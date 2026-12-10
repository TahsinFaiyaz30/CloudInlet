using System.Security.Cryptography;
using System.Text;
using CloudInlet.Connectors;
using CloudInlet.Core.Transfers;

namespace CloudInlet.Application;

public sealed partial class ClientController
{
    private static readonly HttpClient WebApi = new(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
        { Timeout = TimeSpan.FromSeconds(45), MaxResponseContentBufferSize = 32_768 };
    private WebWorkspace? _webWorkspace;
    internal WebWorkspace Web => _accountOwner?.Web ?? (_webWorkspace ??= new(_storage.DirectoryPath, WebApi));

    internal async Task<Uri> OpenBackupWebAsync(CloudInlet.Core.ActivityActionTarget? item, CancellationToken token)
    {
        var workspace = Web.Load() ?? throw new InvalidOperationException("Set up CloudInlet Web first.");
        var settings = Settings;
        var connectorRoot=item is null ? null : ConnectorRootFor(item.Location);
        if (item is not null && connectorRoot is null && !CloudInlet.Core.ActivityLocationResolver.MatchesCurrentRoot(item.Location, settings))
            throw new IOException("This activity belongs to a backup that is no longer connected.");
        var mode = await Web.AccessModeAsync(token);
        WebDestination? target = null;
        if (connectorRoot is { } synced && item is not null)
        {
            var path=string.Join("/",new[]{synced.Location.Path.Trim('/'),item.Location.RelativePath.Trim('/')}.Where(p=>p.Length>0));
            target=WebDestination.ForBackup(workspace.Folders,loc=>loc.Provider==synced.Location.Provider && loc.AccountId==synced.Location.AccountId &&
                loc.ContainerId==synced.Location.ContainerId,synced.StorageIdentity,path,!item.IsFolder,false);
        }
        else if (settings.IsConfigured)
        {
            var root = GetB2TransferRoot(settings.BucketId, settings.BucketName);
            var prefix = (item?.Location.Prefix ?? settings.Prefix).Trim('/');
            var path = string.Join("/", new[] { prefix, item?.Location.RelativePath?.Replace('\\', '/').Trim('/') }.Where(p => !string.IsNullOrEmpty(p)));
            var storage = CloudInlet.Core.WebStorageScope.Id(root.Provider, settings.AccountId, root.ContainerId);
            target = WebDestination.ForBackup(workspace.Folders, loc => loc.Provider == root.Provider && loc.ContainerId == root.ContainerId &&
                (loc.AccountId == root.AccountId || loc.AccountId == settings.AccountId || UsesBackupBucket(loc)), storage, path, item is { IsFolder: false }, item is null);
        }
        return await Web.OpenInBrowserAsync(target?.ConnectionId, mode.Mode is "pairing" or "both", token, target);
    }

    internal async Task<IReadOnlyList<ConnectorField>> LiveFieldsAsync(TransferLocation location, CancellationToken ct)
    {
        var (session, owner) = await OpenTransferSessionAsync(location.Provider, location.AccountId, ct);
        using var lease = owner;
        return session is IWebLiveConnector live ? live.WebFields.ToArray() :
            [new ConnectorField("gateway", "HTTPS origin of the independent connector gateway")];
    }

    internal async Task ConnectLiveAsync(TransferLocation location, IReadOnlyDictionary<string,string> fields, bool writable, DateTimeOffset? until, CancellationToken ct)
    {
        var (session, owner) = await OpenTransferSessionAsync(location.Provider, location.AccountId, ct);
        using var lease = owner;
        var binding = session is IWebLiveConnector live ? await live.ConfigureWebAsync(location, fields, writable, until, ct) :
            new WebLiveBinding("gateway-v1", WebWorkspace.Origin(fields.GetValueOrDefault("gateway") ?? ""), null);
        if (binding.Protocol == "gateway-v1" && until is not null) throw new InvalidOperationException("Set an access expiry in this gateway’s configuration.");
        await Web.ConnectLiveAsync(location, binding, Connectors.Snapshot.Installed[location.Provider].Current.Manifest.Version, writable, until, ct);
    }
    internal async Task EnableRemoteNotificationsAsync(WebFolder folder, Uri receiver, string secret, CancellationToken ct)
    {
        var (session, owner)=await OpenTransferSessionAsync(folder.Location.Provider,folder.Location.AccountId,ct);
        using var lease=owner;
        if(session is not IWebNotificationConnector notifier) throw new NotSupportedException("This connector uses its own changes feed.");
        await notifier.EnableNotificationsAsync(folder.Location,receiver,secret,ct);
        await Web.EnableNotificationsAsync(folder,ct);
    }
    internal async Task RefreshWebBindingsAsync(CancellationToken ct)
    {
        if (Web.Load() is not { SetupComplete: true } profile) return;
        foreach (var folder in profile.Folders.Where(f => f.Live && f.Binding is not null))
        {
            if (!Connectors.Snapshot.Installed.TryGetValue(folder.Location.Provider, out var installed) ||
                !installed.Enabled || installed.Current.Manifest.Version == folder.ConnectorVersion || folder.Until <= DateTimeOffset.UtcNow) continue;
            try
            {
                var old = System.Text.Json.JsonSerializer.Deserialize<CloudInlet.Connectors.WebLiveBinding>(folder.Binding!,
                    new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web)) ?? throw new InvalidDataException();
                var (session, owner) = await OpenTransferSessionAsync(folder.Location.Provider, folder.Location.AccountId, ct);
                using var lease = owner;
                var updated = session is IWebLiveConnector live ? await live.UpdateWebAsync(folder.Location, old, ct) : old;
                if (updated.Protocol != old.Protocol || updated.Gateway != old.Gateway)
                    throw new IOException("Review the connector’s new gateway in Web setup.");
                await Web.ConnectLiveAsync(folder.Location, updated, installed.Current.Manifest.Version, folder.Writable, folder.Until, ct, folder);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            { AddActivity(new(DateTimeOffset.UtcNow, CloudInlet.Core.ActivityKind.Error, "", "Web connection update for " + folder.Location.DisplayName + " needs attention. Open Web setup to retry. " + e.Message)); }
        }
    }
    internal async Task<int> PublishWebFolderAsync(TransferLocation location, DateTimeOffset expiry, IProgress<int>? progress, CancellationToken token)
    {
        var (session, owner) = await OpenTransferSessionAsync(location.Provider, location.AccountId, token).ConfigureAwait(false);
        using var lease = owner;
        var endpoint = session?.OpenEndpoint(location);
        if (endpoint is not IWebReadGrantEndpoint grants)
            throw new NotSupportedException("This connector can use an always-on web gateway. For direct access, install a connector version that supports web read grants.");
        var entries = new List<WebFile>();
        var paths = new HashSet<string>(StringComparer.Ordinal);
        var cursors = new HashSet<string>(StringComparer.Ordinal);
        string? cursor = null;
        do
        {
            var page = await endpoint.DiscoverAsync(cursor, token).ConfigureAwait(false);
            foreach (var file in page.Entries)
            {
                token.ThrowIfCancellationRequested();
                if (string.IsNullOrEmpty(file.RelativePath) || file.RelativePath.Contains('\\') ||
                    file.RelativePath.Split('/').Any(p => p is "" or "." or ".." || p.Any(char.IsControl)) || !paths.Add(file.RelativePath))
                    throw new InvalidDataException("The connector returned an unsafe or duplicate name. Refresh the folder before publishing.");
                if (file.Size is < 0 or > 9_007_199_254_740_991)
                    throw new InvalidDataException("The connector returned a size outside the supported browser range.");
                var id = WebWorkspace.Base64Url(SHA256.HashData(Encoding.UTF8.GetBytes(file.RelativePath)));
                WebReadGrant? grant = file.IsFolder ? null : await grants.CreateReadGrantAsync(file, expiry, token).ConfigureAwait(false)
                    ?? throw new InvalidDataException("The connector did not issue a file permission.");
                if (grant is not null && (!grant.Url.IsAbsoluteUri || grant.Url.Scheme != "https" ||
                    grant.Url.UserInfo.Length + grant.Url.Fragment.Length != 0 || string.IsNullOrWhiteSpace(grant.Version) ||
                    grant.ExpiresAt <= DateTimeOffset.UtcNow || grant.ExpiresAt > expiry))
                    throw new InvalidDataException("The connector returned an invalid file permission.");
                entries.Add(new(id, file.RelativePath, file.Size, grant?.Version ?? file.Version, file.IsFolder, file.ModifiedUtc,
                    grant?.Url.AbsoluteUri, grant?.ExpiresAt));
                if (entries.Count % 25 == 0) progress?.Report(entries.Count);
            }
            cursor = page.NextCursor;
            if (cursor is not null && !cursors.Add(cursor)) throw new InvalidDataException("The connector repeated a discovery page.");
        } while (cursor is not null);
        await Web.PublishAsync(location, entries, token).ConfigureAwait(false);
        return entries.Count;
    }
}
