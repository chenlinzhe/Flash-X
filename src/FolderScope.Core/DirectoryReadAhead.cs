using System.Collections.Concurrent;
using System.Runtime.ExceptionServices;

namespace FolderScope.Core;

// Only the consumer updates these collections. Start the next root on this disk
// after all the previous root's batches and discovered subdirectories are consumed.
internal sealed class DirectoryQueue(int readers)
{
    internal int Readers { get; } = readers;
    internal Queue<(DirectoryInfo Folder, int Id)> Roots { get; } = new();
    internal Stack<(DirectoryInfo Folder, int Id)> Pending { get; } = new();
    internal HashSet<int> Active { get; } = [];
    internal bool HasWork => Pending.Count != 0 || Active.Count != 0 || Roots.Count != 0;
}

// Workers only enumerate. A single consumer owns node IDs, totals, previews and the detail file.
internal sealed class DirectoryReadAhead : IDisposable
{
    private const int BatchSize = 256;
    private const int FoldersPerRequest = 12;
    internal sealed class Batch
    {
        internal DirectoryQueue Source { get; private set; } = null!;
        internal DirectoryInfo Folder { get; private set; } = null!;
        internal int Id { get; private set; }
        internal List<FileSystemInfo?> Entries { get; } = [];
        internal bool Finished { get; set; }
        internal Exception? Error { get; set; }

        internal void Start(DirectoryQueue source, DirectoryInfo folder, int id)
        {
            Source = source;
            Folder = folder;
            Id = id;
            Finished = false;
            Error = null;
            Entries.Clear();
        }
    }

    // Ownership passes from a single enumerator to the consumer, then back to the pool.
    // A page never contains more than one batch per folder in a request.
    private sealed class Page
    {
        private readonly Batch?[] _batches = new Batch[FoldersPerRequest];
        private int _count;
        private int _position;
        public bool Consumed => _position == _count;
        public Batch Take() => _batches[_position++]!;
        public Batch Start(DirectoryQueue source, DirectoryInfo folder, int id)
        {
            var batch = _batches[_count++] ??= new Batch();
            batch.Start(source, folder, id);
            return batch;
        }
        public void Reset() => _position = _count = 0;
    }

    private readonly DirectoryQueue[] _queues;
    private readonly BlockingCollection<(DirectoryInfo Folder, int Id)[]>[] _requests;
    private readonly BlockingCollection<Page> _results;
    private readonly ConcurrentQueue<Page> _spare = new();
    private Page? _ready;
    private readonly CancellationTokenSource _stop;
    private readonly Task[] _workers;
    private ExceptionDispatchInfo? _failure;

    internal DirectoryReadAhead(DirectoryQueue[] queues, Func<DirectoryInfo, IEnumerable<FileSystemInfo?>> enumerate,
        CancellationToken cancellationToken)
    {
        _queues = queues;
        _stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _requests = queues.Select(_ => new BlockingCollection<(DirectoryInfo Folder, int Id)[]>()).ToArray();
        _workers = new Task[queues.Sum(queue => queue.Readers)];
        _results = new BlockingCollection<Page>(_workers.Length * 2);
        var worker = 0;
        for (var i = 0; i < queues.Length; i++)
        {
            var disk = i;
            for (var j = 0; j < queues[i].Readers; j++)
                _workers[worker++] = Task.Factory.StartNew(() => Run(disk, enumerate, _stop.Token),
                    CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        }
    }

    private void Schedule(int disk)
    {
        var source = _queues[disk];
        var pending = source.Pending;
        if (pending.Count == 0 && source.Active.Count == 0 && source.Roots.TryDequeue(out var root))
            pending.Push(root);
        var width = Math.Clamp(pending.Count / source.Readers, 1, FoldersPerRequest);
        while (source.Active.Count < source.Readers * width * 3 && pending.Count > 0)
        {
            var request = new (DirectoryInfo Folder, int Id)[Math.Min(width, pending.Count)];
            for (var i = 0; i < request.Length; i++)
            {
                request[i] = pending.Pop();
                source.Active.Add(request[i].Id);
            }
            _requests[disk].Add(request);
        }
    }

    // The returned batch is valid until the next call.
    internal Batch Next()
    {
        if (_ready is null || _ready.Consumed)
        {
            if (_ready is not null)
            {
                _ready.Reset();
                _spare.Enqueue(_ready);
            }
            for (var i = 0; i < _queues.Length; i++) Schedule(i);
            try { _ready = _results.Take(_stop.Token); }
            catch (OperationCanceledException)
            {
                Volatile.Read(ref _failure)?.Throw();
                throw;
            }
        }
        var batch = _ready.Take();
        if (batch.Finished) batch.Source.Active.Remove(batch.Id);
        return batch;
    }

    private Page GetPage() => _spare.TryDequeue(out var page) ? page : new Page();

    private void Run(int disk, Func<DirectoryInfo, IEnumerable<FileSystemInfo?>> enumerate, CancellationToken token)
    {
        try
        {
            if (OperatingSystem.IsWindows() && !Thread.CurrentThread.IsThreadPoolThread)
                Thread.CurrentThread.Priority = ThreadPriority.BelowNormal;
            foreach (var request in _requests[disk].GetConsumingEnumerable(token))
            {
                var results = GetPage();
                foreach (var (folder, id) in request)
                {
                    token.ThrowIfCancellationRequested();
                    var batch = results.Start(_queues[disk], folder, id);
                    try
                    {
                        foreach (var entry in enumerate(folder))
                        {
                            token.ThrowIfCancellationRequested();
                            batch.Entries.Add(entry);
                            if (batch.Entries.Count < BatchSize) continue;
                            _results.Add(results, token);
                            results = GetPage();
                            batch = results.Start(_queues[disk], folder, id);
                        }
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
                    {
                        // Let the scanner commit the readable prefix before handling the error.
                        batch.Error = ex;
                    }
                    batch.Finished = true;
                }
                _results.Add(results, token);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            // A failed worker cannot post a final batch. Wake the consumer and propagate the fault.
            Interlocked.CompareExchange(ref _failure, ExceptionDispatchInfo.Capture(ex), null);
            _stop.Cancel();
        }
    }

    public void Dispose()
    {
        _stop.Cancel();
        Task.WaitAll(_workers);
        _stop.Dispose();
        foreach (var requests in _requests) requests.Dispose();
        _results.Dispose();
    }
}
