using CloudInlet.Connectors;
using CloudInlet.Core.Transfers;

namespace CloudInlet.Core.Connectors;

public static class ConnectorTransferRoute
{
    public static async Task<bool> CanPipelineAsync(TransferLocation source, IConnectorSession sourceSession,
        TransferLocation destination, IConnectorSession destinationSession, CancellationToken token) =>
        (await InspectAsync(source, sourceSession, destination, destinationSession, token).ConfigureAwait(false)).CanPipeline;

    public static async Task<(bool CanPipeline, string? NestedDestination, bool CaseSensitive)> InspectAsync(
        TransferLocation source, IConnectorSession sourceSession, TransferLocation destination, IConnectorSession destinationSession, CancellationToken token)
    {
        if (source.Provider != destination.Provider || source.ContainerId != destination.ContainerId) return (true, null, false);
        var from = await GetScopeAsync(sourceSession, source, token).ConfigureAwait(false);
        var to = await GetScopeAsync(destinationSession, destination, token).ConfigureAwait(false);
        if (from.AccountScope.Length > 0 && to.AccountScope.Length > 0 && from.AccountScope != to.AccountScope) return (true, null, false);
        var sensitive = from.CaseSensitive && to.CaseSensitive;
        var nested = TransferValidation.NestedDestination(from.Path, to.Path, sensitive);
        if (source.FolderId.Length > 0 && source.FolderId == destination.FolderId ||
            nested is null && TransferValidation.FoldersOverlap(from.Path, to.Path, sensitive))
            throw new InvalidDataException("The destination cannot be the source folder or one of its parents.");
        return (nested is null && from.IsFixedPrefix && to.IsFixedPrefix, nested, sensitive);
    }

    public static async Task<TransferFolderScope> GetScopeAsync(IConnectorSession session, TransferLocation location, CancellationToken token)
    {
        if (session is IConnectorFolderScope provider)
        {
            var scope = await provider.GetFolderScopeAsync(location, token).ConfigureAwait(false);
            if (scope?.Path is null || scope.AccountScope is null)
                throw new InvalidDataException("The connector could not identify the selected folder.");
            return scope;
        }

        // Existing packs can use a path as their address. An opaque folder ID can survive a move.
        // Reopen its reviewed path from a current connector root before relying on that path.
        var path = location.Path.Trim('/');
        if (location.FolderId.Length == 0) return new("", path);
        var roots = await session.GetRootsAsync(location.AccountId, token).ConfigureAwait(false);
        var folder = roots.Where(r => r.Provider == location.Provider && r.AccountId == location.AccountId &&
                r.ContainerId == location.ContainerId && Contains(r.Path.Trim('/'), path))
            .OrderByDescending(r => r.Path.Trim('/').Length).FirstOrDefault();
        while (folder is not null && folder.Path.Trim('/') != path)
        {
            var parentPath = folder.Path.Trim('/');
            var offset = parentPath.Length == 0 ? 0 : parentPath.Length + 1;
            var end = path.IndexOf('/', offset);
            var nextPath = end < 0 ? path : path[..end];
            var endpoint = session.OpenEndpoint(folder);
            if (endpoint.Location != folder) throw new InvalidDataException("The connector opened a different transfer folder.");
            string? cursor = null;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            TransferFolder? child = null;
            do
            {
                token.ThrowIfCancellationRequested();
                var page = await endpoint.BrowseFoldersAsync(cursor, token).ConfigureAwait(false);
                child = page.Folders.FirstOrDefault(f => f.Path.Trim('/') == nextPath);
                cursor = page.NextCursor;
                if (cursor is not null && !seen.Add(cursor)) throw new InvalidDataException("The connector repeated a folder page.");
            } while (child is null && cursor is not null);
            folder = child is null ? null : folder with { FolderId = child.Id, Path = child.Path };
        }
        if (folder is null || folder.FolderId != location.FolderId)
            throw new IOException("A selected folder moved or is no longer accessible. Choose the transfer folders again.");
        return new("", path);
    }

    private static bool Contains(string root, string path) =>
        root.Length == 0 || path == root || path.StartsWith(root + "/", StringComparison.Ordinal);
}
