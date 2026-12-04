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
        if (item is not null && !CloudInlet.Core.ActivityLocationResolver.MatchesCurrentRoot(item.Location, settings))
            throw new IOException("This activity belongs to a backup that is no longer connected.");
        var mode = await Web.AccessModeAsync(token);
        WebDestination? target = null;
        if (settings.IsConfigured)
        {
            var root = GetB2TransferRoot(settings.BucketId, settings.BucketName);
            var prefix = (item?.Location.Prefix ?? settings.Prefix).Trim('/');
            var path = string.Join("/", new[] { prefix, item?.Location.RelativePath?.Replace('\\', '/').Trim('/') }.Where(p => !string.IsNullOrEmpty(p)));
            var storage = CloudInlet.Core.WebStorageScope.Id(root.Provider, settings.AccountId, root.ContainerId);
            target = WebDestination.ForBackup(workspace.Folders, loc => loc.Provider == root.Provider && loc.ContainerId == root.ContainerId &&
                (loc.AccountId == root.AccountId || loc.AccountId == settings.AccountId || UsesBackupBucket(loc)), storage, path, item is { IsFolder: false }, item is null);
        }
        return await Web.OpenInBrowserAsync(target?.ConnectionId, mode.Mode == "pairing", token, target);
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
                if (entries.Count >= 5_000) throw new InvalidDataException("Select a folder containing up to 5,000 files and folders.");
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
