using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using FolderScope.Core;

namespace FolderScope.Desktop;

public sealed partial class ScanWindow
{
    private readonly DispatcherTimer _filterDelay = new(DispatcherPriority.Background)
    {
        Interval = TimeSpan.FromMilliseconds(240)
    };
    private readonly ComboBox _resultScope = new()
    {
        ItemsSource = new[] { "全部", "文件", "目录" }, SelectedIndex = 0, Width = 78,
        ToolTip = "在整份扫描结果中查找全部项目、文件或目录"
    };
    private readonly Button _resultFilterButton = MakeButton("筛选");
    private readonly Button _clearSearch = MakeButton("清空");
    private bool _searchRunning;
    private bool _changingSearch;
    private bool HasSearch => _resultScope.SelectedIndex > 0 || _searchInput.Text.Length > 0 || _resultMinimumMiB.Text.Length > 0;

    private StackPanel BuildSearchBar()
    {
        var bar = new StackPanel { Orientation = Orientation.Horizontal };
        bar.Children.Add(_resultScope);
        bar.Children.Add(new TextBlock { Text = "名称或路径", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0) });
        bar.Children.Add(_searchInput);
        bar.Children.Add(new TextBlock { Text = "大于", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0) });
        bar.Children.Add(_resultMinimumMiB);
        bar.Children.Add(new TextBlock { Text = "MiB", VerticalAlignment = VerticalAlignment.Center });
        bar.Children.Add(_resultFilterButton);
        bar.Children.Add(_clearSearch);
        _resultFilterButton.IsEnabled = false;
        _resultFilterButton.ToolTip = "筛选全部扫描结果（Enter）";
        _clearSearch.ToolTip = "清空搜索条件并返回当前目录（Esc）";
        _clearSearch.IsEnabled = false;
        _clearSearch.Click += (_, _) => ClearSearch();
        _resultFilterButton.Click += async (_, _) => await ApplyResultFilters();
        _searchInput.ToolTip = "输入名称或路径自动筛选 · Ctrl+F 聚焦";
        _searchInput.TextChanged += (_, _) => QueueFilter();
        _resultMinimumMiB.TextChanged += (_, _) => QueueFilter();
        _resultScope.SelectionChanged += (_, _) => QueueFilter();
        _filterDelay.Tick += async (_, _) =>
        {
            if (!_busy) await ApplyResultFilters();
        };
        bar.PreviewKeyDown += async (_, e) =>
        {
            if (_resultScope.IsDropDownOpen) return;
            if (e.Key == Key.Enter && e.OriginalSource is TextBox)
            {
                e.Handled = true;
                await ApplyResultFilters();
            }
            else if (e.Key == Key.Escape && HasSearch)
            {
                e.Handled = true;
                ClearSearch();
            }
        };
        Closed += (_, _) => _filterDelay.Stop();
        return bar;
    }

    private void QueueFilter()
    {
        if (_changingSearch) return;
        _clearSearch.IsEnabled = HasSearch;
        if (_searchRunning) _cancellation?.Cancel();
        _filterDelay.Stop();
        _filterDelay.Start();
    }

    private void ClearSearch()
    {
        _changingSearch = true;
        try
        {
            _searchInput.Clear();
            _resultMinimumMiB.Clear();
            _resultScope.SelectedIndex = 0;
        }
        finally { _changingSearch = false; }
        _clearSearch.IsEnabled = false;
        _filterDelay.Stop();
        if (_report is null || !CanBrowseFolders) return;
        SelectFolder(_currentFolderId);
        _status.Text = "已清空搜索条件";
    }

    private async Task ApplyResultFilters()
    {
        if (_busy)
        {
            _filterDelay.Start();
            if (!_searchRunning) _status.Text = "数据就绪后将自动筛选";
            return;
        }
        _filterDelay.Stop();
        if (_report is null) return;
        var query = _searchInput.Text.Trim();
        long? minimumBytes = null;
        if (!string.IsNullOrWhiteSpace(_resultMinimumMiB.Text))
        {
            if (!long.TryParse(_resultMinimumMiB.Text.Trim(), System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out var minimum) || minimum < 0 || minimum > long.MaxValue / 1048576)
            {
                _status.Text = "大小请输入非负整数 MiB";
                return;
            }
            minimumBytes = minimum * 1048576;
        }
        var scope = _resultScope.SelectedIndex switch
        {
            1 => ReportScope.Files,
            2 => ReportScope.Directories,
            _ => ReportScope.All
        };
        if (query.Length == 0 && minimumBytes is null && scope == ReportScope.All)
        {
            SelectFolder(_currentFolderId);
            _status.Text = "已清空搜索条件";
            return;
        }
        var listFilter = _nameFilter;
        bool Matches(ScanNode node) =>
            (minimumBytes is null || NodeSizeStatus.SortableBytes(node) > minimumBytes.Value)
            && listFilter(node) && (query.Length == 0 || node.Path.Contains(query, StringComparison.OrdinalIgnoreCase));
        _searchRunning = true;
        try { await ShowReport("全局筛选", Matches, scope); }
        finally { _searchRunning = false; }
    }

    private async Task ShowReport(string kind, Func<ScanNode, bool>? resultFilter = null, ReportScope? searchScope = null)
    {
        if (_report is null || _busy) return;
        if (kind == "文件和目录") { SelectFolder(_currentFolderId); return; }
        var byAllocation = kind == "全局实际占用排序";
        if (byAllocation && !_report.MeasuresAllocatedSpace)
        {
            _status.Text = "此记录未统计实际占用。请在“扫描”菜单开启统计后重新扫描。";
            return;
        }
        var scope = searchScope ?? (byAllocation || kind.EndsWith("文件和目录") || kind == "最长路径" ? ReportScope.All
            : kind.EndsWith("目录") ? ReportScope.Directories : ReportScope.Files);
        var order = byAllocation ? ReportOrder.LargestAllocated
            : searchScope.HasValue || kind.StartsWith("最大") ? ReportOrder.Largest
            : kind.StartsWith("最旧") ? ReportOrder.Oldest
            : kind.StartsWith("最新") ? ReportOrder.Newest : ReportOrder.LongestPath;
        var report = _report;
        var filter = resultFilter ?? _nameFilter;
        var directoryCounts = _directDirectoryCounts;
        var cache = _fileQueries;
        var budget = CurrentMemoryLimit();
        var (token, request) = BeginListQuery();
        _status.Text = searchScope.HasValue ? "正在筛选…" : "正在整理列表…";
        List<NodeRow> rows;
        string? missingDetails = null;
        bool limited = false;
        const int limit = 10000;
        try
        {
            rows = await Task.Run(() =>
            {
                List<NodeRow> Rank(IEnumerable<ScanNode> candidates)
                {
                    var top = ReportQuery.SelectTop(candidates, scope, order, limit + 1, filter, token);
                    limited = top.Count > limit;
                    return top.Take(limit).Select(n => new NodeRow(n, PercentBase(report, n, report.Root.TotalBytes),
                        n.IsDirectory ? directoryCounts.GetValueOrDefault(n.Id) : 0, report.MeasuresAllocatedSpace, report.MinimumFileBytes)).ToList();
                }

                var nodes = report.Nodes.Skip(1);
                if (report.RetainsFileNodes || scope == ReportScope.Directories) return Rank(nodes);
                if (report.FileDetailsPath is not null)
                {
                    try
                    {
                        var files = cache.Read(report, budget, token);
                        return Rank(scope == ReportScope.Files ? files : nodes.Concat(files));
                    }
                    catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or JsonException)
                    { missingDetails = "文件明细不可读"; }
                }
                else missingDetails = "这次扫描未保存文件明细";
                return scope == ReportScope.Files ? [] : Rank(nodes);
            }, token);
            token.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            if (request == _browseRequest && !_filterDelay.IsEnabled) _status.Text = "已停止查询";
            return;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or IOException or InvalidDataException
            or UnauthorizedAccessException or JsonException or System.Text.RegularExpressions.RegexMatchTimeoutException)
        {
            if (request == _browseRequest) _status.Text = "查询失败，保留之前视图 · " + ex.Message;
            return;
        }
        finally { EndListQuery(); }
        if (request != _browseRequest || !ReferenceEquals(_report, report)) return;
        var count = limited ? "仅显示前 10,000 项" : $"{rows.Count:N0} 项";
        var caption = searchScope.HasValue ? $"筛选结果 · {_resultScope.SelectedItem}" : kind;
        _selectedPath.Text = $"{caption} · {count} · {report.RootPath}";
        var hint = _selectedPath.Text;
        if (byAllocation) hint += " · 占用未知项不参与排序，硬链接按去重占用";
        if (order is ReportOrder.Oldest or ReportOrder.Newest) hint += " · 按修改时间排列";
        if (report.MinimumFileBytes > 0) hint += $" · 仅计入 > {FormatBytes(report.MinimumFileBytes)} 的文件";
        if (_filterDescription.Length > 0) hint += " · 列表筛选 " + _filterDescription;
        _selectedPath.ToolTip = hint;
        _emptyList.Text = missingDetails ?? "没有匹配项，请调整类型、名称或大小";
        _folderPager.Visibility = _filePager.Visibility = Visibility.Collapsed;
        SetRows(rows, showLocation: true);
        TargetForAnalysis(report.Nodes[_currentFolderId]);
        _status.Text = missingDetails is not null
            ? missingDetails + (scope == ReportScope.Files ? "，无法显示文件" : "，仅显示目录")
            : rows.Count == 0 ? "本次筛选完成" : "双击目录进入 · 双击文件定位到所在目录";
        if (!_reportComplete) _status.Text += " · 原扫描为部分结果";
        _chartCancellation?.Cancel();
        ++_chartRequest;
        _chart.SetSummary([]);
    }
}
