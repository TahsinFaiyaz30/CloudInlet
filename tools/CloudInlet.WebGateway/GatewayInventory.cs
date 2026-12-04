using System.Security.Cryptography;
using System.Diagnostics;
using System.Text.Json;
using CloudInlet.Connectors;
using CloudInlet.Core.Sync;
using CloudInlet.Core.Transfers;
using Microsoft.AspNetCore.StaticFiles;

namespace CloudInlet.WebGateway;

internal sealed record WebEntry(string Id, string Path, long Size, string Version, bool Directory, DateTimeOffset? Modified, string? Mime);
internal sealed record GatewayItem(WebEntry Web, TransferEntry? Source);

internal sealed class GatewayInventory
{
    private static readonly FileExtensionContentTypeProvider Types = new();
    private readonly GatewaySettings _settings;
    private readonly IConnectorSession _session;
    private readonly SemaphoreSlim _discoveryGate = new(1);
    private sealed record Snapshot(long Completed, long Generation, bool FixedPrefix, ITransferEndpoint Endpoint, GatewayItem[] Items);
    private long _generation;
    private Snapshot? _latest;
    private readonly object _ownerGate = new();
    private Task<(ITransferEndpoint Endpoint, GatewayItem[] Items, bool FixedPrefix)>? _ownerListing;
    private long _ownerGeneration, _ownerFinished;
    public GatewayInventory(GatewaySettings settings, IConnectorSession session)
        => (_settings, _session) = (settings, session);

    internal void Invalidate() => Interlocked.Increment(ref _generation);

    static string DirectoryPath(string path) => path.TrimEnd('/');

    // Establish the approved location from the authenticated provider's own navigation.
    // A new folder at the old path must not inherit a previously approved opaque folder ID.
    private async Task<TransferLocation> ResolveLocation(CancellationToken ct)
    {
        var configured = _settings.Location;
        var target = DirectoryPath(configured.Path);
        var roots = await _session.GetRootsAsync(configured.AccountId, ct);
        var current = roots.SingleOrDefault(r => r.Provider == configured.Provider && r.AccountId == configured.AccountId &&
            r.ContainerId == configured.ContainerId && (DirectoryPath(r.Path).Length == 0 ||
            DirectoryPath(r.Path) == target || target.StartsWith(DirectoryPath(r.Path) + "/", StringComparison.Ordinal)))
            ?? throw new InvalidDataException("The approved connector root is unavailable.");
        var rootPath = DirectoryPath(current.Path);
        if (target != rootPath)
        {
            var relative = rootPath.Length == 0 ? target : target[(rootPath.Length + 1)..];
            ValidatePath(relative);
            foreach (var name in relative.Split('/'))
            {
                var expectedPath = DirectoryPath(current.Path).Length == 0 ? name : DirectoryPath(current.Path) + "/" + name;
                var endpoint = _session.OpenEndpoint(current);
                var cursors = new HashSet<string>(StringComparer.Ordinal);
                TransferFolder? found = null;
                string? cursor = null;
                do
                {
                    var page = await endpoint.BrowseFoldersAsync(cursor, ct);
                    foreach (var folder in page.Folders.Where(f => f.Name == name && DirectoryPath(f.Path) == expectedPath))
                    {
                        if (found is not null && found != folder) throw new InvalidDataException("Ambiguous connector folder.");
                        found = folder;
                    }
                    cursor = page.NextCursor;
                    if (cursor is not null && (cursor.Length > 4 * 1024 * 1024 || !cursors.Add(CursorDigest(cursor)) || cursors.Count > _settings.MaxEntries))
                        throw new InvalidDataException("The connector folder listing is incomplete.");
                } while (cursor is not null);
                if (found is null) throw new InvalidDataException("The approved connector folder is unavailable.");
                current = current with { FolderId = found.Id, Path = found.Path };
            }
        }
        if (current.FolderId != configured.FolderId || DirectoryPath(current.Path) != target)
            throw new InvalidDataException("The approved connector folder has changed.");
        return current;
    }

    internal static void ValidatePath(string path)
    {
        if (path.Length is 0 or > 4096 || path.Contains('\\') || path.Any(char.IsControl) ||
            path.Count(c => c == '/') >= 100 || path.Split('/').Any(s => s.Length == 0 || s is "." or ".."))
            throw new InvalidDataException("Connector returned an unsafe relative path.");
    }

    internal string Identity(string kind, string path, string? itemId, string? version)
    {
        var l = _settings.Location;
        // Length-delimited encoding scopes identical folder names and versions to the configured account and root.
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new[] { _settings.WorkspaceId, _settings.ConnectionId,
            l.Provider, l.AccountId, l.ContainerId, l.FolderId, l.Path, kind, path, itemId, version });
        return Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
    }

    internal async Task<(string Storage, string Path)> WebLocationAsync(CancellationToken ct)
    {
        var location = await ResolveLocation(ct);
        var account = location.AccountId;
        var path = location.Path;
        if (_session is IConnectorFolderScope scoped)
        {
            var scope = await scoped.GetFolderScopeAsync(location, ct);
            account = scope.AccountScope;
            path = scope.Path;
        }
        return (CloudInlet.Core.WebStorageScope.Id(location.Provider, account, location.ContainerId), path.Trim('/'));
    }

    internal async Task<(TransferLocation Location, bool FixedPrefix)> ResolveScope(CancellationToken ct)
    {
        var location = await ResolveLocation(ct);
        var fixedPrefix = false;
        if (_session is IConnectorFolderScope scoped)
        {
            var scope = await scoped.GetFolderScopeAsync(location, ct);
            fixedPrefix = scope.IsFixedPrefix && scope.CaseSensitive &&
                DirectoryPath(scope.Path) == DirectoryPath(location.Path);
        }
        return (location, fixedPrefix);
    }

    // A large owner listing survives short HTTP requests. Concurrent browser polls share one bounded metadata scan.
    public Task<(ITransferEndpoint Endpoint, GatewayItem[] Items, bool FixedPrefix)> OwnerListing(CancellationToken stopping)
    {
        lock (_ownerGate)
        {
            var generation = Volatile.Read(ref _generation);
            if (_ownerGeneration == generation && _ownerListing is { } existing &&
                (!existing.IsCompleted || Stopwatch.GetElapsedTime(Volatile.Read(ref _ownerFinished)) < TimeSpan.FromSeconds(5)))
                return existing;
            _ownerGeneration = generation;
            return _ownerListing = Load();
        }
        async Task<(ITransferEndpoint Endpoint, GatewayItem[] Items, bool FixedPrefix)> Load()
        {
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(stopping);
            budget.CancelAfter(TimeSpan.FromMinutes(4));
            try { return await ReadAsync(false, budget.Token, TimeSpan.FromMinutes(4)).ConfigureAwait(false); }
            finally { Volatile.Write(ref _ownerFinished, Stopwatch.GetTimestamp()); }
        }
    }

    public async Task<(ITransferEndpoint Endpoint, GatewayItem[] Items, bool FixedPrefix)> ReadAsync(bool exactFileRead, CancellationToken ct, TimeSpan? budget = null)
    {
        var requested = Stopwatch.GetTimestamp();
        await _discoveryGate.WaitAsync(ct);
        try
        {
            // Concurrent requests can share a listing that completed after they started. A literal
            // object namespace can also reuse recent inventory for an individually authorised,
            // immutable file. Movable folder membership is rediscovered for a folder share.
            var generation = Volatile.Read(ref _generation);
            if (_latest is { } previous && previous.Generation == generation && (previous.Completed >= requested || exactFileRead && previous.FixedPrefix &&
                Stopwatch.GetElapsedTime(previous.Completed) < TimeSpan.FromSeconds(90)))
                return (previous.Endpoint, previous.Items, previous.FixedPrefix);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(budget ?? TimeSpan.FromSeconds(100));
            ct = timeout.Token;
            var (location, fixedPrefix) = await ResolveScope(ct);
            var endpoint = _session.OpenEndpoint(location);
            var items = new Dictionary<string, GatewayItem>(StringComparer.Ordinal);
            var cursors = new HashSet<string>(StringComparer.Ordinal);
            var charBudget = 0L;
            string? cursor = null;
            void Add(string path, TransferEntry? source)
            {
                var directory = source?.IsFolder ?? true;
                if (items.TryGetValue(path, out var prior))
                {
                    if (prior.Web.Directory != directory || (source is not null && prior.Source is not null && prior.Source != source))
                        throw new InvalidDataException("The connector returned conflicting file metadata.");
                    if (source is null || prior.Source is not null) return;
                }
                else
                {
                    charBudget += path.Length + (source?.Version.Length ?? 0) + (source?.Id.Length ?? 0);
                    if (items.Count >= _settings.MaxEntries || charBudget > 8000000)
                        throw new InvalidDataException("The selected location exceeds the gateway inventory limit.");
                }
                var version = Identity(directory ? "directory" : "file", path, source?.Id, directory ? null : source?.Version);
                string? mime = null;
                if (!directory) Types.TryGetContentType(path, out mime);
                var row = new WebEntry(version, path, source?.Size ?? 0, version, directory, source?.ModifiedUtc, mime);
                items[path] = new(row, source);
            }
            do
            {
                var page = await endpoint.DiscoverAsync(cursor, ct);
                foreach (var entry in page.Entries)
                {
                    if (entry.RelativePath is null || entry.Id is not { Length: > 0 and <= 8192 } ||
                        entry.Version is null || (!entry.IsFolder && entry.Version.Length == 0) ||
                        entry.Version.Length > 8192 || entry.Size is < 0 or > 9007199254740991L)
                        throw new InvalidDataException("The connector returned invalid entry metadata.");
                    ValidatePath(entry.RelativePath);
                    if (ConnectorPaths.IsExcluded(entry.RelativePath, [])) continue;
                    for (var slash = entry.RelativePath.IndexOf('/'); slash >= 0; slash = entry.RelativePath.IndexOf('/', slash + 1))
                        Add(entry.RelativePath[..slash], null);
                    Add(entry.RelativePath, entry);
                }
                cursor = page.NextCursor;
                if (cursor is not null && (cursor.Length > 4 * 1024 * 1024 || !cursors.Add(CursorDigest(cursor)) || cursors.Count > _settings.MaxEntries))
                    throw new InvalidDataException("The connector inventory is incomplete.");
            } while (cursor is not null);
            var result = items.Values.OrderBy(v => v.Web.Path, StringComparer.Ordinal).ToArray();
            _latest = new(Stopwatch.GetTimestamp(), generation, fixedPrefix, endpoint, result);
            return (endpoint, result, fixedPrefix);
        }
        finally { _discoveryGate.Release(); }
    }

    private static string CursorDigest(string cursor) =>
        Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(cursor)));

    public static IEnumerable<GatewayItem> Visible(GatewayItem[] items, GatewayTicket ticket, bool fixedPrefix = true)
    {
        if (ticket.Scope == "owner") return items;
        var selected = ticket.Selection.ToHashSet(StringComparer.Ordinal);
        var roots = items.Where(i => selected.Contains(i.Web.Id) && (!i.Web.Directory || i.Source is not null || fixedPrefix))
            .Select(i => i.Web).OrderBy(e => e.Path, StringComparer.Ordinal).ToArray();
        var directories = roots.Where(r => r.Directory).Select(r => r.Path).ToHashSet(StringComparer.Ordinal);
        var aliases = new Dictionary<string, string>(StringComparer.Ordinal);
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var counters = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var root in roots)
        {
            if (ParentIn(root.Path, directories) is not null) continue;
            var name = root.Path[(root.Path.LastIndexOf('/') + 1)..];
            var alias = name;
            var suffix = counters.GetValueOrDefault(name, 1);
            while (!used.Add(alias))
            {
                var ext = root.Directory ? "" : Path.GetExtension(name);
                alias = name[..(name.Length - ext.Length)] + $" ({++suffix})" + ext;
            }
            counters[name] = suffix;
            aliases[root.Path] = alias;
        }
        return Project();

        IEnumerable<GatewayItem> Project()
        {
            foreach (var item in items)
            {
                var path = item.Web.Path;
                // Only the first selected ancestor can be a published root.
                var root = ParentIn(path, directories) ?? path;
                if (aliases.TryGetValue(root, out var alias))
                    yield return item with { Web = item.Web with { Path = alias + path[root.Length..] } };
            }
        }
    }

    private static string? ParentIn(string path, HashSet<string> directories)
    {
        for (var slash = path.IndexOf('/'); slash >= 0; slash = path.IndexOf('/', slash + 1))
            if (directories.Contains(path[..slash])) return path[..slash];
        return null;
    }
}
