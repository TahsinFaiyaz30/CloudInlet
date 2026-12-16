using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;

namespace CloudInlet.Core.Sync;

public sealed partial class SyncEngine
{
    private readonly ConcurrentDictionary<string, byte> _stopped = new(StringComparer.OrdinalIgnoreCase);
    private const string StoppedMessage = "Stopped. Choose Retry in Activity to continue syncing this item.";
    // CfHydratePlaceholder returns HRESULT_FROM_WIN32(ERROR_CLOUD_FILE_REQUEST_CANCELED)
    // to its caller even when the connector's own cancellation token is unrelated.
    private static bool NativeDownloadCancelled(Exception error) =>
        error.HResult == unchecked((int)0x8007018E) ||
        error is System.ComponentModel.Win32Exception { NativeErrorCode: 398 } ||
        error.InnerException is { } inner && NativeDownloadCancelled(inner);

    private IOException Stopped(string path)
    {
        if (_stopped.TryAdd(path, 1))
        {
            try { _manifest.SetStopped(path, true); }
            catch { _stopped.TryRemove(path, out _); throw; }
        }
        return new IOException(StoppedMessage);
    }

    private void ThrowIfStopped(string path)
    {
        if (_stopped.ContainsKey(path)) throw Stopped(path);
    }

    private async Task<CloudObject> MovePlaceholderAsync(ICloudMoveStore mover, IMovePlaceholderService native,
        AppSettings settings, SyncEntry old, string target, CancellationToken ct, bool copy = false)
    {
        var restore = old.Remote.IsTrashPlaceholder;
        var key = settings.Prefix + target;
        var path = PathRules.FullPath(settings.RootPath, target);
        var operation = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\0',
            copy ? "CloudInlet-copy-v1" : "CloudInlet-move-v1", settings.BucketId, old.Remote.Key, old.Remote.FileId, key)))).ToLowerInvariant();
        var prior = _snapshot;
        using var control = new CloudOperationControl(ct);
        control.Changed += () => SetStatus(_snapshot);
        var progress = new ControlledProgress<CloudDeletionProgress>(control, value =>
        {
            var label = value.Stage switch
            {
                CloudDeletionStage.VerifyingCopy => "Verifying the copy",
                CloudDeletionStage.RemovingOriginal => "Finishing the move",
                CloudDeletionStage.AwaitingConfirmation => "Waiting for copy confirmation",
                _ => restore ? "Restoring from cloud Trash" : copy ? "Copying in cloud storage" : "Moving in cloud storage"
            };
            SetStatus(prior with
            {
                State = ClientState.Syncing, Message = label, Deletion = value,
                DeletionItem = CloudDeletion.Item("move:" + operation, _rootName, settings.RootPath, target,
                    label, value) with { Kind = restore ? ActivityKind.Restore : copy ? ActivityKind.Copy : ActivityKind.Move, Control = control }
            });
        });
        try
        {
            progress.Report(new(CloudDeletionStage.Checking, TotalBytes: old.Remote.Size));
            await control.WaitAsync(ct);
            var destination = await mover.CopyForMoveAsync(settings.BucketId, old.Remote, key, operation, progress, control.Token);
            if (destination.Key != key || destination.Action != "upload" || destination.IsTrashPlaceholder ||
                destination.Size != old.Remote.Size || string.IsNullOrWhiteSpace(destination.FileId) ||
                !string.IsNullOrEmpty(old.Remote.Sha1) && !string.Equals(old.Remote.Sha1, destination.Sha1, StringComparison.OrdinalIgnoreCase))
                throw new IOException("The cloud copy did not match. The original was kept.");
            await control.WaitAsync(ct);
            if (!copy)
            {
                progress.Report(new(CloudDeletionStage.RemovingOriginal, destination.Size, destination.Size));
                await control.WaitAsync(ct);
            }
            using var commit = await control.EnterRequestAsync(ct);
            var identity = native.ReadMoveIdentity(path);
            if (identity?.FileId != old.Remote.FileId || identity.Key != old.Remote.Key ||
                identity.IsTrashPlaceholder != restore ||
                (!restore && !copy && !IsAbsent(PathRules.FullPath(settings.RootPath, old.RelativePath))) ||
                File.GetLastWriteTimeUtc(path) != old.LocalWriteUtc.UtcDateTime)
                throw new IOException("The file changed during the move. The original was kept.");
            if (!copy) await mover.FinishMoveAsync(settings.BucketId, old.Remote, destination, operation, control.Token);
            // Once storage has committed the move, finish the local bookkeeping even if Stop was pressed.
            await native.RebindMovedFileAsync(path, old.Remote, destination, ct);
            RememberFile(new(target, destination, old.LocalSize, old.LocalWriteUtc));
            if (restore) _refreshTrash = true;
            else if (!copy)
            {
                _manifest.Remove(old.RelativePath);
                _cloudIndex?.TryRemove(old.Remote.Key, out _);
                _inventoryWrites.Add(old.RelativePath);
            }
            _inventoryWrites.Add(target);
            Record(restore ? ActivityKind.Restore : copy ? ActivityKind.Copy : ActivityKind.Move, target,
                restore ? "Restored from cloud Trash." : copy ? "Copied in cloud storage." : "Moved in cloud storage.", destination.Size);
            return destination;
        }
        catch (OperationCanceledException) when (control.IsStopping && !ct.IsCancellationRequested)
        { throw Stopped(target); }
        finally { SetStatus(prior); }
    }
}
