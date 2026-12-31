using FolderScope.Core;
using System.Text.Json;

internal static class AuditChecks
{
    private sealed class RejectProgress : IProgress<ScanProgress>
    {
        public void Report(ScanProgress value) => throw new InvalidOperationException("A drive was unexpectedly queued");
    }

    private sealed class CancelQueuedDrive(CancellationTokenSource stop) : IProgress<ScanProgress>
    {
        public void Report(ScanProgress value) => stop.Cancel();
    }

    public static void Run()
    {
        var project = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../")));
        if (!project.Equals(@"D:\mypj5\nixiang\folder-size-ai", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Audit fixture must stay inside the authorized D: project.");
        var scratch = Path.Combine(project, "research", "audit-tiny-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(scratch);
        var failures = new List<string>();
        var count = 0;
        void Check(string name, Action test)
        {
            try { test(); Console.WriteLine("PASS " + name); count++; }
            catch (Exception ex) { failures.Add(name); Console.WriteLine("FAIL " + name + ": " + ex.GetType().Name + " " + ex.Message); }
        }
        void Require(bool value, string message) { if (!value) throw new Exception(message); }
        try
        {
            var fixture = Path.Combine(scratch, "fixture");
            Directory.CreateDirectory(Path.Combine(fixture, "child"));
            File.WriteAllBytes(Path.Combine(fixture, "first.bin"), new byte[7]);
            File.WriteAllBytes(Path.Combine(fixture, "empty.bin"), []);
            File.WriteAllBytes(Path.Combine(fixture, "child", "second.bin"), new byte[5]);
            Check("allocated skipped-link records remain readable in page and ranking", () =>
            {
                var path = Path.Combine(scratch, "skipped.jsonl");
                using (var store = new FileDetailStore(path)) store.Append(new ScanNode
                { Id = 1, ParentId = 0, Path = Path.Combine(fixture, "link"), Name = "link", LinkSkipped = true,
                    OwnAllocatedBytes = 0, TotalAllocatedBytes = null, UnlistedAllocatedBytes = 0 });
                var page = FileDetailStore.ReadPage(path, 0);
                var top = FileDetailStore.ReadLargest(path, 0);
                Require(page.Files.Count == 1 && top.Files.Count == 1 && page.Files[0].LinkSkipped && top.Files[0].TotalAllocatedBytes is null,
                    "Skipped link must retain unknown allocation");
            });
            Check("cancelled scan preserves browsable pages without an index", () =>
            {
                using var stop = new CancellationTokenSource();
                IEnumerable<FileSystemInfo> Enumerate(DirectoryInfo dir, EnumerationOptions options)
                {
                    yield return new FileInfo(Path.Combine(dir.FullName, "first.bin"));
                    yield return new FileInfo(Path.Combine(dir.FullName, "empty.bin"));
                    stop.Cancel();
                }
                var path = Path.Combine(scratch, "cancelled-pages.jsonl");
                ScanReport report;
                using (var store = new FileDetailStore(path))
                {
                    report = new DirectoryScanner(Enumerate).Scan(fixture, stop.Token, retainFileNodes: false, fileDetails: store);
                    store.Finish(writeIndex: !stop.IsCancellationRequested);
                }
                Require(report.Cancelled && !report.Complete && !File.Exists(path + ".index.json"), "Unexpected completion or index");
                var first = FileDetailStore.ReadPage(path, 0, 0, 1, expectedStoreId: report.FileDetailsStoreId);
                var last = FileDetailStore.ReadPage(path, 0, 1, 1, expectedStoreId: report.FileDetailsStoreId);
                Require(first.HasMore && !last.HasMore && first.Files.Single().Name == "first.bin" &&
                    last.Files.Single().Name == "empty.bin" && last.Files.Single().TotalBytes == 0, "Partial pages lost or duplicated");
            });
            Check("computer root exhausts its node budget before any drive is queued", () =>
            {
                var report = ComputerScanner.Scan(maximumNodes: 1, measureAllocatedSpace: true,
                    progress: new RejectProgress());
                Require(report.Nodes.Count == 1 && !report.Complete && !report.Cancelled
                    && report.Root.TotalAllocatedBytes is null
                    && (report.Root.IncompleteReasons & ScanIncompleteReason.NodeLimit) != 0,
                    "Exhausted global node budget did not produce an incomplete computer root");
                var snapshot = Path.Combine(scratch, "computer-root-limit.json");
                ReportWriter.Write(report, snapshot);
                Require(!ReportReader.Read(snapshot).Complete, "Partial computer root did not round trip");
            });
            Check("pre-cancelled computer scan preserves unknown allocation after reload", () =>
            {
                using var stop = new CancellationTokenSource();
                stop.Cancel();
                var report = ComputerScanner.Scan(stop.Token, progress: new RejectProgress(), measureAllocatedSpace: true);
                var snapshot = Path.Combine(scratch, "cancelled-computer.json");
                ReportWriter.Write(report, snapshot);
                var restored = ReportReader.Read(snapshot);
                Require(restored.Cancelled && !restored.Complete && restored.Nodes.Count == 1
                    && restored.Root.TotalAllocatedBytes is null
                    && (restored.Root.IncompleteReasons & ScanIncompleteReason.Cancelled) != 0,
                    "Pre-cancelled computer root lost its cancellation or unknown allocation");
            });
            Check("cancelling as a drive queues stops before any drive is opened", () =>
            {
                using var stop = new CancellationTokenSource();
                var report = ComputerScanner.Scan(stop.Token, progress: new CancelQueuedDrive(stop),
                    measureAllocatedSpace: true);
                Require(stop.IsCancellationRequested && report.Cancelled && report.Nodes.Count == 1
                    && report.Root.TotalAllocatedBytes is null, "Queued drive was opened after cancellation");
            });
            Check("multi-root merge preserves totals, detail ownership and cancellation after snapshot reload", () =>
            {
                var other = Path.Combine(scratch, "second-root");
                Directory.CreateDirectory(other);
                var secondPath = Path.Combine(other, "other.bin");
                File.WriteAllBytes(secondPath, new byte[3]);
                foreach (var cancelSecond in new[] { false, true })
                {
                    using var stop = new CancellationTokenSource();
                    IEnumerable<FileSystemInfo> Enumerate(DirectoryInfo dir, EnumerationOptions options)
                    {
                        yield return new FileInfo(secondPath);
                        if (cancelSecond) stop.Cancel();
                    }

                    var path = Path.Combine(scratch, $"merged-{cancelSecond}.jsonl");
                    ScanReport merged;
                    using (var store = new FileDetailStore(path))
                    {
                        merged = new ScanReport { RootPath = ComputerScanner.SelectionName, RetainsFileNodes = false,
                            FileDetailsPath = path, FileDetailsStoreId = store.StoreId, StartedUtc = DateTime.UtcNow,
                            MeasuresAllocatedSpace = true, AllocationTotalsVersion = 1 };
                        merged.Nodes.Add(new ScanNode { Id = 0, Path = "shell:MyComputerFolder",
                            Name = ComputerScanner.SelectionName, IsDirectory = true,
                            OwnAllocatedBytes = 0, UnlistedAllocatedBytes = 0, TotalAllocatedBytes = 0 });
                        foreach (var (scanner, root) in new[] { (new DirectoryScanner(), fixture), (new DirectoryScanner(Enumerate), other) })
                        {
                            var scanned = scanner.Scan(root, stop.Token, retainFileNodes: false, fileDetails: store,
                                measureAllocatedSpace: true, fileDetailNodeIdOffset: merged.Nodes.Count);
                            ComputerScanner.MergeDrive(merged, scanned, Path.GetFileName(root));
                        }
                        merged.FinishedUtc = DateTime.UtcNow;
                        store.Finish(writeIndex: !stop.IsCancellationRequested);
                    }
                    var snapshot = Path.Combine(scratch, $"merged-{cancelSecond}.json");
                    ReportWriter.Write(merged, snapshot);
                    var restored = ReportReader.Read(snapshot);
                    Require(restored.Cancelled == cancelSecond && restored.Complete != cancelSecond
                        && restored.Root.TotalBytes == 15 && restored.Root.TotalFiles == 4
                        && restored.Root.TotalDirectories == 3, "Combined report lost totals or cancellation");
                    var first = restored.Nodes.Single(n => n.Path == fixture);
                    var second = restored.Nodes.Single(n => n.Path == other);
                    var child = restored.Nodes.Single(n => n.Path == Path.Combine(fixture, "child"));
                    Require(first.ParentId == 0 && second.ParentId == 0 && child.ParentId == first.Id
                        && !first.Incomplete && second.Incomplete == cancelSecond,
                        "Root or descendant relationships changed");
                    Require(first.TotalAllocatedBytes.HasValue && (cancelSecond
                        ? restored.Root.TotalAllocatedBytes is null && second.TotalAllocatedBytes is null
                        : second.TotalAllocatedBytes.HasValue &&
                            restored.Root.TotalAllocatedBytes == first.TotalAllocatedBytes + second.TotalAllocatedBytes),
                        "Allocated totals or unknown state were lost");
                    Require(FileDetailStore.ReadPage(path, first.Id, expectedStoreId: restored.FileDetailsStoreId).Files.Count == 2
                        && FileDetailStore.ReadPage(path, child.Id, expectedStoreId: restored.FileDetailsStoreId).Files.Single().TotalBytes == 5
                        && FileDetailStore.ReadPage(path, second.Id, expectedStoreId: restored.FileDetailsStoreId).Files.Single().Path == secondPath,
                        "A file was lost or assigned to the wrong root");
                }
            });
            Check("drive planning groups physical devices on every scan and bounds parallelism", () =>
            {
                var drives = "DEFGHIJKLM".Select(letter => new DriveInfo($"{letter}:\\")).ToArray();
                VolumeLayout.Plan Plan(int processors, params int?[] numbers) =>
                    VolumeLayout.CreatePlan(drives.Take(numbers.Length).ToArray(), processors, d =>
                        numbers[Array.IndexOf(drives, d)] is int id ? new VolumeLayout.Device(id, false) : null, default);
                var single = Plan(16, 19, 19, 19);
                Require(single.DiskCount == 1 && single.Readers.Length == 1 && single.Volumes.All(v => v.Queue == 0),
                    "A partition was counted as a physical disk");
                var mixed = Plan(16, 19, 4, null, 19, 37);
                Require(mixed.DiskCount == 3 && mixed.Readers.Length == 3 && mixed.Readers.Sum() <= 6
                    && mixed.Deferred.Single() == drives[2] && mixed.Volumes.Select(v => v.Queue).SequenceEqual(new[] { 0, 1, 0, 2 }),
                    "Mixed storage layout lost a volume or forced all disks into one queue");
                var low = Plan(2, 0, 1, 2, 3, 4);
                Require(low.DiskCount == 5 && low.Readers.Length == 1 && low.Readers.Sum() <= 2,
                    "Low-core host started too many workers");
                var many = Plan(64, 10, 11, 12, 13, 14, 15, 16, 17, 18, 19);
                Require(many.DiskCount == 10 && many.Readers.Sum() <= 6 && many.Volumes.Length == 10
                    && many.Volumes.All(v => v.Queue >= 0 && v.Queue < many.Readers.Length),
                    "Reader budget omitted or oversubscribed a drive");
                var unknown = Plan(8, null, null);
                Require(unknown.Readers.Length == 0 && unknown.Deferred.Length == 2, "Unverified hardware used parallel queues");
                var media = VolumeLayout.CreatePlan(drives[..3], 8, d => d == drives[0]
                    ? new VolumeLayout.Device(0, true) : new VolumeLayout.Device(1, d == drives[1] ? null : false), default);
                Require(media.Readers.SequenceEqual(new[] { 1, 2 }), "Seek penalties or missing media data ignored");
                using var stop = new CancellationTokenSource();
                int probes = 0;
                try
                {
                    VolumeLayout.CreatePlan(drives, 8, _ => { ++probes; stop.Cancel(); return null; }, stop.Token);
                    throw new Exception("Drive detection ignored cancellation");
                }
                catch (OperationCanceledException) when (probes == 1) { }
            });
            Check("scan budgets scale with memory pressure and CPU count", () =>
            {
                const long mib = 1L << 20;
                var configured = 8192 * mib;
                Require(ScanResources.ManagedLimit(configured, 4096 * mib, 3072 * mib, 100 * mib) == 1024 * mib,
                    "4 GiB machine inherited the 8 GiB desktop ceiling");
                Require(ScanResources.ManagedLimit(configured, 16384 * mib, 768 * mib, 100 * mib) == 228 * mib,
                    "Current free memory did not constrain the budget");
                Require(ScanResources.ManagedLimit(2048 * mib, 65536 * mib, 32768 * mib, 100 * mib) == 2048 * mib,
                    "Explicit settings ceiling exceeded");
                Require(ScanResources.ReaderLimit(2, configured) == 1 && ScanResources.ReaderLimit(8, configured) == 4
                    && ScanResources.ReaderLimit(32, configured) == 6 && ScanResources.ReaderLimit(32, 768 * mib) == 1,
                    "Reader budget did not reserve CPU or account for limited memory");
                var volumes = new[] { new DriveInfo("D"), new DriveInfo("E"), new DriveInfo("F") };
                var limited = VolumeLayout.CreatePlan(volumes, 32,
                    d => new VolumeLayout.Device(d.Name[0], false), default, 768 * mib);
                Require(limited.DiskCount == 3 && limited.Readers.SequenceEqual(new[] { 1 })
                    && limited.Volumes.Length == 3, "Low-memory planning dropped a drive or used extra workers");
            });
            Check("low-memory stop covers multi-disk queues and seven-day processing", () =>
            {
                var root = Directory.CreateDirectory(Path.Combine(scratch, "memory-guard"));
                var second = Directory.CreateDirectory(Path.Combine(scratch, "memory-guard-2"));
                var plan = new VolumeLayout.Plan([(root, 0), (second, 1)], [1, 1], [], 2);
                var report = new ScanReport { RootPath = ComputerScanner.SelectionName, RetainsFileNodes = false,
                    StartedUtc = DateTime.UtcNow, MinimumFileBytes = 4 };
                report.Nodes.Add(new ScanNode { Name = ComputerScanner.SelectionName, Path = "shell:MyComputerFolder", IsDirectory = true });
                new DirectoryScanner().ScanVolumes(report, plan, default, null, 100, 1, null, null, null);
                Require(!report.Complete && report.Nodes.Count == 3 && report.Issues.Single().Operation == "memory-limit"
                    && report.Nodes.All(n => n.IncompleteReasons.HasFlag(ScanIncompleteReason.MemoryLimit)),
                    "Low-memory drive appeared empty or complete");
                try { RecentFiles.Calculate(new DirectoryScanner().Scan(fixture), maximumManagedBytes: 1); }
                catch (InvalidDataException) { return; }
                throw new Exception("Seven-day memory limit ignored");
            });
            Check("single and multi-disk queues finish every root even when the last disk finishes late", () =>
            {
                foreach (var count in new[] { 1, 3, 5 })
                {
                    var roots = Enumerable.Range(0, count).Select(i =>
                        (Root: Directory.CreateDirectory(Path.Combine(scratch, $"layout-{count}-{i}")), Queue: i)).ToArray();
                    var last = roots[^1].Root.CreateSubdirectory("nested").CreateSubdirectory("deeper");
                    File.WriteAllBytes(Path.Combine(last.FullName, "last.bin"), new byte[11]);
                    var report = new ScanReport { RootPath = ComputerScanner.SelectionName, RetainsFileNodes = false,
                        StartedUtc = DateTime.UtcNow, MinimumFileBytes = 4 };
                    report.Nodes.Add(new ScanNode { Name = ComputerScanner.SelectionName, Path = "shell:MyComputerFolder", IsDirectory = true });
                    var plan = new VolumeLayout.Plan(roots, Enumerable.Repeat(1, count).ToArray(), [], count);
                    new DirectoryScanner().ScanVolumes(report, plan, default, null, 100, long.MaxValue, null, null, null);
                    Require(report.Complete && report.Root.TotalFiles == 1 && report.Root.TotalDirectories == count + 2
                        && report.Root.TotalBytes == 11 && report.Nodes.Single(n => n.Path == last.FullName).TotalBytes == 11,
                        "Last queue or nested directory skipped");
                }
            });
            Check("independent disks overlap while partitions queue and stored files keep their parent", () =>
            {
                var roots = new[] { "one", "two", "three" }.Select((name, i) =>
                    (Root: Directory.CreateDirectory(Path.Combine(scratch, "disk-" + name)), Queue: i == 1 ? 1 : 0)).ToArray();
                for (int i = 0; i < roots.Length; i++)
                {
                    var sub = roots[i].Root.CreateSubdirectory("same-name");
                    File.WriteAllBytes(Path.Combine(sub.FullName, "data.bin"), new byte[10 + i]);
                    File.WriteAllBytes(Path.Combine(sub.FullName, "small.bin"), new byte[4]);
                }

                using var together = new CountdownEvent(2);
                var firstFinished = false;
                IEnumerable<FileSystemInfo> Enumerate(DirectoryInfo folder, EnumerationOptions options)
                {
                    if (folder.FullName == roots[0].Root.FullName || folder.FullName == roots[1].Root.FullName)
                    {
                        together.Signal();
                        if (!together.Wait(TimeSpan.FromSeconds(5))) throw new InvalidOperationException("Independent drives serialized");
                    }
                    if (folder.FullName == roots[2].Root.FullName && !Volatile.Read(ref firstFinished))
                        throw new InvalidOperationException("Partitions of a single disk overlapped");
                    foreach (var item in folder.EnumerateFileSystemInfos("*", options)) yield return item;
                    if (folder.FullName == Path.Combine(roots[0].Root.FullName, "same-name"))
                        Volatile.Write(ref firstFinished, true);
                }
                var path = Path.Combine(scratch, "parallel-drives.jsonl");
                using var store = new FileDetailStore(path);
                var report = new ScanReport { RootPath = ComputerScanner.SelectionName, RetainsFileNodes = false,
                    StartedUtc = DateTime.UtcNow, MinimumFileBytes = 4, FileDetailsPath = path, FileDetailsStoreId = store.StoreId };
                report.Nodes.Add(new ScanNode { Name = ComputerScanner.SelectionName, Path = "shell:MyComputerFolder", IsDirectory = true });
                var progress = new LatestScanProgress();
                var plan = new VolumeLayout.Plan(roots, [2, 2], [], 2);
                new DirectoryScanner(Enumerate).ScanVolumes(report, plan, default, progress, 100, long.MaxValue, store, null, null);
                store.Finish(writeIndex: true);
                Require(report.Complete && report.Root.TotalFiles == 3 && report.Root.TotalDirectories == 6
                    && report.Root.TotalBytes == 33 && report.EstimateExcludedFiles == 3
                    && progress.TakeLatest() is { AcrossDrives: true, IncludedFiles: 3, ExcludedFiles: 3 },
                    "Cross-drive totals are incorrect");
                var snapshot = Path.Combine(scratch, "parallel-drives.json");
                ReportWriter.WriteHistorySnapshot(report, snapshot);
                var restored = ReportReader.Read(snapshot);
                for (var i = 0; i < roots.Length; i++)
                {
                    var drive = restored.Nodes.Single(n => n.Path == roots[i].Root.FullName);
                    var child = restored.Nodes.Single(n => n.ParentId == drive.Id);
                    var file = FileDetailStore.ReadPage(path, child.Id, expectedStoreId: restored.FileDetailsStoreId).Files.Single();
                    Require(drive.ParentId == 0 && drive.TotalBytes == 10 + i && file.TotalBytes == drive.TotalBytes
                        && file.Path == Path.Combine(child.Path, "data.bin"), "Disk detail parent mismatch");
                }
            });
            Check("multi-disk cancellation marks both queued and in-flight directories", () =>
            {
                var roots = Enumerable.Range(0, 3).Select(i =>
                    (Root: Directory.CreateDirectory(Path.Combine(scratch, "stop-" + i)), Queue: i % 2)).ToArray();
                using var stop = new CancellationTokenSource();
                var report = new ScanReport { RootPath = ComputerScanner.SelectionName, RetainsFileNodes = false,
                    StartedUtc = DateTime.UtcNow, MinimumFileBytes = 4 };
                report.Nodes.Add(new ScanNode { Name = ComputerScanner.SelectionName, Path = "shell:MyComputerFolder", IsDirectory = true });
                IEnumerable<FileSystemInfo> Enumerate(DirectoryInfo folder, EnumerationOptions options)
                {
                    stop.Cancel();
                    yield break;
                }
                var plan = new VolumeLayout.Plan(roots, [2, 2], [], 2);
                new DirectoryScanner(Enumerate).ScanVolumes(report, plan, stop.Token, null, 100, long.MaxValue, null, null, null);
                Require(report.Cancelled && !report.Complete && report.Nodes.Count == 4
                    && report.Nodes.All(n => n.Incomplete && n.IncompleteReasons.HasFlag(ScanIncompleteReason.Cancelled)),
                    "Queued or active directory appeared empty on cancellation");
            });
            Check("detail index mid-sort cancellation reaches caller", () =>
            {
                var method = typeof(FileDetailStore).GetMethod("SortWithCancellation", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!.MakeGenericMethod(typeof(int));
                foreach (var asArray in new[] { true, false })
                {
                    using var cancellation = new CancellationTokenSource();
                    var input = Enumerable.Range(0, 4096).Reverse().ToArray();
                    IList<int> values = asArray ? input : input.ToList();
                    var comparisons = 0;
                    Comparison<int> compare = (a, b) => { if (++comparisons == 1) cancellation.Cancel(); return a.CompareTo(b); };
                    var cancelled = false;
                    try { method.Invoke(null, new object[] { values, compare, cancellation.Token }); }
                    catch (System.Reflection.TargetInvocationException ex) when (ex.InnerException is OperationCanceledException oce)
                    { cancelled = oce.CancellationToken == cancellation.Token; }
                    Require(cancelled && comparisons > 0 && comparisons <= 1024, "Mid-sort cancellation was lost or delayed");
                }
            });
            Check("offline skipped item is distinguished from a normal link and true zero", () =>
            {
                var offline = new ScanNode { Name = "offline", Path = "offline", LinkSkipped = true,
                    Attributes = (int)(FileAttributes.Offline | FileAttributes.ReparsePoint) };
                var link = new ScanNode { Name = "link", Path = "link", LinkSkipped = true,
                    Attributes = (int)FileAttributes.ReparsePoint };
                Require(ScanDiagnostics.DescribeNode(offline).Contains("按需取回")
                    && !ScanDiagnostics.DescribeNode(link).Contains("按需取回")
                    && NodeSizeStatus.SortableBytes(offline) is null,
                    "Offline skipped size must remain unknown");
            });
            Check("size bounds distinguish zero unknown and partial totals", () =>
            {
                var empty = new ScanNode { Name = "empty", Path = "empty", TotalBytes = 0 };
                var unknown = new ScanNode { Name = "unknown", Path = "unknown", TotalBytes = 0, Incomplete = true };
                var partial = new ScanNode { Name = "partial", Path = "partial", TotalBytes = 1024, Incomplete = true };
                var skipped = new ScanNode { Name = "skipped", Path = "skipped", LinkSkipped = true };
                var minimum = NodeFilter.Create(new NodeFilterOptions { MinimumBytes = 0 });
                Require(minimum(empty) && !minimum(unknown) && !minimum(skipped), "Unknown size passed a zero minimum");
                var boundary = NodeFilter.Create(new NodeFilterOptions { MinimumBytes = 1024 });
                Require(boundary(partial), "Known lower bound failed inclusive minimum");
                var maximum = NodeFilter.Create(new NodeFilterOptions { MaximumBytes = 2048 });
                Require(!maximum(partial) && maximum(empty), "Partial size was treated as a known upper bound");
                var excluded = NodeFilter.Create(new NodeFilterOptions { MinimumBytes = 2048, ExcludeMatches = true });
                Require(!excluded(partial) && !excluded(unknown) && excluded(empty), "Exclusion misclassified uncertain sizes");
                Require(NodeFilter.Create(new NodeFilterOptions())(unknown), "Unbounded browsing hid unknown nodes");
            });
            Check("size ranking places true zero before unknown in both query paths", () =>
            {
                var report = new ScanReport { RootPath = "root", Nodes =
                [
                    new() { Name = "root", Path = "root", IsDirectory = true },
                    new() { Name = "a-unknown", Path = "a-unknown", Incomplete = true },
                    new() { Name = "z-empty", Path = "z-empty" },
                    new() { Name = "partial", Path = "partial", TotalBytes = 7, Incomplete = true },
                    new() { Name = "full", Path = "full", TotalBytes = 12 }
                ] };
                var expected = new[] { "full", "partial", "z-empty", "a-unknown" };
                Require(ReportQuery.Select(report, ReportScope.Files, ReportOrder.Largest).Select(n => n.Name).SequenceEqual(expected), "Full query conflated unknown and zero");
                foreach (var limit in new[] { 1, 3, 4, 10 })
                    Require(ReportQuery.SelectTop(report, ReportScope.Files, ReportOrder.Largest, limit).Select(n => n.Name).SequenceEqual(expected.Take(limit)), "Bounded query conflated unknown and zero");
            });
            Check("incomplete zero totals stay unknown after empty files were counted", () =>
            {
                var node = new ScanNode { Name = "dir", Path = "dir", IsDirectory = true,
                    TotalFiles = 2, TotalBytes = 0, Incomplete = true,
                    IncompleteReasons = ScanIncompleteReason.Cancelled };
                Require(NodeSizeStatus.Get(node) == NodeSizeState.Unknown, "Incomplete zero was classified as known");
                var description = ScanDiagnostics.DescribeNode(node);
                Require(description.Contains("大小未知") && description.Contains("扫描已取消"), "Empty files hid unknown size or cancellation reason");
                node.Incomplete = false;
                node.IncompleteReasons = ScanIncompleteReason.None;
                Require(NodeSizeStatus.Get(node) == NodeSizeState.Known && ScanDiagnostics.DescribeNode(node) == "", "Complete zero was labelled unknown");
            });
            Check("logical byte text distinguishes exact zero lower bound and unknown", () =>
            {
                var node = new ScanNode { Name = "test", Path = "test" };
                Require(NodeSizeStatus.DescribeLogicalBytes(node) == "0", "True zero lost");
                node.Incomplete = true;
                Require(NodeSizeStatus.DescribeLogicalBytes(node) == "unknown", "Unknown printed as zero");
                node.TotalBytes = 7;
                Require(NodeSizeStatus.DescribeLogicalBytes(node) == ">= 7 (partial)", "Partial printed as exact");
                node.LinkSkipped = true;
                Require(NodeSizeStatus.DescribeLogicalBytes(node) == "unknown (skipped)", "Skipped record printed as measured");
            });
            Check("pre-cancelled snapshot write creates no output", () =>
            {
                using var stop = new CancellationTokenSource();
                stop.Cancel();
                var output = Path.Combine(scratch, "cancelled-export.json");
                var rejected = false;
                try { ReportWriter.Write(new DirectoryScanner().Scan(fixture), output, stop.Token); }
                catch (OperationCanceledException) { rejected = true; }
                Require(rejected && !File.Exists(output)
                    && !Directory.EnumerateFiles(scratch, ".folderscope-*.tmp").Any(),
                    "Cancelled write created a committed or temporary snapshot");
            });
            Check("snapshot output rejects each write path after cancellation", () =>
            {
                using var stop = new CancellationTokenSource();
                var output = Path.Combine(scratch, "cancelled-stream.tmp");
                using (var stream = new ReportWriter.CancellableOutputStream(output, stop.Token))
                {
                    stream.WriteByte(7);
                    stop.Cancel();
                    var rejected = 0;
                    try { stream.WriteByte(8); } catch (OperationCanceledException) { rejected++; }
                    try { stream.Write(new byte[] { 9 }, 0, 1); } catch (OperationCanceledException) { rejected++; }
                    try { stream.Write(new byte[] { 10 }.AsSpan()); } catch (OperationCanceledException) { rejected++; }
                    Require(rejected == 3, "A snapshot write path ignored cancellation");
                }
                Require(File.ReadAllBytes(output).SequenceEqual(new byte[] { 7 }), "Cancelled stream wrote additional data");
            });

            Check("cancelled snapshot load does not open source", () =>
            {
                using var cancellation = new CancellationTokenSource();
                cancellation.Cancel();
                var cancelled = false;
                try { ReportReader.Read(Path.Combine(scratch, "missing.json"), cancellationToken: cancellation.Token); }
                catch (OperationCanceledException) { cancelled = true; }
                Require(cancelled, "Load opened the source despite cancellation");
            });
            Check("snapshot budget rejects before opening source", () =>
            {
                var rejected = false;
                try { ReportReader.Read(Path.Combine(scratch, "missing-budget.json"), maximumManagedBytes: 1); }
                catch (InvalidDataException) { rejected = true; }
                Require(rejected, "Memory budget was not checked before opening source");
            });
            Check("both allocation readers reject offline files", () =>
            {
                var file = Path.Combine(fixture, "first.bin");
                var original = File.GetAttributes(file);
                try
                {
                    File.SetAttributes(file, original | FileAttributes.Offline);
                    Require((File.GetAttributes(file) & FileAttributes.Offline) != 0, "Offline attribute was not applied");
                    var modern = false; var legacy = false;
                    try { FileSpaceReader.Read(file); } catch (IOException ex) { modern = ex.Message.Contains("recall-marked"); }
                    try { AllocatedSpace.ReadFile(file); } catch (IOException ex) { legacy = ex.Message.Contains("recall-marked"); }
                    Require(modern && legacy, "An allocation reader bypassed offline protection");
                    var page = DirectoryFileReader.Read(fixture, minimumFileBytes: 6);
                    var listed = page.Files.Single();
                    Require(listed.Name == "first.bin" && listed.TotalBytes == 7 && listed.TotalAllocatedBytes is null
                        && FileSpaceReader.MayRecallData((FileAttributes)listed.Attributes),
                        "Live file browsing confused the logical length with unavailable allocation");
                    Require(DirectoryFileReader.Read(fixture, minimumFileBytes: 7).Files.Count == 0,
                        "Live file browsing allowed an offline file exactly at the threshold");
                }
                finally { File.SetAttributes(file, original); }
            });
            Check("offline allocation uncertainty preserves logical totals across all detail modes", () =>
            {
                var file = Path.Combine(fixture, "first.bin");
                var attributes = File.GetAttributes(file);
                try
                {
                    File.SetAttributes(file, attributes | FileAttributes.Offline);
                    for (var mode = 0; mode < 3; mode++)
                    {
                        var details = mode == 2 ? new FileDetailStore(Path.Combine(scratch, "offline-details.jsonl")) : null;
                        using (details)
                        {
                            var report = new DirectoryScanner().Scan(fixture, retainFileNodes: mode == 0,
                                measureAllocatedSpace: true, fileDetails: details);
                            details?.Finish(writeIndex: true);
                            Require(report.Root.TotalBytes == 12 && report.Root.TotalFiles == 3
                                && report.Root.TotalAllocatedBytes is null && !report.Complete
                                && !report.Root.Incomplete, "Offline allocation failure changed logical completeness or totals");
                            Require(report.Issues.Count == 1 && report.Issues[0].Operation == "allocated-space",
                                "Offline allocation issue was lost or duplicated");
                            if (mode == 0 || details is not null)
                            {
                                var nodes = mode == 0 ? report.Nodes : FileDetailStore.ReadAllFiles(details!.FilePath, report.FileDetailsStoreId).ToList();
                                var entry = nodes.Single(node => node.Name == "first.bin");
                                Require(entry.TotalBytes == 7 && entry.TotalFiles == 1 && entry.TotalAllocatedBytes is null
                                    && NodeSizeStatus.Get(entry) == NodeSizeState.Known,
                                    "Known logical size was confused with unknown allocation");
                            }
                        }
                    }
                }
                finally { File.SetAttributes(file, attributes); }
            });

            Check("file changing to directory is a recoverable metadata error", () =>
            {
                var rejectedAsIo = false;
                try { FileSpaceReader.Read(fixture); } catch (IOException) { rejectedAsIo = true; }
                Require(rejectedAsIo, "Changed filesystem type escaped the recoverable error boundary");
            });
            Check("scanner rejects its own growing detail output before enumeration", () =>
            {
                using var store = new FileDetailStore(Path.Combine(fixture, "inside.jsonl"));
                var rejected = false;
                try { new DirectoryScanner().Scan(fixture, maximumNodes: 1, retainFileNodes: false, fileDetails: store); }
                catch (ArgumentException) { rejected = true; }
                Require(rejected, "Scanner accepted file details inside scan input");
            });
            // Remove only the two exact files created by the previous probe, before total checks.
            File.Delete(Path.Combine(fixture, "inside.jsonl"));
            File.Delete(Path.Combine(fixture, "inside.jsonl.index.json"));
            Check("logical and allocated totals agree across memory, compact and disk modes", () =>
            {
                var fakeIdentity = new FileIdentity(1, 2, 3);
                FileSpaceInfo Space(string path) => path.EndsWith("empty.bin") ? new(0, 0, 1) : new(new FileInfo(path).Length, 4096, 2, fakeIdentity);
                for (var mode = 0; mode < 3; mode++)
                {
                    using var details = mode == 2 ? new FileDetailStore(Path.Combine(scratch, "valid.jsonl")) : null;
                    var report = new DirectoryScanner(Space).Scan(fixture, retainFileNodes: mode == 0, measureAllocatedSpace: true, fileDetails: details);
                    details?.Dispose();
                    Require(report.Complete && report.Root.TotalBytes == 12 && report.Root.TotalFiles == 3 && report.Root.TotalDirectories == 1
                        && report.Root.TotalAllocatedBytes == 4096 && report.DuplicateHardLinkPaths == 1, "Mode disagreement " + mode);
                    var path = Path.Combine(scratch, "mode-" + mode + ".json");
                    ReportWriter.Write(report, path);
                    var restored = ReportReader.Read(path);
                    Require(restored.Root.TotalBytes == 12 && restored.Root.TotalAllocatedBytes == 4096, "Snapshot mismatch");
                }
            });
            Check("index cancellation aborts loading but sort cancellation preserves scan entries", () =>
            {
                var report = new DirectoryScanner().Scan(fixture);
                using var cancellation = new CancellationTokenSource();
                cancellation.Cancel();
                var cancelled = false;
                try { DirectoryIndex.Create(report, cancellationToken: cancellation.Token); }
                catch (OperationCanceledException) { cancelled = true; }
                Require(cancelled, "Index load ignored cancellation");
                var budgetRejected = false;
                try { DirectoryIndex.Create(report, maximumManagedBytes: 1); }
                catch (InvalidDataException) { budgetRejected = true; }
                Require(budgetRejected, "Index ignored its memory budget");
                var partialSort = DirectoryIndex.Create(report, sortCancellationToken: cancellation.Token);
                Require(partialSort.SortingCancelled && partialSort.Children.Values.Sum(v => v.Count) == report.Nodes.Count - 1,
                    "Stopping scan sorting discarded entries");
            });
            Check("allocation failures preserve logical counts and leave allocation unknown", () =>
            {
                foreach (var retain in new[] { true, false })
                foreach (var error in new Exception[] { new UnauthorizedAccessException("audit"), new InvalidDataException("audit") })
                {
                    var report = new DirectoryScanner(_ => throw error).Scan(fixture, retainFileNodes: retain, measureAllocatedSpace: true);
                    var expectedErrorCode = error is UnauthorizedAccessException ? (int?)5 : null;
                    Require(!report.Complete && report.Root.TotalBytes == 12 && report.Root.TotalFiles == 3
                        && !report.Root.Incomplete && report.Root.TotalAllocatedBytes is null && report.Issues.Count == 3
                        && report.Issues.All(i => i.ErrorCode == expectedErrorCode && i.Operation == "allocated-space"),
                        "Allocation failure lost logical size or produced a fabricated allocation");
                }
            });
            Check("invalid allocation metadata preserves disk detail after snapshot reload", () =>
            {
                var details = Path.Combine(scratch, "allocation-invalid.jsonl");
                var snapshot = Path.Combine(scratch, "allocation-invalid.json");
                var scanner = new DirectoryScanner(_ => throw new InvalidDataException("audit"));
                ScanReport report;
                using (var store = new FileDetailStore(details))
                {
                    report = scanner.Scan(fixture, retainFileNodes: false, measureAllocatedSpace: true, fileDetails: store);
                    store.Finish(writeIndex: true);
                }
                ReportWriter.WriteHistorySnapshot(report, snapshot);
                var restored = ReportReader.Read(snapshot);
                var files = FileDetailStore.ReadAllFiles(details, restored.FileDetailsStoreId).ToArray();
                Require(!restored.RetainsFileNodes && !restored.Complete && restored.Root.TotalFiles == 3
                    && restored.Root.TotalBytes == 12 && restored.Root.TotalAllocatedBytes is null
                    && files.Length == 3 && files.Sum(file => file.TotalBytes) == 12
                    && files.All(file => file.TotalAllocatedBytes is null && NodeSizeStatus.Get(file) == NodeSizeState.Known),
                    "Disk details lost logical size or turned unknown allocation into zero");
            });
            Check("pre-cancel and safety limits cannot claim a complete zero result", () =>
            {
                using var cancelled = new CancellationTokenSource(); cancelled.Cancel();
                var report = new DirectoryScanner().Scan(fixture, cancelled.Token);
                Require(report.Cancelled && !report.Complete && NodeSizeStatus.Get(report.Root) == NodeSizeState.Unknown && report.Root.IncompleteReasons.HasFlag(ScanIncompleteReason.Cancelled), "Cancelled scan appears empty");
                var limited = new DirectoryScanner().Scan(fixture, maximumNodes: 1, measureAllocatedSpace: true);
                Require(!limited.Complete && limited.Root.Incomplete && limited.Root.TotalAllocatedBytes is null && limited.Issues.Any(x => x.Operation == "node-limit") && limited.Root.IncompleteReasons.HasFlag(ScanIncompleteReason.NodeLimit), "Limit appears complete");
            });
            Check("mid-scan node limits preserve parent sums and incomplete reasons", () =>
            {
                foreach (var limit in new[] { 2, 3, 4 })
                {
                    var report = new DirectoryScanner().Scan(fixture, maximumNodes: limit, measureAllocatedSpace: true);
                    Require(!report.Complete && report.Root.IncompleteReasons.HasFlag(ScanIncompleteReason.NodeLimit), "Mid-scan limit appears complete");
                    foreach (var parent in report.Nodes.Where(n => n.IsDirectory))
                    {
                        var children = report.Nodes.Where(n => n.ParentId == parent.Id).ToArray();
                        Require(parent.TotalBytes == parent.OwnBytes + parent.UnlistedFileBytes + children.Sum(n => n.TotalBytes), "Parent lost or duplicated known bytes");
                        foreach (var child in children.Where(n => n.Incomplete))
                            Require(parent.Incomplete && (parent.IncompleteReasons & child.IncompleteReasons) == child.IncompleteReasons, "Parent lost child failure reason");
                        if (parent.Incomplete)
                            Require(parent.TotalAllocatedBytes is null && NodeSizeStatus.Get(parent) != NodeSizeState.Known, "Incomplete parent claimed known totals");
                    }
                }
            });
            Check("cancel during final enumeration does not report a complete scan", () =>
            {
                using var stop = new CancellationTokenSource();
                IEnumerable<FileSystemInfo> Enumerate(DirectoryInfo directory, EnumerationOptions options)
                {
                    yield return new FileInfo(Path.Combine(directory.FullName, "first.bin"));
                    stop.Cancel();
                }
                var report = new DirectoryScanner(Enumerate).Scan(fixture, stop.Token);
                Require(report.Cancelled && !report.Complete && report.Root.TotalBytes == 7,
                    "Late cancellation lost or discarded previously read bytes");
            });
            Check("recent creation window keeps direct totals disjoint and includes nested folders", () =>
            {
                var end = new DateTime(2026, 12, 20, 12, 0, 0, DateTimeKind.Utc);
                var report = new ScanReport { RootPath = fixture, FinishedUtc = end };
                report.Nodes.Add(new ScanNode { Name = "root", Path = fixture, IsDirectory = true, TotalFiles = 6, TotalBytes = 33 });
                report.Nodes.Add(new ScanNode { Id = 1, ParentId = 0, Name = "a", Path = "a", IsDirectory = true });
                report.Nodes.Add(new ScanNode { Id = 2, ParentId = 1, Name = "b", Path = "b", IsDirectory = true });
                void FileNode(int parent, string name, DateTime? created, long bytes)
                {
                    report.Nodes.Add(new ScanNode { Id = report.Nodes.Count, ParentId = parent, Name = name,
                        Path = name, TotalBytes = bytes, OwnBytes = bytes, TotalFiles = 1, CreatedUtc = created, ModifiedUtc = end });
                }
                FileNode(1, "boundary", end.AddDays(-7), 5);
                FileNode(1, "old", end.AddDays(-7).AddTicks(-1), 9);
                FileNode(2, "now", end, 8);
                FileNode(2, "future", end.AddTicks(1), 7);
                FileNode(2, "zero", end, 0);
                FileNode(2, "no-date", null, 4);
                var recent = RecentFiles.Calculate(report);
                Require(recent.TotalBytes == 13 && recent.FileCount == 3 && recent.Partial && recent.MissingDates == 1,
                    "Wrong creation window or missing date classification");
                Require(recent.Groups.Sum(g => g.Bytes) == 13 && recent.Groups.First().Directory.Id == 2
                    && recent.BytesFor(report.Nodes[1]) == 13 && recent.BytesFor(report.Nodes[2]) == 8,
                    "Direct ranking double counted nested data");
                Require(recent.Largest.Select(f => f.Name).SequenceEqual(new[] { "now", "boundary", "zero" }),
                    "Modified dates leaked into recent creation ranking");
            });
            Check("recent files agree for memory and disk, detect missing details and cancellation", () =>
            {
                var path = Path.Combine(scratch, "recent.jsonl");
                ScanReport disk;
                using (var store = new FileDetailStore(path))
                    disk = new DirectoryScanner().Scan(fixture, retainFileNodes: false, fileDetails: store, minimumFileBytes: 4);
                var memory = new DirectoryScanner().Scan(fixture, minimumFileBytes: 4);
                foreach (var report in new[] { disk, memory })
                {
                    var recent = RecentFiles.Calculate(report);
                    Require(recent.FileCount == 2 && recent.TotalBytes == 12 && recent.Groups.Count == 2,
                        "Stored and in-memory creation totals disagree");
                    try { RecentFiles.Calculate(report, new CancellationToken(true)); throw new Exception("Cancellation ignored"); }
                    catch (OperationCanceledException) { }
                }
                disk.FileDetailsPath = null;
                try { RecentFiles.Calculate(disk); throw new Exception("Missing data treated as zero"); }
                catch (InvalidDataException) { }
            });
            Check("refresh removes deleted recent files and re-ranks retained paths without changing the snapshot", () =>
            {
                foreach (var mode in new[] { "memory", "disk" })
                {
                    var root = Directory.CreateDirectory(Path.Combine(scratch, "refresh-" + mode));
                    var sub = root.CreateSubdirectory("nested");
                    var removed = Path.Combine(root.FullName, "removed.bin");
                    var resized = Path.Combine(sub.FullName, "resized.bin");
                    var smaller = Path.Combine(sub.FullName, "smaller.bin");
                    File.WriteAllBytes(removed, new byte[12]);
                    File.WriteAllBytes(resized, new byte[6]);
                    File.WriteAllBytes(smaller, new byte[8]);
                    ScanReport report;
                    using (var store = mode == "disk" ? new FileDetailStore(Path.Combine(scratch, "refresh.jsonl")) : null)
                        report = new DirectoryScanner().Scan(root.FullName, retainFileNodes: store is null,
                            fileDetails: store, minimumFileBytes: 4);
                    var folder = report.Nodes.Single(n => n.Name == "nested");
                    var original = RecentFiles.Calculate(report);
                    File.Delete(removed);
                    using (var stream = File.OpenWrite(resized)) stream.SetLength(11);
                    using (var stream = File.OpenWrite(smaller)) stream.SetLength(4);
                    File.WriteAllBytes(Path.Combine(root.FullName, "after-scan.bin"), new byte[20]);
                    var updated = RecentFiles.Refresh(report);
                    Require(updated.MissingFiles == 1 && updated.OutsideCriteria == 1 && updated.UnavailableFiles == 0
                        && updated.TotalBytes == 11 && updated.FileCount == 1 && updated.CheckedUtc.HasValue,
                        "Refresh failed to remove deleted and subthreshold paths " + mode);
                    Require(updated.Groups.Single().Directory == folder && updated.Largest.Single().Path == resized
                        && updated.BytesFor(report.Root) == 11 && updated.BytesFor(folder) == 11,
                        "Updated ranking and ancestor totals disagree " + mode);
                    var details = updated.FolderFiles(report, folder.Id, report.Nodes.Where(n => n.ParentId == folder.Id), default);
                    Require(details.Single().TotalBytes == 11 && original.TotalBytes == 26
                        && RecentFiles.Calculate(report).TotalBytes == 26, "Drill-down or original snapshot changed " + mode);
                    File.Delete(resized);
                    var empty = RecentFiles.Refresh(report);
                    Require(empty.FileCount == 0 && empty.Largest.Count == 0 && empty.Groups.Count == 0
                        && empty.BytesFor(report.Root) is null, "Empty refreshed view retained old rows");
                    try { RecentFiles.Refresh(report, new CancellationToken(true)); throw new Exception("Refresh ignored cancellation"); }
                    catch (OperationCanceledException) { }
                }
            });
            Check("first enumeration failure is not a verified empty directory", () =>
            {
                var root = Path.Combine(scratch, "first-enumeration");
                Directory.CreateDirectory(Path.Combine(root, "empty"));
                Directory.CreateDirectory(Path.Combine(root, "blocked"));
                IEnumerable<FileSystemInfo> Enumerate(DirectoryInfo directory, EnumerationOptions options)
                {
                    if (directory.Name == "blocked") throw new UnauthorizedAccessException("Injected access denial");
                    foreach (var entry in directory.EnumerateFileSystemInfos("*", options)) yield return entry;
                }

                foreach (var mode in new[] { "memory", "compact", "disk" })
                {
                    using var store = mode == "disk" ? new FileDetailStore(Path.Combine(scratch, "first-enumeration.jsonl")) : null;
                    var report = new DirectoryScanner(Enumerate).Scan(root, retainFileNodes: mode == "memory", fileDetails: store);
                    var empty = report.Nodes.Single(n => n.Name == "empty");
                    var blocked = report.Nodes.Single(n => n.Name == "blocked");
                    Require(empty.TotalBytes == 0 && NodeSizeStatus.Get(empty) == NodeSizeState.Known,
                        "Normal empty directory was not a verified zero in " + mode);
                    Require(blocked.TotalBytes == 0 && NodeSizeStatus.Get(blocked) == NodeSizeState.Unknown
                        && blocked.IncompleteReasons.HasFlag(ScanIncompleteReason.AccessDenied),
                        "Denied directory appeared empty in " + mode);
                    Require(!report.Complete && NodeSizeStatus.Get(report.Root) == NodeSizeState.Unknown
                        && report.Root.IncompleteReasons.HasFlag(ScanIncompleteReason.AccessDenied),
                        "Denial did not propagate to the root in " + mode);
                    Require(report.Issues.Single() is { Operation: "enumerate", ErrorCode: 5 } issue && issue.Path == blocked.Path,
                        "Denial diagnostics did not identify the blocked directory in " + mode);
                    store?.Finish(writeIndex: true);
                    var markdown = Path.Combine(scratch, $"first-enumeration-{mode}.md");
                    AnalysisReportWriter.Write(report, markdown);
                    var text = File.ReadAllText(markdown);
                    Require(text.Contains("文件逻辑大小合计：未知；") && text.Contains($"| {empty.Path} | 0 |")
                        && text.Contains($"| {blocked.Path} | 未知 |"),
                        "AI report did not distinguish unavailable totals from verified zero in " + mode);
                }
            });
            Check("child enumeration failure preserves bytes and propagates to root", () =>
            {
                IEnumerable<FileSystemInfo> Enumerate(DirectoryInfo directory, EnumerationOptions options)
                {
                    foreach (var entry in directory.EnumerateFileSystemInfos("*", options)) yield return entry;
                    if (directory.Name == "child") throw new IOException("Injected enumeration failure");
                }
                foreach (var retain in new[] { true, false })
                {
                    var updates = new List<ScanPreview>();
                    var report = new DirectoryScanner(Enumerate).Scan(fixture, retainFileNodes: retain, preview: updates.Add);
                    var child = report.Nodes.Single(n => n.Name == "child");
                    var preview = updates.Last(update => update.Path == child.Path);
                    Require(preview.Enumerated && preview.Incomplete && preview.DirectBytes == 5,
                        "Live preview lost the enumeration failure or the bytes already read");
                    Require(child.TotalBytes == 5 && report.Root.TotalBytes == 12 && !report.Complete, "Lost known bytes after enumeration failed");
                    var markdown = Path.Combine(scratch, $"partial-enumeration-{retain}.md");
                    AnalysisReportWriter.Write(report, markdown);
                    Require(File.ReadAllText(markdown).Contains("文件逻辑大小合计：至少 12 字节（部分结果）；"),
                        "AI report presented partial bytes as an exact total");
                    Require(new[] { child, report.Root }.All(n => NodeSizeStatus.Get(n) == NodeSizeState.Partial && n.IncompleteReasons.HasFlag(ScanIncompleteReason.ReadError)), "Lost partial state or error reason");
                    Require(report.Issues.Any(i => i.Path == child.Path && i.Operation == "enumerate"), "Lost failing directory");
                }
                var detailPath = Path.Combine(scratch, "partial-enumeration.jsonl");
                ScanReport stored;
                using (var store = new FileDetailStore(detailPath))
                    stored = new DirectoryScanner(Enumerate).Scan(fixture, retainFileNodes: false, fileDetails: store);
                var folder = stored.Nodes.Single(n => n.Name == "child");
                var files = FileDetailStore.ReadPage(detailPath, folder.Id, expectedStoreId: stored.FileDetailsStoreId).Files;
                Require(files.Count == 1 && files[0].Name == "second.bin" && files[0].TotalBytes == 5, "Previously recorded file missing from disk page");
                Require(folder.TotalBytes == 5 && stored.Root.TotalBytes == 12 && !stored.Complete &&
                    new[] { folder, stored.Root }.All(n => NodeSizeStatus.Get(n) == NodeSizeState.Partial && n.IncompleteReasons.HasFlag(ScanIncompleteReason.ReadError)), "Disk mode lost partial totals or failure reason");
            });
            Check("subthreshold files still qualify their directory across detail modes", () =>
            {
                var path = Path.Combine(scratch, "aggregate-threshold.jsonl");
                foreach (var mode in new[] { "memory", "summary", "disk" })
                {
                    ScanReport report;
                    using (var store = mode == "disk" ? new FileDetailStore(path) : null)
                        report = new DirectoryScanner().Scan(fixture, retainFileNodes: mode == "memory", fileDetails: store);
                    IEnumerable<ScanNode> candidates = report.Nodes;
                    if (mode == "disk") candidates = candidates.Concat(FileDetailStore.ReadAllFiles(path, report.FileDetailsStoreId));
                    var filter = NodeFilter.Create(new NodeFilterOptions { MinimumBytes = 12 });
                    var hits = ReportQuery.SelectTop(candidates, ReportScope.All, ReportOrder.Largest, 10, filter, default);
                    Require(report.Complete && report.Root.TotalBytes == 12 && hits.Count == 1 && hits[0] == report.Root,
                        mode + ": directory assembled from smaller files missing at exact threshold");
                }
            });
            Check("quick scan preserves nested totals, detail ownership and cancellation across read-ahead batches", () =>
            {
                var root = Directory.CreateDirectory(Path.Combine(scratch, "parallel"));
                for (var i = 0; i < 12; i++)
                {
                    var child = root.CreateSubdirectory($"part-{i}");
                    var nested = child.CreateSubdirectory("nested");
                    File.WriteAllBytes(Path.Combine(nested.FullName, "keep"), new byte[10 + i]);
                    File.WriteAllBytes(Path.Combine(child.FullName, "small"), new byte[4]);
                }
                var wide = root.CreateSubdirectory("wide");
                for (var i = 0; i < 265; i++)
                    File.WriteAllBytes(Path.Combine(wide.FullName, i.ToString()), new byte[5]);
                var serial = new DirectoryScanner().Scan(root.FullName, minimumFileBytes: 4);
                var details = Path.Combine(scratch, "parallel.jsonl");
                var progress = new LatestScanProgress();
                var previews = new List<ScanPreview>();
                ScanReport quick;
                using (var store = new FileDetailStore(details))
                    quick = new DirectoryScanner().Scan(root.FullName, retainFileNodes: false, fileDetails: store,
                        progress: progress, minimumFileBytes: 4, preview: previews.Add);
                Require(quick.Complete && quick.Root.TotalBytes == 1511 && quick.Root.TotalFiles == 277
                    && quick.Root.TotalDirectories == 25 && quick.EstimateExcludedFiles == 12,
                    "Read-ahead changed totals");
                Require(progress.TakeLatest() is { Entries: 315, IncludedFiles: 277, ExcludedFiles: 12 },
                    "Read-ahead lost progress");
                Require(previews.Count(p => p.Enumerated) == 26 &&
                    previews.Single(p => p.Path == wide.FullName && p.Enumerated).DirectBytes == 1325,
                    "A chunk was incorrectly published as a completed directory");
                var expected = serial.Nodes.Where(n => n.IsDirectory).ToDictionary(n => n.Path);
                foreach (var folder in quick.Nodes)
                {
                    var original = expected[folder.Path];
                    Require(folder.TotalBytes == original.TotalBytes && folder.TotalFiles == original.TotalFiles
                        && folder.TotalDirectories == original.TotalDirectories, "Directory totals changed");
                    var page = FileDetailStore.ReadPage(details, folder.Id, expectedStoreId: quick.FileDetailsStoreId);
                    Require(page.Files.Count == folder.UnlistedFileCount &&
                        page.Files.All(f => Path.GetDirectoryName(f.Path) == folder.Path), "File assigned to wrong parent");
                }
                using var stop = new CancellationTokenSource();
                var cancelled = new DirectoryScanner().Scan(root.FullName, stop.Token, new CancelQueuedDrive(stop),
                    minimumFileBytes: 4, retainFileNodes: false);
                Require(cancelled.Cancelled && !cancelled.Complete &&
                    cancelled.Nodes.Where(n => n.Path == wide.FullName).All(n => n.Incomplete),
                    "Partial directory was marked complete after cancellation");
                var limited = new DirectoryScanner().Scan(root.FullName, maximumNodes: 15, minimumFileBytes: 4,
                    retainFileNodes: false);
                Require(limited.Nodes.Count == 15 && limited.Root.IncompleteReasons.HasFlag(ScanIncompleteReason.NodeLimit)
                    && limited.Nodes.Where(n => n.ParentId == 0 && n.TotalFiles == 0).All(n => n.Incomplete),
                    "Scheduled directories appeared empty after reaching a limit");
                var snapshot = Path.Combine(scratch, "read-ahead.json");
                ReportWriter.WriteHistorySnapshot(quick, snapshot);
                Require(ReportReader.Read(snapshot).Root.TotalBytes == serial.Root.TotalBytes, "Read-ahead snapshot mismatch");
            });
            Check("quick estimate filters at the exact MiB boundary and keeps nested matches", () =>
            {
                const long mib = 1L << 20;
                var root = Path.Combine(scratch, "mib");
                var child = Directory.CreateDirectory(Path.Combine(root, "child"));
                foreach (var size in new[] { mib - 1, mib, mib + 1 })
                {
                    using var stream = File.Create(Path.Combine(size > mib ? child.FullName : root, $"{size}.bin"));
                    stream.SetLength(size);
                }
                foreach (var mode in new[] { "memory", "summary", "disk" })
                {
                    var progress = new LatestScanProgress();
                    var path = Path.Combine(scratch, "mib.jsonl");
                    using var store = mode == "disk" ? new FileDetailStore(path) : null;
                    var scan = new DirectoryScanner().Scan(root, progress: progress, minimumFileBytes: mib,
                        retainFileNodes: mode == "memory", fileDetails: store);
                    store?.Finish(writeIndex: true);
                    Require(scan.Complete && scan.Root.TotalBytes == mib + 1 && scan.Root.TotalFiles == 1
                        && scan.Root.TotalDirectories == 1 && scan.EstimateExcludedFiles == 2,
                        "Wrong threshold totals in " + mode);
                    Require(progress.TakeLatest() is { Entries: 5, IncludedFiles: 1, ExcludedFiles: 2 },
                        "Progress counted excluded files incorrectly in " + mode);
                    if (store is not null)
                        Require(FileDetailStore.ReadAllFiles(path, store.StoreId).Single().TotalBytes == mib + 1,
                            "Wrong stored file at threshold");
                }
                Require(new DirectoryScanner().Scan(root, minimumFileBytes: 0).Root.TotalBytes == 3 * mib,
                    "Full scan missed a boundary file");
            });
            Check("cancellation remains responsive when every file is below the cutoff", () =>
            {
                var root = Directory.CreateDirectory(Path.Combine(scratch, "only-small"));
                for (var i = 0; i < 105; i++)
                    File.WriteAllBytes(Path.Combine(root.FullName, i.ToString()), []);
                using var stop = new CancellationTokenSource();
                var report = new DirectoryScanner().Scan(root.FullName, stop.Token,
                    new CancelQueuedDrive(stop), minimumFileBytes: 1);
                Require(report.Cancelled && !report.Complete && report.Root.TotalFiles == 0
                    && report.EstimateExcludedFiles < 100 && NodeSizeStatus.Get(report.Root) == NodeSizeState.Unknown,
                    "Skipped items bypassed progress or cancellation");
            });
            Check("quick estimate excludes files at or below its threshold", () =>
            {
                var path = Path.Combine(scratch, "threshold.jsonl");
                ScanReport report;
                using (var store = new FileDetailStore(path))
                    report = new DirectoryScanner().Scan(fixture, retainFileNodes: false, fileDetails: store, minimumFileBytes: 6);
                var saved = FileDetailStore.ReadAllFiles(path, report.FileDetailsStoreId).Single();
                Require(report.Complete && report.Root.TotalFiles == 1 && report.Root.TotalBytes == 7 &&
                    saved.Name == "first.bin" && saved.TotalBytes == 7 && report.MinimumFileBytes == 6 && report.EstimateExcludedFiles == 2,
                    "Quick estimate included files at or below the threshold or saved the wrong files");
                var snapshot = Path.Combine(scratch, "threshold-snapshot.json");
                ReportWriter.Write(report, snapshot);
                var reopened = ReportReader.Read(snapshot);
                Require(reopened.MinimumFileBytes == 6 && reopened.EstimateExcludedFiles == 2 && reopened.Root.TotalFiles == 1 && reopened.Root.TotalBytes == 7 &&
                    FileDetailStore.ReadAllFiles(reopened.FileDetailsPath!, reopened.FileDetailsStoreId).Single().Name == saved.Name,
                    "Reopening a thresholded snapshot lost the threshold, totals, or retained detail");
            });
            Check("compact history preserves report mode, zero values and disk details", () =>
            {
                var details = Path.Combine(scratch, "compact-history.jsonl");
                ScanReport report;
                using (var store = new FileDetailStore(details))
                    report = new DirectoryScanner().Scan(fixture, retainFileNodes: false, fileDetails: store);
                var exported = Path.Combine(scratch, "history-export.json");
                var compact = Path.Combine(scratch, "history-compact.json");
                ReportWriter.Write(report, exported);
                ReportWriter.WriteHistorySnapshot(report, compact);
                var restored = ReportReader.Read(compact);
                var previousFormat = JsonSerializer.SerializeToUtf8Bytes(report, new JsonSerializerOptions
                {
                    DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault
                });
                Require(previousFormat.AsSpan().SequenceEqual(File.ReadAllBytes(compact)),
                    "History serialization changed the snapshot format");
                Require(new FileInfo(compact).Length < new FileInfo(exported).Length,
                    "Compact history did not reduce serialized size");
                Require(restored.Complete && !restored.RetainsFileNodes && restored.Root.TotalBytes == 12
                    && restored.Root.TotalFiles == 3 && restored.FileDetailsStoreId == report.FileDetailsStoreId
                    && FileDetailStore.ReadPage(details, 0, expectedStoreId: restored.FileDetailsStoreId).Files.Any(n => n.TotalBytes == 0),
                    "Compact history changed report mode, totals or zero-byte detail");
                Console.WriteLine($"Compact fixture: {new FileInfo(exported).Length} -> {new FileInfo(compact).Length} bytes");
            });
            Check("allocated ranking uses deduplicated bytes and skips unknown allocations", () =>
            {
                var nodes = new[]
                {
                    new ScanNode { Name = "logical-large", Path = "logical-large", TotalBytes = 1000, TotalAllocatedBytes = 0 },
                    new ScanNode { Name = "unknown", Path = "unknown", TotalBytes = 1000 },
                    new ScanNode { Name = "allocated-large", Path = "allocated-large", TotalBytes = 20, TotalAllocatedBytes = 50 },
                    new ScanNode { Name = "duplicate", Path = "duplicate", TotalBytes = 20, FileAllocatedBytes = 50,
                        TotalAllocatedBytes = 0, HardLinkDuplicate = true }
                };
                var ranked = ReportQuery.SelectTop(nodes, ReportScope.All, ReportOrder.LargestAllocated, 10, null, default);
                Require(ranked.Count == 3 && ranked[0].Name == "allocated-large"
                    && ranked.Skip(1).All(node => node.TotalAllocatedBytes == 0),
                    "Allocation ranking used logical bytes or mixed unknown with zero");
            });
            Check("AI report separates logical zero, unknown allocation and deduplicated links", () =>
            {
                var report = new ScanReport { RootPath = fixture, MeasuresAllocatedSpace = true };
                report.Nodes.Add(new ScanNode { Name = "root", Path = fixture, IsDirectory = true, TotalBytes = 10 });
                report.Nodes.Add(new ScanNode { Id = 1, ParentId = 0, Name = "unknown", Path = "unknown", IsDirectory = true, Incomplete = true });
                report.Nodes.Add(new ScanNode { Id = 2, ParentId = 0, Name = "empty", Path = "empty", TotalAllocatedBytes = 0 });
                report.Nodes.Add(new ScanNode { Id = 3, ParentId = 0, Name = "alias", Path = "alias", TotalBytes = 10,
                    TotalAllocatedBytes = 0, HardLinkDuplicate = true });
                var output = Path.Combine(scratch, "ai-allocation.md");
                AnalysisReportWriter.Write(report, output);
                var rendered = File.ReadAllText(output);
                Require(rendered.Contains("| unknown | 未知 | 未知 | Unknown | 未知 |")
                    && rendered.Contains("| empty | 0 | 0 | Known | 0.00% |")
                    && rendered.Contains("| alias | 10 | 0（重复硬链接） | Known | 100.00% |"),
                    "AI report lost an allocation or logical-size distinction");
            });
            Check("AI report explains when compact scans omit file details", () =>
            {
                var report = new DirectoryScanner().Scan(fixture, retainFileNodes: false);
                Require(report.Complete && report.Root.TotalFiles == 3 && report.Root.TotalBytes == 12,
                    "Compact fixture did not retain file aggregates");
                var output = Path.Combine(scratch, "ai-no-file-details.md");
                AnalysisReportWriter.Write(report, output);
                var rendered = File.ReadAllText(output);
                Require(rendered.Contains("文件数：3") && rendered.Contains("未保留单文件明细")
                    && !rendered.Contains("最大文件（最多50项）"),
                    "The report implied the largest-file table covered the scan");
            });
            Check("global ranking includes exact GiB across stored parents", () =>
            {
                const long gib = 1L << 30;
                var path = Path.Combine(scratch, "global-boundary.jsonl");
                Guid identity;
                using (var store = new FileDetailStore(path))
                {
                    identity = store.StoreId;
                    for (var i = 0; i < 3; i++)
                    {
                        var bytes = gib - 1 + i;
                        store.Append(new ScanNode { Id = i + 4, ParentId = i + 1, Name = "f" + i, Path = "D:\\p" + i + "\\f" + i,
                            OwnBytes = bytes, TotalBytes = bytes, TotalFiles = 1 });
                    }
                }
                var directory = new ScanNode { Id = 1, ParentId = 0, Name = "dir", Path = "D:\\dir", IsDirectory = true, TotalBytes = gib };
                var candidates = new[] { directory }.Concat(FileDetailStore.ReadAllFiles(path, identity));
                var filter = NodeFilter.Create(new NodeFilterOptions { MinimumBytes = gib });
                var rows = ReportQuery.SelectTop(candidates, ReportScope.All, ReportOrder.Largest, 10, filter, default);
                Require(rows.Count == 3 && rows[0].Name == "f2" && rows.Any(n => n.Name == "f1") && rows.Contains(directory), "Boundary or cross-parent match lost");
            });
            Check("drive roots and similar path prefixes do not bypass output exclusion", () =>
            {
                Require(!ScanCacheLocation.IsOutsideScan(@"D:\", @"D:\output.jsonl") && !ScanCacheLocation.IsOutsideScan(@"D:\", @"D:\")
                    && !ScanCacheLocation.IsOutsideScan(@"D:\data", @"D:\data\output.jsonl")
                    && ScanCacheLocation.IsOutsideScan(@"D:\data", @"D:\database\output.jsonl"), "Path containment mismatch");
            });
            Check("diagnostics classify native access errors and preserve legacy unknowns", () =>
            {
                var error = new IOException("native", new System.ComponentModel.Win32Exception(5));
                Require(ScanDiagnostics.ReasonFor(error) == ScanIncompleteReason.AccessDenied
                    && ScanDiagnostics.Issue(fixture, "metadata", error).ErrorCode == 5, "Native access error misclassified");
                var node = new ScanNode { Id = 0, Name = "old", Path = fixture, Incomplete = true };
                Require(ScanDiagnostics.DescribeNode(node).Contains("旧结果") && ScanDiagnostics.DescribeNode(node).Contains("未知"),
                    "Legacy partial result invented a cause or zero");
                var cancelledReport = new DirectoryScanner().Scan(fixture, new CancellationToken(true));
                var saved = Path.Combine(scratch, "cancelled.json");
                ReportWriter.Write(cancelledReport, saved);
                Require(ReportReader.Read(saved).Root.IncompleteReasons == ScanIncompleteReason.Cancelled,
                    "Incomplete reason lost on snapshot round trip");
            });
            Check("snapshot preflight chunk boundaries and envelope rejection", () =>
            {
                var json = JsonSerializer.Serialize(new DirectoryScanner().Scan(fixture));
                var path = Path.Combine(scratch, "chunked.json");
                File.WriteAllText(path, "{\"Padding\":\"" + new string('x', 70000) + "\"," + json[1..]);
                Require(ReportReader.Read(path).Root.TotalBytes == 12, "Cross-buffer token lost data");
                File.WriteAllText(path, json, new System.Text.UTF8Encoding(true));
                Require(ReportReader.Read(path).Root.TotalBytes == 12, "UTF-8 BOM snapshot rejected");
                var limited = false;
                try { ReportReader.Read(path, maximumNodes: 1); } catch (InvalidDataException) { limited = true; }
                Require(limited, "Node limit ignored");
                File.WriteAllText(path, "{\"Nodes\":[]," + json[1..]);
                var duplicate = false;
                try { ReportReader.Read(path); } catch (InvalidDataException) { duplicate = true; }
                Require(duplicate, "Duplicate envelope accepted");
                File.WriteAllText(path, json[..^1]);
                var truncated = false;
                try { ReportReader.Read(path); } catch (JsonException) { truncated = true; }
                Require(truncated, "Truncated snapshot accepted");
                File.WriteAllText(path, "{\"Padding\":\"" + new string('x', 1024 * 1024 + 1) + "\"," + json[1..]);
                var oversized = false;
                try { ReportReader.Read(path); }
                catch (InvalidDataException ex) { oversized = ex.Message.Contains("token exceeds"); }
                Require(oversized, "Oversized token bypassed bounded preflight buffer");
            });
            Check("snapshot node blocks preserve positions, BOM and field validation", () =>
            {
                var original = new DirectoryScanner().Scan(fixture);
                var json = JsonSerializer.Serialize(original);
                // Force entries across small read buffers without generating a large fixture.
                var padded = json.Replace("\"Id\":", "\"Extra\":\"" + new string('x', 72000) + "\",\"Id\":");
                var bytes = System.Text.Encoding.UTF8.GetPreamble().Concat(System.Text.Encoding.UTF8.GetBytes(padded)).ToArray();
                using var stream = new MemoryStream(bytes);
                var layout = SnapshotPreflight.Validate(stream, 100, default, collectBlocks: true)!;
                var ids = new List<int>();
                foreach (var block in layout.Blocks)
                {
                    var objects = System.Text.Encoding.UTF8.GetString(bytes, (int)block.Start, (int)(block.End - block.Start));
                    var nodes = JsonSerializer.Deserialize<ScanNode[]>("[" + objects + "]")!;
                    Require(nodes.Length == block.Count, "Invalid node block length");
                    ids.AddRange(nodes.Select(n => n.Id));
                }
                Require(layout.Blocks.Count >= 2 && ids.SequenceEqual(original.Nodes.Select(n => n.Id)),
                    "Cross-buffer node block skipped, duplicated or reordered entries");
            });
            Check("query reuse, cancellation and locating a file by path on a later page", () =>
            {
                var path = Path.Combine(scratch, "quick-queries.jsonl");
                var report = new ScanReport { RootPath = fixture, RetainsFileNodes = false, FileDetailsPath = path };
                report.Nodes.Add(new ScanNode { Path = fixture, Name = "parent", IsDirectory = true, TotalFiles = 7, TotalBytes = 21 });
                using var store = new FileDetailStore(path);
                for (var i = 0; i < 7; i++)
                    store.Append(new ScanNode { Id = 1, ParentId = 0, Name = $"file{i}", Path = Path.Combine(fixture, $"file{i}"),
                        TotalFiles = 1, OwnBytes = i, TotalBytes = i });
                store.Finish(writeIndex: true);
                var source = new ScanReport { RootPath = fixture, Nodes = report.Nodes, RetainsFileNodes = false,
                    FileDetailsPath = path, FileDetailsStoreId = store.StoreId };
                var cache = new FileDetailStore.QueryCache();
                const long room = 1024L * 1024 * 1024;
                using var stop = new CancellationTokenSource();
                using (var it = cache.Read(source, room, stop.Token).GetEnumerator())
                {
                    Require(it.MoveNext(), "Expected records");
                    stop.Cancel();
                    try { it.MoveNext(); throw new Exception("Cancelled query continued"); }
                    catch (OperationCanceledException) { }
                }
                foreach (var budget in new[] { 1L, room, room })
                {
                    var bytes = cache.Read(source, budget, default).Select(file => file.TotalBytes).ToArray();
                    Require(bytes.SequenceEqual(new long[] { 0, 1, 2, 3, 4, 5, 6 }), "Incomplete cache published after interruption");
                }
                var target = Path.Combine(fixture, "file4");
                var located = FileDetailStore.LocatePage(path, 0, target, 3, default, store.StoreId);
                Require(located.Offset == 3 && located.Page.HasMore && located.Page.Files[1].Path == target,
                    "Location used a repeated ID or started on the wrong page");
                var last = FileDetailStore.LocatePage(path, 0, Path.Combine(fixture, "file6"), 3, default, store.StoreId);
                Require(last.Offset == 6 && !last.Page.HasMore && last.Page.Files.Count == 1, "Final page incorrect");
                var contents = File.ReadAllLines(path);
                File.WriteAllLines(path, contents.Take(contents.Length - 1));
                try { _ = cache.Read(source, room, default).ToList(); throw new Exception("Truncated detail file appeared complete"); }
                catch (InvalidDataException) { }
                var other = Path.Combine(scratch, "other-queries.jsonl");
                using (var otherStore = new FileDetailStore(other)) otherStore.Flush();
                source.FileDetailsPath = other;
                try { _ = cache.Read(source, room, default).ToList(); throw new Exception("Replaced detail file matched cached data"); }
                catch (InvalidDataException) { }
            });
            Check("cancelling AI summary export leaves no output", () =>
            {
                var report = new DirectoryScanner().Scan(fixture);
                var path = Path.Combine(scratch, "stop.md");
                using var stop = new CancellationTokenSource();
                stop.Cancel();
                try { AnalysisReportWriter.Write(report, path, stop.Token); throw new Exception("Cancelled export succeeded"); }
                catch (OperationCanceledException) { }
                Require(!File.Exists(path), "Cancelled export left a file");
                File.WriteAllText(path, "existing");
                try { AnalysisReportWriter.Write(report, path); throw new Exception("Output replaced"); }
                catch (IOException) { }
                Require(File.ReadAllText(path) == "existing", "Existing file overwritten");
            });
            Check("malformed snapshot names and parent completeness are rejected", () =>
            {
                var report = new DirectoryScanner().Scan(fixture);
                var valid = System.Text.Json.Nodes.JsonNode.Parse(JsonSerializer.Serialize(report))!.AsObject();
                void Reject(System.Text.Json.Nodes.JsonObject value)
                {
                    var path = Path.Combine(scratch, "malformed.json");
                    File.WriteAllText(path, value.ToJsonString());
                    var rejected = false;
                    try { ReportReader.Read(path); } catch (InvalidDataException) { rejected = true; }
                    Require(rejected, "Malformed snapshot accepted");
                }
                var missingName = valid.DeepClone().AsObject();
                missingName["Nodes"]![0]!["Name"] = null;
                Reject(missingName);
                var missingRoot = valid.DeepClone().AsObject();
                missingRoot["RootPath"] = null;
                Reject(missingRoot);
                var falseComplete = valid.DeepClone().AsObject();
                var child = report.Nodes.Single(n => n.IsDirectory && n.ParentId == 0);
                falseComplete["Nodes"]![child.Id]!["Incomplete"] = true;
                Reject(falseComplete);
            });
            Check("corrupted and legacy indexes fall back without hiding files", () =>
            {
                var path = Path.Combine(scratch, "index-check.jsonl");
                using (var store = new FileDetailStore(path))
                {
                    store.Append(new ScanNode { Id = 1, ParentId = 0, Name = "a", Path = "D:\\a", OwnBytes = 7, TotalBytes = 7, TotalFiles = 1 });
                    store.Append(new ScanNode { Id = 2, ParentId = 1, Name = "b", Path = "D:\\b", OwnBytes = 5, TotalBytes = 5, TotalFiles = 1 });
                }
                var original = JsonSerializer.Deserialize<FileDetailStore.DetailIndex>(File.ReadAllText(path + ".index.json"))!;
                Require(original.Version == 1 && original.Digest?.Length == 64, "Missing index digest");
                void Verify(FileDetailStore.DetailIndex index)
                {
                    File.WriteAllText(path + ".index.json", JsonSerializer.Serialize(index));
                    Require(FileDetailStore.ReadPage(path, 0).Files.Single().Name == "a", "Directory 0 silently lost");
                    Require(FileDetailStore.ReadLargest(path, 1).Files.Single().Name == "b", "Directory 1 silently lost");
                }
                Verify(original);
                Verify(original with { Ranges = new() { [9] = original.Ranges[0], [1] = original.Ranges[1] } });
                Verify(original with { Ranges = new() { [0] = original.Ranges[1], [1] = original.Ranges[0] } });
                var first = original.Ranges[0][0];
                var second = original.Ranges[1][0];
                Verify(original with { Ranges = new() { [0] = [first, first], [1] = [second] } });
                Verify(original with { Ranges = new() { [0] = [first], [1] = [second with { Start = first.End - 1 }] } });
                Verify(original with { Ranges = new() { [0] = [first], [1] = [second with { Start = first.End + 1 }] } });
                Verify(original with { Version = 0, Digest = null });
            });
            Check("detail association rejects replacement and preserves legacy browsing", () =>
            {
                var path = Path.Combine(scratch, "association.jsonl");
                Guid identity;
                ScanReport report;
                using (var store = new FileDetailStore(path))
                {
                    identity = store.StoreId;
                    report = new DirectoryScanner().Scan(fixture, retainFileNodes: false, fileDetails: store);
                }
                var snapshot = Path.Combine(scratch, "association.json");
                ReportWriter.Write(report, snapshot);
                var loaded = ReportReader.Read(snapshot);
                Require(loaded.FileDetailsStoreId == identity, "Snapshot identity did not round-trip");
                Require(FileDetailStore.ReadPage(path, 0, expectedStoreId: identity).Files.Count == 2, "Matching identity failed");
                FileDetailStore.ValidateAssociation(path, identity);
                void Reject(Action read)
                {
                    var rejected = false;
                    try { read(); } catch (InvalidDataException) { rejected = true; }
                    Require(rejected, "Wrong scan identity accepted");
                }
                Reject(() => FileDetailStore.ReadPage(path, 0, expectedStoreId: Guid.NewGuid()));
                Reject(() => FileDetailStore.ReadLargest(path, 0, expectedStoreId: Guid.NewGuid()));
                var other = Path.Combine(scratch, "other-scan.jsonl");
                using (var empty = new FileDetailStore(other)) { }
                Reject(() => FileDetailStore.ReadPage(other, 0, expectedStoreId: identity));
                var legacy = Path.Combine(scratch, "legacy-detail.jsonl");
                File.WriteAllText(legacy, JsonSerializer.Serialize(new ScanNode { Id = 1, ParentId = 0, Path = "D:\\a", Name = "a", TotalFiles = 1 }) + "\n");
                Require(FileDetailStore.ReadPage(legacy, 0).Files.Count == 1, "Legacy record lost");
                Reject(() => FileDetailStore.ReadPage(legacy, 0, expectedStoreId: identity));
                var malformed = Path.Combine(scratch, "bad-header.jsonl");
                File.WriteAllText(malformed, "{\"DetailSchema\":42,\"StoreId\":\"" + identity + "\"}\n");
                Reject(() => FileDetailStore.ValidateAssociation(malformed, identity));
            });
            Console.WriteLine($"Audit checks: {count} passed, {failures.Count} failed; only tiny input files, no drive scan.");
            if (failures.Count > 0) throw new Exception("Audit failures: " + string.Join("; ", failures));
        }
        finally
        {
            var parent = Path.GetFullPath(Path.Combine(project, "research")) + Path.DirectorySeparatorChar;
            var resolved = Path.GetFullPath(scratch);
            if (resolved.StartsWith(parent, StringComparison.OrdinalIgnoreCase) && Path.GetFileName(resolved).StartsWith("audit-tiny-", StringComparison.Ordinal)
                && (File.GetAttributes(resolved) & FileAttributes.ReparsePoint) == 0)
                Directory.Delete(resolved, recursive: true);
        }
    }
}
