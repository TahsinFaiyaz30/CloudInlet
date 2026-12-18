using System.Security.Cryptography;
using CloudInlet.Connectors;
using CloudInlet.Core;
using CloudInlet.Core.Sync;
using CloudInlet.Core.Transfers;

namespace CloudInlet.Windows.Drives;

internal sealed partial class ConnectorDrive
{
    internal Action<Guid, SyncSnapshot?>? DeletionChanged { get; init; }
    internal Action<ActivityEvent>? DeletionFinished { get; init; }

    internal const ConnectorCapabilities WriteCapabilities = ConnectorCapabilities.Write | ConnectorCapabilities.Verify;
    internal bool Writable => capabilities.HasFlag(WriteCapabilities);
    internal bool CanDelete => Writable && capabilities.HasFlag(ConnectorCapabilities.DeleteExactVersion);

    internal async Task<TransferEntry?> FindAsync(string path, CancellationToken ct)
    {
        if (path.Length == 0) return Root;
        if (!Visible(path)) throw new UnauthorizedAccessException();
        var item = Root;
        foreach (var part in path.Split('/'))
        {
            if (!item.IsFolder) return null;
            var children = await ListAsync(item, ct).ConfigureAwait(false);
            item = children.FirstOrDefault(x => Name(x.RelativePath).Equals(part, StringComparison.OrdinalIgnoreCase));
            if (item is null) return null;
        }
        return item;
    }

    internal static string Name(string path) => path[(path.LastIndexOf('/') + 1)..];
    private static string Parent(string path) => path[..Math.Max(0, path.LastIndexOf('/'))];
    private static string OperationId() => Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();

    private async Task<string> TargetAsync(string path, CancellationToken ct)
    {
        if (!Writable || !Visible(path)) throw new UnauthorizedAccessException();
        if (await FindAsync(Parent(path), ct).ConfigureAwait(false) is not { IsFolder: true } folder)
            throw new DirectoryNotFoundException();
        return folder == Root ? Name(path) : folder.RelativePath + "/" + Name(path);
    }

    internal async Task<TransferReceipt> PutAsync(string path, TransferEntry? prior, Stream input, long length, bool folder, CancellationToken ct)
    {
        var target = await TargetAsync(path, ct).ConfigureAwait(false);
        if (prior is not null && (folder || prior.IsFolder)) throw new TransferConflictException("The destination already exists.");
        using var upload = await DriveUpload.PrepareAsync(target, folder, input, length, ct).ConfigureAwait(false);
        using var operation = new DriveOperation(this, target, ActivityKind.Upload, length, ct);
        var receipt = await CopyAndVerifyAsync(upload, target, prior, operation.Control.Token, operation.Progress).ConfigureAwait(false);
        operation.Finish();
        return receipt;
    }

    private async Task<TransferReceipt> CopyAndVerifyAsync(ITransferSourceFile file, string path, TransferEntry? prior, CancellationToken ct, IProgress<TransferProgress> progress)
    {
        if (prior is not null)
        {
            if (prior.IsFolder || file.Entry.IsFolder || !prior.RelativePath.Equals(path, StringComparison.OrdinalIgnoreCase))
                throw new TransferConflictException("The destination already exists.");
            var current = await FindAsync(prior.RelativePath, ct).ConfigureAwait(false);
            if (current?.Id != prior.Id || current.Version != prior.Version)
                throw new TransferSourceChangedException("The destination changed during the copy.");
            path = prior.RelativePath;
        }
        // Providers may memoize folder IDs during an upload. Never reuse that
        // cache after Explorer has moved or recreated a directory.
        var destination = openDestination?.Invoke() ?? source;
        if (destination.Location != source.Location) throw new IOException("The selected cloud location changed.");
        var request = new TransferUploadRequest(OperationId(), path,
            prior is null ? TransferConflictPolicy.Fail : TransferConflictPolicy.Replace);
        TransferCheckpoint? pending = null;
        TransferReceipt receipt;
        try
        {
            receipt = await destination.UploadAsync(request, file, null, (checkpoint, _) =>
            {
                pending = checkpoint;
                return Task.CompletedTask;
            }, progress, ct).ConfigureAwait(false);
        }
        catch (Exception error) when (pending is not null && !ct.IsCancellationRequested &&
            error is IOException or HttpRequestException && error is not (TransferConflictException or TransferSourceChangedException))
        {
            // A lost acknowledgement must never cause a blind second write.
            var found = await destination.ReconcileAsync(request, file, pending, ct).ConfigureAwait(false);
            if (found is null) throw;
            receipt = found;
        }
        if (receipt.RelativePath.TrimEnd('/') != path || receipt.OperationId != request.OperationId ||
            receipt.Size != file.Entry.Size) throw new IOException("The connector returned a different destination.");
        return await destination.VerifyReceiptAsync(receipt, file, ct).ConfigureAwait(false);
    }

    private async Task<List<TransferEntry>> ReviewAsync(TransferEntry start, CancellationToken ct)
    {
        if (start == Root || !Visible(start.RelativePath)) throw new UnauthorizedAccessException();
        var tree = new List<TransferEntry> { start };
        for (int i = 0; i < tree.Count; i++)
        {
            var item = tree[i];
            if (!item.IsFolder) continue;
            if (objects is not null)
            {
                // Directory listings can include synthetic prefixes. Save only a real,
                // empty directory marker as a candidate for a later exact removal.
                var key = objects.Prefix + item.RelativePath + "/";
                var marker = await objects.Store.GetCurrentObjectAsync(objects.Container, key, ct).ConfigureAwait(false);
                if (marker is not null && (marker.Key != key || marker.Size != 0 || marker.FileId.Length == 0))
                    throw new TransferConflictException("Another object uses this folder name.");
                tree[i] = item with { Id = marker?.FileId ?? "", Version = marker?.FileId ?? "",
                    ModifiedUtc = marker?.ModifiedUtc ?? item.ModifiedUtc, Sha1 = marker?.Sha1 };
            }
            tree.AddRange(await ListAsync(item, ct, strict: true).ConfigureAwait(false));
        }
        return tree;
    }

    internal async Task DeleteAsync(TransferEntry entry, CancellationToken ct)
    {
        RequireRemoval(entry);
        if (objects is not null && entry.IsFolder)
        {
            await StartTreeAsync(entry, null, ActivityKind.Delete, ct).ConfigureAwait(false);
            return;
        }
        var reviewed = await ReviewAsync(entry, ct).ConfigureAwait(false);
        await RemoveReviewedAsync(reviewed, false, ct).ConfigureAwait(false);
    }

    private void RequireRemoval(TransferEntry entry)
    {
        if (!CanDelete || entry == Root || entry.IsFolder && source is not ITransferFolderCleanup && objects is null)
            throw new UnauthorizedAccessException();
    }

    private async Task RemoveReviewedAsync(List<TransferEntry> tree, bool moved, CancellationToken ct, CloudOperationControl? operation = null)
    {
        bool permanent = !moved && permanentDelete?.Invoke() == true;
        for (int i = tree.Count - 1; i >= 0; i--)
        {
            if (operation is not null) await operation.WaitAsync(ct).ConfigureAwait(false);
            var entry = tree[i];
            ct.ThrowIfCancellationRequested();
            if (objects is not null)
            {
                var key = objects.Prefix + entry.RelativePath + (entry.IsFolder ? "/" : "");
                if (entry.IsFolder && (await ListAsync(entry, ct, strict: true).ConfigureAwait(false)).Count != 0)
                    throw new TransferConflictException("The folder is no longer empty.");
                var current = await objects.Store.GetCurrentObjectAsync(objects.Container, key, ct).ConfigureAwait(false);
                if (entry.IsFolder && current is null && entry.Id.Length == 0) continue;
                if (current is null || current.Key != key || current.FileId != entry.Id || current.Size != entry.Size)
                    throw new TransferSourceChangedException("Cloud storage changed. Refresh the drive and try again.");
                if (moved) await source.DeleteSourceAsync(entry, ct).ConfigureAwait(false);
                else
                {
                    var id = Guid.NewGuid();
                    using var control = new CloudOperationControl(ct);
                    try
                    {
                        await CloudDeletion.RunAsync(objects.Store, objects.Container, current, permanent,
                            entry.RelativePath, (message, value) => DeletionChanged?.Invoke(id,
                                new(ClientState.Syncing, message)
                                {
                                    Deletion = value,
                                    DeletionItem = CloudDeletion.Item("drive:" + id, Label, null, entry.RelativePath, message, value) with { Control = control }
                                }), control.Token, control).ConfigureAwait(false);
                    }
                    catch
                    {
                        DeletionFinished?.Invoke(new(DateTimeOffset.UtcNow, control.IsStopping ? ActivityKind.Cancelled : ActivityKind.Error,
                            entry.RelativePath, control.IsStopping ? "Deletion stopped. Refresh to check what finished." : "Drive deletion was not confirmed."));
                        throw;
                    }
                    finally { DeletionChanged?.Invoke(id, null); }
                    DeletionFinished?.Invoke(new(DateTimeOffset.UtcNow, ActivityKind.Delete, entry.RelativePath,
                        permanent ? "Permanently deleted the reviewed cloud versions." :
                        objects.Store.ListTrashAsync(objects.Container, objects.Prefix, CancellationToken.None) is not null
                            ? "Moved to cloud Trash." : "Removed from cloud files."));
                }
            }
            else if (!entry.IsFolder) await source.DeleteSourceAsync(entry, ct).ConfigureAwait(false);
            else if (source is not ITransferFolderCleanup cleanup ||
                !await cleanup.RemoveMovedFolderAsync(entry, ct).ConfigureAwait(false))
                throw new TransferConflictException("The source folder changed or could not be removed safely.");
        }
    }

    internal async Task TransferAsync(TransferEntry entry, string target, TransferEntry? prior, bool move, CancellationToken ct, string? resumeId = null)
    {
        if (move) RequireRemoval(entry);
        target = await TargetAsync(target, ct).ConfigureAwait(false);
        if (entry == Root || entry.RelativePath.Equals(target, StringComparison.OrdinalIgnoreCase) ||
            target.StartsWith(entry.RelativePath + "/", StringComparison.OrdinalIgnoreCase) ||
            entry.RelativePath.StartsWith(target + "/", StringComparison.OrdinalIgnoreCase))
            throw new TransferConflictException("The destination overlaps the source.");
        if (entry.IsFolder && prior is null && objects?.Store is ICloudMoveStore)
        {
            await StartTreeAsync(entry, target, move ? ActivityKind.Move : ActivityKind.Copy, ct).ConfigureAwait(false);
            return;
        }
        using var operation = new DriveOperation(this, target, move ? ActivityKind.Move : ActivityKind.Copy, entry.Size, ct);
        await TransferCoreAsync(entry, target, prior, move, operation, operation.Control.Token, resumeId).ConfigureAwait(false);
        operation.Finish();
    }

    private async Task TransferCoreAsync(TransferEntry entry, string target, TransferEntry? prior, bool move, DriveOperation operation, CancellationToken ct, string? resumeId)
    {
        await operation.Control.WaitAsync(ct);
        if (prior is null && !entry.IsFolder && objects?.Store is ICloudMoveStore storage)
        {
            var key = objects.Prefix + entry.RelativePath;
            var current = await objects.Store.GetCurrentObjectAsync(objects.Container, key, ct).ConfigureAwait(false);
            if (current is null || current.Key != key || current.FileId != entry.Id || current.Size != entry.Size)
                throw new TransferSourceChangedException("The original file changed.");
            if (resumeId is null && File.Exists(WorkPath))
                throw new IOException("A previous drive transfer is still pending.");
            var id = resumeId ?? (move ? Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(
                string.Join('\0', "CloudInlet-drive-move-v1", objects.Container, key, current.FileId, objects.Prefix + target)))).ToLowerInvariant()
                : OperationId());
            await CopyInStorageAsync(storage, new(entry, target, move, id), current, operation, ct).ConfigureAwait(false);
            return;
        }
        if (move && prior is null && source is IConnectorDriveMove mover)
        {
            var parent = await FindAsync(Parent(target), ct).ConfigureAwait(false) ?? throw new DirectoryNotFoundException();
            await mover.MoveWithinDriveAsync(entry, parent == Root ? null : parent, target, operation.Control, ct).ConfigureAwait(false);
            return;
        }
        if (prior is null && source is IWebOrganizeEndpoint native &&
            (move ? native.CanWebMove : native.CanWebCopy) && Name(entry.RelativePath) == Name(target))
        {
            var parent = await FindAsync(Parent(target), ct).ConfigureAwait(false) ?? throw new DirectoryNotFoundException();
            var job = new WebOrganizeItem(OperationId(), move ? TransferOperation.Move : TransferOperation.Copy,
                entry, parent == Root ? null : new WebEditFolder(parent.RelativePath, parent.Id), target);
            string? checkpoint = null;
            try { await native.OrganizeAsync(job, false, null, Save, ct).ConfigureAwait(false); }
            catch (HttpRequestException) when (checkpoint is not null && !ct.IsCancellationRequested)
            {
                await native.OrganizeAsync(job, true, checkpoint, Save, ct).ConfigureAwait(false);
            }
            return;
            Task Save(string value) { checkpoint = value; return Task.CompletedTask; }
        }
        var tree = await ReviewAsync(entry, ct).ConfigureAwait(false);
        foreach (var item in tree)
        {
            await operation.Control.WaitAsync(ct);
            var path = target + item.RelativePath[entry.RelativePath.Length..];
            if (item.IsFolder)
            {
                using var folder = DriveUpload.Folder(path);
                await CopyAndVerifyAsync(folder, path, prior, ct, operation.Progress).ConfigureAwait(false);
            }
            else
            {
                var file = source.OpenSource(item);
                if (file.Entry != item) throw new TransferSourceChangedException("The source changed.");
                await CopyAndVerifyAsync(file, path, prior, ct, operation.Progress).ConfigureAwait(false);
            }
        }
        // Never remove a single source until every destination has verified.
        if (move) await RemoveReviewedAsync(tree, true, ct, operation.Control).ConfigureAwait(false);
    }

    private sealed class DriveOperation : IDisposable
    {
        private readonly ConnectorDrive _owner;
        private readonly Guid _id = Guid.NewGuid();
        private TransferSnapshot _row;
        private bool _finished;
        public CloudOperationControl Control { get; }
        public IProgress<TransferProgress> Progress { get; }

        internal DriveOperation(ConnectorDrive owner, string target, ActivityKind kind, long size, CancellationToken token)
        {
            _owner = owner;
            Control = new(token);
            var label = kind switch { ActivityKind.Move => "Moving in storage", ActivityKind.Copy => "Copying in storage", _ => "Uploading" };
            _row = new("drive:" + _id, owner.Label, target, kind, TransferPhase.Uploading, 0, size)
                { OperationLabel = label, Control = Control };
            Progress = new ControlledProgress<TransferProgress>(Control, p =>
            {
                _row = _row with { Bytes = p.Bytes, TotalBytes = p.TotalBytes };
                Publish();
            });
            Control.Changed += Publish;
            Publish();
        }

        private void Publish() => _owner.DeletionChanged?.Invoke(_id, new(ClientState.Syncing, _row.OperationLabel!)
            { Transfers = [_row], ActiveTransfers = 1 });
        public void Verify()
        {
            _row = _row with { Phase = TransferPhase.Verifying, OperationLabel = "Finishing the move" };
            Publish();
        }
        public void Finish() => _finished = true;
        public void Dispose()
        {
            Control.Dispose();
            _owner.DeletionChanged?.Invoke(_id, null);
            if (!_finished && _owner.Shutdown.IsCancellationRequested && !Control.CancelledByUser) return;
            var result = _finished ? _row.Kind : Control.IsStopping ? ActivityKind.Cancelled : ActivityKind.Error;
            _owner.DeletionFinished?.Invoke(new(DateTimeOffset.UtcNow, result,
                _row.RelativePath, _finished ? "Cloud drive operation completed." : Control.IsStopping ?
                "Stopped. Check the destination before trying again." : "The drive operation could not be confirmed. Refresh the folder and try again."));
        }
    }
}
