namespace CloudInlet.Core.Sync;

public enum BatchItemState { Active, Failed, Queued, Completed, Stopped }

public sealed record BatchItem(string Path, BatchItemState State, CloudDeletionProgress? Progress = null)
{
    public bool Folder => Path.EndsWith('/');
    public string Stage => State != BatchItemState.Active ? State.ToString() : Progress?.Stage switch
    {
        CloudDeletionStage.CopyingInStorage or CloudDeletionStage.CopyingToTrash => "Copying",
        CloudDeletionStage.VerifyingTrash or CloudDeletionStage.VerifyingCopy => "Verifying",
        CloudDeletionStage.RemovingOriginal => "Removing original",
        CloudDeletionStage.DeletingVersions => "Deleting versions",
        CloudDeletionStage.AwaitingConfirmation => "Waiting for confirmation",
        _ => "Checking"
    };
}

public sealed record BatchPage(BatchItem[] Rows, int Offset, int Matches, int Active, int Completed, int Failed, int Stopped);

// The worker owns one index per selection. UI snapshots carry a reference, never a
// copy of the queue. Only an open details pane pays for searching individual names.
public sealed class CloudBatchDetails
{
    private readonly object _gate = new();
    private readonly Dictionary<string, int> _index = new(StringComparer.Ordinal);
    private readonly BatchItem[] _rows;
    private readonly HashSet<int> _active = [];
    private readonly int[] _counts = new int[Enum.GetValues<BatchItemState>().Length];
    private long _revision;
    public int Count => _rows.Length;
    public long Revision => Interlocked.Read(ref _revision);

    internal CloudBatchDetails(IEnumerable<string> paths)
    {
        _rows = paths.Select(p => new BatchItem(p, BatchItemState.Queued)).ToArray();
        for (var i = 0; i < _rows.Length; i++) _index.Add(_rows[i].Path, i);
        _counts[(int)BatchItemState.Queued] = Count;
    }

    internal void Set(string path, BatchItemState state, CloudDeletionProgress? progress = null)
    {
        lock (_gate)
        {
            var i = _index[path];
            var prior = _rows[i];
            if (prior.State is BatchItemState.Completed or BatchItemState.Failed or BatchItemState.Stopped) return;
            if (state == prior.State && progress == prior.Progress) return;
            if (state != prior.State)
            {
                if (state == BatchItemState.Active) _active.Add(i);
                else _active.Remove(i);
                _counts[(int)prior.State]--;
                _counts[(int)state]++;
            }
            _rows[i] = new(path, state, progress);
            Interlocked.Increment(ref _revision);
        }
    }

    internal void Reset()
    {
        lock (_gate)
        {
            Array.Clear(_counts);
            _active.Clear();
            _counts[(int)BatchItemState.Queued] = Count;
            for (int i = 0; i < Count; i++) _rows[i] = new(_rows[i].Path, BatchItemState.Queued);
            Interlocked.Increment(ref _revision);
        }
    }

    internal void StopUnfinished()
    {
        lock (_gate)
        {
            int remaining = _active.Count + _counts[(int)BatchItemState.Queued];
            if (remaining == 0) return;
            for (int i = 0; i < _rows.Length; i++)
                if (_rows[i].State is BatchItemState.Queued or BatchItemState.Active)
                    _rows[i] = new(_rows[i].Path, BatchItemState.Stopped);
            _active.Clear();
            _counts[(int)BatchItemState.Queued] = _counts[(int)BatchItemState.Active] = 0;
            _counts[(int)BatchItemState.Stopped] += remaining;
            Interlocked.Increment(ref _revision);
        }
    }

    public BatchItem[] ActiveItems()
    {
        lock (_gate) return _active.Select(i => _rows[i]).ToArray();
    }

    public BatchPage Read(string search = "", BatchItemState? state = null, int offset = 0, int size = 30)
    {
        size = Math.Clamp(size, 1, 100);
        search = search.Trim();
        BatchItem[] rows;
        int active, completed, failed, stopped;
        lock (_gate)
        {
            active = _active.Count;
            completed = _counts[(int)BatchItemState.Completed];
            failed = _counts[(int)BatchItemState.Failed];
            stopped = _counts[(int)BatchItemState.Stopped];
            // The default view is bounded by the worker count. Search off the lock
            // so a large selection cannot block a connector callback.
            if (state is null && search.Length == 0)
            {
                var first = Math.Clamp(offset, 0, Math.Max(0, (Count - 1) / size * size));
                return new(_rows[first..Math.Min(Count, first + size)], first, Count, active, completed, failed, stopped);
            }
            rows = state == BatchItemState.Active ? _active.Select(i => _rows[i]).ToArray() : (BatchItem[])_rows.Clone();
        }
        if (state is not null && state != BatchItemState.Active || search.Length != 0)
            rows = rows.Where(row => (state is null || row.State == state) &&
                row.Path.Contains(search, StringComparison.OrdinalIgnoreCase)).ToArray();
        var start = Math.Clamp(offset, 0, Math.Max(0, (rows.Length - 1) / size * size));
        return new(rows[start..Math.Min(rows.Length, start + size)], start, rows.Length, active, completed, failed, stopped);
    }
}
