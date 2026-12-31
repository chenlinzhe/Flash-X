using System.Buffers;
using System.Text;
using System.Text.Json;
namespace FolderScope.Core;

public sealed record StoredFilePage(IReadOnlyList<ScanNode> Files, bool HasMore);
// Append-only scan storage. Caller owns the path; existing files are never overwritten.
public sealed class FileDetailStore : IDisposable
{
    private readonly FileStream _writer;
    private readonly ArrayBufferWriter<byte> _line = new(1024);
    private readonly Utf8JsonWriter _json;
    private bool _disposed;
    public string? IndexWriteError { get; private set; }
    private readonly string _path;
    public string FilePath => Path.GetFullPath(_path);
    public Guid StoreId { get; } = Guid.NewGuid();
    private long _writtenBytes;
    private readonly Dictionary<int, List<DetailRange>> _ranges = [];
    public sealed record DetailRange(long Start, long End);
    public sealed record DetailIndex(long Length, long LastWriteTicks, Dictionary<int, List<DetailRange>> Ranges, int Version = 0, string? Digest = null);
    public FileDetailStore(string path)
    {
        _path = path;
        if (File.Exists(path + ".index.json")) throw new IOException("Detail index already exists.");
        _json = new Utf8JsonWriter(_line);
        var header = JsonSerializer.SerializeToUtf8Bytes(new { DetailSchema = "folderscope.details.v1", StoreId });
        _writer = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read, 65536);
        try
        {
            _writer.Write(header);
            _writer.WriteByte((byte)'\n');
            _writtenBytes = header.Length + 1;
        }
        catch
        {
            _writer.Dispose();
            throw;
        }
    }
    public void Append(ScanNode file, int nodeIdOffset = 0)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (file.IsDirectory || file.ParentId is null || nodeIdOffset < 0) throw new ArgumentException("Expected a file with a parent directory and a nonnegative ID offset.", nameof(file));
        var stored = nodeIdOffset == 0 ? file : new ScanNode
        {
            Id = checked(file.Id + nodeIdOffset), ParentId = checked(file.ParentId.Value + nodeIdOffset), Path = file.Path, Name = file.Name,
            IsDirectory = file.IsDirectory, UnlistedAllocatedBytes = file.UnlistedAllocatedBytes, FileAllocatedBytes = file.FileAllocatedBytes,
            HardLinkDuplicate = file.HardLinkDuplicate, OwnAllocatedBytes = file.OwnAllocatedBytes, TotalAllocatedBytes = file.TotalAllocatedBytes,
            OwnBytes = file.OwnBytes, UnlistedFileBytes = file.UnlistedFileBytes, UnlistedFileCount = file.UnlistedFileCount,
            TotalBytes = file.TotalBytes, TotalFiles = file.TotalFiles, TotalDirectories = file.TotalDirectories, Attributes = file.Attributes,
            ModifiedUtc = file.ModifiedUtc, CreatedUtc = file.CreatedUtc, AccessedUtc = file.AccessedUtc, LinkSkipped = file.LinkSkipped,
            Incomplete = file.Incomplete, IncompleteReasons = file.IncompleteReasons
        };
        _line.ResetWrittenCount();
        _json.Reset(_line);
        HistoryNodeJson.Default.ScanNode.SerializeHandler!(_json, stored);
        _json.Flush();
        var end = checked(_writtenBytes + _line.WrittenCount + 1);
        _writer.Write(_line.WrittenSpan);
        _writer.WriteByte((byte)'\n'); // Index offsets cover the exact bytes on disk, including LF.
        if (!_ranges.TryGetValue(stored.ParentId!.Value, out var ranges)) _ranges.Add(stored.ParentId.Value, ranges = []);
        if (ranges.Count > 0 && ranges[^1].End == _writtenBytes) ranges[^1] = ranges[^1] with { End = end };
        else ranges.Add(new(_writtenBytes, end));
        _writtenBytes = end;
    }
    public void Flush() { ObjectDisposedException.ThrowIf(_disposed, this); _writer.Flush(); }
    public void Dispose() => Finish(writeIndex: true);
    public void Finish(bool writeIndex)
    {
        if (_disposed) return;
        _disposed = true;
        _json.Dispose();
        _writer.Dispose();
        try
        {
            if (!writeIndex) return;
            using var indexStream = new FileStream(_path + ".index.json", FileMode.CreateNew, FileAccess.Write);
            var index = new DetailIndex(_writtenBytes, File.GetLastWriteTimeUtc(_path).Ticks, _ranges, 1);
            JsonSerializer.Serialize(indexStream, index with { Digest = ComputeDigest(index, CancellationToken.None) });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { IndexWriteError = ex.Message; }
        finally
        {
            _ranges.Clear();
            _ranges.TrimExcess();
        }
    }
    // Accidental index corruption detection, not authentication or binding to a scan.
    private static string ComputeDigest(DetailIndex index, CancellationToken token)
    {
        using var hash = System.Security.Cryptography.IncrementalHash.CreateHash(System.Security.Cryptography.HashAlgorithmName.SHA256);
        var buffer = new byte[8];
        void Add(long value)
        {
            System.Buffers.Binary.BinaryPrimitives.WriteInt64LittleEndian(buffer, value);
            hash.AppendData(buffer);
        }
        Add(index.Version); Add(index.Length); Add(index.LastWriteTicks); Add(index.Ranges.Count);
        var parents = new int[index.Ranges.Count];
        var position = 0;
        foreach (var parent in index.Ranges.Keys)
        {
            token.ThrowIfCancellationRequested();
            parents[position++] = parent;
        }
        SortWithCancellation(parents, static (a, b) => a.CompareTo(b), token);
        foreach (var parent in parents)
        {
            token.ThrowIfCancellationRequested();
            var ranges = index.Ranges[parent];
            Add(parent); Add(ranges.Count);
            foreach (var range in ranges) { token.ThrowIfCancellationRequested(); Add(range.Start); Add(range.End); }
        }
        return Convert.ToHexString(hash.GetHashAndReset());
    }
    private static void SortWithCancellation<T>(IList<T> values, Comparison<T> comparison, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var comparisons = 0;
        int Compare(T a, T b)
        {
            if ((++comparisons & 1023) == 0) token.ThrowIfCancellationRequested();
            return comparison(a, b);
        }
        try
        {
            if (values is T[] array) Array.Sort(array, Compare);
            else ((List<T>)values).Sort(Compare);
        }
        catch (InvalidOperationException ex) when (ex.InnerException is OperationCanceledException && token.IsCancellationRequested)
        {
            // Framework sorting wraps comparer exceptions; cancellation must reach the caller.
            throw new OperationCanceledException(token);
        }
        token.ThrowIfCancellationRequested();
    }
    private static bool CoversAllRecords(DetailIndex index, long dataStart, CancellationToken token)
    {
        var ordered = new List<DetailRange>();
        foreach (var ranges in index.Ranges.Values)
        {
            token.ThrowIfCancellationRequested();
            if (ranges is null) return false;
            foreach (var range in ranges)
            {
                token.ThrowIfCancellationRequested();
                if (range is null || range.Start < 0 || range.End <= range.Start || range.End > index.Length) return false;
                ordered.Add(range);
            }
        }
        token.ThrowIfCancellationRequested();
        SortWithCancellation(ordered, static (a, b) => a.Start.CompareTo(b.Start), token);
        long end = dataStart;
        foreach (var range in ordered)
        {
            token.ThrowIfCancellationRequested();
            if (range.Start != end) return false;
            end = range.End;
        }
        return end == index.Length;
    }
    // Read and validate the header on the same handle used for all records, preventing replacement
    // between identity checking and reading. FileShare.Read denies writes/deletion while browsing.
    private static long ReadHeader(FileStream stream, Guid? expectedStoreId)
    {
        var prefix = new List<byte>();
        var terminated = false;
        for (var i = 0; i < 512; i++)
        {
            var value = stream.ReadByte();
            if (value < 0) break;
            if (value == 10) { terminated = true; break; }
            prefix.Add((byte)value);
        }
        if (terminated)
        {
            using var header = JsonDocument.Parse(Encoding.UTF8.GetString(prefix.ToArray()));
            if (header.RootElement.ValueKind == JsonValueKind.Object && header.RootElement.TryGetProperty("DetailSchema", out var schema))
            {
                if (schema.ValueKind != JsonValueKind.String || schema.GetString() != "folderscope.details.v1"
                    || !header.RootElement.TryGetProperty("StoreId", out var id)
                    || id.ValueKind != JsonValueKind.String || !Guid.TryParse(id.GetString(), out var storeId) || storeId == Guid.Empty)
                    throw new InvalidDataException("文件明细标识损坏，不能关联本次结果。");
                if (expectedStoreId is Guid expected && expected != storeId)
                    throw new InvalidDataException("文件明细属于另一次扫描，已停止读取以避免显示错误结果。");
                return stream.Position;
            }
        }
        if (expectedStoreId is not null) throw new InvalidDataException("文件明细缺少本次扫描标识，不能验证关联。");
        stream.Position = 0; // Legacy detail files contain only records.
        return 0;
    }
    public static void ValidateAssociation(string path, Guid? expectedStoreId)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        ReadHeader(stream, expectedStoreId);
    }
    // Retain only the last verified index. Recheck the bytes even when a replacement preserves timestamps.
    private sealed record CachedIndex(Guid StoreId, long DataStart, byte[] ContentHash, DetailIndex Index);
    private static CachedIndex? _lastIndex;

    private static DetailIndex? ReadVerifiedIndex(FileStream indexStream, FileStream dataStream,
        Guid? expectedStoreId, long dataStart, CancellationToken token)
    {
        if (indexStream.Length > 8 * 1024 * 1024) return null;
        var length = (int)indexStream.Length;
        var buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(length);
        try
        {
            var bytes = buffer.AsSpan(0, length);
            for (var offset = 0; offset < length; offset += 65536)
            {
                token.ThrowIfCancellationRequested();
                indexStream.ReadExactly(bytes.Slice(offset, Math.Min(65536, length - offset)));
            }
            var ticks = File.GetLastWriteTimeUtc(dataStream.SafeFileHandle).Ticks;
            var hash = expectedStoreId.HasValue ? System.Security.Cryptography.SHA256.HashData(bytes) : null;
            token.ThrowIfCancellationRequested();
            var cached = Volatile.Read(ref _lastIndex);
            if (cached is not null && cached.StoreId == expectedStoreId && cached.DataStart == dataStart
                && cached.Index.Length == dataStream.Length && cached.Index.LastWriteTicks == ticks
                && cached.ContentHash.AsSpan().SequenceEqual(hash))
                return cached.Index;

            var index = JsonSerializer.Deserialize<DetailIndex>(bytes);
            token.ThrowIfCancellationRequested();
            if (index is null || index.Length != dataStream.Length || index.LastWriteTicks != ticks
                || index.Ranges is null || index.Version != 1 || index.Digest is null
                || !CoversAllRecords(index, dataStart, token)
                || !string.Equals(index.Digest, ComputeDigest(index, token), StringComparison.Ordinal))
                return null;
            if (expectedStoreId is Guid id && hash is not null)
                Volatile.Write(ref _lastIndex, new CachedIndex(id, dataStart, hash, index));
            return index;
        }
        finally { System.Buffers.ArrayPool<byte>.Shared.Return(buffer); }
    }

    private static IEnumerable<string> ReadDirectoryLines(string path, int parentId, CancellationToken token, Guid? expectedStoreId)
    {
        token.ThrowIfCancellationRequested();
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        var dataStart = ReadHeader(stream, expectedStoreId);
        List<DetailRange>? ranges = null;
        var indexPath = path + ".index.json";
        try
        {
            if (File.Exists(indexPath) && new FileInfo(indexPath).Length <= 8 * 1024 * 1024)
            {
                token.ThrowIfCancellationRequested();
                using var indexStream = new FileStream(indexPath, FileMode.Open, FileAccess.Read, FileShare.Read);
                var index = ReadVerifiedIndex(indexStream, stream, expectedStoreId, dataStart, token);
                if (index is not null)
                    ranges = index.Ranges.GetValueOrDefault(parentId) ?? [];
            }
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException) { ranges = null; }
        if (ranges is null)
        {
            stream.Position = dataStart;
            using var all = new StreamReader(stream, Encoding.UTF8, true, 4096, leaveOpen: true);
            while (all.ReadLine() is { } line) { token.ThrowIfCancellationRequested(); yield return line; }
            yield break;
        }
        foreach (var range in ranges)
        {
            token.ThrowIfCancellationRequested();
            stream.Seek(range.Start, SeekOrigin.Begin);
            using var reader = new StreamReader(stream, Encoding.UTF8, true, 4096, leaveOpen: true);
            var position = range.Start;
            while (position < range.End && reader.ReadLine() is { } line)
            {
                token.ThrowIfCancellationRequested();
                position += Encoding.UTF8.GetByteCount(line) + 1;
                yield return line;
            }
        }
    }
    public static IEnumerable<ScanNode> ReadAllFiles(string path, Guid? expectedStoreId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.SequentialScan);
        stream.Position = ReadHeader(stream, expectedStoreId);
        foreach (var file in ReadRecords(stream, cancellationToken)) yield return file;
    }

    private static IEnumerable<ScanNode> ReadRecords(FileStream stream, CancellationToken token)
    {
        // Parse JSONL directly as UTF-8 instead of decoding a string and transcoding every line back.
        var buffer = ArrayPool<byte>.Shared.Rent(128 * 1024);
        var buffered = 0;
        try
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                var count = stream.Read(buffer, buffered, buffer.Length - buffered);
                var end = buffered + count;
                var start = 0;
                while (start < end)
                {
                    token.ThrowIfCancellationRequested();
                    var newline = Array.IndexOf(buffer, (byte)'\n', start, end - start);
                    if (newline < 0 && count != 0) break;
                    var length = (newline < 0 ? end : newline) - start;
                    var file = JsonSerializer.Deserialize<ScanNode>(buffer.AsSpan(start, length))
                        ?? throw new InvalidDataException("Empty file record.");
                    ValidateFileRecord(file);
                    yield return file;
                    start += length + 1;
                }
                if (count == 0) yield break;
                buffered = end - start;
                if (buffered == buffer.Length)
                {
                    if (buffer.Length >= 1024 * 1024) throw new InvalidDataException("文件明细单条记录过大。");
                    var larger = ArrayPool<byte>.Shared.Rent(buffer.Length * 2);
                    buffer.CopyTo(larger, 0);
                    ArrayPool<byte>.Shared.Return(buffer);
                    buffer = larger;
                }
                else if (buffered > 0) Buffer.BlockCopy(buffer, start, buffer, 0, buffered);
            }
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    // One optional cache per displayed snapshot, populated by the first complete traversal.
    // Memory-constrained machines and large scans keep using the streaming path.
    public sealed class QueryCache
    {
        private sealed record Entry(Guid Id, string Path, long Length, long Ticks, List<ScanNode> Files);
        private Entry? _entry;
        private int _building;

        public IEnumerable<ScanNode> Read(ScanReport report, long budget, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var path = report.FileDetailsPath ?? throw new InvalidDataException("没有文件明细。");
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.SequentialScan);
            stream.Position = ReadHeader(stream, report.FileDetailsStoreId);
            var ticks = File.GetLastWriteTimeUtc(stream.SafeFileHandle).Ticks;
            var length = stream.Length;
            var entry = Volatile.Read(ref _entry);
            if (entry is not null && entry.Id == report.FileDetailsStoreId && entry.Path == path
                && entry.Length == length && entry.Ticks == ticks)
            {
                foreach (var file in entry.Files)
                {
                    token.ThrowIfCancellationRequested();
                    yield return file;
                }
                yield break;
            }

            const long MiB = 1024 * 1024;
            var allowance = Math.Min(128 * MiB, Math.Min(budget / 12, (budget - GC.GetTotalMemory(false)) / 4));
            var canCache = report.FileDetailsStoreId.HasValue && allowance > 0 && length <= 2 * allowance
                && report.Root.TotalFiles <= allowance / 256 && !ScanResources.UnderPressure();
            var owner = canCache && Interlocked.CompareExchange(ref _building, 1, 0) == 0;
            try
            {
                List<ScanNode>? files = owner ? new List<ScanNode>((int)report.Root.TotalFiles) : null;
                long totalFiles = 0, totalBytes = 0;
                foreach (var file in ReadRecords(stream, token))
                {
                    if (file.ParentId is not int parent || (uint)parent >= report.Nodes.Count || !report.Nodes[parent].IsDirectory)
                        throw new InvalidDataException("文件明细与目录不匹配。");
                    if (file.TotalBytes > report.Root.TotalBytes - totalBytes)
                        throw new InvalidDataException("文件明细大小超过扫描汇总。");
                    totalFiles += file.TotalFiles;
                    totalBytes += file.TotalBytes;
                    if (files is not null)
                    {
                        allowance -= 320L + 2L * (file.PathLength + file.Name.Length);
                        if (allowance < 0 || (files.Count % 4096 == 0 &&
                            (GC.GetTotalMemory(false) >= budget - 64 * MiB || ScanResources.UnderPressure())))
                            files = null;
                        else files.Add(file);
                    }
                    yield return file;
                }
                token.ThrowIfCancellationRequested();
                if (totalFiles != report.Root.TotalFiles || totalBytes != report.Root.TotalBytes)
                    throw new InvalidDataException("文件明细数量或大小与扫描记录不符。");
                if (files is not null && report.FileDetailsStoreId is Guid id)
                    Volatile.Write(ref _entry, new Entry(id, path, length, ticks, files));
            }
            finally { if (owner) Volatile.Write(ref _building, 0); }
        }
    }
    private static void ValidateFileRecord(ScanNode node)
    {
        // Older scans initialized a skipped link's own allocation to 0 while its total stayed unknown.
        var legacySkippedAllocation = node.LinkSkipped && node.OwnAllocatedBytes == 0 && node.TotalAllocatedBytes is null;
        if (node.IsDirectory || node.ParentId is null || node.ParentId < 0
            || string.IsNullOrWhiteSpace(node.Path) || string.IsNullOrEmpty(node.Name)
            || node.OwnBytes < 0 || node.TotalBytes != node.OwnBytes || node.TotalFiles < 0 || node.TotalFiles > 1
            || (!node.Incomplete && !node.LinkSkipped && node.TotalFiles != 1)
            || (node.LinkSkipped && (node.TotalBytes != 0 || node.TotalFiles != 0 || node.TotalAllocatedBytes is not null))
            || node.FileAllocatedBytes < 0 || node.OwnAllocatedBytes < 0 || node.TotalAllocatedBytes < 0
            || (!legacySkippedAllocation && node.TotalAllocatedBytes != node.OwnAllocatedBytes)
            || (node.HardLinkDuplicate && (node.OwnAllocatedBytes != 0 || node.FileAllocatedBytes is null)))
            throw new InvalidDataException("Invalid file record.");
    }
    internal static IEnumerable<ScanNode> ReadDirectoryFiles(string path, int parentId, CancellationToken token, Guid? expectedStoreId)
    {
        foreach (var line in ReadDirectoryLines(path, parentId, token, expectedStoreId))
        {
            token.ThrowIfCancellationRequested();
            var node = JsonSerializer.Deserialize<ScanNode>(line) ?? throw new InvalidDataException("Empty file record.");
            ValidateFileRecord(node);
            if (node.ParentId == parentId) yield return node;
        }
    }

    public static StoredFilePage ReadPage(string path, int parentId, int offset = 0, int limit = 1000, CancellationToken cancellationToken = default, Guid? expectedStoreId = null)
    {
        if (offset < 0 || limit < 1 || limit > 10000) throw new ArgumentOutOfRangeException(nameof(limit));
        cancellationToken.ThrowIfCancellationRequested();
        var files = new List<ScanNode>();
        var matched = 0L;
        foreach (var node in ReadDirectoryFiles(path, parentId, cancellationToken, expectedStoreId))
        {
            if (matched++ < offset) continue;
            if (files.Count == limit) return new(files, true);
            files.Add(node);
        }
        return new(files, false);
    }

    // File IDs in disk-backed snapshots may repeat. Locate a result by its full path
    // and collect its page in a single pass, even when the optional index is absent.
    public static (StoredFilePage Page, int Offset) LocatePage(string path, int parentId, string targetPath,
        int limit, CancellationToken token, Guid? expectedStoreId)
    {
        if (limit is < 1 or > 10000) throw new ArgumentOutOfRangeException(nameof(limit));
        var files = new List<ScanNode>();
        var offset = 0;
        var found = false;
        foreach (var file in ReadDirectoryFiles(path, parentId, token, expectedStoreId))
        {
            if (files.Count == limit)
            {
                if (found) return (new StoredFilePage(files, true), offset);
                offset = checked(offset + limit);
                files.Clear();
            }
            files.Add(file);
            if (file.Path.Equals(targetPath, StringComparison.Ordinal)) found = true;
        }
        if (found) return (new StoredFilePage(files, false), offset);
        throw new InvalidDataException("原扫描记录中找不到所选文件。");
    }

    public static StoredFilePage ReadLargest(string path, int parentId, int limit = 1000, CancellationToken cancellationToken = default, Guid? expectedStoreId = null, Func<ScanNode, bool>? filter = null)
    {
        if (limit < 1 || limit > 10000) throw new ArgumentOutOfRangeException(nameof(limit));
        cancellationToken.ThrowIfCancellationRequested();
        int Compare(ScanNode a, ScanNode b)
        {
            var size = Nullable.Compare(NodeSizeStatus.SortableBytes(b), NodeSizeStatus.SortableBytes(a));
            return size != 0 ? size : ScanNode.ComparePaths(a, b);
        }
        var heap = new PriorityQueue<ScanNode, ScanNode>(Comparer<ScanNode>.Create((a, b) => Compare(b, a)));
        var matched = 0L;
        foreach (var node in ReadDirectoryFiles(path, parentId, cancellationToken, expectedStoreId))
        {
            if (filter is not null && !filter(node)) continue;
            matched++;
            if (heap.Count < limit) heap.Enqueue(node, node);
            else if (Compare(node, heap.Peek()) < 0) { heap.Dequeue(); heap.Enqueue(node, node); }
        }
        cancellationToken.ThrowIfCancellationRequested();
        var files = heap.UnorderedItems.Select(item => item.Element).ToList();
        files.Sort(Compare);
        cancellationToken.ThrowIfCancellationRequested();
        return new(files, matched > limit);
    }}
