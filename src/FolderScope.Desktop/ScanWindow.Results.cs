using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using FolderScope.Core;

namespace FolderScope.Desktop;

public sealed partial class ScanWindow
{
    private TaskCompletionSource? _interruptible;
    private int _switchRequest;
    private bool _reportComplete;
    private bool _closing;
    // An isolated host (e.g. the desktop interaction tests) owns its own three history slots.
    internal string? HistoryDirectory { get; init; }

    // Restore and query are read-only. Wait for their finally blocks before taking over
    // the shared progress controls. A newer click supersedes an earlier pending click.
    private async Task<bool> ReadyForNewResult()
    {
        if (_interruptible is { } previous)
        {
            var request = ++_switchRequest;
            _cancellation?.Cancel();
            await previous.Task;
            if (_switchRequest != request) return false;
        }
        return !_busy && !_closing;
    }

    private void EndInterruptibleOperation()
    {
        var completed = _interruptible;
        _interruptible = null;
        completed?.TrySetResult();
    }

    private void RequestStop()
    {
        ++_switchRequest;
        _filterDelay.Stop();
        if (_cancellation is not { IsCancellationRequested: false } active) return;
        _cancel.IsEnabled = false;
        _status.Text = "正在停止…";
        active.Cancel();
    }

    private void FillHistoryMenu(ItemsControl menu)
    {
        menu.Items.Clear();
        try
        {
            foreach (var snapshot in ScanHistory.Recent(HistoryDirectory))
            {
                var record = ScanHistoryEntry.Read(snapshot);
                var entry = new MenuItem
                {
                    Header = record.Label,
                    ToolTip = $"{record.FinishedUtc.ToLocalTime():yyyy-MM-dd HH:mm:ss} · {record.Target}",
                    IsCheckable = true,
                    IsChecked = record.FinishedUtc == _historyFinishedUtc
                };
                entry.Click += async (_, _) => await LoadReport(record.Path);
                menu.Items.Add(entry);
            }
            if (menu.Items.Count == 0) menu.Items.Add(new MenuItem { Header = "暂无扫描记录", IsEnabled = false });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        {
            menu.Items.Add(new MenuItem { Header = "读取记录失败", ToolTip = ex.Message, IsEnabled = false });
            _status.Text = "历史记录读取失败 · " + ex.Message;
        }
    }

    private void InstallReport(ScanReport report, DirectoryIndex index, bool complete)
    {
        _chartCancellation?.Cancel();
        ++_chartRequest;
        _chartSummaries.Clear();
        CancelFolderBrowse();
        _detailPageFolder = -1;
        _detailPageOffset = 0;
        _detailHasMore = false;
        _treeContextNode = null;
        _report = report;
        _reportComplete = complete;
        _children = index.Children;
        _directDirectoryCounts = index.DirectDirectories;
        if (report.RootPath == ComputerScanner.SelectionName && _children.TryGetValue(0, out var drives))
            drives.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Path, b.Path));
        _fileDetailsPath = report.FileDetailsPath;
        _fileDetailsReport = report.FileDetailsPath is null ? null : report;
        _path.Text = _scanTarget;
        _resultFilterButton.IsEnabled = true;
        _allocatedColumn.Visibility = report.MeasuresAllocatedSpace ? Visibility.Visible : Visibility.Collapsed;
        SetHistoryRecord(report.RootPath, report.FinishedUtc);
        _summary.Text = Summary(report.Root, complete, report.MinimumFileBytes, report.MeasuresAllocatedSpace);
        _ = UpdateRecentFiles(report);
    }

    private string EmptyFolderMessage(ScanNode node)
    {
        if (node.LinkSkipped || node.Incomplete) return ScanDiagnostics.DescribeNode(node);
        if (_filterDescription.Length > 0) return "当前列表筛选条件下没有匹配项";
        if (_report is { RetainsFileNodes: false, FileDetailsPath: null } && node.UnlistedFileCount > 0)
            return $"本次仅保存目录汇总 · 直属文件 {node.UnlistedFileCount:N0} 个";
        if (_report is { MinimumFileBytes: > 0 } report)
            return $"未记录大于 {FormatBytes(report.MinimumFileBytes)} 的文件";
        return "扫描时此目录为空";
    }

    private static string Summary(ScanNode root, bool complete, long minimum, bool allocated)
    {
        var size = NodeSizeStatus.SortableBytes(root) is long bytes ? FormatBytes(bytes) : "大小未知";
        var mode = minimum > 0 ? $" · 文件 > {FormatBytes(minimum)}" : "";
        var allocation = allocated
            ? " · 占用 " + (root.TotalAllocatedBytes is long used ? FormatBytes(used) : "未知") : "";
        return $"{(complete ? "" : "部分结果 · ")}{size} · {root.TotalFiles:N0} 个文件 · {root.TotalDirectories:N0} 个目录{mode}{allocation}";
    }
}
