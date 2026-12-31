namespace FolderScope.Core;

// A snapshot can describe creation times, but cannot establish net disk growth.
public sealed class RecentFiles
{
    public sealed record Group(ScanNode Directory, long Bytes, long Count, string LargestName, long LargestBytes);
    private readonly Dictionary<int, long> _folderBytes = [];
    // Disk-backed file IDs can repeat. Only retain differences from the snapshot, keyed by path.
    private readonly Dictionary<string, ScanNode?> _changes = new(StringComparer.Ordinal);
    public DateTime? CheckedUtc { get; private set; }
    public long MissingFiles { get; private set; }
    public long UnavailableFiles { get; private set; }
    public long OutsideCriteria { get; private set; }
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

    private bool InWindow(ScanNode node) => !node.IsDirectory && !node.Incomplete && !node.LinkSkipped
        && node.CreatedUtc is DateTime created && created >= StartUtc && created <= EndUtc;

    private ScanNode? CurrentFile(ScanNode node)
    {
        if (!InWindow(node)) return null;
        return _changes.Count > 0 && _changes.TryGetValue(node.Path, out var changed) ? changed : node;
    }

    public bool Includes(ScanNode node) => CurrentFile(node) is not null;

    public long? BytesFor(ScanNode node)
    {
        if (node.IsDirectory) return _folderBytes.TryGetValue(node.Id, out var bytes) ? bytes : null;
        return CurrentFile(node)?.TotalBytes;
    }

    public IReadOnlyList<ScanNode> FolderFiles(ScanReport report, int parentId,
        IEnumerable<ScanNode> children, CancellationToken token)
    {
        var files = report.RetainsFileNodes ? children
            : FileDetailStore.ReadDirectoryFiles(report.FileDetailsPath!, parentId, token, report.FileDetailsStoreId);
        return ReportQuery.SelectTop(files.Select(CurrentFile).OfType<ScanNode>(), ReportScope.Files,
            ReportOrder.Largest, Limit, null, token);
    }

    public static RecentFiles Calculate(ScanReport report, CancellationToken token = default, long maximumManagedBytes = long.MaxValue,
        FileDetailStore.QueryCache? queryCache = null)
        => Build(report, false, token, maximumManagedBytes, queryCache);

    public static RecentFiles Refresh(ScanReport report, CancellationToken token = default, long maximumManagedBytes = long.MaxValue)
        => Build(report, true, token, maximumManagedBytes);

    private ScanNode? CheckFile(ScanNode file, ScanReport report)
    {
        var path = file.Path;
        try
        {
            // Imported snapshots may contain non-local paths. Never probe a network share on refresh.
            if (!Path.IsPathFullyQualified(path) || path.StartsWith(@"\\", StringComparison.Ordinal)
                || !string.Equals(Path.GetFileName(path), file.Name, StringComparison.Ordinal)
                || !string.Equals(Path.GetFullPath(path), Path.Combine(report.Nodes[file.ParentId!.Value].Path, file.Name),
                    StringComparison.OrdinalIgnoreCase))
            {
                UnavailableFiles++;
                return null;
            }
            var info = new FileInfo(path);
            var attributes = info.Attributes;
            if (attributes == (FileAttributes)(-1))
            {
                // Length throws the underlying metadata error, unlike FileInfo.Exists.
                _ = info.Length;
            }
            if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0
                || FileSpaceReader.MayRecallData(attributes))
            {
                UnavailableFiles++;
                return null;
            }
            var created = info.CreationTimeUtc;
            var size = info.Length;
            if (created < StartUtc || created > EndUtc || (report.MinimumFileBytes > 0 && size <= report.MinimumFileBytes))
            {
                OutsideCriteria++;
                return null;
            }
            if (size == file.TotalBytes && created == file.CreatedUtc) return file;
            return new ScanNode
            {
                Id = file.Id, ParentId = file.ParentId, Name = file.Name, Path = path,
                CreatedUtc = created, ModifiedUtc = info.LastWriteTimeUtc, Attributes = (int)attributes,
                TotalFiles = 1, OwnBytes = size, TotalBytes = size
            };
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            if (Directory.Exists(Path.GetPathRoot(path))) MissingFiles++;
            else UnavailableFiles++;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
            or NotSupportedException or System.Security.SecurityException)
        {
            UnavailableFiles++;
        }
        return null;
    }

    private static RecentFiles Build(ScanReport report, bool refresh, CancellationToken token, long maximumManagedBytes,
        FileDetailStore.QueryCache? queryCache = null)
    {
        void CheckMemory()
        {
            if (GC.GetTotalMemory(false) >= maximumManagedBytes || ScanResources.UnderPressure())
                throw new InvalidDataException("可用内存不足，已停止统计近 7 天新增。");
        }
        token.ThrowIfCancellationRequested();
        CheckMemory();
        var result = new RecentFiles(report.FinishedUtc);
        var groups = new Dictionary<int, Group>();
        IEnumerable<ScanNode> files = report.Nodes;
        if (!report.RetainsFileNodes)
        {
            if (report.FileDetailsPath is not string path) throw new InvalidDataException("此记录只有目录汇总，缺少创建时间明细。");
            if (report.FileDetailsStoreId is null) throw new InvalidDataException("旧版记录缺少文件明细关联标识，请重新扫描。");
            files = queryCache?.Read(report, maximumManagedBytes, token)
                ?? FileDetailStore.ReadAllFiles(path, report.FileDetailsStoreId, token);
        }

        long seen = 0, bytes = 0;
        IEnumerable<ScanNode> Candidates()
        {
            foreach (var original in files)
            {
                token.ThrowIfCancellationRequested();
                if (original.IsDirectory || original.Incomplete || original.LinkSkipped) continue;
                seen++;
                if ((seen & 2047) == 0) CheckMemory();
                bytes = checked(bytes + original.TotalBytes);
                if (original.CreatedUtc is null || original.CreatedUtc == default(DateTime)) result.MissingDates++;
                if (!result.InWindow(original)) continue;
                if (original.ParentId is not int id || (uint)id >= report.Nodes.Count || !report.Nodes[id].IsDirectory)
                    throw new InvalidDataException("文件明细与目录不匹配。");
                var file = refresh ? result.CheckFile(original, report) : original;
                if (!ReferenceEquals(original, file)) result._changes[original.Path] = file;
                if (file is not null) yield return file;
            }
        }
        bool Collect(ScanNode file)
        {
            var id = file.ParentId!.Value;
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

        result.Largest = ReportQuery.SelectTop(Candidates(), ReportScope.Files, ReportOrder.Largest, Limit, Collect, token);
        CheckMemory();
        if (seen != report.Root.TotalFiles || bytes != report.Root.TotalBytes)
            throw new InvalidDataException("明细数量或大小与快照不一致，请重新扫描。");
        if (refresh) result.CheckedUtc = DateTime.UtcNow;
        result.Partial = !report.Complete || result.MissingDates > 0 || result.UnavailableFiles > 0;
        result.Groups = groups.Values.OrderByDescending(g => g.Bytes)
            .ThenBy(g => g.Directory.Path, StringComparer.OrdinalIgnoreCase).Take(Limit).ToArray();

        // Only the browsing column includes descendants. The ranking groups each file once.
        foreach (var (id, group) in groups)
        {
            if ((result._folderBytes.Count & 2047) == 0)
            {
                token.ThrowIfCancellationRequested();
                CheckMemory();
            }
            result._folderBytes[id] = group.Bytes;
        }
        if (groups.Count == 0) return result;
        for (var i = report.Nodes.Count - 1; i > 0; i--)
        {
            token.ThrowIfCancellationRequested();
            if ((i & 4095) == 0) CheckMemory();
            if (!report.Nodes[i].IsDirectory || !result._folderBytes.TryGetValue(i, out var value)) continue;
            var parent = report.Nodes[i].ParentId!.Value;
            result._folderBytes[parent] = checked(result._folderBytes.GetValueOrDefault(parent) + value);
        }
        return result;
    }
}
