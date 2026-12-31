namespace FolderScope.Core;

using System.Runtime.InteropServices;

public sealed class DirectoryIndex
{
    public Dictionary<int, List<ScanNode>> Children { get; } = [];
    public Dictionary<int, int> DirectDirectories { get; } = [];
    public bool SortingCancelled { get; private set; }

    public static DirectoryIndex Create(ScanReport report, CancellationToken cancellationToken = default, bool sortChildren = true, CancellationToken sortCancellationToken = default, long? maximumManagedBytes = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (maximumManagedBytes is < 1) throw new ArgumentOutOfRangeException(nameof(maximumManagedBytes));
        void CheckBudget()
        {
            if (maximumManagedBytes is long budget && (GC.GetTotalMemory(false) > budget || ScanResources.UnderPressure()))
                throw new InvalidDataException("可用内存不足或已达到内存预算，目录索引构建已停止。");
        }
        CheckBudget();
        var visited = 0;
        var index = new DirectoryIndex();
        foreach (var node in report.Nodes)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if ((++visited & 1023) == 0) CheckBudget();
            if (node.ParentId is not int parent) continue;
            ref var children = ref CollectionsMarshal.GetValueRefOrAddDefault(index.Children, parent, out _);
            (children ??= []).Add(node);
            if (node.IsDirectory)
                CollectionsMarshal.GetValueRefOrAddDefault(index.DirectDirectories, parent, out _)++;
        }
        var sortedLists = 0;
        if (sortChildren) foreach (var children in index.Children.Values)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if ((++sortedLists & 1023) == 0) CheckBudget();
            if (sortCancellationToken.IsCancellationRequested) { index.SortingCancelled = true; break; }
            if (children.Count < 2) continue;
            // Only abort a load here: the partially sorted index is discarded.
            // Scan sorting cancellation keeps every entry and is checked between lists.
            var comparisons = 0;
            try
            {
                children.Sort((a, b) =>
                {
                    if ((++comparisons & 1023) == 0) cancellationToken.ThrowIfCancellationRequested();
                    var size = b.TotalBytes.CompareTo(a.TotalBytes);
                    return size != 0 ? size : a.Id.CompareTo(b.Id);
                });
            }
            catch (InvalidOperationException ex) when (ex.InnerException is OperationCanceledException && cancellationToken.IsCancellationRequested)
            {
                throw new OperationCanceledException(cancellationToken);
            }
        }
        cancellationToken.ThrowIfCancellationRequested();
        CheckBudget();
        return index;
    }
}
