using System.Runtime.CompilerServices;

namespace CloudInlet.Core.Sync;

public sealed partial class SyncEngine
{
    private long _trashDue = long.MaxValue;

    private static string TrashScope(AppSettings settings) => Digest(new
    {
        settings.AccountId, settings.BucketId, settings.RootPath, settings.Prefix,
        Key = settings.AccountId.Length == 0 ? settings.KeyId : null
    });

    private static bool TrashNetworkError(Exception error) =>
        error is TimeoutException or HttpRequestException { StatusCode: null } ||
        error is HttpRequestException { StatusCode: { } code } && ((int)code is 408 or 429 or >= 500);

    private void RequestTrashRefresh()
    {
        _refreshTrash = true;
        Wake();
    }

    private void ScheduleTrashRetry() =>
        Interlocked.CompareExchange(ref _trashDue, DateTime.UtcNow.AddSeconds(20).Ticks, long.MaxValue);

    private void QueueTrashRequest(AppSettings settings, string path, CloudObject item)
    {
        if (TrashScope(settings) != TrashScope(_settings)) throw new IOException("The backup location changed.");
        _manifest.SetTrashRequest(TrashScope(settings), path, item, true);
        Interlocked.Exchange(ref _trashDue, 0);
        _activity(new(DateTimeOffset.UtcNow, ActivityKind.Waiting, path,
            "Cloud Trash deletion queued. CloudInlet will remove this exact version when connected."));
        Wake();
    }

    // Called under the normal sync gate. A failed permission or version
    // check ends the request and restores the provider view. Never retarget.
    private async Task ReplayTrashRequestsAsync(AppSettings settings, CancellationToken token)
    {
        Interlocked.Exchange(ref _trashDue, long.MaxValue);
        var scope = TrashScope(settings);
        var pending = _manifest.TrashRequests(scope);
        // Keep a retry scheduled until every receipt is committed, even if
        // a checkpoint write fails or a sync cycle is cancelled mid-batch.
        if (pending.Count > 0) ScheduleTrashRetry();
        foreach (var (path, file) in pending)
        {
            try
            {
                token.ThrowIfCancellationRequested();
                if (TrashScope(_settings) != scope) return;
                await _cloud.PurgeTrashItemAsync(settings.BucketId, settings.Prefix, file, token).ConfigureAwait(false);
                Record(ActivityKind.Delete, path, "Permanently deleted this version from cloud Trash.");
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                ScheduleTrashRetry();
                throw;
            }
            catch (Exception error) when (TrashNetworkError(error))
            {
                ScheduleTrashRetry();
                return;
            }
            catch (Exception error)
            {
                _activity(new(DateTimeOffset.UtcNow, ActivityKind.Error, path,
                    "Cloud Trash deletion was not confirmed. " + error.Message));
            }
            _manifest.SetTrashRequest(scope, path, file, false);
            _refreshTrash = true;
        }
        if (pending.Count > 0)
        {
            var due = Interlocked.Read(ref _trashDue);
            if (due != 0) Interlocked.CompareExchange(ref _trashDue, long.MaxValue, due);
        }
    }

    private async IAsyncEnumerable<(string Path, CloudObject File)> VisibleTrashAsync(
        IAsyncEnumerable<(string Path, CloudObject File)> items, AppSettings settings,
        [EnumeratorCancellation] CancellationToken token)
    {
        var pending = _manifest.TrashRequests(TrashScope(settings))
            .Select(r => (r.File.Key, r.File.FileId)).ToHashSet();
        await foreach (var row in items.WithCancellation(token))
            if (!pending.Contains((row.File.Key, row.File.FileId))) yield return row;
    }
}
