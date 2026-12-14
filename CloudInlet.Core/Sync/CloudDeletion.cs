namespace CloudInlet.Core.Sync;

/// <summary>Present the same provider receipts for a sync root and an Explorer drive.
/// A late callback after failure or cancellation cannot resurrect the operation.</summary>
public static class CloudDeletion
{
    public static async Task RunAsync(ICloudStore store, string bucket, CloudObject file, bool permanent,
        string path, Action<string, CloudDeletionProgress> report, CancellationToken token)
    {
        var progress = new DeletionReporter(value =>
        {
            var action = value.Stage switch
            {
                CloudDeletionStage.CopyingToTrash => "Copying to cloud Trash",
                CloudDeletionStage.VerifyingTrash => "Verifying the Trash copy",
                CloudDeletionStage.RemovingOriginal => "Removing the cloud original",
                CloudDeletionStage.DeletingVersions => "Deleting cloud versions",
                _ => permanent ? "Checking cloud versions" : "Moving to cloud Trash"
            };
            report($"{action} · {path}", value);
        });
        progress.Report(new(CloudDeletionStage.Checking));
        try
        {
            await store.DeleteReviewedAsync(bucket, file, permanent, progress, token).ConfigureAwait(false);
        }
        finally { progress.Close(); }
    }

    private sealed class DeletionReporter(Action<CloudDeletionProgress> report) : IProgress<CloudDeletionProgress>
    {
        private readonly object _gate = new();
        private bool _closed;
        public void Report(CloudDeletionProgress value) { lock (_gate) if (!_closed) report(value); }
        public void Close() { lock (_gate) _closed = true; }
    }
}
