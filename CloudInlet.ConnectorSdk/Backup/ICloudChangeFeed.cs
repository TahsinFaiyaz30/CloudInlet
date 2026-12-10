namespace CloudInlet.Core;

/// <summary>Optional connector change feed. Keys are storage keys, including the configured prefix.
/// Each notification is a hint. Only an exact current-object lookup can authorize a sync action.</summary>
public interface ICloudChangeFeed
{
    Task<CloudChangeBatch?> ReadChangesAsync(string bucketId, string prefix, string? cursor, bool waitForChanges, CancellationToken token);
}
public sealed record CloudChangeBatch(string Cursor, IReadOnlyList<string> Keys, bool Reset, bool CoversExternalChanges = true);
