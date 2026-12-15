namespace CloudInlet.Core;

public enum CloudDeletionStage { Checking, CopyingToTrash, VerifyingTrash, RemovingOriginal, DeletingVersions, AwaitingConfirmation, CopyingInStorage, VerifyingCopy }

/// <summary>Provider-confirmed work for one reviewed object. Unknown totals stay null.
/// Bytes are copied inside storage, never counted as local upload traffic.</summary>
public sealed record CloudDeletionProgress(CloudDeletionStage Stage, long BytesCopied = 0,
    long? TotalBytes = null, int VersionsDeleted = 0, int? TotalVersions = null);

public interface ICloudStore : IDisposable
{
    // The legacy account setup entry points are optional for an already authenticated Windows sync session.
    Task<CloudAccount> ConnectAsync(B2Credentials credentials, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("Use the connector account setup.");
    Task<IReadOnlyList<CloudBucket>> ListBucketsAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException("Use the connector location picker.");
    IAsyncEnumerable<CloudObject> ListAsync(string bucketId, string prefix, CancellationToken cancellationToken = default);
    /// <summary>Enumerates a complete snapshot of current objects. Failed or cancelled enumeration must not be used to infer deletions.</summary>
    IAsyncEnumerable<CloudObject> ListCurrentAsync(string bucketId, string prefix, CancellationToken cancellationToken = default) =>
        ListAsync(bucketId, prefix, cancellationToken);
    /// <summary>Optional cloud Trash. Paths are relative to this sync root.
    /// Entries retain their immutable provider identities for on-demand reads. A null
    /// enumeration means this root has no Trash view. A failed page is never an empty view.</summary>
    IAsyncEnumerable<(string Path, CloudObject File)>? ListTrashAsync(string bucketId, string prefix,
        CancellationToken cancellationToken = default) => null;
    /// <summary>Permanently remove only the projected Trash identity after an explicit
    /// Windows delete request. Verify the account, scope and current version first.
    /// A connector without this capability must leave the placeholder intact.</summary>
    Task PurgeTrashItemAsync(string bucketId, string prefix, CloudObject expected, CancellationToken token) =>
        Task.FromException(new NotSupportedException("This connector exposes read-only Trash. Update the connector or use its recovery tools."));

    /// <summary>Resolve one exact name. Providers with an indexed lookup should override this method.</summary>
    async Task<CloudObject?> GetCurrentObjectAsync(string bucketId, string key, CancellationToken token)
    {
        await foreach (var file in ListCurrentAsync(bucketId, key, token))
            if (file.Action == "upload" && file.Key == key) return file;
        return null;
    }
    Task<CloudObject> UploadAsync(string bucketId, string key, Stream source, long length, string sha1,
        DateTimeOffset modifiedUtc, IProgress<TransferProgress>? progress = null, CancellationToken cancellationToken = default);
    /// <summary>Providers can compute multipart and whole-file hashes together while the caller holds a stable read handle.</summary>
    async Task<string> PrepareUploadChecksumAsync(string bucketId, string key, Stream source, long length,
        DateTimeOffset modifiedUtc, CancellationToken cancellationToken = default)
    {
        await TransferResources.Hashing.WaitAsync(cancellationToken);
        var position = source.Position;
        try
        {
            return await Task.Run(async () => Convert.ToHexString(await System.Security.Cryptography.SHA1.HashDataAsync(source, cancellationToken))
                .ToLowerInvariant(), cancellationToken);
        }
        finally { source.Position = position; TransferResources.Hashing.Release(); }
    }
    /// <summary>Independently confirms an upload's immutable version metadata before local data is marked clean.</summary>
    Task VerifyUploadAsync(CloudObject file, string bucketId, CancellationToken cancellationToken = default) => Task.CompletedTask;
    Task DownloadAsync(CloudObject file, Stream destination, long offset = 0, long? length = null,
        IProgress<TransferProgress>? progress = null, CancellationToken cancellationToken = default);
    /// <summary>Downloads an immutable version into private staging; checkpoints are committed only after a durable flush.</summary>
    async Task DownloadFileAsync(CloudObject file, FileStream destination, IReadOnlyList<DownloadChunk> completedChunks,
        Func<DownloadChunk, CancellationToken, Task> checkpoint, IProgress<TransferProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        destination.Position = 0;
        destination.SetLength(0);
        await DownloadAsync(file, destination, progress: progress, cancellationToken: cancellationToken);
        await destination.FlushAsync(cancellationToken);
        destination.Flush(true);
        if (destination.Length != file.Size) throw new InvalidDataException("The downloaded file length does not match its cloud version.");
        if (file.Sha1 is { Length: 40 } sha1 && sha1.All(Uri.IsHexDigit))
        {
            await TransferResources.Hashing.WaitAsync(cancellationToken);
            try
            {
                destination.Position = 0;
                var hash = await System.Security.Cryptography.SHA1.HashDataAsync(destination, cancellationToken);
                if (!Convert.ToHexString(hash).Equals(sha1, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("The downloaded file failed its cloud checksum verification.");
            }
            finally { TransferResources.Hashing.Release(); }
        }
    }
    /// <summary>Report progress inline until completion. Success means the reviewed removal
    /// has been confirmed. Existing connectors retain their reviewed deletion behavior.</summary>
    Task DeleteReviewedAsync(string bucketId, CloudObject expected, bool permanently,
        IProgress<CloudDeletionProgress>? progress, CancellationToken token) =>
        permanently ? DeleteHistoryReviewedAsync(bucketId, expected, token) : HideReviewedAsync(bucketId, expected, token);

    Task DeleteHistoryReviewedAsync(string bucketId, CloudObject expected, CancellationToken token) =>
        Task.FromException(new NotSupportedException("Update this connector to support permanent deletion of reviewed file versions."));

    Task HideAsync(string bucketId, string key, CancellationToken cancellationToken = default);

    /// <summary>Retain history and only commit the local deletion baseline after checking the current cloud view.</summary>
    async Task HideReviewedAsync(string bucketId, CloudObject expected, CancellationToken token)
    {
        async Task<CloudObject?> CurrentAsync()
        {
            await foreach (var item in ListCurrentAsync(bucketId, expected.Key, token).ConfigureAwait(false))
                if (item.Key == expected.Key && item.Action == "upload") return item;
            return null;
        }
        var current = await CurrentAsync().ConfigureAwait(false);
        if (current is null) return;
        if (current.FileId != expected.FileId) throw new IOException("The cloud version changed before deletion. Review it again.");
        await HideAsync(bucketId, expected.Key, token).ConfigureAwait(false);
        if (await CurrentAsync().ConfigureAwait(false) is not null) throw new IOException("The file is still visible in cloud storage. Deletion could not be confirmed.");
    }
    Task<IReadOnlyList<CloudObject>> VersionsAsync(string bucketId, string key, CancellationToken cancellationToken = default);
    Task<CloudObject> RestoreAsync(string bucketId, CloudObject version, CancellationToken cancellationToken = default);
    /// <summary>Copies an immutable source into a reviewed destination, reconciling a stable operation receipt after interruption.</summary>
    Task<CloudObject> CopyToAsync(string destinationBucketId, string destinationKey, CloudObject source,
        string operationId, CancellationToken cancellationToken = default) =>
        Task.FromException<CloudObject>(new NotSupportedException("Direct cloud import is unavailable for this provider."));
    /// <summary>Read-only validation of a completed import receipt and its immutable source identity.</summary>
    Task VerifyCopyAsync(string destinationBucketId, string destinationKey, CloudObject source,
        string operationId, CloudObject existing, CancellationToken cancellationToken = default) =>
        Task.FromException(new NotSupportedException("Direct cloud import receipt verification is unavailable for this provider."));
}
