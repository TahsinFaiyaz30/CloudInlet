using System.Buffers;
using CloudInlet.Connectors;
using CloudInlet.Core.Sync;
using CloudInlet.Core.Transfers;

namespace CloudInlet.Windows.Drives;

/// <summary>One connector endpoint per drive. This is independent of Windows sync roots.</summary>
internal sealed partial class ConnectorDrive(ITransferEndpoint source, ConnectorCapabilities capabilities,
    Func<bool>? permanentDelete = null, WindowsSyncBinding? objects = null,
    Func<ITransferEndpoint>? openDestination = null, string? label = null)
{
    internal readonly TransferEntry Root = new("", "", "", 0, DateTimeOffset.UtcNow, IsFolder: true);
    private volatile string _label = DisplayLabel(source.Location, label);
    internal string Label => _label;
    internal void SetLabel(string label) => _label = DisplayLabel(source.Location, label);
    private readonly SemaphoreSlim _reads = new(4);

    // Only presentation uses the connector's display name. Neither the mount
    // address nor the provider's stable IDs should ever be based on this text.
    internal static string DisplayLabel(TransferLocation location, string? label = null)
    {
        static string Clean(string value)
        {
            var invalid = Path.GetInvalidFileNameChars();
            return string.Concat(value.Select(c => char.IsControl(c) || invalid.Contains(c) ||
                c is >= '\u202a' and <= '\u202e' or >= '\u2066' and <= '\u2069' ? ' ' : c)).Trim().TrimEnd('.');
        }
        var custom = Clean(label ?? "");
        var root = custom.Length == 0 ? Clean(location.DisplayName) : custom;
        var folder = custom.Length == 0 ? Clean(Name(location.Path.TrimEnd('/'))) : "";
        if (folder.Length > 0 && !folder.Equals(root, StringComparison.OrdinalIgnoreCase))
            root = root.Length == 0 ? folder : $"{root} · {folder}";
        if (root.Length == 0) return "CloudInlet";
        // Keep long folder names within Explorer's label field, including Unicode.
        return root.Length <= 120 ? root : root[..(char.IsHighSurrogate(root[118]) ? 118 : 119)] + "…";
    }

    // Opening the app should never walk every page of every saved drive.
    internal async Task CheckAccessAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        _ = await source.ListDirectoryAsync(null, null, ct).ConfigureAwait(false);
    }

    internal static bool Visible(string relative)
    {
        if (string.IsNullOrWhiteSpace(relative) || relative.Contains('\\') ||
            relative.Split('/').Any(part => part.Length > 255 ||
                part.Equals("desktop.ini", StringComparison.OrdinalIgnoreCase) ||
                part.Equals("autorun.inf", StringComparison.OrdinalIgnoreCase))) return false;
        try { ConnectorPaths.ValidateRelative(relative); }
        catch (InvalidDataException) { return false; }
        return !ConnectorPaths.IsExcluded(relative, Array.Empty<string>());
    }

    internal async Task<IReadOnlyCollection<TransferEntry>> ListAsync(TransferEntry folder, CancellationToken ct, bool strict = false)
    {
        if (!folder.IsFolder) throw new DirectoryNotFoundException();
        var path = folder.RelativePath;
        var prefix = path.Length == 0 ? "" : path + "/";
        var result = new SortedDictionary<string, TransferEntry>(StringComparer.OrdinalIgnoreCase);
        var cursors = new HashSet<string>(StringComparer.Ordinal);
        string? cursor = null;
        do
        {
            ct.ThrowIfCancellationRequested();
            var page = await source.ListDirectoryAsync(path.Length == 0 ? null : folder, cursor, ct).ConfigureAwait(false);
            foreach (var entry in page.Entries)
            {
                var relative = entry.IsFolder ? entry.RelativePath.TrimEnd('/') : entry.RelativePath;
                if (!relative.StartsWith(prefix, StringComparison.Ordinal)) continue;
                if (!Visible(relative))
                {
                    if (strict) throw new TransferConflictException("A hidden or unsupported name prevents moving this folder safely.");
                    continue;
                }
                var name = relative[prefix.Length..];
                var separator = name.IndexOf('/');
                // Older recursive connectors can return descendants without folder markers.
                var child = relative == entry.RelativePath ? entry : entry with { RelativePath = relative };
                if (separator >= 0)
                {
                    name = name[..separator];
                    child = new("", prefix + name, "", 0, DateTimeOffset.UnixEpoch, IsFolder: true);
                }
                if (!child.IsFolder && (child.Size < 0 || string.IsNullOrEmpty(child.Version) || string.IsNullOrEmpty(child.Id)))
                    throw new InvalidDataException("The connector returned an invalid file identity.");
                if (result.TryGetValue(name, out var existing))
                {
                    if (existing == child || (existing.IsFolder && child.IsFolder && child.Id.Length == 0 &&
                        existing.RelativePath == child.RelativePath)) continue;
                    if (!existing.IsFolder || !child.IsFolder || existing.Id.Length != 0 || existing.RelativePath != child.RelativePath)
                        throw new InvalidDataException("Two cloud names collide in Windows. Choose a narrower folder.");
                }
                result[name] = child;
            }
            cursor = page.NextCursor;
            if (cursor is not null && (cursor.Length == 0 || !cursors.Add(cursor)))
                throw new InvalidDataException("The connector repeated a directory page.");
        } while (cursor is not null);
        return result.Values;
    }

    internal async Task ReadAsync(TransferEntry entry, long offset, long count, Stream target, CancellationToken ct)
    {
        if (entry.IsFolder || offset < 0 || count < 0 || offset > entry.Size || count > entry.Size - offset)
            throw new IOException("The requested range is outside the selected file.");
        if (count == 0) return;
        await _reads.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var file = source.OpenSource(entry);
            if (file.Entry != entry) throw new IOException("The cloud file changed. Refresh the drive.");
            // Only publish bytes after confirming their version. Bound each unpinned
            // request so a large Explorer read never needs a whole-file buffer.
            var chunk = ArrayPool<byte>.Shared.Rent(256 * 1024);
            try
            {
                while (count > 0)
                {
                    var range = file.HasContentBoundVersion ? count : Math.Min(count, chunk.Length);
                    if (!file.HasContentBoundVersion) await file.ValidateAsync(ct).ConfigureAwait(false);
                    await using var stream = await file.OpenReadAsync(offset, range, ct).ConfigureAwait(false);
                    while (range > 0)
                    {
                        int size = (int)Math.Min(chunk.Length, range);
                        var bytes = chunk.AsMemory(0, size);
                        await stream.ReadExactlyAsync(bytes, ct).ConfigureAwait(false);
                        if (!file.HasContentBoundVersion) await file.ValidateAsync(ct).ConfigureAwait(false);
                        await target.WriteAsync(bytes, ct).ConfigureAwait(false);
                        count -= size;
                        offset += size;
                        range -= size;
                    }
                }
            }
            finally { ArrayPool<byte>.Shared.Return(chunk, clearArray: true); }
        }
        finally { _reads.Release(); }
    }
}
