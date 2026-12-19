namespace CloudInlet.Core.Sync;

/// <summary>A user selection with one control and one progress row. Individual
/// objects are still version checked by the connector. Only verified completions
/// advance the counter. Single-file operations retain their detailed byte events.</summary>
public sealed class CloudBatch : IDisposable
{
    private readonly object _gate = new();
    private readonly string _id, _name;
    private string _label;
    private readonly string? _root;
    private readonly Action<TransferSnapshot> _publish;
    private readonly ActivityKind _kind;
    private readonly Action<string>? _retire;
    private int _settled;
    private long _last;
    private TransferSnapshot? _row;
    public string Path { get; }
    public int Count { get; }
    public int Completed { get; private set; }
    public Exception? Failure { get; private set; }
    public CloudOperationControl Control { get; }
    private readonly CloudBatchDetails? _details;
    public string? SelectionName { get; }

    public CloudBatch(string id, string name, string? root, string path, ActivityKind kind, string label,
        int count, bool looseFiles, Action<TransferSnapshot> publish, CancellationToken token, Action<string>? retire = null,
        IEnumerable<string>? paths = null)
    {
        (_id, _name, _root, Path, _kind, _label, Count, _publish) = (id, name, root, path, kind, label, count, publish);
        SelectionName = looseFiles && count > 1 ? $"{count:N0} files" : null;
        _retire = retire;
        if (count > 1 && paths is not null) _details = new(paths);
        Control = new(token);
        Control.Changed += Changed;
    }

    private void Changed()
    {
        lock (_gate) if (_row is not null && _settled < Count) _publish(_row);
    }

    public void ReportItem(string path, string message, CloudDeletionProgress value)
    {
        _details?.Set(path, BatchItemState.Active, value);
        Report(message, value);
    }

    public void Report(string message, CloudDeletionProgress value)
    {
        lock (_gate)
        {
            if (_settled == Count || Control.IsClosed) return;
            if (Count > 1)
            {
                if (_row is not null && Completed != Count &&
                    System.Diagnostics.Stopwatch.GetElapsedTime(_last) < TimeSpan.FromMilliseconds(150)) return;
                _last = System.Diagnostics.Stopwatch.GetTimestamp();
                message = _label;
                value = new(CloudDeletionStage.Checking, VersionsDeleted: Completed, TotalVersions: Count);
            }
            _row = CloudDeletion.Item(_id, _name, _root, Path, message, value) with
            {
                Kind = _kind, Control = Control, SelectionName = SelectionName, Details = _details
            };
            _publish(_row);
        }
    }

    // A mounted move verifies the entire tree before retiring its originals.
    // Each phase has its own count and uses the same control and operation ID.
    public void BeginPhase(string label)
    {
        lock (_gate)
        {
            _label = label;
            _details?.Reset();
            _row = null;
            Completed = _settled = 0;
            Report(label, new(CloudDeletionStage.RemovingOriginal));
        }
    }

    private void Complete(Exception? error)
    {
        lock (_gate)
        {
            if (error is not null) Failure ??= error;
            else Completed++;
            if (Count > 1 && (_details is not null || Completed == Count))
                Report(_label, new(CloudDeletionStage.Checking));
            if (++_settled == Count) _retire?.Invoke(_id);
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            Control.Dispose();
            _details?.StopUnfinished();
        }
    }

    // Interleave independent folders rather than letting the first large tree
    // occupy the entire queue. There is one worker limit across all selections.
    private static async IAsyncEnumerable<T> FairOrder<T>(IEnumerable<T> items, Func<T, CloudBatch> batch,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken token)
    {
        var queues = new Queue<Queue<T>>(items.GroupBy(batch).Select(group => new Queue<T>(group)));
        int paused = 0;
        while (queues.TryDequeue(out var queue))
        {
            token.ThrowIfCancellationRequested();
            var control = batch(queue.Peek()).Control;
            if (control.IsPaused && !control.IsStopping)
            {
                // A paused folder must not take all the remaining worker slots.
                queues.Enqueue(queue);
                if (++paused >= queues.Count)
                {
                    paused = 0;
                    await Task.Delay(100, token).ConfigureAwait(false);
                }
                continue;
            }
            paused = 0;
            yield return queue.Dequeue();
            if (queue.Count != 0) queues.Enqueue(queue);
        }
    }

    public static async Task RunAsync<T>(IEnumerable<T> items, int workers, Func<T, CloudBatch> batch,
        Func<T, CloudBatch, CancellationToken, Task> execute, Action<T, Exception?> settled, CancellationToken token,
        Func<T, string>? path = null)
    {
        var options = new ParallelOptions { MaxDegreeOfParallelism = Math.Clamp(workers, 1, 16), CancellationToken = token };
        var gate = new object();
        Exception? offline = null;
        await Parallel.ForEachAsync(FairOrder(items, batch, token), options, async (item, ct) =>
        {
            var group = batch(item);
            var name = path?.Invoke(item);
            Exception? error = Volatile.Read(ref offline);
            if (error is null && !group.Control.IsStopping)
            {
                try
                {
                    await group.Control.WaitAsync(ct).ConfigureAwait(false);
                    group.Control.Token.ThrowIfCancellationRequested();
                    if (name is not null && group._details is { } details)
                    {
                        details.Set(name, BatchItemState.Active);
                        group.Report(group._label, new(CloudDeletionStage.Checking));
                    }
                    await execute(item, group, group.Control.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception failure)
                {
                    error = failure;
                    if (failure is HttpRequestException { StatusCode: null } or TimeoutException ||
                        failure is HttpRequestException { StatusCode: { } code } && (int)code is 408 or 429 or >= 500)
                        Interlocked.CompareExchange(ref offline, failure, null);
                }
            }
            else if (error is null) error = new OperationCanceledException(group.Control.Token);
            // Never update the manifest or a shared inventory concurrently.
            lock (gate) settled(item, error);
            if (name is not null) group._details?.Set(name, error is null ? BatchItemState.Completed :
                group.Control.IsStopping ? BatchItemState.Stopped : BatchItemState.Failed);
            group.Complete(error);
        }).ConfigureAwait(false);
    }
}
