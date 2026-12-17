namespace CloudInlet.Core.Sync;

/// <summary>Present the same provider receipts for a sync root and an Explorer drive.
/// A late callback after failure or cancellation cannot resurrect the operation.</summary>
public static class CloudDeletion
{
    public static TransferSnapshot Item(string id, string rootName, string? root, string path,
        string message, CloudDeletionProgress value) =>
        new(id, rootName, path.TrimEnd('/'), ActivityKind.Delete, TransferPhase.Verifying, 0, 0)
        {
            LocalRoot = root, Deletion = value,
            OperationLabel = message.EndsWith(" · " + path, StringComparison.Ordinal)
                ? message[..^(path.Length + 3)] : message
        };

    public static async Task RunAsync(ICloudStore store, string bucket, CloudObject file, bool permanent,
        string path, Action<string, CloudDeletionProgress> report, CancellationToken token, CloudOperationControl? control = null, (Guid Id, int Depth)? group = null)
    {
        var progress = new DeletionReporter(control, group, value =>
        {
            var action = value.Stage switch
            {
                CloudDeletionStage.CopyingToTrash => "Copying to cloud Trash",
                CloudDeletionStage.AwaitingConfirmation => "Waiting for copy confirmation",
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
            await progress.WaitAsync(token).ConfigureAwait(false);
            await store.DeleteReviewedAsync(bucket, file, permanent, progress, token).ConfigureAwait(false);
        }
        finally { progress.Close(); }
    }

    private sealed class DeletionReporter(CloudOperationControl? control, (Guid Id, int Depth)? group, Action<CloudDeletionProgress> report)
        : IProgress<CloudDeletionProgress>, ICloudRequestGate, ICloudTrashGroup
    {
        public Guid? GroupId => group?.Id;
        public int Depth => group?.Depth ?? 0;
        public ValueTask<IDisposable?> EnterRequestAsync(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            return control?.EnterRequestAsync(token) ?? default;
        }
        public ValueTask WaitAsync(CancellationToken token) => control?.WaitAsync(token) ?? ValueTask.CompletedTask;
        private readonly object _gate = new();
        private bool _closed;
        public void Report(CloudDeletionProgress value) { lock (_gate) if (!_closed) report(value); }
        public void Close() { lock (_gate) _closed = true; }
    }
}
