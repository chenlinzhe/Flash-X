using System.Buffers;
using System.Runtime.ExceptionServices;
using System.Text.Json;

namespace FolderScope.Core;

public static class ReportReader
{
    private static readonly JsonSerializerOptions SnapshotJson = new() { DefaultBufferSize = 256 * 1024 };

    public static ScanReport Read(string source, int maximumNodes = 500000, CancellationToken cancellationToken = default, long maximumManagedBytes = 8L * 1024 * 1024 * 1024, long maximumSnapshotBytes = 128L * 1024 * 1024)
    {
        if (maximumNodes < 1) throw new ArgumentOutOfRangeException(nameof(maximumNodes));
        if (maximumManagedBytes < 1) throw new ArgumentOutOfRangeException(nameof(maximumManagedBytes));
        cancellationToken.ThrowIfCancellationRequested();
        CheckMemoryBudget(maximumManagedBytes);
        using var stream = new CancellableReadStream(source, cancellationToken, maximumManagedBytes);
        if (stream.Length > maximumSnapshotBytes) throw new InvalidDataException("快照超过当前内存预算允许的加载大小，原始结果仍保留。");
        var report = ReadSnapshot(stream, maximumNodes, maximumManagedBytes, cancellationToken);
        CheckMemoryBudget(maximumManagedBytes);
        if (report.Nodes is null || report.Issues is null || report.Issues.Any(i => i is null))
            throw new InvalidDataException("Snapshot contains null collections or entries.");
        if (string.IsNullOrWhiteSpace(report.RootPath)) throw new InvalidDataException("Snapshot root path is missing.");
        if (report.FileDetailsStoreId == Guid.Empty || (report.FileDetailsStoreId is not null && string.IsNullOrWhiteSpace(report.FileDetailsPath))) throw new InvalidDataException("Invalid file detail association.");
        if (report.DuplicateHardLinkPaths < 0) throw new InvalidDataException("Invalid duplicate hard-link count.");
        if (report.UnlistedSkippedLinks < 0 || report.SuppressedIssueCount < 0) throw new InvalidDataException("Invalid suppressed error count.");
        if (report.Nodes.Count == 0 || report.Nodes[0] is not { Id: 0, ParentId: null, IsDirectory: true })
            throw new InvalidDataException("Invalid root node.");
        for (var i = 0; i < report.Nodes.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var node = report.Nodes[i] ?? throw new InvalidDataException("Snapshot contains a null node.");
            if (node.Id != i || string.IsNullOrWhiteSpace(node.Path) || string.IsNullOrEmpty(node.Name) || node.TotalBytes < 0 || node.OwnBytes < 0 || node.TotalFiles < 0 || node.TotalDirectories < 0 || node.UnlistedFileBytes < 0 || node.UnlistedFileCount < 0)
                throw new InvalidDataException("Invalid node data.");
            if ((report.RetainsFileNodes || !node.IsDirectory) && (node.UnlistedFileBytes != 0 || node.UnlistedFileCount != 0))
                throw new InvalidDataException("Unexpected unlisted file totals.");
            if (node.UnlistedAllocatedBytes < 0 || node.FileAllocatedBytes < 0 || node.OwnAllocatedBytes < 0 || node.TotalAllocatedBytes < 0)
                throw new InvalidDataException("Negative allocated-space value.");
            if (node.HardLinkDuplicate && (node.IsDirectory || node.OwnAllocatedBytes != 0 || node.FileAllocatedBytes is null))
                throw new InvalidDataException("Invalid duplicate hard-link allocation.");
            if (node.IsDirectory && node.OwnBytes != 0) throw new InvalidDataException("Directory has invalid own-byte count.");
            if (i == 0) continue;
            if (node.ParentId is not int parent || parent < 0 || parent >= i || !report.Nodes[parent].IsDirectory)
                throw new InvalidDataException("Invalid or cyclic parent relationship.");
            if ((node.Incomplete || node.LinkSkipped) && !report.Nodes[parent].Incomplete)
                throw new InvalidDataException("Incomplete child has a falsely complete parent.");
            if (!node.IsDirectory) CompactPath(node, report.Nodes[parent].Path);
        }
        try
        {
            // Reuse one buffer instead of retaining three full-size aggregate arrays.
            cancellationToken.ThrowIfCancellationRequested();
            CheckMemoryBudget(maximumManagedBytes, 24L + 8L * report.Nodes.Count);
            var totals = new long[report.Nodes.Count];
            CheckMemoryBudget(maximumManagedBytes);
            for (var metric = 0; metric < 3; metric++)
            {
                // Parents always precede their children. Combine direct and accumulated values
                // in one reverse pass, clearing consumed slots for the next metric.
                for (var i = totals.Length - 1; i >= 0; i--)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var node = report.Nodes[i];
                    var own = metric switch
                    {
                        0 => checked(node.OwnBytes + node.UnlistedFileBytes),
                        1 => checked(node.UnlistedFileCount + (!node.IsDirectory && !node.LinkSkipped && !node.Incomplete ? 1L : 0L)),
                        _ => 0
                    };
                    var expected = metric switch { 0 => node.TotalBytes, 1 => node.TotalFiles, _ => node.TotalDirectories };
                    if (expected != checked(own + totals[i])) throw new InvalidDataException("Inconsistent scan totals.");
                    if (node.ParentId is int parent)
                        totals[parent] = checked(totals[parent] + expected + (metric == 2 && node.IsDirectory ? 1 : 0));
                    totals[i] = 0;
                }
            }
        }
        catch (OverflowException ex) { throw new InvalidDataException("Scan totals overflow.", ex); }
        if (report.MeasuresAllocatedSpace && (report.RetainsFileNodes || report.AllocationTotalsVersion == 1))
        {
            cancellationToken.ThrowIfCancellationRequested();
            CheckMemoryBudget(maximumManagedBytes, 24L + 16L * report.Nodes.Count);
            var allocatedTotals = report.Nodes.Select(n => n.Incomplete || n.LinkSkipped ? (long?)null : n.IsDirectory && !report.RetainsFileNodes ? n.UnlistedAllocatedBytes : n.OwnAllocatedBytes).ToArray();
            CheckMemoryBudget(maximumManagedBytes);
            try
            {
                for (var i = report.Nodes.Count - 1; i >= 0; i--)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var node = report.Nodes[i];
                    if (node.TotalAllocatedBytes != allocatedTotals[i]) throw new InvalidDataException("Inconsistent allocated-space totals.");
                    if (node.ParentId is int parent)
                        allocatedTotals[parent] = allocatedTotals[parent].HasValue && allocatedTotals[i].HasValue
                            ? checked(allocatedTotals[parent]!.Value + allocatedTotals[i]!.Value) : null;
                }
            }
            catch (OverflowException ex) { throw new InvalidDataException("Allocated-space totals overflow.", ex); }
        }
        cancellationToken.ThrowIfCancellationRequested();
        CheckMemoryBudget(maximumManagedBytes);
        return report;
    }

    // Only canonical file paths can share the parent's string. Preserve unusual legacy paths verbatim.
    private static void CompactPath(ScanNode node, string directoryPath)
    {
        var path = node.Path;
        var separatorLength = Path.EndsInDirectorySeparator(directoryPath) ? 0 : 1;
        if (path.Length == directoryPath.Length + separatorLength + node.Name.Length
            && path.AsSpan(0, directoryPath.Length).SequenceEqual(directoryPath.AsSpan())
            && (separatorLength == 0 || path[directoryPath.Length] == Path.DirectorySeparatorChar)
            && path.AsSpan(directoryPath.Length + separatorLength).SequenceEqual(node.Name.AsSpan()))
            node.ShareDirectoryPath(directoryPath);
    }

    private static ScanReport ReadSnapshot(FileStream stream, int maximumNodes, long budget, CancellationToken token)
    {
        // Small reports and constrained devices use the streaming reader. For large reports the
        // existing preflight pass also identifies independent blocks without splitting a node.
        var workers = Math.Min(4, ScanResources.ReaderLimit(Environment.ProcessorCount, budget));
        var parallel = stream.Length >= 4 * 1024 * 1024 && workers > 1;
        var layout = SnapshotPreflight.Validate(stream, maximumNodes, token, parallel);
        if (layout is null || layout.Blocks.Count < 2
            || stream.Length - (layout.ArrayEnd - layout.ArrayStart) > 4 * 1024 * 1024
            || layout.Blocks.Any(block => block.End - block.Start > 2 * 1024 * 1024)
            || GC.GetTotalMemory(false) + 64L * 1024 * 1024 >= budget)
        {
            stream.Position = 0;
            return JsonSerializer.Deserialize<ScanReport>(stream, SnapshotJson)
                ?? throw new InvalidDataException("Empty scan report.");
        }

        // Keep the original metadata and issues, replacing only the contents of Nodes with [].
        // RandomAccess uses the preflight handle, so a path change cannot swap in another file.
        var handle = stream.SafeFileHandle;
        void ReadAt(long position, Span<byte> buffer)
        {
            while (!buffer.IsEmpty)
            {
                token.ThrowIfCancellationRequested();
                var read = RandomAccess.Read(handle, buffer, position);
                if (read == 0) throw new EndOfStreamException("读取快照时文件已截断。");
                position += read;
                buffer = buffer[read..];
            }
        }

        var prefix = checked((int)layout.ArrayStart + 1);
        var metadata = new byte[checked(prefix + (int)(stream.Length - layout.ArrayEnd))];
        ReadAt(0, metadata.AsSpan(0, prefix));
        ReadAt(layout.ArrayEnd, metadata.AsSpan(prefix));
        using var envelope = new MemoryStream(metadata, writable: false);
        var report = JsonSerializer.Deserialize<ScanReport>(envelope, SnapshotJson)
            ?? throw new InvalidDataException("Empty scan report.");
        var blocks = layout.Blocks;
        var decoded = new ScanNode[blocks.Count][];
        var options = new ParallelOptions { CancellationToken = token, MaxDegreeOfParallelism = workers };
        try
        {
            Parallel.For(0, blocks.Count, options, i =>
            {
                CheckMemoryBudget(budget);
                var block = blocks[i];
                var size = checked((int)(block.End - block.Start) + 2);
                var bytes = ArrayPool<byte>.Shared.Rent(size);
                try
                {
                    bytes[0] = (byte)'[';
                    ReadAt(block.Start, bytes.AsSpan(1, size - 2));
                    bytes[size - 1] = (byte)']';
                    var nodes = JsonSerializer.Deserialize<ScanNode[]>(bytes.AsSpan(0, size), SnapshotJson);
                    if (nodes is null || nodes.Length != block.Count)
                        throw new InvalidDataException("快照中的目录数量不一致。");
                    decoded[i] = nodes;
                }
                finally { ArrayPool<byte>.Shared.Return(bytes); }
            });
        }
        catch (AggregateException ex)
        {
            token.ThrowIfCancellationRequested();
            ExceptionDispatchInfo.Capture(ex.Flatten().InnerExceptions[0]).Throw();
            throw;
        }
        var count = blocks.Sum(block => block.Count);
        CheckMemoryBudget(budget, 24L + IntPtr.Size * (long)count);
        report.Nodes.EnsureCapacity(count);
        foreach (var part in decoded)
        {
            token.ThrowIfCancellationRequested();
            report.Nodes.AddRange(part);
        }
        return report;
    }

    private static void CheckMemoryBudget(long maximumManagedBytes, long upcomingBytes = 0)
    {
        if (upcomingBytes > maximumManagedBytes || GC.GetTotalMemory(false) > maximumManagedBytes - upcomingBytes)
            throw new InvalidDataException("加载已停止：托管内存超过加载预算。原扫描结果保留，请关闭不需要的结果后重试。");
    }

    // Cancellation is checked between reads; it cannot interrupt a blocked filesystem call.
    private sealed class CancellableReadStream(string path, CancellationToken token, long maximumManagedBytes)
        : FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 4096, FileOptions.SequentialScan)
    {
        public override int Read(byte[] buffer, int offset, int count)
        {
            token.ThrowIfCancellationRequested();
            CheckMemoryBudget(maximumManagedBytes);
            return base.Read(buffer, offset, count);
        }
        public override int Read(Span<byte> buffer)
        {
            token.ThrowIfCancellationRequested();
            CheckMemoryBudget(maximumManagedBytes);
            return base.Read(buffer);
        }
    }
}
