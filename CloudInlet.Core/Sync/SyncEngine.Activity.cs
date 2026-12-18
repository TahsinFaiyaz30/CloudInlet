using System.Collections.Concurrent;

namespace CloudInlet.Core.Sync;

public sealed partial class SyncEngine
{
    private sealed record RetryAction(Guid Id, string Message, bool Requested = false);
    private readonly ConcurrentDictionary<string, RetryAction> _retryActions = new(StringComparer.OrdinalIgnoreCase);

    public Guid? PendingReviewId { get { lock (_stateGate) return _reviewId; } }
    // A detached local-copy prompt must never approve an outbound deletion
    // or an incoming replacement. Mixed decisions use the full review flow.
    public Guid? PendingLocalCopyDecision
    {
        get
        {
            lock (_stateGate)
                return _approvedDeletionReview is null && _localDeletions.Count > 0 &&
                    _pendingDeletionReview?.Count == _localDeletions.Count ? _reviewId : null;
        }
    }
    public IEnumerable<Guid> PendingRetryIds => _retryActions.Values.Select(item => item.Id);

    public bool Retry(Guid id)
    {
        // The row only identifies a live operation. Never use a log entry as a
        // filesystem path, a provider command or an approval.
        if (_paused || _lifetime.IsCancellationRequested) return false;
        foreach (var (path, issue) in _retryActions)
        {
            if (issue.Id != id || issue.Requested || !_retryActions.TryUpdate(path, issue with { Requested = true }, issue)) continue;
            if (_stopped.ContainsKey(path))
            {
                try { _manifest.SetStopped(path, false); }
                catch
                {
                    _retryActions.TryUpdate(path, issue, issue with { Requested = true });
                    throw;
                }
                _stopped.TryRemove(path, out _);
            }
            _activity(new(DateTimeOffset.UtcNow, ActivityKind.Retrying, path, "Retry requested. Checking this item again.") { SyncActionId = id });
            Interlocked.Exchange(ref _retryRequested, 1);
            Wake();
            return true;
        }
        return false;
    }

    private void ScheduleRetry()
    {
        var seconds = Math.Min(60, 2 << Math.Min(_retryAttempts, 5));
        _retryAttempts = Math.Min(5, _retryAttempts + 1);
        _nextRetry = DateTimeOffset.UtcNow.AddSeconds(seconds);
    }

    private void ClearResolvedActions()
    {
        foreach (var path in _retryActions.Keys)
            if (!_outstanding.Contains(path) && !_deferredFolderStatus.Contains(path) && !_unrepresentableCloudKeys &&
                _localInventory?.Conflicts.Issues.ContainsKey(path) != true)
                ResolveIssue(path);
    }

    private void ResolveIssue(string path)
    {
        if (_retryActions.TryRemove(path, out _))
            _activity(new(DateTimeOffset.UtcNow, ActivityKind.Information, path, "Sync issue resolved."));
    }

    public static string ReviewPath(string version) => version[2..version.IndexOf('\0')];

    private void RecordReview(HashSet<string> versions, Guid id, bool localCopies)
    {
        var first = versions.Select(ReviewPath).Order(StringComparer.OrdinalIgnoreCase).First();
        var message = localCopies
            ? "Removed from cloud storage. Choose whether to keep the local copies on this PC."
            : versions.Count == 1
            ? "Review this change before CloudInlet applies it."
            : $"Review {versions.Count:N0} changes in this sync folder before applying them.";
        _activity(new(DateTimeOffset.UtcNow, ActivityKind.Review, first, message) { SyncActionId = id });
    }

    private void RecordWaiting(string path) =>
        Record(ActivityKind.Waiting, path, "Another app is using this file. CloudInlet will retry automatically.");

    private void Record(ActivityKind kind, string path, string message, long bytes = 0, string? selectionName = null)
    {
        Guid? id = null;
        if (kind is ActivityKind.Error or ActivityKind.Waiting)
        {
            if (_retryActions.TryGetValue(path, out var active) && !active.Requested && active.Message == message) return;
            var action = new RetryAction(active?.Id ?? Guid.NewGuid(), message);
            _retryActions[path] = action;
            id = action.Id;
            if (message == StoppedMessage) kind = ActivityKind.Cancelled;
        }
        else if (kind is ActivityKind.Move or ActivityKind.Copy or ActivityKind.Restore or ActivityKind.Delete or ActivityKind.Download or ActivityKind.Upload ||
                 kind == ActivityKind.Information && path.Length > 0)
            _retryActions.TryRemove(path, out _);
        _activity(new(DateTimeOffset.UtcNow, kind, path, message, bytes) { SyncActionId = id, SelectionName = selectionName });
    }
}
