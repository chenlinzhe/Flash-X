using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using FolderScope.Core;

namespace FolderScope.Desktop;

public sealed partial class ScanWindow
{
    private readonly Button _recentButton = new()
    {
        Content = "近 7 天新增", Visibility = Visibility.Collapsed,
        Height = 28, MinHeight = 28, Margin = new Thickness(8, 0, 0, 0),
        Padding = new Thickness(10, 1, 10, 1), FontWeight = FontWeights.SemiBold,
        Foreground = new SolidColorBrush(Color.FromRgb(16, 100, 78)),
        Background = new SolidColorBrush(Color.FromRgb(230, 246, 238)),
        BorderBrush = new SolidColorBrush(Color.FromRgb(185, 225, 204))
    };
    private readonly DataGridTextColumn _recentColumn = new()
    {
        Header = "7 天新增", Binding = new Binding(nameof(NodeRow.RecentSize)),
        SortMemberPath = nameof(NodeRow.RecentBytes), Visibility = Visibility.Collapsed,
        MinWidth = 85, Width = 106
    };
    private CancellationTokenSource? _recentCancellation;
    private RecentFiles? _recent;
    private FileDetailStore.QueryCache _fileQueries = new();

    private void SetRows(List<NodeRow> rows, bool showLocation = false)
    {
        foreach (var row in rows) row.RecentBytes = _recent?.BytesFor(row.Node);
        _locationColumn.Visibility = showLocation ? Visibility.Visible : Visibility.Collapsed;
        _table.ItemsSource = !showLocation && _fileDetailsPath is not null
            ? new System.Collections.ObjectModel.ObservableCollection<NodeRow>(rows)
            : rows;
    }

    private void ShowRecentColumn(RecentFiles recent)
    {
        if (_table.ItemsSource is IEnumerable<NodeRow> rows)
            foreach (var row in rows) row.RecentBytes = recent.BytesFor(row.Node);
        _recentColumn.Visibility = Visibility.Visible;
    }

    private void DisplayRecentFiles(ScanReport report, RecentFiles result)
    {
        _recent = result;
        var label = result.EndUtc.ToLocalTime().Date == DateTime.Today
            ? "近 7 天新增" : $"7 天新增 · 截至 {result.EndUtc.ToLocalTime():MM/dd}";
        if (result.Partial) label += "（部分）";
        _recentButton.Content = result.FileCount > 0
            ? $"{label}   {FormatBytes(result.TotalBytes)}  ›"
            : $"{label} · {(result.UnavailableFiles > 0 ? "待核对" : "未发现")}";
        _recentButton.ToolTip = RecentDescription(report, result);
        _recentButton.IsEnabled = true;
        if (_historyPreview is not null) return;
        if (result.FileCount > 0) ShowRecentColumn(result);
        else _recentColumn.Visibility = Visibility.Collapsed;
        if (result.CheckedUtc.HasValue) _table.Items.Refresh();
    }

    private async Task UpdateRecentFiles(ScanReport report)
    {
        _recentCancellation?.Cancel();
        using var cancellation = new CancellationTokenSource();
        _recentCancellation = cancellation;
        var cache = _fileQueries = new FileDetailStore.QueryCache();
        _recent = null;
        _recentColumn.Visibility = Visibility.Collapsed;
        _recentButton.Visibility = Visibility.Visible;
        _recentButton.IsEnabled = false;
        _recentButton.Content = "正在统计近 7 天…";
        _recentButton.ToolTip = null;
        try
        {
            if (report.Root.IncompleteReasons.HasFlag(ScanIncompleteReason.MemoryLimit))
            {
                _recentButton.Content = "内存保护 · 已跳过 7 天统计";
                return;
            }
            var token = cancellation.Token;
            var limit = CurrentMemoryLimit();
            var result = await Task.Run(() => RecentFiles.Calculate(report, token, limit, cache), token);
            if (token.IsCancellationRequested || !ReferenceEquals(report, _report)) return;
            DisplayRecentFiles(report, result);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException
            or ArgumentException or JsonException or OverflowException or System.Security.SecurityException or NotSupportedException)
        {
            if (cancellation.IsCancellationRequested || !ReferenceEquals(report, _report)) return;
            _recentButton.Content = "7 天新增 · 暂不可用";
            _recentButton.ToolTip = ex.Message;
            ToolTipService.SetShowOnDisabled(_recentButton, true);
        }
        finally
        {
            if (ReferenceEquals(_recentCancellation, cancellation)) _recentCancellation = null;
        }
    }

    private static string RecentDescription(ScanReport report, RecentFiles recent)
    {
        var range = $"{recent.StartUtc.ToLocalTime():yyyy/MM/dd HH:mm} 至 {recent.EndUtc.ToLocalTime():yyyy/MM/dd HH:mm}";
        var threshold = report.MinimumFileBytes > 0 ? $" · 仅计入 > {FormatBytes(report.MinimumFileBytes)}" : "";
        var partial = recent.Partial ? " · 数据不完整" : "";
        if (recent.MissingDates > 0) partial += $" · {recent.MissingDates:N0} 项缺少创建时间";
        var check = recent.CheckedUtc is DateTime time
            ? $"\n{time.ToLocalTime():MM/dd HH:mm} 已核对原清单 · 找不到 {recent.MissingFiles:N0} 项 · 不再符合条件 {recent.OutsideCriteria:N0} 项 · 无法核实 {recent.UnavailableFiles:N0} 项"
            : "";
        return $"{range} · 按文件创建时间统计逻辑大小{threshold}{partial}{check}";
    }

    private void ShowRecentFiles()
    {
        if (_busy) { _status.Text = "当前操作完成后可查看新增明细。"; return; }
        if (_report is not { } report || _recent is not { } recent) return;
        var window = new Window
        {
            Owner = this, Title = "Flash-X · 7 天新增", WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Width = Math.Min(980, ActualWidth * 0.95), Height = Math.Min(630, ActualHeight * 0.92),
            MinWidth = 580, MinHeight = 360, Background = Background, FontFamily = FontFamily
        };
        window.Resources.MergedDictionaries.Add(InterfaceTheme.Create());
        var layout = new DockPanel { Margin = new Thickness(18) };
        window.Content = layout;
        var heading = new StackPanel();
        SetTop(heading);
        var titleRow = new DockPanel();
        var refresh = MakeButton("刷新清单");
        refresh.ToolTip = "核对原清单中的文件，更新大小并剔除已删除项。要发现扫描后新建的文件，请重新扫描。";
        DockPanel.SetDock(refresh, Dock.Right);
        titleRow.Children.Add(refresh);
        var total = new TextBlock
        {
            FontSize = 19, FontWeight = FontWeights.SemiBold, Foreground = _recentButton.Foreground,
            VerticalAlignment = VerticalAlignment.Center
        };
        titleRow.Children.Add(total);
        heading.Children.Add(titleRow);
        var description = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            Foreground = Brushes.SlateGray, Margin = new Thickness(0, 5, 0, 12)
        };
        heading.Children.Add(description);
        void UpdateHeading()
        {
            var caption = recent.CheckedUtc.HasValue ? "已核实" : "新增";
            total.Text = $"{caption} {FormatBytes(recent.TotalBytes)}   ·   {recent.FileCount:N0} 个文件";
            description.Text = RecentDescription(report, recent);
        }
        UpdateHeading();
        var toolbar = new StackPanel { Orientation = Orientation.Horizontal };
        SetTop(toolbar);
        var folders = MakeButton("按所在目录");
        var files = MakeButton("新增大文件");
        var drill = MakeButton("查看目录内新增");
        var locate = MakeButton("在主界面查看");
        toolbar.Children.Add(folders);
        toolbar.Children.Add(files);
        toolbar.Children.Add(drill);
        toolbar.Children.Add(locate);
        var hint = new TextBlock { Margin = new Thickness(0, 8, 0, 8), TextWrapping = TextWrapping.Wrap };
        SetTop(hint);
        var grid = new DataGrid
        {
            AutoGenerateColumns = false, IsReadOnly = true, CanUserAddRows = false,
            SelectionMode = DataGridSelectionMode.Single, EnableRowVirtualization = true
        };
        layout.Children.Add(grid);
        void SetTop(UIElement element)
        {
            DockPanel.SetDock(element, Dock.Top);
            layout.Children.Add(element);
        }
        void Column(string title, string field, string sort, double width)
        {
            grid.Columns.Add(new DataGridTextColumn
            {
                Header = title, Binding = new Binding(field), SortMemberPath = sort,
                Width = width == 0 ? new DataGridLength(1, DataGridLengthUnitType.Star) : new DataGridLength(width),
                MinWidth = width == 0 ? 240 : 70
            });
        }
        ScanNode? selection = null;
        using var lifetime = new CancellationTokenSource();
        window.Closed += (_, _) => lifetime.Cancel();
        ScanNode? openFolder = null;
        void ShowList(bool byFolder, ScanNode? parent = null, IReadOnlyList<ScanNode>? direct = null)
        {
            openFolder = parent;
            grid.ItemsSource = null;
            grid.Columns.Clear();
            folders.IsEnabled = !byFolder;
            files.IsEnabled = byFolder || direct is not null;
            drill.Visibility = byFolder ? Visibility.Visible : Visibility.Collapsed;
            drill.IsEnabled = false;
            locate.IsEnabled = false;
            Column(byFolder ? "所在目录" : "文件路径", "Path", "Path", 0);
            Column("新增大小", "Size", "Bytes", 116);
            if (byFolder)
            {
                Column("文件数", "Count", "Count", 78);
                Column("最大新增文件", "LargestName", "LargestName", 186);
                grid.ItemsSource = recent.Groups.Select(g => new
                {
                    Node = g.Directory, g.Directory.Path, g.Bytes, Size = FormatBytes(g.Bytes), g.Count, g.LargestName
                }).ToList();
            }
            else
            {
                Column("创建时间", "Created", "Created", 165);
                grid.ItemsSource = (direct ?? recent.Largest).Select(f => new
                {
                    Node = f, f.Path, Bytes = f.TotalBytes, Size = FormatBytes(f.TotalBytes),
                    Created = f.CreatedUtc?.ToLocalTime().ToString("yyyy-MM-dd HH:mm")
                }).ToList();
            }
            hint.Text = recent.FileCount == 0 ? "已核实范围内没有符合条件的新建文件。"
                : (byFolder ? "每个文件仅计入直属目录。主列表的 7 天新增包含子目录。" : "按新建文件的逻辑大小排列。")
                  + $" 显示最大的 {grid.Items.Count:N0} 项。";
            if (parent is not null)
                hint.Text = $"{parent.Path} · 直属新增文件，显示最大的 {grid.Items.Count:N0} 项";
        }
        grid.SelectedValuePath = "Node";
        CancellationTokenSource? refreshing = null;
        refresh.Click += async (_, _) =>
        {
            if (refreshing is not null)
            {
                refreshing.Cancel();
                refresh.IsEnabled = false;
                return;
            }
            using var request = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
            refreshing = request;
            refresh.Content = "取消刷新";
            var byFolder = !folders.IsEnabled;
            var parent = openFolder;
            var children = parent is null ? null : _children.GetValueOrDefault(parent.Id);
            toolbar.IsEnabled = grid.IsEnabled = false;
            hint.Text = "正在核对原清单的文件大小和创建时间…";
            try
            {
                var limit = CurrentMemoryLimit();
                var (updated, direct) = await Task.Run(() =>
                {
                    var result = RecentFiles.Refresh(report, request.Token, limit);
                    var filesInFolder = parent is null ? null : result.FolderFiles(report, parent.Id, children ?? [], request.Token);
                    return (result, filesInFolder);
                }, request.Token);
                request.Token.ThrowIfCancellationRequested();
                if (!ReferenceEquals(report, _report)) return;
                recent = updated;
                DisplayRecentFiles(report, updated);
                UpdateHeading();
                if (direct is { Count: 0 }) ShowList(true);
                else ShowList(byFolder, parent, direct);
            }
            catch (OperationCanceledException) when (request.IsCancellationRequested)
            { hint.Text = "已取消刷新，保留原清单。"; }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException
                or ArgumentException or JsonException or OverflowException or System.Security.SecurityException or NotSupportedException)
            { hint.Text = "刷新失败，保留原清单：" + ex.Message; }
            finally
            {
                refreshing = null;
                refresh.Content = "刷新清单";
                refresh.IsEnabled = toolbar.IsEnabled = grid.IsEnabled = true;
            }
        };
        grid.SelectionChanged += (_, _) =>
        {
            locate.IsEnabled = grid.SelectedValue is ScanNode;
            drill.IsEnabled = grid.SelectedValue is ScanNode { IsDirectory: true };
        };
        drill.Click += async (_, _) =>
        {
            if (grid.SelectedValue is not ScanNode { IsDirectory: true } parent) return;
            var token = lifetime.Token;
            refresh.IsEnabled = toolbar.IsEnabled = grid.IsEnabled = false;
            hint.Text = "正在读取目录内的新建文件…";
            try
            {
                var children = _children.GetValueOrDefault(parent.Id);
                var direct = await Task.Run(() => recent.FolderFiles(report, parent.Id, children ?? [], token), token);
                if (token.IsCancellationRequested) return;
                ShowList(false, parent, direct);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or JsonException or ArgumentException)
            { hint.Text = "新增明细读取失败：" + ex.Message; }
            finally { refresh.IsEnabled = toolbar.IsEnabled = grid.IsEnabled = true; }
        };
        void OpenSelection()
        {
            if (grid.SelectedValue is not ScanNode selected) return;
            selection = selected;
            window.DialogResult = true;
        }
        locate.Click += (_, _) => OpenSelection();
        grid.MouseDoubleClick += (_, e) =>
        {
            if (ItemsControl.ContainerFromElement(grid, e.OriginalSource as DependencyObject) is DataGridRow)
                OpenSelection();
        };
        folders.Click += (_, _) => ShowList(true);
        files.Click += (_, _) => ShowList(false);
        ShowList(true);
        if (window.ShowDialog() != true || selection is null || !ReferenceEquals(report, _report)) return;
        if (selection.IsDirectory) OpenFolder(selection.Id);
        else LocateEntry(selection);
    }
}
