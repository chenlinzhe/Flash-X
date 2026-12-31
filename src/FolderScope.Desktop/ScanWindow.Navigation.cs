using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using FolderScope.Core;

namespace FolderScope.Desktop;

public sealed partial class ScanWindow
{
    private readonly ContextMenu _treeMenu = new();
    private ScanNode? _treeContextNode;

    private void ConfigureNavigation()
    {
        var openFolder = new MenuItem { Header = "在资源管理器中打开" };
        var copyFolder = new MenuItem { Header = "复制完整路径" };
        openFolder.Click += (_, _) => { if (_treeContextNode is not null) OpenInExplorer(_treeContextNode.Path); };
        copyFolder.Click += (_, _) => { if (_treeContextNode is not null) CopyPath(_treeContextNode); };
        _treeMenu.Items.Add(openFolder);
        _treeMenu.Items.Add(copyFolder);
        AddAnalysisActions(_treeMenu, () => _treeContextNode);
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.F && Keyboard.Modifiers == ModifierKeys.Control)
            {
                _searchInput.Focus();
                _searchInput.SelectAll();
                e.Handled = true;
            }
            else if (e.SystemKey == Key.Up && Keyboard.Modifiers == ModifierKeys.Alt
                && !_analysisChat.IsKeyboardFocusWithin && !_scanScope.IsDropDownOpen && !_resultScope.IsDropDownOpen)
            {
                NavigateUp();
                e.Handled = true;
            }
        };

        _tree.PreviewKeyDown += (_, e) =>
        {
            if (_tree.SelectedItem is not TreeViewItem { Tag: int id } item) return;
            if (e.Key == Key.Back && Keyboard.Modifiers == ModifierKeys.None)
            {
                NavigateUp();
                e.Handled = true;
            }
            else if (e.Key == Key.C && Keyboard.Modifiers == (ModifierKeys.Control | ModifierKeys.Shift))
            {
                if (_historyPreview is not null && item.DataContext is ValueTuple<ScanNode, long> preview)
                    CopyPath(preview.Item1);
                else if (_report is not null) CopyPath(_report.Nodes[id]);
                e.Handled = true;
            }
        };
        _table.PreviewKeyDown += (_, e) =>
        {
            if (Keyboard.Modifiers == (ModifierKeys.Control | ModifierKeys.Shift) && e.Key == Key.C
                && _table.SelectedItem is NodeRow selected)
            {
                CopyPath(selected.Node);
                e.Handled = true;
                return;
            }
            if (Keyboard.Modifiers != ModifierKeys.None) return;
            if (e.Key == Key.Back) NavigateUp();
            else if (e.Key == Key.Enter && _table.SelectedItem is NodeRow row) ActivateRow(row.Node);
            else if (e.Key == Key.Escape && HasSearch) ClearSearch();
            else if (e.Key == Key.Escape && _locationColumn.Visibility == Visibility.Visible && CanBrowseFolders)
                SelectFolder(_currentFolderId);
            else return;
            e.Handled = true;
        };
        _table.MouseDoubleClick += (_, e) =>
        {
            if (e.ChangedButton != MouseButton.Left || e.OriginalSource is not DependencyObject source) return;
            var row = ItemsControl.ContainerFromElement(_table, source) as DataGridRow;
            if (row?.Item is not NodeRow entry) return;
            e.Handled = true;
            ActivateRow(entry.Node);
        };
        _table.SelectionChanged += (_, _) =>
        {
            if (_historyPreview is null && _report is not null && _table.SelectedItem is NodeRow row)
                TargetForAnalysis(row.Node);
        };

        var menu = new ContextMenu();
        var locate = new MenuItem { Header = "定位到所在目录" };
        var open = new MenuItem { Header = "在资源管理器中查看" };
        var copy = new MenuItem { Header = "复制完整路径", InputGestureText = "Ctrl+Shift+C" };
        menu.Items.Add(locate);
        menu.Items.Add(open);
        menu.Items.Add(copy);
        _table.ContextMenu = menu;
        ScanNode? contextNode = null;
        _table.ContextMenuOpening += (_, e) =>
        {
            var row = ItemsControl.ContainerFromElement(_table, e.OriginalSource as DependencyObject) as DataGridRow;
            var entry = row?.Item as NodeRow;
            if (e.CursorLeft == -1 && e.CursorTop == -1) entry = _table.SelectedItem as NodeRow;
            if (entry is null || _historyPreview is not null || !CanBrowseFolders)
            {
                e.Handled = true;
                return;
            }
            _table.SelectedItem = entry;
            contextNode = entry.Node;
            locate.IsEnabled = contextNode.ParentId.HasValue;
        };
        locate.Click += (_, _) => { if (contextNode is not null) LocateEntry(contextNode); };
        open.Click += (_, _) => { if (contextNode is not null) OpenInExplorer(contextNode.Path); };
        copy.Click += (_, _) => { if (contextNode is not null) CopyPath(contextNode); };
        AddAnalysisActions(menu, () => contextNode);
    }

    private void CopyPath(ScanNode node)
    {
        try
        {
            Clipboard.SetText(node.Path);
            _status.Text = "已复制路径 · " + node.Path;
        }
        catch (System.Runtime.InteropServices.ExternalException)
        {
            _status.Text = "剪贴板正在使用，请重试。";
        }
    }

    private void TargetForAnalysis(ScanNode node)
    {
        if (_report is not { } report) return;
        _analysisChat.SetTarget(report, node.Id, node.Path, () => BuildAnalysisMaterial(report, node));
    }

    private void ActivateRow(ScanNode node)
    {
        if (_historyPreview is not null)
        {
            if (node.IsDirectory && _tree.SelectedItem is TreeViewItem current)
            {
                current.IsExpanded = true;
                var item = current.Items.OfType<TreeViewItem>().FirstOrDefault(child => Equals(child.Tag, node.Id));
                if (item is not null) item.IsSelected = true;
            }
            return;
        }
        if (!CanBrowseFolders || _report is null) return;
        if (node.IsDirectory) OpenFolder(node.Id);
        else if (node.ParentId.HasValue && (_locationColumn.Visibility == Visibility.Visible || node.ParentId != _currentFolderId))
            LocateEntry(node);
        else OpenInExplorer(node.Path);
    }

    private void OpenFolder(int id, ScanNode? highlight = null)
    {
        if (_report is null || _historyPreview is not null || !CanBrowseFolders) return;
        ShowFolderPage(id, 0, highlight);
        SyncTree(id);
    }

    private void LocateEntry(ScanNode node)
    {
        if (node.ParentId is int parent) OpenFolder(parent, node);
    }

    private void HighlightEntry(ScanNode target)
    {
        var row = _table.Items.OfType<NodeRow>().FirstOrDefault(item =>
            item.Node.IsDirectory == target.IsDirectory && item.Node.Path.Equals(target.Path, StringComparison.Ordinal));
        if (row is null)
        {
            _status.Text = "已打开所在目录，当前列表筛选条件隐藏了目标。";
            return;
        }
        _table.SelectedItem = row;
        _table.ScrollIntoView(row);
        _status.Text = "已定位 · " + target.Path;
    }

    // Select the matching branch for a jump from search, the chart or the recent-files list.
    // Reuse expanded branches and only materialize the relevant page of a wide directory.
    private void SyncTree(int id)
    {
        if (_report is null || _tree.Items.Count == 0 || _tree.Items[0] is not TreeViewItem { Tag: 0 } root) return;
        if (_tree.SelectedItem is TreeViewItem selected && Equals(selected.Tag, id)) return;
        var ancestors = new Stack<int>();
        for (var cursor = id; cursor != 0; cursor = _report.Nodes[cursor].ParentId!.Value)
            ancestors.Push(cursor);
        var current = root;
        _restoringHistoryView = true;
        try
        {
            while (ancestors.TryPop(out var next))
            {
                var child = current.Items.OfType<TreeViewItem>().FirstOrDefault(item => Equals(item.Tag, next));
                if (child is null)
                {
                    var parent = (int)current.Tag;
                    if (!_children.TryGetValue(parent, out var siblings)) return;
                    var index = 0;
                    foreach (var sibling in siblings)
                    {
                        if (sibling.Id == next) break;
                        if (sibling.IsDirectory) index++;
                    }
                    PopulateTreePage(current, parent, index / TreePageSize * TreePageSize);
                    child = current.Items.OfType<TreeViewItem>().FirstOrDefault(item => Equals(item.Tag, next));
                    if (child is null) return;
                }
                current.IsExpanded = true;
                current = child;
            }
            current.IsSelected = true;
            if (current.Header is FrameworkElement header) header.BringIntoView();
            else current.BringIntoView();
        }
        finally { _restoringHistoryView = false; }
    }
}
