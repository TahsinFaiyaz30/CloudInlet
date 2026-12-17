namespace CloudInlet.Core;

public sealed record B2Credentials(string KeyId, string ApplicationKey);
public sealed record CloudAccount(string AccountId, string ApiUrl, string DownloadUrl,
    IReadOnlyList<string> Capabilities, string? AllowedBucketId = null, string? AllowedNamePrefix = null);
public sealed record CloudBucket(string Id, string Name);
/// <summary>Listing-only information about the immutable version that was removed.
/// A non-null group identifies one folder deletion, even across pages.</summary>
public sealed record TrashOrigin(string Version, string? Folder = null, string? Group = null);

public sealed record CloudObject(string FileId, string Key, long Size, string? Sha1,
    DateTimeOffset ModifiedUtc, string Action = "upload")
{
    [System.Text.Json.Serialization.JsonIgnore]
    public TrashOrigin? TrashOrigin { get; init; }

    // Only Windows writes this flag into its private placeholder identity.
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool IsTrashPlaceholder { get; init; }
}
public sealed record TransferProgress(long Bytes, long TotalBytes)
{
    /// <summary>Bytes already confirmed before this request; they are not new network traffic.</summary>
    public bool IsBaseline { get; init; }
}
public sealed record DownloadChunk(long Offset, long Length, string Sha1);
