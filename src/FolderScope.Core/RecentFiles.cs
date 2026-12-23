namespace FolderScope.Core;

// A snapshot can describe creation times, but cannot establish net disk growth.
public sealed class RecentFiles
{
    public sealed record Group(ScanNode Directory, long Bytes, long Count, string LargestName, long LargestBytes);
    private readonly Dictionary<int, long> _folderBytes = [];
    public DateTime StartUtc { get; }
    public DateTime EndUtc { get; }
    public long FileCount { get; private set; }
    public long TotalBytes { get; private set; }
    public long MissingDates { get; private set; }
    public bool Partial { get; private set; }
    public IReadOnlyList<Group> Groups { get; private set; } = [];
    public IReadOnlyList<ScanNode> Largest { get; private set; } = [];
    public const int Limit = 200;

    private RecentFiles(DateTime end)
    {
        if (end.Ticks < TimeSpan.TicksPerDay * 7) throw new InvalidDataException("扫描记录缺少完成时间。");
        EndUtc = end;
        StartUtc = end.AddDays(-7);
    }

    public bool Includes(ScanNode node) => !node.IsDirectory && !node.Incomplete && !node.LinkSkipped
        && node.CreatedUtc is DateTime created && created >= StartUtc && created <= EndUtc;

    public long? BytesFor(ScanNode node)
    {
        if (node.IsDirectory) return _folderBytes.TryGetValue(node.Id, out var bytes) ? bytes : null;
        return Includes(node) ? node.TotalBytes : null;
    }

    public static RecentFiles Calculate(ScanReport report, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        var result = new RecentFiles(report.FinishedUtc);
        var groups = new Dictionary<int, Group>();
        IEnumerable<ScanNode> files = report.Nodes;
        if (!report.RetainsFileNodes)
        {
            if (report.FileDetailsPath is not string path) throw new InvalidDataException("此记录只有目录汇总，缺少创建时间明细。");
            if (report.FileDetailsStoreId is null) throw new InvalidDataException("旧版记录缺少文件明细关联标识，请重新扫描。");
            files = FileDetailStore.ReadAllFiles(path, report.FileDetailsStoreId, token);
        }

        long seen = 0, bytes = 0;
        bool Collect(ScanNode file)
        {
            if (file.Incomplete || file.LinkSkipped) return false;
            seen++;
            bytes = checked(bytes + file.TotalBytes);
            if (file.CreatedUtc is null || file.CreatedUtc == default(DateTime)) result.MissingDates++;
            if (!result.Includes(file)) return false;
            if (file.ParentId is not int id || (uint)id >= report.Nodes.Count || !report.Nodes[id].IsDirectory)
                throw new InvalidDataException("文件明细与目录不匹配。");
            result.FileCount++;
            result.TotalBytes = checked(result.TotalBytes + file.TotalBytes);
            if (!groups.TryGetValue(id, out var group))
                group = new Group(report.Nodes[id], 0, 0, file.Name, file.TotalBytes);
            groups[id] = group with
            {
                Bytes = checked(group.Bytes + file.TotalBytes),
                Count = group.Count + 1,
                LargestName = file.TotalBytes > group.LargestBytes ? file.Name : group.LargestName,
                LargestBytes = Math.Max(group.LargestBytes, file.TotalBytes)
            };
            return true;
        }

        result.Largest = ReportQuery.SelectTop(files, ReportScope.Files, ReportOrder.Largest, Limit, Collect, token);
        if (seen != report.Root.TotalFiles || bytes != report.Root.TotalBytes)
            throw new InvalidDataException("明细数量或大小与快照不一致，请重新扫描。");
        result.Partial = !report.Complete || result.MissingDates > 0;
        result.Groups = groups.Values.OrderByDescending(g => g.Bytes)
            .ThenBy(g => g.Directory.Path, StringComparer.OrdinalIgnoreCase).Take(Limit).ToArray();

        // Only the browsing column includes descendants. The ranking groups each file once.
        foreach (var (id, group) in groups) result._folderBytes[id] = group.Bytes;
        if (groups.Count == 0) return result;
        for (var i = report.Nodes.Count - 1; i > 0; i--)
        {
            token.ThrowIfCancellationRequested();
            if (!report.Nodes[i].IsDirectory || !result._folderBytes.TryGetValue(i, out var value)) continue;
            var parent = report.Nodes[i].ParentId!.Value;
            result._folderBytes[parent] = checked(result._folderBytes.GetValueOrDefault(parent) + value);
        }
        return result;
    }
}
