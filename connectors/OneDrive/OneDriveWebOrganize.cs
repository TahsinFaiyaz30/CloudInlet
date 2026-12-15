using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using CloudInlet.Connectors;
using CloudInlet.Core.Sync;
using CloudInlet.Core.Transfers;

namespace CloudInlet.Core.OneDrive;

public sealed partial class OneDriveTransferEndpoint : IConnectorDriveMove
{
    // Graph checks source eTags for moves and handles target naming conflicts server-side. The
    // destination parent can itself move concurrently, so restrict organization to an entire drive.
    public bool CanWebCopy => Location.Path.Length == 0;
    public bool CanWebMove => Location.Path.Length == 0;
    private sealed record CopyState(string Digest, string? Monitor = null, string? ResultId = null);

    public async Task MoveWithinDriveAsync(TransferEntry entry, TransferEntry? parent, string targetPath,
        ICloudOperationCheckpoint? control, CancellationToken token)
    {
        ValidateRelativePath(entry.RelativePath);
        ValidateRelativePath(targetPath);
        var drive = Location.ContainerId;
        var root = Location.FolderId;
        var name = targetPath.Split('/')[^1];
        var expected = parent is null ? name : Join(parent.RelativePath, name);
        if (expected != targetPath || parent is { IsFolder: false } ||
            targetPath.Equals(entry.RelativePath, StringComparison.OrdinalIgnoreCase) ||
            targetPath.StartsWith(entry.RelativePath + "/", StringComparison.OrdinalIgnoreCase) ||
            ConnectorPaths.IsExcluded(targetPath, []) || ConnectorPaths.IsExcluded(entry.RelativePath, []))
            throw new TransferConflictException("Review the source and destination folders.");
        var current = await _client.GetByPathAsync(drive, root, entry.RelativePath, token);
        if (current is null || current.Id != entry.Id || current.ETag != entry.Version || current.IsFolder != entry.IsFolder)
            throw new TransferSourceChangedException("The source item changed.");
        if (current.IsFolder) await TreeDigest(current, token, metadataOnly: true, control);
        if (await _client.GetByPathAsync(drive, root, targetPath, token) is not null)
            throw new TransferConflictException("The destination already exists.");
        if (parent is not null)
        {
            ValidateRelativePath(parent.RelativePath);
            var folder = await _client.GetByPathAsync(drive, root, parent.RelativePath, token);
            if (folder is not { IsFolder: true } || folder.Id != parent.Id)
                throw new TransferSourceChangedException("The destination folder changed.");
        }
        if (control is not null) await control.WaitAsync(token);
        try { await _client.MoveWebItem(drive, current, parent?.Id ?? root, token, name); }
        catch (HttpRequestException) when (!token.IsCancellationRequested)
        {
            // A lost PATCH response can be confirmed by the original driveItem ID.
            if ((await _client.GetByPathAsync(drive, root, targetPath, token))?.Id != current.Id) throw;
            return;
        }
        if ((await _client.GetByPathAsync(drive, root, targetPath, token))?.Id != current.Id)
            throw new TransferConflictException("The moved item could not be verified in the selected folder.");
    }

    public async Task OrganizeAsync(WebOrganizeItem work, bool resumed, string? checkpoint,
        Func<string, Task> saveCheckpoint, CancellationToken ct)
    {
        var drive = Location.ContainerId;
        var root = await _client.GetRootAsync(drive, ct);
        if (!CanWebMove || root.Id != Location.FolderId) throw new NotSupportedException("Organization requires an approved drive root.");
        var nextParent = root.Id;
        if (work.Destination is { } destination)
        {
            var parent = await _client.GetByPathAsync(drive, root.Id, destination.RelativePath, ct);
            if (parent is not { IsFolder: true } || parent.Id != destination.FolderId)
                throw new TransferSourceChangedException("The destination folder changed.");
            nextParent = parent.Id;
        }
        var expectedName = work.Source.RelativePath.Split('/')[^1];
        var targetPath = work.Destination is null ? expectedName : work.Destination.RelativePath + "/" + expectedName;
        if (work.TargetPath != targetPath || targetPath.Equals(work.Source.RelativePath, StringComparison.OrdinalIgnoreCase) ||
            targetPath.StartsWith(work.Source.RelativePath + "/", StringComparison.OrdinalIgnoreCase))
            throw new TransferConflictException("The destination overlaps the source.");
        var target = await _client.GetByPathAsync(drive, root.Id, targetPath, ct);
        if (work.Operation == TransferOperation.Move && resumed && checkpoint == "moving" && target?.Id == work.Source.Id)
            return; // The original driveItem itself occupies the reviewed destination.
        var source = await _client.GetByPathAsync(drive, root.Id, work.Source.RelativePath, ct);
        if (source is null || source.Id != work.Source.Id || source.ETag != work.Source.Version || source.IsFolder != work.Source.IsFolder)
            throw new TransferSourceChangedException("The source changed before organization.");
        if (work.Operation == TransferOperation.Move)
        {
            if (target is not null) throw new TransferConflictException("The destination already exists.");
            if (source.IsFolder) await TreeDigest(source, ct, metadataOnly: true); // Refuse internal recovery data and unsafe namespaces.
            await saveCheckpoint("moving");
            await _client.MoveWebItem(drive, source, nextParent, ct);
            target = await _client.GetByPathAsync(drive, root.Id, targetPath, ct);
            if (target?.Id != source.Id) throw new TransferConflictException("The original item could not be verified at the destination.");
            return;
        }
        var state = checkpoint is null ? null : JsonSerializer.Deserialize<CopyState>(checkpoint);
        if (state is null)
        {
            if (target is not null) throw new TransferConflictException("The destination already exists.");
            state = new(await TreeDigest(source, ct));
            // The intent is durable before POST. An ambiguous copy with no monitor must never be submitted twice.
            await saveCheckpoint(JsonSerializer.Serialize(state));
            var monitor = await _client.StartWebCopy(drive, source, nextParent, ct);
            state = state with { Monitor = monitor };
            await saveCheckpoint(JsonSerializer.Serialize(state));
        }
        if (state.ResultId is null)
        {
            if (state.Monitor is null) throw new TransferConflictException("The copy outcome needs review before another operation.");
            var resultId = await _client.WebCopyResult(state.Monitor, ct);
            state = state with { Monitor = null, ResultId = resultId };
            await saveCheckpoint(JsonSerializer.Serialize(state));
        }
        target = await _client.GetByPathAsync(drive, root.Id, targetPath, ct);
        if (target is null || target.Id != state.ResultId || target.Id == source.Id || target.IsFolder != source.IsFolder ||
            await TreeDigest(target, ct) != state.Digest)
            throw new TransferConflictException("The copied contents could not be verified at the requested destination.");
    }

    private async Task<string> TreeDigest(OneDriveItem root, CancellationToken ct, bool metadataOnly = false,
        ICloudOperationCheckpoint? control = null)
    {
        var pending = new Stack<(string Path, OneDriveItem Item)>();
        pending.Push(("", root));
        var content = new SortedDictionary<string, string>(StringComparer.Ordinal);
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var queued = 1;
        long chars = 0;
        while (pending.TryPop(out var current))
        {
            ct.ThrowIfCancellationRequested();
            if (!ids.Add(current.Item.Id) || (chars += current.Path.Length) > 4000000)
                throw new InvalidDataException("The selected folder contains an invalid or excessive inventory.");
            var item = current.Item;
            if (!item.IsFolder)
            {
                if (metadataOnly) continue;
                var hash = item.Sha256;
                if (hash is not { Length: 64 } || !hash.All(char.IsAsciiHexDigit))
                {
                    var file = OpenSource(new(item.Id, current.Path.Length == 0 ? item.Name : current.Path, item.ETag, item.Size, item.ModifiedUtc, item.Sha1));
                    await file.ValidateAsync(ct);
                    await using var bytes = await file.OpenReadAsync(0, item.Size, ct);
                    hash = Convert.ToHexString(await SHA256.HashDataAsync(bytes, ct));
                    await file.ValidateAsync(ct);
                }
                content.Add(current.Path, item.Size.ToString(System.Globalization.CultureInfo.InvariantCulture) + "/" + hash.ToUpperInvariant());
                continue;
            }
            content.Add(current.Path, "/");
            var pageCursors = new HashSet<string>(StringComparer.Ordinal);
            string? cursor = null;
            do
            {
                if (control is not null) await control.WaitAsync(ct);
                var page = await _client.ListChildrenPageAsync(Location.ContainerId, item.Id, cursor, ct);
                foreach (var child in page.Items)
                {
                    ValidateName(child.Name);
                    var path = Join(current.Path, child.Name);
                    if (++queued > 20000 || path.Length > 4096 || ConnectorPaths.IsExcluded(path, []))
                        throw new NotSupportedException("The folder exceeds the review limit or contains internal recovery files.");
                    pending.Push((path, child));
                }
                cursor = page.NextLink;
                if (cursor is not null && (!pageCursors.Add(cursor) || pageCursors.Count > 20000)) throw new InvalidDataException("Invalid folder listing.");
            } while (cursor is not null);
        }
        return Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(content)));
    }
}

public sealed partial class OneDriveClient
{
    internal async Task MoveWebItem(string drive, OneDriveItem source, string parent, CancellationToken ct, string? name = null)
    {
        using var res = await SendGraphAsync(() =>
        {
            var req = new HttpRequestMessage(HttpMethod.Patch, GraphUri($"drives/{Segment(drive)}/items/{Segment(source.Id)}"));
            req.Headers.TryAddWithoutValidation("If-Match", source.ETag);
            req.Content = name is null ? JsonContent.Create(new { parentReference = new { id = parent } }) :
                JsonContent.Create(new { parentReference = new { id = parent }, name });
            return req;
        }, ct, retryTransient: false);
        if (res.StatusCode is HttpStatusCode.Conflict or HttpStatusCode.PreconditionFailed)
            throw new TransferConflictException("The move conflicted with another change.");
        if (!res.IsSuccessStatusCode) await ThrowApiAsync(res, ct);
        using var json = await ParseAsync(res, ct);
        if (ParseItem(json.RootElement).Id != source.Id) throw new InvalidDataException("Graph returned another moved item.");
    }

    internal async Task<string> StartWebCopy(string drive, OneDriveItem source, string parent, CancellationToken ct)
    {
        // Graph's documented default is fail on a name conflict. Consumer drives reject the optional
        // conflictBehavior argument. Omitting it retains fail semantics without requesting replace or rename.
        using var response = await SendGraphAsync(() => new HttpRequestMessage(HttpMethod.Post,
            GraphUri($"drives/{Segment(drive)}/items/{Segment(source.Id)}/copy"))
            { Content = JsonContent.Create(new { parentReference = new { driveId = drive, id = parent } }) }, ct, retryTransient: false);
        if (response.StatusCode == HttpStatusCode.Conflict) throw new TransferConflictException("The destination already exists.");
        if (response.StatusCode != HttpStatusCode.Accepted) await ThrowApiAsync(response, ct);
        var uri = response.Headers.Location;
        if (!SafeCopyMonitor(uri)) throw new InvalidDataException("Graph did not provide a supported, authenticated copy receipt.");
        return uri!.AbsoluteUri;
    }

    private static bool SafeCopyMonitor(Uri? uri) => uri is { IsAbsoluteUri: true, Scheme: "https", IsDefaultPort: true } &&
        uri.UserInfo.Length == 0 && uri.Fragment.Length == 0 && uri.AbsoluteUri.Length <= 8192 &&
        (uri.Host.EndsWith(".sharepoint.com", StringComparison.OrdinalIgnoreCase) || uri.Host == "api.onedrive.com" || uri.Host == "graph.microsoft.com");

    internal async Task<string> WebCopyResult(string monitor, CancellationToken ct)
    {
        var uri = new Uri(monitor);
        if (!SafeCopyMonitor(uri)) throw new InvalidDataException("Invalid copy status origin.");
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            // Microsoft documents the monitoring URL as a short-lived capability. The Graph
            // account token is never attached to requests to the monitor.
            using var req = new HttpRequestMessage(HttpMethod.Get, uri);
            using var res = await SendContentAsync(req, ct);
            if (res.StatusCode == HttpStatusCode.SeeOther && res.Headers.Location is { } result && SafeCopyMonitor(result))
            {
                var parts = result.AbsolutePath.Split('/');
                if (parts.Length > 2 && parts[^2] == "items" && parts[^1].Length > 0) return Uri.UnescapeDataString(parts[^1]);
                throw new InvalidDataException("The copy monitor returned an unrecognized result.");
            }
            if (!res.IsSuccessStatusCode) await ThrowApiAsync(res, ct);
            using var json = await ParseAsync(res, ct);
            var status = OneDriveAuthClient.Text(json.RootElement, "status");
            if (status == "completed" && OneDriveAuthClient.Text(json.RootElement, "resourceId") is { Length: > 0 } id) return id;
            if (status is not ("inProgress" or "notStarted" or "waiting" or "updating" or "running"))
                throw new TransferConflictException("Graph could not confirm the copy.");
            await Task.Delay(TimeSpan.FromSeconds(1), ct);
        }
    }
}
