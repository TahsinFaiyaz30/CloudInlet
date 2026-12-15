namespace CloudInlet.Core.B2;

public sealed partial class B2CloudStore
{
    private void ValidateMove(string bucket, CloudObject source, string destination, string operationId)
    {
        if (source.IsTrashPlaceholder || source.Key == destination || source.Action != "upload" ||
            string.IsNullOrEmpty(source.FileId) || operationId.Length != 64 || !operationId.All(Uri.IsHexDigit))
            throw new InvalidDataException("A move requires an immutable file and a distinct destination.");
        if (_syncTrash is { } scope && (scope.Bucket != bucket ||
            !source.Key.StartsWith(scope.Prefix, StringComparison.Ordinal) ||
            !destination.StartsWith(scope.Prefix, StringComparison.Ordinal) ||
            source.Key.StartsWith(scope.Trash, StringComparison.Ordinal) ||
            destination.StartsWith(scope.Trash, StringComparison.Ordinal)))
            throw new IOException("The move is outside the connected folder.");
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
        if ((await FindTransferCurrentAsync(bucket, source.Key, token).ConfigureAwait(false))?.FileId != source.FileId)
            throw new IOException("The original changed before the move.");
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
        await HideCurrentAsync(bucket, source, token, verifyPrevious: true).ConfigureAwait(false);
    }
}
