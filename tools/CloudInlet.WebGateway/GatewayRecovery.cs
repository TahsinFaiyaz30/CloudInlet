using CloudInlet.Core;
using CloudInlet.Core.Sync;
using CloudInlet.Core.Transfers;

namespace CloudInlet.WebGateway;

internal sealed record GatewayCapabilities(bool Versions, bool Trash, bool Restore = false, bool Edit = false, bool Copy = false, bool Move = false);
internal sealed record RecoveryEntry(string Id, string Path, string Version, DateTimeOffset Modified, long? Size, bool Restorable = false);

internal sealed class GatewayRecovery(GatewaySettings settings, GatewayInventory inventory, ICloudStore? store)
{
    internal static string FolderPrefix(string path) => path.TrimEnd('/') is { Length: > 0 } folder ? folder + "/" : "";

    // ICloudStore uses literal bucket keys. An opaque or movable folder ID cannot be translated
    // to an object namespace just because the connector also implements backup.
    internal GatewayCapabilities Capabilities(bool fixedPrefix) => new(store is not null && fixedPrefix, store is not null && fixedPrefix);

    internal async Task<IReadOnlyList<RecoveryEntry>> VersionsAsync(string relative, CancellationToken ct)
    {
        GatewayInventory.ValidatePath(relative);
        if (ConnectorPaths.IsExcluded(relative, [])) throw new InvalidDataException("Internal recovery paths are unavailable.");
        var bucket = settings.Location.ContainerId;
        var key = FolderPrefix(settings.Location.Path) + relative;
        var versions = await store!.VersionsAsync(bucket, key, ct);
        if (versions.Count > settings.MaxEntries || (long)versions.Count * (relative.Length + 128) > 8000000)
            throw new InvalidDataException("Version history exceeds the configured limit.");
        var results = new List<RecoveryEntry>();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in versions)
        {
            ct.ThrowIfCancellationRequested();
            // Some storage APIs use a prefix for the underlying version lookup.
            if (row.Key != key || row.Action != "upload") continue;
            var entry = Entry(relative, row);
            if (!ids.Add(entry.Id)) throw new InvalidDataException("The provider repeated a version identity.");
            results.Add(entry);
        }
        return results;
    }

    internal async Task<IReadOnlyList<RecoveryEntry>> TrashAsync(TransferLocation location, CancellationToken ct)
    {
        var root = FolderPrefix(location.Path);
        var prefix = settings.TrashKeyPrefix ?? root;
        if (!prefix.StartsWith(root, StringComparison.Ordinal)) throw new InvalidDataException("The approved trash prefix changed.");
        var results = new List<RecoveryEntry>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var count = 0;
        long characters = 0;
        await foreach (var row in store!.ListAsync(location.ContainerId, prefix, ct).WithCancellation(ct))
        {
            ct.ThrowIfCancellationRequested();
            if (++count > settings.MaxEntries) throw new InvalidDataException("Trash inventory exceeds the configured limit.");
            if (!row.Key.StartsWith(prefix, StringComparison.Ordinal) || row.Key.Length == root.Length || row.Key.EndsWith('/')) continue;
            var relative = row.Key[root.Length..];
            GatewayInventory.ValidatePath(relative);
            if (ConnectorPaths.IsExcluded(relative, [])) continue;
            if ((characters += relative.Length) > 8000000) throw new InvalidDataException("Trash metadata exceeds the configured limit.");
            // ListAsync reports each current upload or hide marker. Refuse multiple conflicting
            // current states for a path rather than treating an older hide marker as current.
            if (!seen.Add(relative)) throw new InvalidDataException("The provider reported conflicting current versions.");
            if (row.Action == "hide") results.Add(Entry(relative, row));
        }
        return results.OrderByDescending(r => r.Modified).ThenBy(r => r.Path, StringComparer.Ordinal).ToArray();
    }

    private RecoveryEntry Entry(string path, CloudObject row)
    {
        if (row.FileId is not { Length: > 0 and <= 8192 } || row.Size is < 0 or > 9007199254740991L)
            throw new InvalidDataException("The signed connector returned invalid version metadata.");
        var id = inventory.Identity("history", path, row.FileId, row.Action);
        return new(id, path, id, row.ModifiedUtc, row.Action == "upload" ? row.Size : null);
    }
}
