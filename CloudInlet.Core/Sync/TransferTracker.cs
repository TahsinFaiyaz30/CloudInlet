using System.Diagnostics;

namespace CloudInlet.Core.Sync;

/// <summary>Per-root transfer state. Only a bounded, immutable window is published to the UI.</summary>
public sealed class TransferTracker(string rootPath, string rootName, TimeProvider? clock = null)
{
    private readonly object _gate = new();
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly Dictionary<string, TransferSnapshot> _items = new(StringComparer.OrdinalIgnoreCase);
    // A Dictionary enumerator scans its removed slots. Keep the pending window
    // independent of how many entries have already completed in a large queue.
    private readonly LinkedList<string> _waiting = new();
    private readonly Dictionary<string, LinkedListNode<string>> _positions = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _active = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, TransferSpeedMeter> _speeds = new(StringComparer.OrdinalIgnoreCase);
    private readonly TransferSpeedMeter _uploadSpeed = new(clock);
    private readonly TransferSpeedMeter _downloadSpeed = new(clock);
    private long _uploadPayload, _downloadPayload;
    private long _completedBytes;
    private long _totalBytes;
    private long _progressBytes;
    private long _lastProgress;
    private bool _paused;
    public void Reset()
    {
        lock (_gate)
        {
            _items.Clear(); _waiting.Clear(); _positions.Clear(); _active.Clear(); _speeds.Clear();
            _completedBytes = _totalBytes = _progressBytes = _lastProgress = _uploadPayload = _downloadPayload = 0;
            _uploadSpeed.Reset(0); _downloadSpeed.Reset(0); _paused = false;
        }
    }
    private string Id(string path, ActivityKind kind) => rootPath + "|" + kind + "|" + path;
    public void Queue(IEnumerable<(string Path, ActivityKind Kind, long Size)> files)
    {
        lock (_gate)
            foreach (var (path, kind, size) in files)
            {
                var id = Id(path, kind);
                if (_items.ContainsKey(id)) continue;
                _items.Add(id, new(id, rootName, path, kind, _paused ? TransferPhase.Paused : TransferPhase.Queued, 0, size) { LocalRoot = rootPath });
                _positions.Add(id, _waiting.AddLast(id));
                _totalBytes += size;
            }
    }
    private void StopWaiting(string id)
    {
        if (_positions.Remove(id, out var node)) _waiting.Remove(node);
    }
    public void Phase(string path, ActivityKind kind, TransferPhase phase)
    {
        lock (_gate)
        {
            var id = Id(path, kind);
            if (!_items.TryGetValue(id, out var item)) return;
            if (_paused) phase = TransferPhase.Paused;
            if (phase is TransferPhase.Uploading or TransferPhase.Downloading && item.Phase != phase)
            {
                if (!_speeds.TryGetValue(id, out var speed)) _speeds[id] = speed = new(_clock);
                speed.Reset(item.Bytes);
            }
            _items[id] = item with { Phase = phase };
            if (phase is TransferPhase.Queued or TransferPhase.Paused or TransferPhase.Retrying)
            {
                if (_active.Remove(id)) _positions.Add(id, _waiting.AddLast(id));
            }
            else if (_active.Add(id)) StopWaiting(id);
        }
    }
    public bool Progress(string path, ActivityKind kind, TransferProgress value)
    {
        lock (_gate)
        {
            var id = Id(path, kind);
            if (!_items.TryGetValue(id, out var item)) return false;
            _totalBytes += value.TotalBytes - item.TotalBytes;
            var bytes = Math.Clamp(value.Bytes, 0, Math.Max(0, value.TotalBytes));
            if (!_paused && _speeds.TryGetValue(id, out var speed))
            {
                if (value.IsBaseline)
                {
                    speed.Reset(bytes);
                    if (kind == ActivityKind.Upload && _uploadPayload == 0) _uploadSpeed.Reset(0);
                    else if (kind == ActivityKind.Download && _downloadPayload == 0) _downloadSpeed.Reset(0);
                }
                else speed.Sample(bytes);
                var added = value.IsBaseline ? 0 : Math.Max(0, bytes - item.Bytes);
                if (kind == ActivityKind.Upload) { _uploadPayload += added; _uploadSpeed.Sample(_uploadPayload); }
                else if (kind == ActivityKind.Download) { _downloadPayload += added; _downloadSpeed.Sample(_downloadPayload); }
            }
            _progressBytes += bytes - item.Bytes;
            _items[id] = item with { Bytes = bytes, TotalBytes = value.TotalBytes };
            var now = Stopwatch.GetTimestamp();
            if (Stopwatch.GetElapsedTime(_lastProgress, now) < TimeSpan.FromMilliseconds(250)) return false;
            _lastProgress = now;
            return true;
        }
    }
    public void Complete(string path, ActivityKind kind)
    {
        lock (_gate)
        {
            var id = Id(path, kind);
            if (_items.Remove(id, out var item)) { _completedBytes += item.TotalBytes; _progressBytes -= item.Bytes; }
            _active.Remove(id);
            StopWaiting(id);
            _speeds.Remove(id);
        }
    }
    public void Discard(string path, ActivityKind kind)
    {
        lock (_gate)
        {
            var id = Id(path, kind);
            if (_items.Remove(id, out var item)) { _totalBytes -= item.TotalBytes; _progressBytes -= item.Bytes; }
            _active.Remove(id);
            StopWaiting(id);
            _speeds.Remove(id);
        }
    }
    public bool DiscardRemovedUploads(string path, bool subtree)
    {
        lock (_gate)
        {
            if (!subtree)
            {
                if (!_items.ContainsKey(Id(path, ActivityKind.Upload))) return false;
                Discard(path, ActivityKind.Upload);
                return true;
            }
            var prefix = path.TrimEnd('/') + "/";
            var removed = _items.Values.Where(item => item.Kind == ActivityKind.Upload &&
                (item.RelativePath.Equals(path, StringComparison.OrdinalIgnoreCase) ||
                 item.RelativePath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))).ToArray();
            foreach (var item in removed) Discard(item.RelativePath, ActivityKind.Upload);
            return removed.Length != 0;
        }
    }
    public void Pause()
    {
        lock (_gate)
        {
            if (_paused) return;
            _paused = true;
            foreach (var id in _items.Keys.ToArray()) _items[id] = _items[id] with { Phase = TransferPhase.Paused };
            foreach (var id in _active) _positions.Add(id, _waiting.AddFirst(id));
            _active.Clear();
            _uploadSpeed.Reset(_uploadPayload); _downloadSpeed.Reset(_downloadPayload);
        }
    }
    public SyncSnapshot Apply(SyncSnapshot snapshot)
    {
        lock (_gate)
        {
            var active = _active.Select(id => _items[id] with
            {
                BytesPerSecond = _items[id].Phase is TransferPhase.Uploading or TransferPhase.Downloading &&
                    _speeds.TryGetValue(id, out var speed) ? speed.BytesPerSecond : 0
            }).ToArray();
            var window = active.Take(256).Concat(_waiting.Take(Math.Max(0, 256 - active.Length)).Select(id => _items[id])).ToArray();
            return snapshot with { Transfers = window, ActiveTransfers = active.Length,
                QueuedTransfers = _items.Count - active.Length,
                UploadBytesPerSecond = !_paused && active.Any(item => item.Kind == ActivityKind.Upload && item.Phase == TransferPhase.Uploading) ? _uploadSpeed.BytesPerSecond : 0,
                DownloadBytesPerSecond = !_paused && active.Any(item => item.Kind == ActivityKind.Download && item.Phase == TransferPhase.Downloading) ? _downloadSpeed.BytesPerSecond : 0,
                TransferredBytes = _completedBytes + _progressBytes, TransferTotalBytes = _totalBytes };
        }
    }
}
