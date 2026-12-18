namespace CloudInlet.Core.B2;

public sealed partial class B2CloudStore
{
    private void ValidateMove(string bucket, CloudObject source, string destination, string operationId)
    {
        if (source.Key == destination || source.Action != "upload" ||
            string.IsNullOrEmpty(source.FileId) || operationId.Length != 64 || !operationId.All(Uri.IsHexDigit))
            throw new InvalidDataException("A move requires an immutable file and a distinct destination.");
        var marker = source.Key.EndsWith('/');
        if (marker != destination.EndsWith('/') || marker && (source.Size != 0 || source.IsTrashPlaceholder))
            throw new InvalidDataException("A folder marker must remain a folder.");
        if (source.IsTrashPlaceholder && _syncTrash is null)
            throw new IOException("Restore the file through its connected backup.");
        if (_syncTrash is { } scope)
        {
            var trash = IsTrashKey(scope, source.Key);
            if (scope.Bucket != bucket || trash != source.IsTrashPlaceholder ||
                (!trash && !source.Key.StartsWith(scope.Prefix, StringComparison.Ordinal)) ||
                !destination.StartsWith(scope.Prefix, StringComparison.Ordinal) ||
                IsTrashKey(scope, destination))
                throw new IOException("The move is outside the connected folder.");
            var relative = destination[scope.Prefix.Length..];
            if (marker && relative.Length > 0) relative = relative[..^1];
            Sync.ConnectorPaths.ValidateRelative(relative);
            if (Sync.ConnectorPaths.IsExcluded(relative, Array.Empty<string>()))
                throw new IOException("Choose a destination outside the provider's private storage.");
        }
        ValidateKey(destination);
        ValidateAccess(bucket, source.Key, "writeFiles");
        ValidateAccess(bucket, destination, "writeFiles");
    }

    public async Task<CloudObject> CopyForMoveAsync(string bucket, CloudObject source, string destination,
        string operationId, IProgress<CloudDeletionProgress>? progress, CancellationToken token)
    {
        ValidateMove(bucket, source, destination, operationId);
        var prior = await FindTransferCurrentAsync(bucket, destination, token).ConfigureAwait(false);
        if (prior is not null)
        {
            await CheckMovedCopyAsync(bucket, source, prior, operationId, token).ConfigureAwait(false);
            return prior;
        }
        var original = source.IsTrashPlaceholder
            ? await ReviewTrashItemAsync(bucket, _syncTrash!.Value.Prefix, source, token).ConfigureAwait(false)
            : await FindTransferCurrentAsync(bucket, source.Key, token).ConfigureAwait(false);
        if (original?.FileId != source.FileId) throw new IOException("The original changed before the move.");
        progress?.Report(new(CloudDeletionStage.CopyingInStorage, TotalBytes: source.Size));
        await progress.CheckpointAsync(token).ConfigureAwait(false);
        await _uploads.EnterAsync(token).ConfigureAwait(false);
        CloudObject copied;
        try
        {
            copied = await CopyToCoreAsync(bucket, destination, source, operationId, token,
                progress: progress, moving: true).ConfigureAwait(false);
        }
        finally { _uploads.Exit(); }
        progress?.Report(new(CloudDeletionStage.VerifyingCopy, source.Size, source.Size));
        await CheckMovedCopyAsync(bucket, source, copied, operationId, token).ConfigureAwait(false);
        return copied;
    }

    private async Task CheckMovedCopyAsync(string bucket, CloudObject source, CloudObject destination,
        string operationId, CancellationToken token)
    {
        var entry = new B2TransferIntentJournal.Entry(1, "copy", Current.Account.AccountId, bucket,
            destination.Key, operationId.ToLowerInvariant(), source.FileId, source.Size,
            source.Sha1?.ToLowerInvariant() ?? "", source.ModifiedUtc.ToUnixTimeMilliseconds());
        await VerifyOperationReceiptAsync(entry, destination, token).ConfigureAwait(false);
        using var versions = await ApiAsync("b2_list_file_versions", new
        {
            bucketId = bucket, prefix = destination.Key, startFileName = destination.Key, maxFileCount = 2
        }, token).ConfigureAwait(false);
        var chain = versions.RootElement.GetProperty("files");
        if (chain.GetArrayLength() < 1 || RequiredString(chain[0], "fileId") != destination.FileId ||
            RequiredString(chain[0], "fileName") != destination.Key || RequiredString(chain[0], "action") != "upload" ||
            chain.GetArrayLength() > 1 && RequiredString(chain[1], "fileName") == destination.Key &&
            RequiredString(chain[1], "action") == "upload")
            throw new IOException("The move destination changed. The original was kept.");
    }

    public async Task FinishMoveAsync(string bucket, CloudObject source, CloudObject destination,
        string operationId, CancellationToken token)
    {
        ValidateMove(bucket, source, destination.Key, operationId);
        await CheckMovedCopyAsync(bucket, source, destination, operationId, token).ConfigureAwait(false);
        if (source.IsTrashPlaceholder)
            await PurgeTrashItemAsync(bucket, _syncTrash!.Value.Prefix, source, token).ConfigureAwait(false);
        else
        {
            // A retry after losing the final acknowledgement is complete
            // only when the verified destination is still current.
            var current = await FindTransferCurrentAsync(bucket, source.Key, token).ConfigureAwait(false);
            if (current is null) return;
            if (current.FileId != source.FileId) throw new IOException("The source changed during the move.");
            await RetireSourceAsync(bucket, source, destination, null, token).ConfigureAwait(false);
        }
    }
}
