using System.IO;
using System.Text.Json;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using FolderScope.Core;
using Microsoft.Win32;

namespace FolderScope.Desktop;

public static class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        if (args.Length > 0 && args[0] == "--watch-responsiveness")
        {
            if (args.Length == 3 && int.TryParse(args[1], out var processId) && long.TryParse(args[2], out var startTicks))
                ResponsivenessWatchdog.Watch(processId, startTicks);
            return;
        }
        void RecordLifecycle(string stage)
        {
            try
            {
                var directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FolderScope");
                Directory.CreateDirectory(directory);
                File.AppendAllText(Path.Combine(directory, $"lifecycle-{Environment.ProcessId}.log"), $"{DateTime.UtcNow:O} {stage}{Environment.NewLine}");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
        }
        RecordLifecycle("starting");
        AppDomain.CurrentDomain.UnhandledException += (_, e) => RecordLifecycle("unhandled-" + e.ExceptionObject.GetType().Name);
        AppDomain.CurrentDomain.ProcessExit += (_, _) => RecordLifecycle("process-exit-code-" + Environment.ExitCode);
        var protection = Task.Run(ResponsivenessWatchdog.Start);
        var application = new Application();
        var window = new ScanWindow(args.FirstOrDefault() == "--snapshot" ? null : args.FirstOrDefault(), args.Length == 2 && args[0] == "--snapshot" ? args[1] : null);
        try { protection.GetAwaiter().GetResult(); }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        { MessageBox.Show("无响应保护未能启动：" + ex.Message, "Flash-X"); return; }
        void ProtectionFailed(string reason) => window.Dispatcher.BeginInvoke(new Action(() => window.ReportProtectionFailure(reason)));
        ResponsivenessWatchdog.ProtectionFailed += ProtectionFailed;
        if (ResponsivenessWatchdog.FailureReason is string failure) window.ReportProtectionFailure(failure);
        window.Closed += (_, _) => RecordLifecycle("window-closed");
        application.Exit += (_, e) => RecordLifecycle("application-exit-code-" + e.ApplicationExitCode);
        try { application.Run(window); }
        finally { ResponsivenessWatchdog.ProtectionFailed -= ProtectionFailed; }
    }
}

public sealed partial class ScanWindow : Window
{
    private readonly TextBlock _protectionWarning = new() { TextWrapping = TextWrapping.Wrap, Foreground = Brushes.DarkRed, Visibility = Visibility.Collapsed };
    public void ReportProtectionFailure(string reason)
    {
        _protectionWarning.Text = "无响应保护失效，已请求停止当前操作，请重新启动程序：" + reason;
        _protectionWarning.Visibility = Visibility.Visible;
        _cancellation?.Cancel();
    }
    private string _scanTarget = ComputerScanner.SelectionName;
    private readonly ComboBox _scanScope = new();
    private readonly TextBox _path = new() { Height = 32, MinWidth = 90, Margin = new Thickness(6, 0, 0, 0), IsReadOnly = true, VerticalContentAlignment = VerticalAlignment.Center, ToolTip = "当前扫描目标；选择盘符或目录后自动更新" };
    private readonly TextBlock _summary = new() { FontSize = 13, FontWeight = FontWeights.Medium, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 7, 0, 8) };
    private readonly TextBlock _status = new() { TextWrapping = TextWrapping.NoWrap, TextTrimming = TextTrimming.CharacterEllipsis, Height = 19, FontSize = 11, Foreground = Brushes.SlateGray, Margin = new Thickness(0, 9, 0, 0) };
    private readonly Button _upButton = new()
    {
        Content = "↑", ToolTip = "返回上一级目录", IsEnabled = false,
        Width = 28, Height = 26, MinHeight = 0, FontSize = 16,
        Padding = new Thickness(0), Margin = new Thickness(0, 0, 8, 0)
    };
    private readonly TextBlock _selectedPath = new() { TextTrimming = TextTrimming.CharacterEllipsis, FontSize = 12, Foreground = Brushes.SlateGray, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _emptyList = new()
    {
        Text = "选择盘符或目录，点击扫描", IsHitTestVisible = false, FontSize = 12,
        HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
        Foreground = Brushes.SlateGray, Margin = new Thickness(8, 30, 8, 0),
        TextTrimming = TextTrimming.CharacterEllipsis
    };
    private const int FolderPageSize = 10000;
    private const int TreePageSize = 2000;
    private readonly StackPanel _folderPager = new() { Orientation = Orientation.Horizontal, Visibility = Visibility.Collapsed };
    private readonly Button _folderPrevious = PageButton("列表上一页", "‹");
    private readonly Button _folderNext = PageButton("列表下一页", "›");
    private readonly TextBlock _folderPageLabel = PageLabel();
    private int _folderPageOffset;
    private CancellationTokenSource? _browseCancellation;
    private long _browseRequest;
    private int _browseOffset;
    private readonly StackPanel _filePager = new() { Orientation = Orientation.Horizontal, Visibility = Visibility.Collapsed };
    private readonly Button _filePrevious = PageButton("文件上一页", "‹");
    private readonly Button _fileNext = PageButton("文件下一页", "›");
    private readonly TextBlock _filePageLabel = PageLabel();
    private readonly TreeView _tree = new();
    private readonly TextBlock _historyLabel = new() { Text = "暂无扫描记录", TextTrimming = TextTrimming.CharacterEllipsis,
        FontSize = 11, VerticalAlignment = VerticalAlignment.Center };
    private readonly Button _historySelector = new() { Height = 26, MinHeight = 26, Padding = new Thickness(8, 2, 8, 2),
        HorizontalContentAlignment = HorizontalAlignment.Stretch };
    private DateTime? _historyFinishedUtc;
    private ScanHistoryOverview? _historyPreview;
    private int _previewNodeId;
    private bool _restoringHistoryView;
    private (string Path, long Length, DateTime WriteUtc)? _loadedSnapshot;
    private bool _selectingTreeContext;
    private readonly DataGrid _table = new() { AutoGenerateColumns = false, EnableRowVirtualization = true, EnableColumnVirtualization = true, IsReadOnly = true, CanUserAddRows = false, CanUserDeleteRows = false, SelectionMode = DataGridSelectionMode.Single };
    private readonly DataGridTextColumn _allocatedColumn = new()
    {
        Header = "占用空间（去重累计）", Width = 160, MinWidth = 110,
        Binding = new Binding(nameof(NodeRow.Allocated)), SortMemberPath = "Node.TotalAllocatedBytes",
        Visibility = Visibility.Collapsed
    };
    private readonly DataGridTextColumn _locationColumn = new()
    {
        Header = "所在目录", Width = 210, MinWidth = 110, Binding = new Binding(nameof(NodeRow.Location)),
        SortMemberPath = nameof(NodeRow.Location), Visibility = Visibility.Collapsed
    };
    private readonly Button _scan = MakeButton("扫描");
    private readonly Button _browseButton = MakeButton("选目录");
    private readonly Button _cancel = MakeButton("停止");
    private readonly Button _export = MakeButton("导出报告");
    private ScanReport? _report;
    private Dictionary<int, List<ScanNode>> _children = [];
    private IReadOnlyDictionary<int, int> _directDirectoryCounts = new Dictionary<int, int>();
    private CancellationTokenSource? _cancellation;
    private bool _busy;
    private int _memoryBudgetGiB = 8;
    private readonly MenuItem _memoryMode = new() { Header = "内存明细", IsCheckable = true, ToolTip = "把文件与目录一起保留在内存中，适合较小的扫描范围" };
    private bool _measureAllocatedSpace;
    private readonly MenuItem _diskMode = new() { Header = "磁盘明细（推荐）", IsCheckable = true, IsChecked = true, ToolTip = "按需载入文件，支持全局筛选和近 7 天新增" };
    private string? _fileDetailsPath;
    private int _detailPageOffset;
    private int _detailPageFolder = -1;
    private bool _detailHasMore;
    private ScanReport? _fileDetailsReport;
    private readonly MenuItem _compactMode = new() { Header = "仅目录汇总", IsCheckable = true, ToolTip = "只保留目录统计，节省内存和磁盘空间，无法查询单个文件或统计近 7 天新增" };
    private int _currentFolderId;
    private readonly SizeChart _chart = new();
    private long _chartRequest;
    private CancellationTokenSource? _chartCancellation;
    private readonly Dictionary<int, IReadOnlyList<ScanNode>> _chartSummaries = [];
    private readonly AnalysisChat _analysisChat = new();
    private readonly Grid _details = new();
    private readonly RowDefinition _chartRow = new() { Height = new GridLength(220), MinHeight = 140 };
    private readonly RowDefinition _chartSplitterRow = new() { Height = new GridLength(6) };
    // Only explicit list filters persist when browsing into or out of search results.
    private Func<ScanNode, bool> _nameFilter = _ => true;
    private bool _runningListQuery;
    private bool CanBrowseFolders => !_busy || _runningListQuery;
    private readonly TextBox _searchInput = new() { Height = 32, Width = 224, Margin = new Thickness(8, 0, 0, 0), ToolTip = "按名称或路径筛选整份扫描结果" };
    private readonly TextBox _resultMinimumMiB = new() { Height = 32, Width = 62, HorizontalContentAlignment = HorizontalAlignment.Center, Margin = new Thickness(8, 0, 7, 0), ToolTip = "筛选整份扫描中严格大于此 MiB 值的项目；留空取消大小筛选" };
    private string _filterDescription = "";
    private bool _filterExclude;
    private string _nameMasks = "";
    private NodeFilterOptions? _advancedFilter;
    private readonly ProgressBar _progress = new() { Height = 8, Visibility = Visibility.Hidden, Margin = new Thickness(0, 4, 0, 0) };

    public ScanWindow(string? initialPath, string? snapshotPath = null)
    {
        Title = "Flash-X v2026.12.31.1 · 磁盘空间分析";
        var area = SystemParameters.WorkArea;
        MinWidth = Math.Min(800, area.Width * 0.96);
        MinHeight = Math.Min(530, area.Height * 0.96);
        Width = Math.Clamp(area.Width * 0.86, MinWidth, 1680);
        Height = Math.Clamp(area.Height * 0.88, MinHeight, 1100);
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Resources.MergedDictionaries.Add(InterfaceTheme.Create());
        FontFamily = new FontFamily("Segoe UI, Microsoft YaHei UI"); FontSize = 13;
        Background = new SolidColorBrush(Color.FromRgb(244, 246, 249));
        var outer = new DockPanel { Margin = new Thickness(14) };
        var menuRow = new DockPanel { Height = 26, Margin = new Thickness(0, 0, 0, 5) };
        var settingsButton = new Button
        {
            Content = new System.Windows.Shapes.Path
            {
                Data = Geometry.Parse("F0 M8,0 L10,0 L10.6,2.3 L12,2.9 L14.1,1.7 L15.5,3.1 L14.3,5.2 L14.9,6.6 L17.2,7.2 L17.2,9.2 L14.9,9.8 L14.3,11.2 L15.5,13.3 L14.1,14.7 L12,13.5 L10.6,14.1 L10,16.4 L8,16.4 L7.4,14.1 L6,13.5 L3.9,14.7 L2.5,13.3 L3.7,11.2 L3.1,9.8 L0.8,9.2 L0.8,7.2 L3.1,6.6 L3.7,5.2 L2.5,3.1 L3.9,1.7 L6,2.9 L7.4,2.3 Z M11.7,8.2 A2.7,2.7 0 1 0 6.3,8.2 A2.7,2.7 0 1 0 11.7,8.2 Z"),
                Fill = Brushes.SlateGray, Width = 16, Height = 16, Stretch = Stretch.Uniform
            },
            Width = 26,
            Height = 26,
            MinHeight = 26,
            Padding = new Thickness(0),
            Background = Brushes.Transparent,
            VerticalAlignment = VerticalAlignment.Center,
            ToolTip = "设置 AI 模型和分析提示词"
        };
        System.Windows.Automation.AutomationProperties.SetName(settingsButton, "模型设置");
        settingsButton.Click += (_, _) => { ModelSettings.Edit(this); _analysisChat.RefreshModels(); };
        DockPanel.SetDock(settingsButton, Dock.Right);
        menuRow.Children.Add(settingsButton);
        var menu = BuildMenu();
        menu.Margin = new Thickness(0);
        menu.VerticalAlignment = VerticalAlignment.Center;
        foreach (MenuItem item in menu.Items) item.Padding = new Thickness(8, 2, 8, 2);
        DockPanel.SetDock(menu, Dock.Left);
        menuRow.Children.Add(menu);
        var dragArea = new Border { Background = Brushes.Transparent };
        dragArea.MouseLeftButtonDown += (_, e) =>
        {
            if (e.ClickCount == 2)
                WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
            else if (e.LeftButton == System.Windows.Input.MouseButtonState.Pressed)
                DragMove();
        };
        menuRow.Children.Add(dragArea);
        DockPanel.SetDock(menuRow, Dock.Top);
        outer.Children.Add(menuRow);
        var top = new StackPanel(); DockPanel.SetDock(top, Dock.Top); top.Children.Add(_protectionWarning);
        var drives = _scanScope;
        drives.Height = 32; drives.Width = 130; drives.Margin = new Thickness(0, 0, 2, 0);
        drives.VerticalContentAlignment = VerticalAlignment.Center;
        drives.Items.Add("整个电脑");
        var driveNames = DriveInfo.GetDrives().Select(d => d.Name).OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToArray();
        foreach (var driveName in driveNames) drives.Items.Add(driveName);
        drives.SelectedIndex = 0;
        _path.Text = ComputerScanner.SelectionName;
        drives.SelectionChanged += (_, _) =>
        {
            if (drives.SelectedItem is string selected && selected != ComputerScanner.SelectionName) _scanTarget = _path.Text = selected;
            else _scanTarget = _path.Text = ComputerScanner.SelectionName;
        };
        var scanBar = new DockPanel { Height = 28, Margin = new Thickness(0, 0, 0, 5) };
        void AddRight(FrameworkElement item) { DockPanel.SetDock(item, Dock.Right); scanBar.Children.Add(item); }
        DockPanel.SetDock(drives, Dock.Left); scanBar.Children.Add(drives);
        var browse = _browseButton;
        browse.Click += (_, _) =>
        {
            var selected = drives.SelectedItem as string;
            var picker = new OpenFolderDialog
            {
                Title = "选择扫描目录",
                InitialDirectory = selected is null or "整个电脑" ? null : _scanTarget
            };
            if (picker.ShowDialog(this) == true) SetTargetPath(picker.FolderName);
        };
        DockPanel.SetDock(browse, Dock.Left); scanBar.Children.Add(browse);
        _scan.Background = new SolidColorBrush(Color.FromRgb(19, 109, 82)); _scan.Foreground = Brushes.White;
        AddRight(_export); AddRight(_cancel); AddRight(_scan);
        AddRight(new TextBlock { Text = "MiB", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(5, 0, 2, 0) });
        AddRight(_detailMinimum);
        AddRight(new TextBlock { Text = "只统计文件 >", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 6, 0) });
        _export.ToolTip = "导出 AI 分析摘要（包含最大目录、最大文件及异常说明），或保存 JSON/CSV/XML 扫描统计。";
        scanBar.Children.Add(_path);
        top.Children.Add(scanBar);
        var search = BuildSearchBar();
        var filterRow = new DockPanel();
        var historyButton = _historySelector;
        var historyContent = new DockPanel();
        var historyArrow = new TextBlock { Text = "⌄", FontSize = 12, Margin = new Thickness(6, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        DockPanel.SetDock(historyArrow, Dock.Right);
        historyContent.Children.Add(historyArrow);
        historyContent.Children.Add(_historyLabel);
        historyButton.Content = historyContent;
        historyButton.ToolTip = "载入最近三次扫描记录";
        System.Windows.Automation.AutomationProperties.SetName(historyButton, "最近三次扫描");
        historyButton.SetResourceReference(StyleProperty, "HistoryMenuButton");
        historyButton.Click += (_, _) =>
        {
            if (_busy && _interruptible is null) { _status.Text = "当前操作完成后可切换扫描记录。"; return; }
            var menu = new ContextMenu { PlacementTarget = historyButton, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
            FillHistoryMenu(menu);
            historyButton.ContextMenu = menu;
            menu.IsOpen = true;
        };
        DockPanel.SetDock(search, Dock.Left);
        filterRow.Children.Add(search);
        _recentButton.HorizontalAlignment = HorizontalAlignment.Right;
        _recentButton.Click += (_, _) => ShowRecentFiles();
        filterRow.Children.Add(_recentButton);
        filterRow.SizeChanged += (_, _) =>
            _searchInput.Width = Math.Clamp(filterRow.ActualWidth - 670, 90, 260);
        filterRow.Height = 28;
        top.Children.Add(filterRow);
        // Compact only the main command rows; preserve settings and chat control sizes.
        foreach (var control in scanBar.Children.OfType<Control>().Concat(search.Children.OfType<Control>()))
        {
            control.Height = control.MinHeight = 28;
            control.Padding = new Thickness(8, 2, 8, 2);
        }
        top.Children.Add(_summary);
        outer.Children.Add(top);
        var footer = new StackPanel(); DockPanel.SetDock(footer, Dock.Bottom);
        footer.Children.Add(_status);
        _status.Cursor = System.Windows.Input.Cursors.Hand;
        _status.MouseLeftButtonUp += (_, _) => ShowIssues();
        _status.SetBinding(ToolTipProperty, new Binding(nameof(TextBlock.Text))
        {
            Source = _status, StringFormat = "{0}\n点击查看扫描问题明细"
        });
        footer.Children.Add(_progress);
        outer.Children.Add(footer);
        var body = new Grid();
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star), MinWidth = 130 });
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(8) });
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(3, GridUnitType.Star), MinWidth = 320 });
        VirtualizingStackPanel.SetIsVirtualizing(_tree, true);
        VirtualizingStackPanel.SetVirtualizationMode(_tree, VirtualizationMode.Recycling);
        var directoryPane = new DockPanel();
        DockPanel.SetDock(historyButton, Dock.Top);
        directoryPane.Children.Add(historyButton);
        directoryPane.Children.Add(_tree);
        _tree.BorderThickness = new Thickness(0);
        body.Children.Add(new Border
        {
            BorderBrush = new SolidColorBrush(Color.FromRgb(224, 231, 235)),
            BorderThickness = new Thickness(1),
            Background = Brushes.White,
            Child = directoryPane
        });
        var splitter = new GridSplitter { Width = 8, HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch, Background = Brushes.Transparent,
            ResizeDirection = GridResizeDirection.Columns, ResizeBehavior = GridResizeBehavior.PreviousAndNext };
        System.Windows.Automation.AutomationProperties.SetName(splitter, "左右窗格分隔条");
        Grid.SetColumn(splitter, 1);
        body.Children.Add(splitter);

        var right = new Grid { Margin = new Thickness(6, 0, 0, 0) };
        right.RowDefinitions.Add(new RowDefinition { Height = new GridLength(3, GridUnitType.Star), MinHeight = 100 });
        right.RowDefinitions.Add(new RowDefinition { Height = new GridLength(8) });
        right.RowDefinitions.Add(new RowDefinition { Height = new GridLength(2, GridUnitType.Star), MinHeight = 153 });
        Grid.SetColumn(right, 2);
        body.Children.Add(right);
        var chatSplitter = new GridSplitter { Height = 8, HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch, Background = new SolidColorBrush(Color.FromRgb(232, 238, 241)),
            ResizeDirection = GridResizeDirection.Rows, ResizeBehavior = GridResizeBehavior.PreviousAndNext };
        System.Windows.Automation.AutomationProperties.SetName(chatSplitter, "列表和聊天分隔条");
        Grid.SetRow(chatSplitter, 1);
        right.Children.Add(chatSplitter);
        var chatSurface = new Border { Child = _analysisChat, Background = Brushes.White,
            BorderBrush = new SolidColorBrush(Color.FromRgb(217, 227, 234)), BorderThickness = new Thickness(1) };
        Grid.SetRow(chatSurface, 2);
        right.Children.Add(chatSurface);
        var details = _details;
        right.Children.Add(details);
        ScrollViewer.SetVerticalScrollBarVisibility(_table, ScrollBarVisibility.Auto);
        ScrollViewer.SetHorizontalScrollBarVisibility(_table, ScrollBarVisibility.Auto);
        details.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        details.RowDefinitions.Add(new RowDefinition { MinHeight = 66 });
        details.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        details.RowDefinitions.Add(_chartSplitterRow); details.RowDefinitions.Add(_chartRow);
        _summary.SetBinding(ToolTipProperty, new Binding("Text") { Source = _summary });
        // Adding file details asynchronously must not move the table under the pointer.
        var pathRow = new DockPanel { Height = 26, Margin = new Thickness(0, 0, 0, 5) };
        System.Windows.Automation.AutomationProperties.SetName(_upButton, "返回上一级目录");
        _upButton.Click += (_, _) => NavigateUp();
        DockPanel.SetDock(_upButton, Dock.Left);
        pathRow.Children.Add(_upButton);
        _folderPrevious.Click += (_, _) => SelectFolder(_currentFolderId, Math.Max(0, _folderPageOffset - FolderPageSize));
        _folderNext.Click += (_, _) => SelectFolder(_currentFolderId, _folderPageOffset + FolderPageSize);
        _folderPager.Children.Add(_folderPrevious); _folderPager.Children.Add(_folderPageLabel); _folderPager.Children.Add(_folderNext);
        _filePrevious.Click += (_, _) => BeginFolderFiles(Math.Max(0, _browseOffset - 1000));
        _fileNext.Click += (_, _) => BeginFolderFiles(_browseOffset + 1000);
        _filePager.Children.Add(_filePrevious); _filePager.Children.Add(_filePageLabel); _filePager.Children.Add(_fileNext);
        foreach (var pager in new[] { _filePager, _folderPager })
        {
            pager.Margin = new Thickness(6, 0, 0, 0);
            DockPanel.SetDock(pager, Dock.Right);
            pathRow.Children.Add(pager);
        }
        pathRow.Children.Add(_selectedPath);
        details.Children.Add(pathRow);
        var chartPanel = new DockPanel(); Grid.SetRow(chartPanel, 4);
        var chartModes = new StackPanel { Orientation = Orientation.Horizontal }; DockPanel.SetDock(chartModes, Dock.Top);
        foreach (var mode in new[] { "饼图", "柱图" })
        {
            var button = MakeButton(mode);
            button.Click += (_, _) => { _chart.Bars = mode == "柱图"; _chart.InvalidateVisual(); };
            chartModes.Children.Add(button);
        }
        chartPanel.Children.Add(chartModes); chartPanel.Children.Add(_chart);
        var chartSplitter = new GridSplitter { Height = 5, HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Stretch, ResizeDirection = GridResizeDirection.Rows, ResizeBehavior = GridResizeBehavior.PreviousAndNext };
        Grid.SetRow(chartSplitter, 3); details.Children.Add(chartSplitter);
        details.Children.Add(chartPanel); Grid.SetRow(_table, 1); details.Children.Add(_table);
        var emptyStyle = new Style(typeof(TextBlock));
        emptyStyle.Triggers.Add(new DataTrigger
        {
            Binding = new Binding(nameof(ItemsControl.HasItems)) { Source = _table },
            Value = true, Setters = { new Setter(VisibilityProperty, Visibility.Collapsed) }
        });
        _emptyList.Style = emptyStyle;
        Grid.SetRow(_emptyList, 1);
        details.Children.Add(_emptyList);
        _chart.Selected += node => { if (node.IsDirectory) OpenFolder(node.Id); else _status.Text = node.Path; };
        // First render the interactive controls. Measure the virtualized grid and chat after input.
        outer.Children.Add(body);
        Content = outer;
        if (string.IsNullOrWhiteSpace(initialPath))
        {
            body.Visibility = Visibility.Collapsed;
            ContentRendered += RevealBody;
            async void RevealBody(object? sender, EventArgs e)
            {
                ContentRendered -= RevealBody;
                await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.Background);
                if (IsLoaded) body.Visibility = Visibility.Visible;
            }
        }
        _table.Columns.Add(new DataGridTemplateColumn
        {
            Header = "名称", MinWidth = 115, Width = 186,
            CellTemplate = (DataTemplate)FindResource("EntryName"), SortMemberPath = nameof(NodeRow.Name),
            ClipboardContentBinding = new Binding(nameof(NodeRow.Name))
        });
        _table.Columns.Add(new DataGridTextColumn { Header = "大小", MinWidth = 85, Binding = new Binding("Size"), SortMemberPath = "SizeValue", Width = 136 });
        _table.Columns.Add(_locationColumn);
        _table.Columns.Add(_recentColumn);
        _table.Columns.Add(_allocatedColumn);
        _table.Columns.Add(new DataGridTemplateColumn
        {
            Header = "百分比", MinWidth = 110, Width = 126, SortMemberPath = "PercentValue",
            CellTemplate = (DataTemplate)FindResource("SizeShare"), ClipboardContentBinding = new Binding("Percent")
        });
        foreach (var (title, member, width) in new[]
        {
            ("文件数", "Files", 86), ("直接目录数", "DirectDirectories", 94), ("累计子目录数", "Directories", 105),
            ("创建时间", "Created", 155), ("修改时间", "Modified", 155), ("访问时间", "Accessed", 155),
            ("属性", "Attributes", 65), ("状态", "State", 180), ("完整路径", "Path", 360),
            ("路径长度", "PathLength", 88), ("名称长度", "NameLength", 88)
        })
        {
            var sortBy = member switch
            {
                "Created" => "Node.CreatedUtc", "Modified" => "Node.ModifiedUtc",
                "Accessed" => "Node.AccessedUtc", _ => member
            };
            _table.Columns.Add(new DataGridTextColumn
            {
                Header = title, Width = width, MinWidth = 55, Binding = new Binding(member), SortMemberPath = sortBy
            });
        }
        var cellText = new Style(typeof(TextBlock), DataGridTextColumn.DefaultElementStyle);
        cellText.Setters.Add(new Setter(VerticalAlignmentProperty, VerticalAlignment.Center));
        cellText.Setters.Add(new Setter(MarginProperty, new Thickness(9, 0, 6, 0)));
        cellText.Setters.Add(new Setter(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis));
        cellText.Setters.Add(new Setter(ToolTipProperty, new Binding("Text") { RelativeSource = RelativeSource.Self }));
        foreach (var column in _table.Columns.OfType<DataGridTextColumn>()) column.ElementStyle = cellText;
        _table.FrozenColumnCount = 1;
        _scan.Click += async (_, _) => await StartScan();
        _cancel.Click += (_, _) => RequestStop();
        _export.Click += async (_, _) => await ExportReport();
        _tree.RequestBringIntoView += (_, e) => { if (_selectingTreeContext) e.Handled = true; };
        _tree.SelectedItemChanged += (_, e) =>
        {
            if (_restoringHistoryView || e.NewValue is not TreeViewItem { Tag: int id }) return;
            if (_historyPreview is { } preview && e.NewValue is TreeViewItem { DataContext: ValueTuple<ScanNode, long> selection })
                ShowHistoryPreviewRows(preview, selection.Item1, selection.Item2);
            else SelectFolder(id);
        };
        VirtualizingStackPanel.SetVirtualizationMode(_table, VirtualizationMode.Recycling);
        VirtualizingPanel.SetCacheLength(_table, new VirtualizationCacheLength(0));
        VirtualizingPanel.SetCacheLength(_tree, new VirtualizationCacheLength(0.25));
        ConfigureNavigation();
        Closing += (_, _) =>
        {
            _closing = true;
            ++_switchRequest;
            _recentCancellation?.Cancel();
            _analysisChat.Cancel();
            CancelFolderBrowse();
            _cancellation?.Cancel();
            _chartCancellation?.Cancel();
            ++_chartRequest;
        };
        _cancel.IsEnabled = _export.IsEnabled = false;
        _summary.Text = "选择目录后开始扫描";
        try
        {
            var settings = DesktopSettings.Load();
            if (File.Exists(DesktopSettings.FilePath))
            {
                Width = Math.Min(settings.Width, area.Width * 0.96);
                Height = Math.Min(settings.Height, area.Height * 0.96);
            }
            _memoryBudgetGiB = settings.MemoryBudgetGiB;
            SetStorageMode(settings.StoreDetailsOnDisk ? _diskMode : settings.RetainFileNodes ? _memoryMode : _compactMode);
            _detailMinimum.Text = settings.MinimumMiB.ToString(System.Globalization.CultureInfo.InvariantCulture);
            _measureAllocatedSpace = settings.MeasureAllocatedSpace;
            SetTargetPath(settings.LastPath); _chart.Bars = settings.Bars;
            _nameFilter = NameFilter.Create(settings.NameMasks, settings.Exclude);
            _filterDescription = settings.NameMasks; _filterExclude = settings.Exclude;
            _nameMasks = settings.NameMasks;
            if (settings.AdvancedFilter is { } advanced)
            {
                _nameFilter = NodeFilter.Create(advanced); _advancedFilter = advanced;
                _filterDescription = DescribeFilter(advanced);
            }
            SetChartVisible(settings.ShowChart);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        { _status.Text = "设置未恢复：" + ex.Message; }
        if (!string.IsNullOrWhiteSpace(snapshotPath)) ContentRendered += OpenSnapshot;
        async void OpenSnapshot(object? sender, EventArgs e)
        {
            ContentRendered -= OpenSnapshot;
            await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.Background);
            if (IsLoaded && !_busy && _report is null) await LoadReport(snapshotPath);
        }
        if (!string.IsNullOrWhiteSpace(initialPath)) { SetTargetPath(initialPath); Loaded += async (_, _) => await StartScan(); }
        else if (string.IsNullOrWhiteSpace(snapshotPath)) ContentRendered += RestoreLatest;
        async void RestoreLatest(object? sender, EventArgs e)
        {
            ContentRendered -= RestoreLatest;
            try
            {
                await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.Background);
                if (!IsLoaded || _busy || _report is not null) return;
                var latest = await Task.Run(() => ScanHistory.Recent(HistoryDirectory).FirstOrDefault());
                if (!IsLoaded || _busy || _report is not null) return;
                if (latest is not null)
                {
                    _resultFilterButton.IsEnabled = true;
                    if (HasSearch) _filterDelay.Start();
                    try { await LoadReport(latest, automatic: true); }
                    finally { _resultFilterButton.IsEnabled = _report is not null; }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            { _status.Text = "上次结果未恢复：" + ex.Message; }
        }
    }

    private void SetTargetPath(string target)
    {
        if (string.IsNullOrWhiteSpace(target) || target == ComputerScanner.SelectionName)
        {
            _scanScope.SelectedIndex = 0;
            _scanTarget = _path.Text = ComputerScanner.SelectionName;
            return;
        }
        var root = Path.GetPathRoot(target);
        var matchingDrive = _scanScope.Items.OfType<string>().FirstOrDefault(name =>
            string.Equals(name, root, StringComparison.OrdinalIgnoreCase));
        if (matchingDrive is null)
        {
            matchingDrive = string.IsNullOrEmpty(root) ? target : root;
            if (!_scanScope.Items.Contains(matchingDrive)) _scanScope.Items.Add(matchingDrive);
        }
        _scanScope.SelectedItem = matchingDrive;
        _scanTarget = _path.Text = target;
    }

    private readonly TextBox _detailMinimum = new() { Height = 32, Text = "1", Width = 54, HorizontalContentAlignment = HorizontalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center, ToolTip = "启动扫描前设置。只累计并记录严格大于此大小的文件，仍会遍历目录。输入 0 包含全部文件。" };
    private async Task StartScan()
    {
        if (_busy && _interruptible is null) return;
        long minimumMiB = 0;
        if (!long.TryParse(_detailMinimum.Text.Trim(), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out minimumMiB)
            || minimumMiB < 0 || minimumMiB > long.MaxValue / 1048576)
        { _status.Text = "请输入快速估算门槛的非负整数 MiB；默认 1。"; return; }
        if (ResponsivenessWatchdog.FailureReason is string protectionFailure) { ReportProtectionFailure(protectionFailure); return; }
        if (!await ReadyForNewResult()) return;
        var elapsed = Stopwatch.StartNew();
        var interruptedRecent = _recentCancellation is not null ? _report : null;
        _recentCancellation?.Cancel();
        CancelFolderBrowse();
        string? diskPath = null;
        _busy = true; _scan.IsEnabled = false; _export.IsEnabled = false; _cancel.IsEnabled = true;
        _cancellation = new CancellationTokenSource();
        _detailMinimum.IsEnabled = _scanScope.IsEnabled = _browseButton.IsEnabled = false;
        var scanMode = minimumMiB == 0 ? "统计全部文件" : $"只统计 > {minimumMiB:N0} MiB 的文件";
        _summary.Text = $"扫描中 · {scanMode}" + (_report is null ? "" : " · 右侧暂保留上次结果");
        _status.Text = "正在读取目录和文件元数据";
        SetProgress(true);
        var scanCancellation = _cancellation;
        var previousTree = _tree.Items.Cast<object>().ToArray();
        var previousSelection = _tree.SelectedItem as TreeViewItem;
        using var livePreview = new LiveScanPreview(_tree);
        using var progress = new ThrottledScanProgress(p =>
        {
            if (_cancellation != scanCancellation || scanCancellation.IsCancellationRequested) return;
            var excluded = minimumMiB > 0 ? $" · 跳过小文件 {p.ExcludedFiles:N0} 个" : "";
            var scope = p.AcrossDrives ? "整机" : "本盘";
            if (p.DriveStrategy is not null)
                _summary.Text = $"扫描中 · {scanMode} · {p.DriveStrategy}" + (_report is null ? "" : " · 右侧暂保留上次结果");
            _status.Text = $"{elapsed.Elapsed.TotalSeconds:N0} 秒 · {scope}已遍历 {p.Entries:N0} 项 · 计入 {p.IncludedFiles:N0} 个文件{excluded} · {p.Path}";
        });
        try
        {
            var path = _scanTarget;
            var wholeComputer = string.Equals(path.Trim(), ComputerScanner.SelectionName, StringComparison.OrdinalIgnoreCase);
            if (_diskMode.IsChecked)
            {
                var userCache = HistoryDirectory is null
                    ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FolderScope", "scan-cache")
                    : Path.GetDirectoryName(HistoryDirectory)!;
                var temporaryCache = Path.Combine(Path.GetTempPath(), "FolderScope", "scan-cache");
                // Prefer the history volume so saving details normally needs only a rename.
                // For a single target the check below also keeps the cache outside that target.
                var candidates = new[] { userCache, Path.Combine(AppContext.BaseDirectory, "scan-cache"), temporaryCache };
                string? cacheFailure = null;
                foreach (var candidate in candidates)
                {
                    if (!wholeComputer && !ScanCacheLocation.IsOutsideScan(path, candidate)) continue;
                    try
                    {
                        Directory.CreateDirectory(candidate);
                        diskPath = Path.Combine(candidate, "scan-" + Guid.NewGuid().ToString("N") + ".jsonl");
                        // Verify write access now; the detail store will create its own fresh file.
                        using (new FileStream(diskPath + ".probe", FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose)) { }
                        break;
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { cacheFailure = ex.Message; diskPath = null; }
                }
                if (diskPath is null) throw new IOException("未找到扫描目录之外的可写缓存位置。" + cacheFailure);
            }
            var token = _cancellation.Token;
            var retainFileNodes = diskPath is null && _memoryMode.IsChecked;
            var measureAllocatedSpace = _measureAllocatedSpace;
            var memoryBudgetBytes = CurrentMemoryLimit();
            // Reserve one quarter for directory indexing and displaying the finished scan.
            var traversalBudget = memoryBudgetBytes - memoryBudgetBytes / 4;
            var (report, index, detailStatus, complete, diagnostics, readTime, saved) = await Task.Run(async () =>
            {
                using var detailStore = diskPath is null ? null : new FileDetailStore(diskPath);
                var report = wholeComputer
                    ? ComputerScanner.Scan(token, progress, maximumManagedBytes: traversalBudget, retainFileNodes: retainFileNodes,
                        measureAllocatedSpace: measureAllocatedSpace, fileDetails: detailStore, minimumFileBytes: minimumMiB * 1048576,
                        excludedCacheDirectory: diskPath is null ? null : Path.GetDirectoryName(diskPath), preview: livePreview.Publish)
                    : new DirectoryScanner().Scan(path, token, progress, maximumManagedBytes: traversalBudget,
                        retainFileNodes: retainFileNodes, measureAllocatedSpace: measureAllocatedSpace, fileDetails: detailStore,
                        minimumFileBytes: minimumMiB * 1048576, preview: livePreview.Publish);
                var readTime = elapsed.Elapsed;
                Dispatcher.Invoke(() =>
                {
                    progress.Dispose();
                    if (_cancellation == scanCancellation)
                    {
                        _status.Text = report.Cancelled ? "已停止读取，正在整理部分结果…" : "文件读取结束，正在整理目录和列表…";
                    }
                });
                var memoryLimited = report.Root.IncompleteReasons.HasFlag(ScanIncompleteReason.MemoryLimit);
                detailStore?.Finish(writeIndex: !token.IsCancellationRequested && !memoryLimited);
                if (detailStore?.IndexWriteError is string indexError)
                    report.AddIssue(new ScanIssue(diskPath!, "file-detail-index", "目录索引保存失败，文件明细将顺序读取：" + indexError));
                var detailStatus = "";
                if (report.FileDetailsPath is string detailPath)
                {
                    try
                    {
                        FileDetailStore.ValidateAssociation(detailPath, report.FileDetailsStoreId);
                        detailStatus = report.FileDetailsStoreId is null ? " · 旧版明细：关联未经验证" : " · 文件明细关联已核对";
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
                    { detailStatus = " · 文件明细不可用：" + ex.Message; }
                }
                // The index reads only the completed node list. Even a cancelled scan needs this
                // index to browse its partial results, so cancellation can stop only the sort.
                var buildIndex = Task.Run(() => DirectoryIndex.Create(report,
                    sortChildren: !report.Cancelled && !memoryLimited, sortCancellationToken: token,
                    maximumManagedBytes: memoryBudgetBytes));
                string? snapshot = null;
                if (report.Cancelled || token.IsCancellationRequested || memoryLimited)
                    detailStatus += " · 已跳过自动保存，可手动导出当前结果";
                else try
                {
                    snapshot = ScanHistory.SaveSnapshot(report, HistoryDirectory, token);
                    detailStatus += " · 已自动保存（保留最近三次）";
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                { detailStatus += " · 自动保存已停止，可手动导出当前结果"; }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
                { detailStatus += " · 自动保存未完成：" + ex.Message; }
                var index = await buildIndex;
                if (snapshot is not null && !token.IsCancellationRequested)
                    ScanHistoryOverview.TryWrite(snapshot, null, report, index);
                (string Path, long Length, DateTime WriteUtc)? saved = null;
                if (snapshot is not null)
                {
                    try
                    {
                        var stamp = ScanHistoryOverview.SnapshotStamp(snapshot);
                        saved = (snapshot, stamp.Length, stamp.WriteUtc);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                }
                return (report, index, detailStatus, report.Complete, ScanDiagnostics.Summarize(report), readTime, saved);
            });
            InstallReport(report, index, complete);
            _loadedSnapshot = saved;
            livePreview.Dispose();
            _tree.Items.Clear();
            var root = TreeNode(report.Root);
            _tree.Items.Add(root);
            root.IsExpanded = true;
            root.IsSelected = true;
            if (report.EstimateExcludedFiles > 0) _summary.Text += $" · 跳过小文件 {report.EstimateExcludedFiles:N0} 个";
            elapsed.Stop();
            _status.Text = $"{(report.Cancelled ? "已取消，结果不完整" : complete ? "扫描完成" : "扫描完成，部分项未读取")}" +
                $" · 总计 {elapsed.Elapsed.TotalSeconds:F2} 秒（读取 {readTime.TotalSeconds:F2} 秒，整理 {(elapsed.Elapsed - readTime).TotalSeconds:F2} 秒）" +
                $" · 问题 {report.Issues.Count + report.SuppressedIssueCount}";
            var limitIssue = report.Issues.FirstOrDefault(i => i.Operation is "node-limit" or "memory-limit");
            if (limitIssue is not null) _status.Text = (limitIssue.Operation == "node-limit" ? "达到节点数量上限，扫描提前停止。请启用扫描菜单中的文件明细落盘后重新扫描。" : "达到内存保护上限，扫描提前停止；目录数据仍占用内存，当前仅为部分结果。") + " · " + limitIssue.Message;
            if (report.DriveStrategy is not null) _status.Text += " · " + report.DriveStrategy;
            _status.Text += " · " + diagnostics + detailStatus;
            if (index.SortingCancelled) _status.Text += " · 已停止后续目录排序，扫描统计保留";
            _export.IsEnabled = true;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException
            or OverflowException or NotSupportedException or System.Security.SecurityException)
        {
            livePreview.Dispose();
            _restoringHistoryView = true;
            try
            {
                _tree.Items.Clear();
                foreach (var item in previousTree) _tree.Items.Add(item);
                if (previousSelection is not null)
                {
                    previousSelection.IsSelected = false;
                    previousSelection.IsSelected = true;
                }
            }
            finally { _restoringHistoryView = false; }
            _summary.Text = _report is null ? "扫描未完成" : "本次扫描未完成 · 下方仍为上次结果";
            _status.Text = ex.Message + (_report is null ? "" : " · 上次结果目录：" + _report.RootPath);
        }
        finally
        {
            _busy = false;
            _detailMinimum.IsEnabled = _scanScope.IsEnabled = _browseButton.IsEnabled = _scan.IsEnabled = true;
            if (interruptedRecent is not null && ReferenceEquals(interruptedRecent, _report))
                _ = UpdateRecentFiles(interruptedRecent);
            _export.IsEnabled = _report != null;
            _cancel.IsEnabled = false;
            _cancellation.Dispose();
            _cancellation = null;
            SetProgress(false);
            BeginFolderFiles(0);
        }
    }
    private long CurrentMemoryLimit() => ScanResources.ManagedLimit((long)_memoryBudgetGiB << 30);

    private TextBlock FolderHeader(TreeViewItem item, string text)
    {
        var header = new TextBlock { Text = text, ToolTip = text };
        header.PreviewMouseLeftButtonDown += (_, e) =>
        {
            e.Handled = true;
            var alreadySelected = item.IsSelected;
            item.Focus();
            item.IsSelected = true;
            if (alreadySelected && _historyPreview is null && CanBrowseFolders && item.Tag is int id
                && (id != _currentFolderId || _locationColumn.Visibility == Visibility.Visible || _table.SelectedItem is not null))
                SelectFolder(id);
            if (item.HasItems) item.IsExpanded = true;
        };
        return header;
    }

    private TreeViewItem TreeNode(ScanNode node)
    {
        var item = new TreeViewItem { Tag = node.Id };
        var header = FolderHeader(item, $"{node.Name}   {DisplayNodeSize(node, _report?.MinimumFileBytes ?? 0)}");
        item.Header = header;
        // A shared menu avoids building thousands of MenuItems for a wide branch.
        header.ContextMenu = _treeMenu;
        header.ContextMenuOpening += (_, e) =>
        {
            if (!CanBrowseFolders) { e.Handled = true; return; }
            _treeContextNode = node;
            if (item.IsSelected) return;
            _selectingTreeContext = true;
            try { item.IsSelected = true; }
            finally { _selectingTreeContext = false; }
        };
        if (_directDirectoryCounts.GetValueOrDefault(node.Id) > 0)
        {
            item.Items.Add("…");
            item.Expanded += (_, e) =>
            {
                if (item.Items.Count == 1 && item.Items[0] is string)
                    PopulateTreePage(item, node.Id, 0);
                e.Handled = true;
            };
        }
        return item;
    }
    private void PopulateTreePage(TreeViewItem item, int parentId, int offset)
    {
        var page = (_children.GetValueOrDefault(parentId) ?? []).Where(n => n.IsDirectory).Skip(offset).Take(TreePageSize + 1).ToList();
        var hasMore = page.Count > TreePageSize;
        item.Items.Clear();
        if (offset > 0)
        {
            var previous = MakeButton("上一页子目录");
            previous.Click += (_, e) => { PopulateTreePage(item, parentId, Math.Max(0, offset - TreePageSize)); e.Handled = true; };
            item.Items.Add(previous);
        }
        foreach (var child in page.Take(TreePageSize)) item.Items.Add(TreeNode(child));
        if (hasMore)
        {
            var next = MakeButton("下一页子目录");
            next.Click += (_, e) => { PopulateTreePage(item, parentId, offset + TreePageSize); e.Handled = true; };
            item.Items.Add(next);
        }
    }
    private void SelectFolder(int id, int pageOffset = 0) => ShowFolderPage(id, pageOffset, null);

    private void ShowFolderPage(int id, int pageOffset, ScanNode? highlight)
    {
        try { SelectFolderCore(id, pageOffset, highlight); }
        catch (System.Text.RegularExpressions.RegexMatchTimeoutException)
        {
            CancelFolderBrowse();
            _chartCancellation?.Cancel();
            ++_chartRequest;
            _table.ItemsSource = null;
            _chart.SetSummary([]);
            _folderPrevious.IsEnabled = false;
            _folderNext.IsEnabled = false;
            _folderPager.Visibility = Visibility.Collapsed;
            _status.Text = "名称筛选耗时过长，本次列表未读取；请清除或简化筛选条件后重试。";
        }
    }
    private void SelectFolderCore(int id, int pageOffset, ScanNode? highlight)
    {
        if (_report is null) return;
        // Navigation supersedes pending searches, but preserve input queued during snapshot restoration.
        if (CanBrowseFolders)
        {
            _filterDelay.Stop();
            if (_runningListQuery) _cancellation?.Cancel();
            if (HasSearch) _status.Text = "已保留搜索条件 · 按 Enter 或点击“筛选”重新查询";
        }
        CancelFolderBrowse(); _detailPageFolder = -1; _detailPageOffset = 0; _detailHasMore = false;
        _currentFolderId = id;
        if (highlight is not null && (highlight.IsDirectory || _report.RetainsFileNodes)
            && _children.TryGetValue(id, out var children) && children.Count > FolderPageSize)
        {
            var before = children.TakeWhile(n => n.Id != highlight.Id).Count(_nameFilter);
            pageOffset = before / FolderPageSize * FolderPageSize;
        }
        _folderPageOffset = pageOffset;
        _upButton.IsEnabled = id != 0 && CanBrowseFolders;
        var node = _report.Nodes[id];
        TargetForAnalysis(node);
        var hint = node.Path + $" · 每页 {FolderPageSize:N0} 项，目录树每页 {TreePageSize:N0} 项，排序仅限当前页";
        if (_report.RootPath == ComputerScanner.SelectionName) hint += " · 百分比按所在盘已读取的逻辑大小计算";
        if (_report.MinimumFileBytes > 0) hint += $" · 仅计入 > {FormatBytes(_report.MinimumFileBytes)} 的文件";
        if (!_report.RetainsFileNodes)
            hint += _fileDetailsPath is not null ? " · 文件明细每页 1,000 项" : " · 仅保留目录汇总";
        if (node.Incomplete || node.LinkSkipped) hint += " · " + ScanDiagnostics.DescribeNode(node);
        _selectedPath.ToolTip = hint;
        _selectedPath.Text = node.Path == "shell:MyComputerFolder" ? "整个电脑" : node.Path;
        _emptyList.Text = EmptyFolderMessage(node);
        var page = (_children.GetValueOrDefault(id) ?? []).Where(_nameFilter).Skip(pageOffset).Take(FolderPageSize + 1).ToList();
        var hasMore = page.Count > FolderPageSize;
        SetRows(page.Take(FolderPageSize).Select(n => new NodeRow(n, PercentBase(_report, n, node.TotalBytes), _directDirectoryCounts.GetValueOrDefault(n.Id), _report.MeasuresAllocatedSpace, _report.MinimumFileBytes)).ToList());
        _folderPrevious.IsEnabled = pageOffset > 0; _folderNext.IsEnabled = hasMore;
        _folderPageLabel.Text = $"{(_report.RetainsFileNodes ? "列表" : "目录")}第{pageOffset / FolderPageSize + 1}页";
        _folderPageLabel.ToolTip = $"{_folderPageLabel.Text} · 本页 {Math.Min(page.Count, FolderPageSize):N0} 项，排序仅限当前页";
        _folderPager.Visibility = pageOffset > 0 || hasMore ? Visibility.Visible : Visibility.Collapsed;
        RefreshChart();
        if (_filterDescription.Length > 0) _selectedPath.Text += " · 列表筛选 " + _filterDescription;
        var onDisk = highlight is { IsDirectory: false } && !_report.RetainsFileNodes && _fileDetailsPath is not null;
        if (!onDisk && highlight is not null) HighlightEntry(highlight);
        BeginFolderFiles(0, onDisk ? highlight : null);
    }
    private void RefreshChart()
    {
        _chartCancellation?.Cancel();
        var request = ++_chartRequest;
        if (_report is null || _chartRow.Height.Value == 0) return;
        var id = _currentFolderId;
        var node = _report.Nodes[id];
        if (_chartSummaries.TryGetValue(id, out var summary)) _chart.SetSummary(summary);
        else
        {
            _chart.SetSummary([]);
            _chartCancellation = new CancellationTokenSource();
            IEnumerable<ScanNode> chartNodes = _children.GetValueOrDefault(id) ?? [];
            if (!_report.RetainsFileNodes && node.UnlistedFileBytes > 0)
            {
                var directFiles = new ScanNode { Id = -2, Path = "", Name = $"直属文件汇总（{node.UnlistedFileCount}项）", TotalBytes = node.UnlistedFileBytes };
                chartNodes = chartNodes.Append(directFiles);
            }
            _ = PrepareChart(_report, id, request, chartNodes, _chartCancellation);
        }
    }
    private void CancelFolderBrowse()
    {
        ++_browseRequest; _browseCancellation?.Cancel(); _browseCancellation = null;
        _filePager.Visibility = Visibility.Collapsed;
    }
    private void BeginFolderFiles(int offset, ScanNode? highlight = null)
    {
        var turningPage = _filePager.Visibility == Visibility.Visible;
        CancelFolderBrowse();
        if (!CanBrowseFolders || _report is null || !ReferenceEquals(_fileDetailsReport, _report) || _fileDetailsPath is null) return;
        var id = _currentFolderId;
        var folder = _report.Nodes[id];
        if (folder.LinkSkipped || (id == 0 && _report.RootPath == ComputerScanner.SelectionName)
            || (folder.UnlistedFileCount == 0 && !folder.Incomplete && highlight is null)) return;
        _browseOffset = offset;
        _emptyList.Text = "正在读取文件明细…";
        var cancellation = new CancellationTokenSource();
        _browseCancellation = cancellation;
        _filePrevious.IsEnabled = _fileNext.IsEnabled = false;
        if (turningPage) _filePager.Visibility = Visibility.Visible;
        _ = PrepareFolderFiles(_report, id, _fileDetailsPath, offset, _folderPageOffset, _browseRequest, cancellation, highlight);
    }

    private async Task PrepareFolderFiles(ScanReport report, int id, string storedPath, int offset, int directoryOffset,
        long request, CancellationTokenSource cancellation, ScanNode? highlight)
    {
        try
        {
            var token = cancellation.Token;
            var (page, actualOffset) = await Task.Run(() => highlight is null
                ? (FileDetailStore.ReadPage(storedPath, id, offset, 1000, token, report.FileDetailsStoreId), offset)
                : FileDetailStore.LocatePage(storedPath, id, highlight.Path, 1000, token, report.FileDetailsStoreId), token);
            token.ThrowIfCancellationRequested();
            if (request != _browseRequest || !ReferenceEquals(report, _report) || id != _currentFolderId || !CanBrowseFolders) return;
            _browseOffset = actualOffset;
            if (!page.HasMore && (long)actualOffset + page.Files.Count < report.Nodes[id].UnlistedFileCount)
                throw new InvalidDataException("明细条数少于扫描记录，无法确认文件列表是否完整。");
            var files = page.Files.Where(_nameFilter)
                .Select(n => new NodeRow(n, PercentBase(report, n, report.Nodes[id].TotalBytes), 0,
                    report.MeasuresAllocatedSpace, report.MinimumFileBytes)).ToList();
            _emptyList.Text = EmptyFolderMessage(report.Nodes[id]);
            if (actualOffset == 0 && _table.ItemsSource is System.Collections.ObjectModel.ObservableCollection<NodeRow> initial
                && (initial.Count == 0 || initial[^1].Node.IsDirectory))
            {
                // Preserve the selected directory, scroll offset and materialized rows on a small async append.
                if (files.Count <= 64)
                {
                    foreach (var file in files)
                    {
                        file.RecentBytes = _recent?.BytesFor(file.Node);
                        initial.Add(file);
                    }
                }
                else SetRows(initial.Concat(files).ToList());
            }
            else
            {
                var directories = (_children.GetValueOrDefault(id) ?? []).Where(_nameFilter)
                    .Skip(directoryOffset).Take(FolderPageSize)
                    .Select(n => new NodeRow(n, PercentBase(report, n, report.Nodes[id].TotalBytes),
                        _directDirectoryCounts.GetValueOrDefault(n.Id), report.MeasuresAllocatedSpace, report.MinimumFileBytes));
                SetRows(directories.Concat(files).ToList());
            }
            if (highlight is not null) HighlightEntry(highlight);
            _filePrevious.IsEnabled = actualOffset > 0;
            _fileNext.IsEnabled = page.HasMore;
            _filePrevious.Visibility = _fileNext.Visibility = Visibility.Visible;
            _filePageLabel.Text = $"文件第{actualOffset / 1000 + 1}页";
            _filePageLabel.ToolTip = $"{_filePageLabel.Text} · 读取 {page.Files.Count:N0} 项，排序和文件筛选仅限当前页";
            _filePager.Visibility = actualOffset > 0 || page.HasMore ? Visibility.Visible : Visibility.Collapsed;
        }
        catch (System.Text.RegularExpressions.RegexMatchTimeoutException)
        {
            if (request == _browseRequest)
            {
                _table.ItemsSource = null;
                ShowFilePageError("名称筛选超时，文件列表未显示；请清除或简化筛选条件。");
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException or JsonException or System.Security.SecurityException)
        {
            if (request == _browseRequest) ShowFilePageError("文件明细未读取：" + ex.Message);
        }
        finally
        {
            if (ReferenceEquals(_browseCancellation, cancellation)) _browseCancellation = null;
            cancellation.Dispose();
        }
    }
    private async Task PrepareChart(ScanReport report, int id, long request, IEnumerable<ScanNode> nodes, CancellationTokenSource cancellation)
    {
        try
        {
            var summary = await Task.Run(() => ChartSummary.Create(nodes, cancellation.Token));
            if (!ReferenceEquals(_report, report) || request != _chartRequest) return;
            if (_chartSummaries.Count >= 128) _chartSummaries.Clear();
            _chartSummaries[id] = summary;
            _chart.SetSummary(summary);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (OverflowException ex) { if (request == _chartRequest) _status.Text = "图表汇总失败：" + ex.Message; }
        finally { if (ReferenceEquals(_chartCancellation, cancellation)) _chartCancellation = null; cancellation.Dispose(); }
    }
    private void SetStorageMode(MenuItem selected)
    {
        _diskMode.IsChecked = ReferenceEquals(selected, _diskMode);
        _memoryMode.IsChecked = ReferenceEquals(selected, _memoryMode);
        _compactMode.IsChecked = ReferenceEquals(selected, _compactMode);
    }

    private Menu BuildMenu()
    {
        var menu = new Menu();
        var file = new MenuItem { Header = "文件" }; menu.Items.Add(file);
        var load = new MenuItem { Header = "打开扫描结果…" }; load.Click += async (_, _) => await LoadReport(); file.Items.Add(load);
        var recent = new MenuItem { Header = "最近三次扫描" };
        recent.SubmenuOpened += (_, _) => FillHistoryMenu(recent);
        file.Items.Add(recent);
        var save = new MenuItem { Header = "保存扫描快照（JSON）…" };
        save.Click += async (_, _) => await ExportReport(snapshot: true);
        file.Items.Add(save);
        var export = new MenuItem { Header = "导出报告…" };
        export.Click += async (_, _) => await ExportReport();
        file.Items.Add(export);
        var exportChart = new MenuItem { Header = "导出图表 PNG…" };
        exportChart.Click += (_, _) => ExportChart();
        file.Items.Add(exportChart);
        file.SubmenuOpened += (_, _) =>
        {
            save.IsEnabled = export.IsEnabled = _export.IsEnabled;
            exportChart.IsEnabled = !_busy && _chart.HasData && _chartRow.Height.Value > 0;
            load.IsEnabled = recent.IsEnabled = !_busy || _interruptible is not null;
        };
        var settings = new MenuItem { Header = "保存当前设置" }; settings.Click += (_, _) => SaveSettings(); file.Items.Add(settings);
        var exit = new MenuItem { Header = "退出" }; exit.Click += (_, _) => Close(); file.Items.Add(exit);
        var scan = new MenuItem { Header = "扫描" }; menu.Items.Add(scan);
        var start = new MenuItem { Header = "开始扫描" };
        start.Click += async (_, _) => await StartScan();
        scan.Items.Add(start);
        var stop = new MenuItem { Header = "停止当前操作" };
        stop.Click += (_, _) => RequestStop();
        scan.Items.Add(stop);
        scan.Items.Add(new Separator());
        var allocated = new MenuItem { Header = "统计实际占用（硬链接去重）", IsCheckable = true };
        allocated.Click += (_, _) => _measureAllocatedSpace = allocated.IsChecked;
        scan.Items.Add(allocated);
        var storage = new MenuItem { Header = "文件明细" };
        foreach (var mode in new[] { _diskMode, _memoryMode, _compactMode })
        {
            mode.Click += (_, _) => SetStorageMode(mode);
            storage.Items.Add(mode);
        }
        scan.Items.Add(storage);
        var memoryBudget = new MenuItem { Header = "内存上限（按可用内存自动下调）" };
        foreach (var gib in new[] { 2, 4, 8, 16 })
        {
            var choice = new MenuItem { Header = $"{gib} GiB", IsCheckable = true, Tag = gib };
            choice.Click += (_, _) => _memoryBudgetGiB = gib;
            memoryBudget.Items.Add(choice);
        }
        memoryBudget.SubmenuOpened += (_, _) =>
        {
            foreach (MenuItem choice in memoryBudget.Items) choice.IsChecked = (int)choice.Tag == _memoryBudgetGiB;
        };
        scan.Items.Add(memoryBudget);
        scan.SubmenuOpened += (_, e) =>
        {
            if (!ReferenceEquals(e.OriginalSource, scan)) return;
            start.IsEnabled = _scan.IsEnabled;
            stop.IsEnabled = _cancel.IsEnabled;
            allocated.IsChecked = _measureAllocatedSpace;
            allocated.IsEnabled = storage.IsEnabled = memoryBudget.IsEnabled = _scan.IsEnabled;
        };
        scan.Items.Add(new Separator());
        var filter = new MenuItem { Header = "名称筛选…" }; filter.Click += (_, _) => ConfigureNameFilter(); scan.Items.Add(filter);
        var advanced = new MenuItem { Header = "高级列表筛选…" }; advanced.Click += (_, _) => ConfigureAdvancedFilter(); scan.Items.Add(advanced);
        var clearFilter = new MenuItem { Header = "清除列表筛选" };
        clearFilter.Click += (_, _) =>
        {
            _nameFilter = _ => true;
            _nameMasks = _filterDescription = "";
            _filterExclude = false;
            _advancedFilter = null;
            ClearSearch();
        };
        scan.Items.Add(clearFilter);
        var view = new MenuItem { Header = "查看" }; menu.Items.Add(view);
        var allocatedRank = new MenuItem { Header = "全局实际占用排序" };
        allocatedRank.Click += async (_, _) => await ShowReport("全局实际占用排序");
        view.Items.Add(allocatedRank);
        var up = new MenuItem { Header = "上一级" };
        up.SetBinding(IsEnabledProperty, new Binding(nameof(IsEnabled)) { Source = _upButton });
        up.Click += (_, _) => NavigateUp();
        view.Items.Add(up);
        var chart = new MenuItem { Header = "显示图表", IsCheckable = true, IsChecked = true };
        view.SubmenuOpened += (_, _) => chart.IsChecked = _chartRow.Height.Value > 0;
        chart.Click += (_, _) => SetChartVisible(chart.IsChecked); view.Items.Add(chart);
        var issues = new MenuItem { Header = "扫描问题明细…" }; issues.Click += (_, _) => ShowIssues(); view.Items.Add(issues);
        var directFiles = new MenuItem { Header = "读取当前目录文件明细（最多1000项）" }; directFiles.Click += async (_, _) => await LoadDirectFiles(); view.Items.Add(directFiles);
        var detailFirst = new MenuItem { Header = "扫描文件明细：第一页（扫描顺序）" };
        detailFirst.Click += async (_, _) => await LoadDirectFiles(0); view.Items.Add(detailFirst);
        var detailNext = new MenuItem { Header = "扫描文件明细：下一页" };
        detailNext.Click += async (_, _) => { if (_detailPageFolder == _currentFolderId && _detailHasMore) await LoadDirectFiles(_detailPageOffset + 1000); };
        view.Items.Add(detailNext);
        var detailPrevious = new MenuItem { Header = "扫描文件明细：上一页" };
        detailPrevious.Click += async (_, _) => { if (_detailPageFolder == _currentFolderId && _detailPageOffset > 0) await LoadDirectFiles(Math.Max(0, _detailPageOffset - 1000)); };
        view.Items.Add(detailPrevious);
        view.SubmenuOpened += (_, _) =>
        {
            directFiles.IsEnabled = !_busy && _report is not null
                && (_currentFolderId != 0 || _report.RootPath != ComputerScanner.SelectionName);
            issues.IsEnabled = !_busy && _report is not null;
            allocatedRank.IsEnabled = !_busy && _report is not null;
            chart.IsEnabled = !_busy && _report is not null;
            var hasStoredFiles = !_busy && _report is not null && ReferenceEquals(_report, _fileDetailsReport) && _fileDetailsPath is not null;
            detailFirst.IsEnabled = hasStoredFiles;
            detailNext.IsEnabled = hasStoredFiles && _detailPageFolder == _currentFolderId && _detailHasMore;
            detailPrevious.IsEnabled = hasStoredFiles && _detailPageFolder == _currentFolderId && _detailPageOffset > 0;
        };
#if DEBUG
        var diagnostics = new MenuItem { Header = "保护验证" }; menu.Items.Add(diagnostics);
        var hangProbe = new MenuItem { Header = "验证持续无响应退出（本测试实例）" };
        hangProbe.Click += (_, _) =>
        {
            if (_busy) return;
            Title = "Flash-X · 180秒无响应保护测试";
            Dispatcher.BeginInvoke(new Action(() => System.Threading.Thread.Sleep(TimeSpan.FromMinutes(4))), System.Windows.Threading.DispatcherPriority.ApplicationIdle);
        };
        diagnostics.Items.Add(hangProbe);
#endif
        var reports = new MenuItem { Header = "报表" }; menu.Items.Add(reports);
        reports.SubmenuOpened += (_, _) =>
        {
            foreach (MenuItem item in reports.Items) item.IsEnabled = !_busy && _report is not null;
        };
        foreach (var kind in new[] { "文件和目录", "最大文件", "最大目录", "最大文件和目录", "最旧文件", "最旧目录", "最旧文件和目录", "最新文件", "最新目录", "最新文件和目录", "最长路径" })
        { var item = new MenuItem { Header = kind }; item.Click += async (_, _) => await ShowReport(kind); reports.Items.Add(item); }
        return menu;
    }
    private (CancellationToken Token, long Request) BeginListQuery()
    {
        CancelFolderBrowse();
        _runningListQuery = _busy = true;
        _interruptible = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _export.IsEnabled = false;
        _cancellation = new CancellationTokenSource();
        _cancel.IsEnabled = true;
        return (_cancellation.Token, _browseRequest);
    }

    private void EndListQuery()
    {
        _runningListQuery = _busy = false;
        _scan.IsEnabled = true;
        _export.IsEnabled = _report is not null;
        _cancel.IsEnabled = false;
        _cancellation?.Dispose();
        _cancellation = null;
        EndInterruptibleOperation();
    }

    private async Task LoadDirectFiles(int? pageOffset = null)
    {
        if (_report is null || _busy) return;
        var report = _report; var id = _currentFolderId; var path = report.Nodes[id].Path;
        var (token, request) = BeginListQuery();
        try
        {
            var storedPath = ReferenceEquals(report, _fileDetailsReport) ? _fileDetailsPath : null;
            if (pageOffset.HasValue && storedPath is null) { _status.Text = "当前结果没有磁盘明细，无法翻页。"; return; }
            var page = await Task.Run(() => storedPath is null ? DirectoryFileReader.Read(path, 1000, token, report.MinimumFileBytes)
                : StoredPage(pageOffset.HasValue ? FileDetailStore.ReadPage(storedPath, id, pageOffset.Value, 1000, token, report.FileDetailsStoreId) : FileDetailStore.ReadLargest(storedPath, id, 1000, token, report.FileDetailsStoreId)));
            token.ThrowIfCancellationRequested();
            if (request != _browseRequest || !ReferenceEquals(report, _report) || id != _currentFolderId) return;
            var rows = page.Files.Where(_nameFilter).Select(n => new NodeRow(n, PercentBase(report, n, report.Nodes[id].TotalBytes), 0, storedPath is not null && report.MeasuresAllocatedSpace, report.MinimumFileBytes)).ToList();
            _emptyList.Text = "本页没有匹配的文件";
            SetRows(rows); _folderPager.Visibility = Visibility.Collapsed;
            _detailPageFolder = pageOffset.HasValue ? id : -1; _detailPageOffset = pageOffset ?? 0; _detailHasMore = page.Truncated;
            _selectedPath.Text = path + (storedPath is null ? " · 实时文件明细（不属于扫描快照）" : pageOffset.HasValue ? $" · 扫描明细第{pageOffset.Value / 1000 + 1}页（扫描顺序，排序仅当前页）" : " · 扫描时保存的文件明细（大小前1000项）");
            if (_filterDescription.Length > 0) _selectedPath.Text += " · 仅筛选本次读取的至多1000项：" + _filterDescription + "（不代表全部文件的匹配结果）";
            _selectedPath.ToolTip = _selectedPath.Text;
            TargetForAnalysis(report.Nodes[id]);
            _status.Text = $"已读取 {page.Files.Count} 项，筛选后显示 {rows.Count} 项；跳过文件链接 {page.SkippedLinks} 项" + (page.Truncated ? (pageOffset.HasValue ? "，可使用下一页继续查看。" : "，当前仅显示1000项，扫描明细可使用分页查看。") : "。");
            _chartCancellation?.Cancel(); ++_chartRequest; _chart.SetSummary([]);
        }
        catch (System.Text.RegularExpressions.RegexMatchTimeoutException)
        {
            _table.ItemsSource = null;
            _detailPageFolder = -1; _detailHasMore = false;
            _chartCancellation?.Cancel(); ++_chartRequest; _chart.SetSummary([]);
            _status.Text = "名称筛选超时，文件明细未显示；请清除或简化筛选条件。";
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        { if (request == _browseRequest) _status.Text = "文件明细读取已取消。"; }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException or JsonException or System.Security.SecurityException)
        { if (request == _browseRequest) _status.Text = "文件明细未读取：" + ex.Message; }
        finally { EndListQuery(); }
    }
    private static DirectoryFilePage StoredPage(StoredFilePage page) => new(page.Files, page.HasMore);
    private void ShowIssues()
    {
        if (_report is null) { _status.Text = "尚无扫描结果。"; return; }
        var dialog = new Window { Owner = this, Title = "扫描问题明细", Width = Math.Min(950, ActualWidth * 0.96),
            Height = Math.Min(520, ActualHeight * 0.95), WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Resources = InterfaceTheme.Create() };
        var panel = new DockPanel { Margin = new Thickness(10) };
        var summary = new TextBlock { Text = $"扫描问题 {_report.Issues.Count + _report.SuppressedIssueCount:N0} 条（含读取失败及安全限制）；保留 {_report.Issues.Count:N0} 条明细，省略 {_report.SuppressedIssueCount:N0} 条。跳过链接单独统计。", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 8) };
        DockPanel.SetDock(summary, Dock.Top); panel.Children.Add(summary);
        var table = new DataGrid { AutoGenerateColumns = false, IsReadOnly = true, CanUserAddRows = false, ItemsSource = _report.Issues.Select(issue => new { issue.Path, issue.Operation, issue.Message, Category = ScanDiagnostics.DescribeIssue(issue), issue.ErrorCode }).ToList() };
        table.Columns.Add(new DataGridTextColumn { Header = "路径", Binding = new Binding("Path"), Width = new DataGridLength(2, DataGridLengthUnitType.Star) });
        table.Columns.Add(new DataGridTextColumn { Header = "类别", Binding = new Binding("Category"), Width = 155 });
        table.Columns.Add(new DataGridTextColumn { Header = "阶段", Binding = new Binding("Operation"), Width = 110 });
        table.Columns.Add(new DataGridTextColumn { Header = "原因", Binding = new Binding("Message"), Width = new DataGridLength(3, DataGridLengthUnitType.Star) });
        var copy = MakeButton("复制问题明细");
        DockPanel.SetDock(copy, Dock.Bottom); panel.Children.Add(copy);
        var report = _report;
        copy.Click += (_, _) =>
        {
            try
            {
                var text = new System.Text.StringBuilder();
                text.AppendLine($"扫描问题 {report.Issues.Count + report.SuppressedIssueCount} 条，省略 {report.SuppressedIssueCount} 条明细");
                foreach (var issue in report.Issues) text.AppendLine($"{issue.Operation}\t{issue.Path}\t{issue.Message}");
                Clipboard.SetText(text.ToString());
                summary.Text = "已复制保留的问题明细；未读取的内容仍不计入扫描大小。";
            }
            catch (System.Runtime.InteropServices.ExternalException ex) { summary.Text = "剪贴板暂不可用：" + ex.Message; }
        };
        panel.Children.Add(table); dialog.Content = panel; dialog.ShowDialog();
    }
    private void NavigateUp()
    {
        if (!_upButton.IsEnabled) return;
        if (_tree.SelectedItem is TreeViewItem selected &&
            ItemsControl.ItemsControlFromItemContainer(selected) is TreeViewItem parentItem &&
            (_historyPreview is not null || selected.Tag is int id && id == _currentFolderId))
        {
            parentItem.IsSelected = true;
            if (parentItem.Header is FrameworkElement header) header.BringIntoView();
            else parentItem.BringIntoView();
            return;
        }
        if (_historyPreview is null && _report?.Nodes[_currentFolderId].ParentId is int parent)
            OpenFolder(parent);
    }
    private void OpenInExplorer(string directory)
    {
        try
        {
            if (string.Equals(directory, "shell:MyComputerFolder", StringComparison.OrdinalIgnoreCase))
            {
                Process.Start(new ProcessStartInfo("explorer.exe", "shell:MyComputerFolder") { UseShellExecute = true });
                return;
            }
            if (!Directory.Exists(directory) && !File.Exists(directory)) throw new FileNotFoundException("路径已不存在或无法访问：" + directory);
            var start = new ProcessStartInfo("explorer.exe") { UseShellExecute = true };
            if (Directory.Exists(directory)) start.ArgumentList.Add(System.IO.Path.GetFullPath(directory));
            else start.Arguments = "/select,\"" + System.IO.Path.GetFullPath(directory) + "\"";
            Process.Start(start);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or System.ComponentModel.Win32Exception)
        { _status.Text = "无法打开资源管理器：" + ex.Message; }
    }
    private void AddAnalysisActions(ContextMenu menu, Func<ScanNode?> selected)
    {
        var setScope = new MenuItem { Header = "设为扫描目录" };
        setScope.Click += (_, _) =>
        {
            if (selected() is not { IsDirectory: true } folder || !_scanScope.IsEnabled) return;
            SetTargetPath(folder.Id == 0 && _report?.RootPath == ComputerScanner.SelectionName
                ? ComputerScanner.SelectionName : folder.Path);
            _status.Text = "已选择扫描范围 · " + _scanTarget;
        };
        var delete = new MenuItem { Header = "移到回收站…" };
        menu.Opened += (_, _) =>
        {
            var node = selected();
            setScope.Visibility = node is { IsDirectory: true } ? Visibility.Visible : Visibility.Collapsed;
            setScope.IsEnabled = _scanScope.IsEnabled && node is { LinkSkipped: false };
            delete.IsEnabled = !_busy && node is { LinkSkipped: false } && node.Path != "shell:MyComputerFolder"
                && !string.Equals(Path.GetPathRoot(node.Path), node.Path, StringComparison.OrdinalIgnoreCase);
        };
        delete.Click += (_, _) => { if (selected() is ScanNode node) DeleteSelected(node); };
        var analyze = new MenuItem { Header = "AI 分析…" };
        analyze.Click += (_, _) =>
        {
            if (selected() is not ScanNode node || _report is null) return;
            TargetForAnalysis(node);
            _analysisChat.FocusComposer();
        };
        menu.Items.Add(setScope);
        menu.Items.Add(analyze);
        menu.Items.Add(new Separator());
        menu.Items.Add(delete);
    }

    private string BuildAnalysisMaterial(ScanReport report, ScanNode node)
    {
        var state = NodeSizeStatus.Get(node) switch
        {
            NodeSizeState.Known => "已读取",
            NodeSizeState.Partial => "部分读取",
            NodeSizeState.SkippedLink => "链接已跳过",
            _ => "大小未知"
        };
        var text = new System.Text.StringBuilder();
        text.AppendLine($"路径：{node.Path}");
        text.AppendLine($"类型：{(node.IsDirectory ? "目录" : "文件")}");
        text.AppendLine($"逻辑大小：{DisplayNodeSize(node, report.MinimumFileBytes)}");
        text.AppendLine($"去重累计占用字节：{(report.MeasuresAllocatedSpace ? node.TotalAllocatedBytes?.ToString() ?? "未知" : "未统计")}");
        text.AppendLine($"文件数：{node.TotalFiles}；子目录数：{node.TotalDirectories}");
        text.AppendLine($"读取状态：{state}。{ScanDiagnostics.DescribeNode(node)}");
        if (!node.IsDirectory && node.ParentId is null)
            text.AppendLine("该文件来自本次实时读取的目录明细，仅获取文件元数据，未读取文件内容。");
        else
            text.AppendLine($"扫描时间：{report.FinishedUtc.ToLocalTime():yyyy-MM-dd HH:mm:ss}。整份扫描{(_reportComplete ? "完整" : "有未读项目")}。材料来自快照，未读取文件内容。");
        if (report.MinimumFileBytes > 0)
            text.AppendLine($"快速估算仅计入逻辑长度严格大于 {report.MinimumFileBytes} 字节的文件。目录统计仅覆盖计入项，零值无法证明目录为空。");
        if (_recent is { } recent && ReferenceEquals(report, _report) && recent.BytesFor(node) is long recentBytes)
            text.AppendLine($"扫描前 7 天内新建文件逻辑大小：{FormatBytes(recentBytes)}（按创建时间，目录含子目录，仅已统计项，不能推算净增长或释放量）。"
                + (recent.CheckedUtc is DateTime time ? $"此项按 {time.ToLocalTime():yyyy-MM-dd HH:mm} 复核原清单的结果计算。" : ""));
        if (node.HardLinkDuplicate)
            text.AppendLine("此路径为重复硬链接，去重累计占用已计入其他路径。");
        if (node.IsDirectory && _children.TryGetValue(node.Id, out var children) && children.Count > 0)
        {
            text.AppendLine("扫描快照中的直接子项（优先列出大项，最多 12 项）：");
            foreach (var child in children.Take(12))
                text.AppendLine($"- {child.Path}｜{(child.IsDirectory ? "目录" : "文件")}｜逻辑大小 {DisplayNodeSize(child, report.MinimumFileBytes)}");
        }
        return text.ToString();
    }

    private void DeleteSelected(ScanNode node)
    {
        try
        {
            if (_busy) { _status.Text = "请先结束扫描，再删除。"; return; }
            var path = System.IO.Path.GetFullPath(node.Path);
            if (System.IO.Path.TrimEndingDirectorySeparator(path).Equals(System.IO.Path.TrimEndingDirectorySeparator(System.IO.Path.GetPathRoot(path)!), StringComparison.OrdinalIgnoreCase))
                throw new IOException("不能删除磁盘根目录。");
            var attributes = File.GetAttributes(path);
            if ((attributes & FileAttributes.ReparsePoint) != 0) throw new IOException("链接或重解析项请在资源管理器中处理。");
            if (MessageBox.Show(this, "将以下项目移到回收站？目录包含其全部内容。\n\n" + path, "确认删除", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
            if ((attributes & FileAttributes.Directory) != 0)
                Microsoft.VisualBasic.FileIO.FileSystem.DeleteDirectory(path, Microsoft.VisualBasic.FileIO.UIOption.AllDialogs, Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin, Microsoft.VisualBasic.FileIO.UICancelOption.ThrowException);
            else Microsoft.VisualBasic.FileIO.FileSystem.DeleteFile(path, Microsoft.VisualBasic.FileIO.UIOption.AllDialogs, Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin, Microsoft.VisualBasic.FileIO.UICancelOption.ThrowException);
            _status.Text = "删除操作已完成；当前结果是旧快照，请手动重新扫描核对。";
        }
        catch (OperationCanceledException) { _status.Text = "删除已取消；如有部分操作，请在资源管理器核对。"; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or System.Security.SecurityException)
        { _status.Text = "删除未完成：" + ex.Message + " · 目录可能已有部分项目被处理，请在资源管理器核对并重新扫描。"; }
    }
    private void SaveSettings()
    {
        try
        {
            if (!long.TryParse(_detailMinimum.Text.Trim(), System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out var minimum) || minimum < 0 || minimum > long.MaxValue / 1048576)
            {
                _status.Text = "请先输入有效的扫描门槛，再保存设置。";
                return;
            }
            new DesktopSettings
            {
                Width = RestoreBounds.Width, Height = RestoreBounds.Height, LastPath = _scanTarget,
                NameMasks = _nameMasks, Exclude = _filterExclude, AdvancedFilter = _advancedFilter,
                Bars = _chart.Bars, ShowChart = _chartRow.Height.Value > 0,
                RetainFileNodes = _memoryMode.IsChecked, StoreDetailsOnDisk = _diskMode.IsChecked,
                MinimumMiB = minimum, MeasureAllocatedSpace = _measureAllocatedSpace, MemoryBudgetGiB = _memoryBudgetGiB
            }.Save();
            _status.Text = "设置已保存：" + DesktopSettings.FilePath;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        { _status.Text = "设置未保存：" + ex.Message; }
    }
    private void SetChartVisible(bool visible)
    {
        _chartRow.MinHeight = 0;
        _chartRow.Height = visible ? new GridLength(0.85, GridUnitType.Star) : new GridLength(0);
        RefreshChart();
        _chartSplitterRow.Height = new GridLength(visible ? 6 : 0);
        foreach (UIElement child in _details.Children)
            if (Grid.GetRow(child) >= 2) child.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
    }
    private void SetProgress(bool running)
    {
        _upButton.IsEnabled = !running && _report is not null && _currentFolderId != 0;
        _recentButton.Visibility = running || _report is null ? Visibility.Collapsed : Visibility.Visible;
        if (!running && _recent is { FileCount: > 0 } recent) ShowRecentColumn(recent);
        _progress.IsIndeterminate = running;
        _progress.Visibility = running ? Visibility.Visible : Visibility.Collapsed;
    }
    private void ConfigureNameFilter()
    {
        var dialog = new Window { Owner = this, Title = "名称筛选", Width = 460, Height = 230, ResizeMode = ResizeMode.NoResize, WindowStartupLocation = WindowStartupLocation.CenterOwner };
        var panel = new StackPanel { Margin = new Thickness(15) };
        panel.Children.Add(new TextBlock { Text = "通配符：* 任意字符，? 单个字符，多个规则用 ; 分隔", TextWrapping = TextWrapping.Wrap });
        var input = new TextBox { Text = _nameMasks, Margin = new Thickness(0, 12, 0, 8) }; panel.Children.Add(input);
        var exclude = new CheckBox { Content = "排除匹配项", IsChecked = _filterExclude }; panel.Children.Add(exclude);
        panel.Children.Add(new TextBlock { Text = "仅筛选列表；扫描累计、目录树、图表和导出不受影响。", Margin = new Thickness(0, 8, 0, 8), TextWrapping = TextWrapping.Wrap });
        var apply = MakeButton("应用"); panel.Children.Add(apply); dialog.Content = new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        apply.Click += (_, _) =>
        {
            try { _nameFilter = NameFilter.Create(input.Text, exclude.IsChecked == true); _nameMasks = input.Text; _advancedFilter = null; _filterExclude = exclude.IsChecked == true; _filterDescription = input.Text; SelectFolder(_currentFolderId); dialog.Close(); }
            catch (Exception ex) when (ex is ArgumentException or System.Text.RegularExpressions.RegexMatchTimeoutException) { MessageBox.Show(dialog, ex is System.Text.RegularExpressions.RegexMatchTimeoutException ? "名称筛选耗时过长，请缩短或简化筛选条件后重试。" : ex.Message); }
        };
        dialog.ShowDialog();
    }
    private void ConfigureAdvancedFilter()
    {
        var dialog = new Window { Owner = this, Title = "高级列表筛选", Width = 490, Height = 530, ResizeMode = ResizeMode.NoResize, WindowStartupLocation = WindowStartupLocation.CenterOwner };
        var panel = new StackPanel { Margin = new Thickness(15) };
        TextBox Input(string caption)
        {
            panel.Children.Add(new TextBlock { Text = caption });
            var field = new TextBox { Margin = new Thickness(0, 4, 0, 10) }; panel.Children.Add(field); return field;
        }
        var masks = Input("名称规则（*、?，多个规则用分号分隔；留空为全部）"); masks.Text = _advancedFilter?.NameMasks ?? _nameMasks;
        var minimum = Input("最小大小（字节，包含边界；留空不限制）");
        var maximum = Input("最大大小（字节，包含边界；留空不限制）");
        minimum.Text = _advancedFilter?.MinimumBytes?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "";
        maximum.Text = _advancedFilter?.MaximumBytes?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "";
        var from = Input("修改时间起点（本地时间 yyyy-MM-dd HH:mm:ss，留空不限制）");
        var to = Input("修改时间终点（包含该秒，留空不限制）");
        from.Text = _advancedFilter?.ModifiedFromUtc?.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss") ?? "";
        to.Text = _advancedFilter?.ModifiedToUtc?.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss") ?? "";
        var scope = new ComboBox { ItemsSource = new[] { "文件和目录", "仅文件", "仅目录" }, SelectedIndex = 0, Margin = new Thickness(0, 0, 0, 10) }; panel.Children.Add(scope);
        scope.SelectedIndex = _advancedFilter?.Scope == ReportScope.Files ? 1 : _advancedFilter?.Scope == ReportScope.Directories ? 2 : 0;
        panel.Children.Add(new TextBlock { Text = "仅筛选列表；目录大小为累计值，图表、扫描总量和导出保持完整结果。", TextWrapping = TextWrapping.Wrap });
        var apply = MakeButton("应用"); panel.Children.Add(apply); dialog.Content = new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        apply.Click += (_, _) =>
        {
            try
            {
                long? ParseBound(string text) => string.IsNullOrWhiteSpace(text) ? null : long.Parse(text, System.Globalization.CultureInfo.InvariantCulture);
                DateTime? ParseTime(string text, bool end) => string.IsNullOrWhiteSpace(text) ? null : DateTime.ParseExact(text.Trim(), "yyyy-MM-dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeLocal).ToUniversalTime().AddTicks(end ? TimeSpan.TicksPerSecond - 1 : 0);
                var options = new NodeFilterOptions { NameMasks = masks.Text, MinimumBytes = ParseBound(minimum.Text), MaximumBytes = ParseBound(maximum.Text), ModifiedFromUtc = ParseTime(from.Text, false), ModifiedToUtc = ParseTime(to.Text, true), Scope = scope.SelectedIndex == 1 ? ReportScope.Files : scope.SelectedIndex == 2 ? ReportScope.Directories : ReportScope.All };
                _nameFilter = NodeFilter.Create(options);
                _advancedFilter = options;
                _nameMasks = masks.Text; _filterExclude = false;
                _filterDescription = DescribeFilter(options);
                SelectFolder(_currentFolderId); dialog.Close();
            }
            catch (Exception ex) when (ex is ArgumentException or FormatException or OverflowException)
            { MessageBox.Show(dialog, ex.Message, "筛选条件无效"); }
        };
        dialog.ShowDialog();
    }
    private static string DescribeFilter(NodeFilterOptions options)
    {
        var scope = options.Scope switch { ReportScope.Files => "仅文件", ReportScope.Directories => "仅目录", _ => "文件和目录" };
        var text = $"高级：{scope}；名称={(options.NameMasks.Length == 0 ? "全部" : options.NameMasks)}；大小={options.MinimumBytes?.ToString() ?? "不限"}至{options.MaximumBytes?.ToString() ?? "不限"}字节";
        if (options.ModifiedFromUtc.HasValue || options.ModifiedToUtc.HasValue)
            text += $"；修改时间={options.ModifiedFromUtc?.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss") ?? "不限"}至{options.ModifiedToUtc?.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss") ?? "不限"}";
        return text;
    }
    private static IEnumerable<ScanHistoryOverview.OverviewEntry> OverviewEntries(ScanHistoryOverview overview) =>
        overview.RootPath == ComputerScanner.SelectionName
            ? overview.Entries.OrderBy(entry => entry.Node.Path, StringComparer.OrdinalIgnoreCase)
            : overview.Entries;

    private void SetHistoryRecord(string target, DateTime finishedUtc)
    {
        _historyFinishedUtc = finishedUtc;
        var name = target == ComputerScanner.SelectionName ? "整个电脑" : target;
        _historyLabel.Text = $"{finishedUtc.ToLocalTime():MM-dd HH:mm} · {name}";
        _historySelector.ToolTip = $"{finishedUtc.ToLocalTime():yyyy-MM-dd HH:mm:ss} · {name}\n点击切换最近三次扫描记录";
    }

    private void ShowHistoryOverview(ScanHistoryOverview overview)
    {
        SetHistoryRecord(overview.RootPath, overview.FinishedUtc);
        _summary.Text = Summary(overview.Root, overview.Complete, overview.MinimumFileBytes, overview.MeasuresAllocatedSpace);
        _historyPreview = overview;
        _recentColumn.Visibility = Visibility.Collapsed;
        _emptyList.Text = "正在载入此目录…";
        _previewNodeId = 0;
        var root = PreviewTreeNode(overview, overview.Root, overview.Root.TotalBytes);
        foreach (var entry in OverviewEntries(overview).Where(entry => entry.Node.IsDirectory))
            root.Items.Add(PreviewTreeNode(overview, entry.Node, entry.Node.TotalBytes));
        _tree.Items.Clear();
        _tree.Items.Add(root);
        root.IsExpanded = true;
        _tree.IsEnabled = true;
        _allocatedColumn.Visibility = overview.MeasuresAllocatedSpace ? Visibility.Visible : Visibility.Collapsed;
        _locationColumn.Visibility = Visibility.Collapsed;
        _table.IsEnabled = true;
        root.IsSelected = true;
        _status.Text = overview.DrivePages is null
            ? "已显示扫描概览 · 正在恢复完整目录…"
            : "已显示扫描概览 · 可先展开盘符浏览，完整目录正在后台载入…";
    }

    private static ScanHistoryOverview.DrivePage? PreviewPage(ScanHistoryOverview overview, int id) =>
        overview.DrivePages?.GetValueOrDefault(id) ?? overview.FolderPages?.GetValueOrDefault(id);

    private TreeViewItem PreviewTreeNode(ScanHistoryOverview overview, ScanNode node, long driveBytes)
    {
        var item = new TreeViewItem
        {
            Tag = node.Id,
            DataContext = (node, driveBytes)
        };
        item.Header = FolderHeader(item, $"{node.Name}   {DisplayNodeSize(node, overview.MinimumFileBytes)}");
        if (PreviewPage(overview, node.Id) is { } page && page.Entries.Any(entry => entry.Node.IsDirectory))
        {
            item.Items.Add("…");
            item.Expanded += (_, e) =>
            {
                if (!ReferenceEquals(e.OriginalSource, item) || item.Items.Count != 1 || item.Items[0] is not string) return;
                item.Items.Clear();
                foreach (var entry in page.Entries.Where(entry => entry.Node.IsDirectory))
                    item.Items.Add(PreviewTreeNode(overview, entry.Node, driveBytes));
            };
        }
        return item;
    }

    private void ShowHistoryPreviewRows(ScanHistoryOverview overview, ScanNode node, long driveBytes)
    {
        var id = node.Id;
        _upButton.IsEnabled = id != 0;
        if (id == 0)
        {
            _previewNodeId = 0;
            _table.ItemsSource = OverviewEntries(overview).Select(entry => new NodeRow(entry.Node,
                overview.RootPath == ComputerScanner.SelectionName ? entry.Node.TotalBytes : overview.Root.TotalBytes,
                entry.DirectDirectories, overview.MeasuresAllocatedSpace, overview.MinimumFileBytes)).ToList();
            _selectedPath.Text = overview.RootPath + (overview.HasMore ? " · 概览最多显示 100 项" : " · 扫描概览");
        }
        else
        {
            _previewNodeId = id;
            var page = PreviewPage(overview, id);
            _table.ItemsSource = page?.Entries.Select(entry => new NodeRow(entry.Node, driveBytes,
                entry.DirectDirectories, overview.MeasuresAllocatedSpace, overview.MinimumFileBytes)).ToList();
            _selectedPath.Text = node.Path + (page is null ? " · 正在载入所选目录…" : page.HasMore
                ? $" · 扫描概览前 {page.Entries.Length} 项" : " · 扫描概览");
        }
        _selectedPath.ToolTip = _selectedPath.Text;
    }

    private static void CollectExpandedPreviewNodes(ItemsControl parent, HashSet<int> expanded)
    {
        foreach (var item in parent.Items.OfType<TreeViewItem>())
        {
            if (!item.IsExpanded || item.Tag is not int id) continue;
            expanded.Add(id);
            CollectExpandedPreviewNodes(item, expanded);
        }
    }

    private static void RestoreExpandedPreviewNodes(ItemsControl parent, HashSet<int> expanded)
    {
        foreach (var item in parent.Items.OfType<TreeViewItem>())
        {
            if (item.Tag is not int id || !expanded.Contains(id)) continue;
            item.IsExpanded = true;
            RestoreExpandedPreviewNodes(item, expanded);
        }
    }

    private async Task LoadReport(string? source = null, bool automatic = false)
    {
        if (_busy && (_interruptible is null || automatic)) return;
        if (source is null)
        {
            var dialog = new OpenFileDialog { Title = "打开 Flash-X 扫描结果", Filter = "Flash-X JSON|*.json" };
            if (dialog.ShowDialog(this) != true) return;
            source = dialog.FileName;
        }
        if (!await ReadyForNewResult()) return;
        var snapshotFile = Path.GetFullPath(source);
        Action? restorePreview = null;
        int? resumeBrowseOffset = null;
        var reportChanged = false;
        _interruptible = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _busy = true;
        _export.IsEnabled = false;
        _cancellation = new CancellationTokenSource(); _cancel.IsEnabled = true;
        var token = _cancellation.Token;
        var memoryBudgetBytes = CurrentMemoryLimit();
        SetProgress(true);
        try
        {
            var stamp = await Task.Run(() => ScanHistoryOverview.SnapshotStamp(snapshotFile), token);
            token.ThrowIfCancellationRequested();
            if (_loadedSnapshot is { } loaded
                && string.Equals(loaded.Path, snapshotFile, StringComparison.OrdinalIgnoreCase)
                && (loaded.Length, loaded.WriteUtc) == stamp)
            {
                _status.Text = "已显示该扫描记录";
                return;
            }

            resumeBrowseOffset = _browseCancellation is null ? null : _browseOffset;
            _status.Text = automatic ? "正在恢复上次扫描结果，可先输入筛选条件…" : "正在载入扫描记录…";
            var overview = await Task.Run(() => ScanHistoryOverview.TryRead(snapshotFile), token);
            token.ThrowIfCancellationRequested();
            if (overview is not null)
            {
                var previousTree = _tree.Items.Cast<object>().ToArray();
                var previousRows = _table.ItemsSource;
                var previousSelection = _tree.SelectedItem as TreeViewItem;
                var previousFilePager = _filePager.Visibility;
                var previousPath = _selectedPath.Text;
                var previousPathHint = _selectedPath.ToolTip;
                var previousEmpty = _emptyList.Text;
                var previousSummary = _summary.Text;
                var previousAllocation = _allocatedColumn.Visibility;
                var previousLocation = _locationColumn.Visibility;
                var previousTime = _historyFinishedUtc;
                var previousLabel = _historyLabel.Text;
                var previousHint = _historySelector.ToolTip;
                var previousFolderPager = _folderPager.Visibility;
                restorePreview = () =>
                {
                    _restoringHistoryView = true;
                    try
                    {
                        _tree.Items.Clear();
                        foreach (var item in previousTree) _tree.Items.Add(item);
                        if (previousSelection is not null && !ReferenceEquals(_tree.SelectedItem, previousSelection))
                        {
                            previousSelection.IsSelected = false;
                            previousSelection.IsSelected = true;
                        }
                    }
                    finally { _restoringHistoryView = false; }
                    _table.ItemsSource = previousRows;
                    _filePager.Visibility = previousFilePager;
                    _selectedPath.Text = previousPath;
                    _selectedPath.ToolTip = previousPathHint;
                    _emptyList.Text = previousEmpty;
                    _summary.Text = previousSummary;
                    _allocatedColumn.Visibility = previousAllocation;
                    _locationColumn.Visibility = previousLocation;
                    _historyFinishedUtc = previousTime;
                    _historyLabel.Text = previousLabel;
                    _historySelector.ToolTip = previousHint;
                    _folderPager.Visibility = previousFolderPager;
                };
                CancelFolderBrowse();
                _folderPager.Visibility = Visibility.Collapsed;
                _analysisChat.SetRestoring(true);
                ShowHistoryOverview(overview);
                await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.Background);
            }
            var (report, index, detailStatus, complete) = await Task.Run(() =>
            {
                var writeOverview = (overview is null || overview.RootPath == ComputerScanner.SelectionName && overview.FolderPages is null)
                    && (automatic || ScanHistory.IsStoredSnapshot(snapshotFile));

                var report = ReportReader.Read(snapshotFile, maximumNodes: (int)Math.Clamp(memoryBudgetBytes / 1024, 1, 10000000L), cancellationToken: token, maximumManagedBytes: memoryBudgetBytes, maximumSnapshotBytes: memoryBudgetBytes / 2);
                var index = DirectoryIndex.Create(report, cancellationToken: token, sortChildren: !report.Cancelled, maximumManagedBytes: memoryBudgetBytes);
                token.ThrowIfCancellationRequested();
                var detailStatus = "";
                if (report.FileDetailsPath is string detailPath)
                {
                    try
                    {
                        FileDetailStore.ValidateAssociation(detailPath, report.FileDetailsStoreId);
                        detailStatus = report.FileDetailsStoreId is null ? " · 旧版明细：关联未经验证" : " · 文件明细关联已核对";
                    }
                    catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or JsonException or ArgumentException)
                    { detailStatus = " · 文件明细不可用：" + ex.Message; }
                }
                if (writeOverview) ScanHistoryOverview.TryWrite(snapshotFile, stamp, report, index);
                return (report, index, detailStatus, report.Complete);
            });
            token.ThrowIfCancellationRequested();
            restorePreview = null;
            _loadedSnapshot = (snapshotFile, stamp.Length, stamp.WriteUtc);
            reportChanged = true;
            var selectedNode = _historyPreview is null ? 0 : _previewNodeId;
            var expandedNodes = new HashSet<int>();
            if (_historyPreview is not null) CollectExpandedPreviewNodes(_tree, expandedNodes);
            _historyPreview = null;
            InstallReport(report, index, complete);
            _tree.Items.Clear();
            var root = TreeNode(report.Root);
            _tree.Items.Add(root);
            root.IsExpanded = true;
            RestoreExpandedPreviewNodes(root, expandedNodes);
            var ancestors = new Stack<int>();
            for (var id = selectedNode; id > 0 && id < report.Nodes.Count; id = report.Nodes[id].ParentId ?? 0)
                ancestors.Push(id);
            var selectedItem = root;
            while (ancestors.TryPop(out var ancestor))
            {
                selectedItem.IsExpanded = true;
                var child = selectedItem.Items.OfType<TreeViewItem>().FirstOrDefault(item => item.Tag is int id && id == ancestor);
                if (child is null) break;
                selectedItem = child;
            }
            selectedItem.IsSelected = true;
            if (_currentFolderId != (int)selectedItem.Tag) SelectFolder((int)selectedItem.Tag);
            _status.Text = $"已载入 {report.FinishedUtc.ToLocalTime():yyyy-MM-dd HH:mm:ss} 的扫描记录" + detailStatus;
        }
        catch (OperationCanceledException) { _status.Text = "已取消加载，保留原扫描结果。"; }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or JsonException or ArgumentException)
        { _status.Text = "结果未恢复，原始文件仍保留：" + ex.Message; if (!automatic) MessageBox.Show(this, ex.Message, "未加载", MessageBoxButton.OK, MessageBoxImage.Information); }
        finally
        {
            _historyPreview = null;
            restorePreview?.Invoke();
            _tree.IsEnabled = _table.IsEnabled = true;
            _analysisChat.SetRestoring(false);
            _cancel.IsEnabled = false;
            _cancellation.Dispose();
            _cancellation = null;
            _busy = false;
            _scan.IsEnabled = true;
            _export.IsEnabled = _report != null;
            SetProgress(false);
            EndInterruptibleOperation();
            if (!_closing)
            {
                if (reportChanged) BeginFolderFiles(0);
                else if (resumeBrowseOffset is int offset) BeginFolderFiles(offset);
            }
        }
    }
    private async Task ExportReport(bool snapshot = false)
    {
        if (_report is null || _busy) return;
        var dialog = new SaveFileDialog
        {
            Title = snapshot ? "保存扫描快照" : "导出扫描报告",
            FileName = "Flash-X-" + DateTime.Now.ToString("yyyyMMdd-HHmmss"),
            DefaultExt = snapshot ? ".json" : ".md",
            Filter = snapshot ? "JSON 扫描快照|*.json" : "AI 分析摘要（Markdown）|*.md|JSON 扫描快照|*.json|CSV 统计表|*.csv|XML 统计表|*.xml",
            OverwritePrompt = false
        };
        if (dialog.ShowDialog(this) != true || _busy) return;
        var destination = dialog.FileName;
        if (File.Exists(destination) || Directory.Exists(destination))
        {
            _status.Text = "目标已存在，请换一个文件名再保存。";
            return;
        }
        var report = _report;
        var resume = _browseCancellation is not null;
        var offset = _browseOffset;
        if (resume) CancelFolderBrowse();
        _export.IsEnabled = _scan.IsEnabled = false;
        _busy = _cancel.IsEnabled = true;
        _cancellation = new CancellationTokenSource();
        var token = _cancellation.Token;
        _status.Text = snapshot ? "正在保存扫描快照…" : "正在导出扫描报告…";
        SetProgress(true);
        try
        {
            await Task.Run(() =>
            {
                if (string.Equals(Path.GetExtension(destination), ".md", StringComparison.OrdinalIgnoreCase))
                    AnalysisReportWriter.Write(report, destination, token);
                else ReportWriter.Write(report, destination, token);
            }, token);
            _status.Text = "已保存 · " + destination;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { _status.Text = "已取消导出"; }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException
            or ArgumentException or JsonException or System.Security.SecurityException)
        { _status.Text = "导出失败 · " + ex.Message; }
        finally
        {
            _busy = _cancel.IsEnabled = false;
            _cancellation.Dispose();
            _cancellation = null;
            _export.IsEnabled = _scan.IsEnabled = true;
            SetProgress(false);
            if (resume && !_closing) BeginFolderFiles(offset);
        }
    }
    private void ExportChart()
    {
        if (_busy || _report is null) return;
        if (!_chart.HasData) { _status.Text = "当前视图没有可导出的占比图表。"; return; }
        if (_chart.ActualWidth <= 0 || _chart.ActualHeight <= 0 || _chart.Visibility != Visibility.Visible || _chartRow.Height.Value == 0)
        { _status.Text = "请先显示图表再导出。"; return; }
        var dialog = new SaveFileDialog { Title = "导出当前图表为新 PNG", Filter = "PNG 图片|*.png", DefaultExt = ".png", FileName = "folderscope-chart-" + DateTime.Now.ToString("yyyyMMdd-HHmmss"), OverwritePrompt = false };
        if (dialog.ShowDialog(this) != true) return;
        var temporary = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(dialog.FileName)!, ".folderscope-chart-" + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            var dpi = VisualTreeHelper.GetDpi(_chart);
            var bitmap = new RenderTargetBitmap((int)Math.Ceiling(_chart.ActualWidth * dpi.DpiScaleX), (int)Math.Ceiling(_chart.ActualHeight * dpi.DpiScaleY), dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
            bitmap.Render(_chart);
            var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            { encoder.Save(stream); stream.Flush(true); }
            File.Move(temporary, dialog.FileName, false);
            _status.Text = "图表已导出：" + dialog.FileName;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        { _status.Text = "图表未导出：" + ex.Message; }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
    private void ShowFilePageError(string message)
    {
        _emptyList.Text = message;
        _filePrevious.Visibility = _fileNext.Visibility = Visibility.Collapsed;
        _filePageLabel.Text = "明细未读取";
        _filePageLabel.ToolTip = _status.Text = message;
        _filePager.Visibility = Visibility.Visible;
    }

    private static Button PageButton(string name, string glyph)
    {
        var button = new Button { Content = glyph, ToolTip = name, Width = 23, Height = 24, MinHeight = 0, Padding = new Thickness(0), FontSize = 16 };
        System.Windows.Automation.AutomationProperties.SetName(button, name);
        return button;
    }

    private static TextBlock PageLabel() => new()
    {
        VerticalAlignment = VerticalAlignment.Center, FontSize = 11, Foreground = Brushes.SlateGray,
        Margin = new Thickness(4, 0, 4, 0), MaxWidth = 70, TextTrimming = TextTrimming.CharacterEllipsis
    };

    private static Button MakeButton(string name) => new() { Content = name, Padding = new Thickness(13, 4, 13, 4), Margin = new Thickness(6, 0, 0, 0) };
    private static long PercentBase(ScanReport report, ScanNode node, long fallback)
    {
        if (report.RootPath != ComputerScanner.SelectionName) return fallback;
        var current = node;
        while (current.ParentId is int parent && parent > 0) current = report.Nodes[parent];
        return current.ParentId == 0 ? current.TotalBytes : 0;
    }
    private sealed class LiveScanPreview : IDisposable
    {
        private readonly System.Collections.Concurrent.ConcurrentQueue<ScanPreview> _pending = new();
        // The single scan worker admits each preview once and reserves its completion update.
        private readonly HashSet<string> _waiting = new(StringComparer.Ordinal);
        private int _remaining = 3000;
        private readonly Dictionary<string, PreviewFolder> _items = new(StringComparer.OrdinalIgnoreCase);
        private readonly HierarchicalDataTemplate _template = new(typeof(PreviewFolder))
        {
            ItemsSource = new Binding(nameof(PreviewFolder.Children))
        };
        private sealed class PreviewFolder(string path) : System.ComponentModel.INotifyPropertyChanged
        {
            public string Path { get; } = path;
            public System.Collections.ObjectModel.ObservableCollection<PreviewFolder> Children { get; } = [];
            public string Label { get; private set; } = "";
            public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;
            public void SetLabel(string label)
            {
                Label = label;
                PropertyChanged?.Invoke(this, new(nameof(Label)));
            }
        }
        private readonly System.Windows.Threading.DispatcherTimer _timer;
        private readonly TreeViewItem _root = new() { Header = "扫描中 · 实时目录（数字为已读直属文件，最多预览3000项；结束后显示完整结果）", IsExpanded = true };
        public LiveScanPreview(TreeView tree)
        {
            // Materialize controls only for visible folders. Collapsed branches keep lightweight data.
            var text = new FrameworkElementFactory(typeof(TextBlock));
            text.SetBinding(TextBlock.TextProperty, new Binding(nameof(PreviewFolder.Label)));
            text.SetBinding(ToolTipProperty, new Binding(nameof(PreviewFolder.Path)));
            _template.VisualTree = text;
            tree.Items.Clear(); tree.Items.Add(_root);
            _timer = new System.Windows.Threading.DispatcherTimer(System.Windows.Threading.DispatcherPriority.Background)
                { Interval = TimeSpan.FromMilliseconds(250) };
            _timer.Tick += (_, _) => Drain();
            _timer.Start();
        }
        public void Publish(ScanPreview value)
        {
            if (value.ParentPath is not null)
            {
                if (_remaining == 0 && _waiting.Count == 0) return;
                if (value.Enumerated && _waiting.Remove(value.Path))
                {
                    _pending.Enqueue(value);
                    return;
                }
                if (_remaining == 0) return;
                _remaining--;
                if (!value.Enumerated) _waiting.Add(value.Path);
            }
            _pending.Enqueue(value);
        }
        private void Drain()
        {
            for (var i = 0; i < 150 && _pending.TryDequeue(out var entry); i++)
            {
                if (!_items.TryGetValue(entry.Path, out var item))
                {
                    item = new PreviewFolder(entry.Path);
                    _items.Add(entry.Path, item);
                    if (entry.ParentPath is not null && _items.TryGetValue(entry.ParentPath, out var parent))
                        parent.Children.Add(item);
                    else
                        _root.Items.Add(new TreeViewItem { Header = item, HeaderTemplate = _template,
                            ItemsSource = item.Children, ItemTemplate = _template, IsExpanded = true });
                }
                item.SetLabel((string.IsNullOrEmpty(entry.Name) ? entry.Path : entry.Name)
                    + (entry.Enumerated
                        ? entry.Incomplete
                            ? entry.DirectBytes == 0 ? " · 部分未读，直属大小未知" : " · 部分未读，直属至少 " + FormatBytes(entry.DirectBytes)
                            : " · 已读直属 " + FormatBytes(entry.DirectBytes)
                        : " · 等待读取"));
            }
        }
        public void Dispose() => _timer.Stop();
    }
    private sealed class ThrottledScanProgress : IProgress<ScanProgress>, IDisposable
    {
        private readonly System.Windows.Threading.DispatcherTimer _timer;
        private readonly LatestScanProgress _latest = new();
        public ThrottledScanProgress(Action<ScanProgress> update)
        {
            _timer = new System.Windows.Threading.DispatcherTimer(System.Windows.Threading.DispatcherPriority.Background)
            { Interval = TimeSpan.FromMilliseconds(80) };
            _timer.Tick += (_, _) =>
            {
                var value = _latest.TakeLatest();
                if (value is not null) update(value);
            };
            _timer.Start();
        }
        public void Report(ScanProgress value) => _latest.Report(value);
        public void Dispose() { _timer.Stop(); _latest.TakeLatest(); }
    }
    private static string DisplayNodeSize(ScanNode node, long minimumFileBytes) => NodeSizeStatus.Get(node) switch
    {
        NodeSizeState.SkippedLink => ScanDiagnostics.DescribeNode(node),
        NodeSizeState.Unknown => ScanDiagnostics.DescribeNode(node) is { Length: > 0 } reason ? reason : "未完成（大小未知）",
        NodeSizeState.Partial => FormatBytes(node.TotalBytes) + "（部分）",
        NodeSizeState.Known when node.IsDirectory && node.TotalBytes == 0 && minimumFileBytes > 0 => "0 B（无达标文件）",
        _ => FormatBytes(node.TotalBytes)
    };
    private static readonly string[] SizeUnits = ["B", "KiB", "MiB", "GiB", "TiB", "PiB", "EiB"];
    public static string FormatBytes(long bytes)
    {
        if (bytes < 1024) return $"{bytes:N0} B";
        var value = (double)bytes;
        var index = 0;
        while (value >= 1024 && index < SizeUnits.Length - 1) { value /= 1024; index++; }
        return $"{value:N2} {SizeUnits[index]}";
    }
    private sealed class NodeRow(ScanNode node, long parentBytes, int directDirectories, bool measuresAllocatedSpace, long minimumFileBytes)
    {
        public ScanNode Node => node;
        public string Name => node.Name;
        public string Path => node.Path;
        public int PathLength => node.PathLength;
        public int NameLength => node.Name.Length;
        public string Kind => node.IsDirectory ? "目录" : "文件";
        public string NameHint => $"{Kind} · {Path}";
        public string? Location => System.IO.Path.GetDirectoryName(node.Path);
        public long? SizeValue => NodeSizeStatus.SortableBytes(node);
        public long? RecentBytes { get; set; }
        public string RecentSize => RecentBytes is long bytes ? FormatBytes(bytes) : "—";
        public string Size => DisplayNodeSize(node, minimumFileBytes);
        public string Allocated => !measuresAllocatedSpace ? "未开启统计" : node.HardLinkDuplicate ? "重复硬链接（已计入其他路径）" : node.TotalAllocatedBytes is long bytes ? FormatBytes(bytes) : "未知（未完整读取）";
        public double? PercentValue => parentBytes > 0 && SizeValue is long bytes ? 100.0 * bytes / parentBytes : null;
        public bool HasPercent => PercentValue.HasValue;
        public double Fraction => Math.Clamp((PercentValue ?? 0) / 100, 0, 1);
        public string Percent => PercentValue is double percent ? $"{percent:F2}%" + (node.Incomplete ? "（已读）" : "") : "—";
        public string Created => node.CreatedUtc?.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss") ?? "";
        public string Accessed => node.AccessedUtc?.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss") ?? "";
        public string Modified => node.ModifiedUtc?.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss") ?? "";
        public string Attributes => Kind;
        public long Files => node.TotalFiles;
        public int DirectDirectories => node.IsDirectory ? directDirectories : 0;
        public long Directories => node.TotalDirectories;
        public string State => ScanDiagnostics.DescribeNode(node);
    }
}
