using System.Security.Cryptography;
using System.Text;
using CloudInlet.Connectors;
using CloudInlet.Core;
using CloudInlet.Core.Sync;
using CloudInlet.Core.Transfers;

namespace CloudInlet.Application;

internal sealed record ShareBackup(ClientController Profile, AppSettings Settings, string? CustomName, string Label, TransferJobPlan? FolderJob = null, ConnectorRootPlan? ConnectorRoot = null)
{
    internal TransferLocation Location => ConnectorRoot?.Location ?? FolderJob?.Destination ?? Profile.GetB2TransferRoot(Settings.BucketId, Settings.BucketName, Settings.Prefix);
    public override string ToString() => Label;
}

public sealed partial class ClientController
{
    internal IEnumerable<ShareBackup> ShareBackups()
    {
        foreach (var profile in BackupProfiles.Where(p => p.Settings.IsConfigured))
        {
            var settings = profile.Settings;
            yield return new(profile, settings, null, settings.BucketName + " · " + settings.RootPath);
            foreach (var custom in settings.CustomBackups)
                yield return new(profile, profile.CustomSettings(custom), custom.Name, settings.BucketName + " · " + custom.SourcePath);
        }
        foreach (var root in ConnectorRoots.Where(r=>!r.Stopping))
            yield return new(this,ConnectorSettings(root),null,root.Location.DisplayName+" · "+root.Path,ConnectorRoot:root);
        foreach (var job in CloudTransferJobs.Where(j => j.Plan.IsFolderBackup && j.Plan.Source.Provider == "local" &&
            j.Plan.Destination.Provider != "local" && j.State != TransferJobState.Cancelled))
        {
            var plan = job.Plan;
            var settings = new AppSettings { RootPath = plan.Source.Path, Prefix = plan.Destination.Path, AccountId = plan.Destination.AccountId,
                BucketId = plan.Destination.ContainerId, BucketName = plan.Destination.DisplayName, Exclusions = plan.Exclusions.ToList() };
            yield return new(this, settings, null, plan.Destination.DisplayName + " · " + plan.Source.Path, plan);
        }
    }

    private async Task<IReadOnlyList<TransferEntry>> ReviewWindowsBackupForShare(ShareBackup backup, string[] items, IProgress<string> progress, CancellationToken ct, bool live)
    {
        if (backup.ConnectorRoot is { } plan) {
            if (!_connectorRoots.TryGetValue(plan.Id,out var runtime)) throw new IOException("Reconnect the Windows sync folder first.");
            return live ? await runtime.Engine.PrepareLiveShareAsync(items,progress,ct) : await runtime.Engine.PrepareShareAsync(items,progress,ct);
        }
        if (_engine is null) await StartAsync();
        var engine = backup.CustomName is null ? _engine : GetCustom(backup.CustomName).Engine;
        if (engine is null) throw new IOException("Reconnect this backup in Cloud services.");
        return await Task.Run(() => live ? engine.PrepareLiveShareAsync(items,progress,ct) : engine.PrepareShareAsync(items, progress, ct), ct);
    }

    internal async Task<ShareResult> ShareFromExplorerAsync(ShareBackup backup, IReadOnlyList<string> paths, ShareOptions options,
        IProgress<string> progress, CancellationToken ct)
    {
        var settings = backup.Settings;
        if (backup.Profile != this || !ShareBackups().Any(b => b.Profile == this && b.FolderJob?.Id == backup.FolderJob?.Id && b.ConnectorRoot?.Id == backup.ConnectorRoot?.Id && b.CustomName == backup.CustomName &&
            b.Settings.RootPath == settings.RootPath && b.Settings.BucketId == settings.BucketId && b.Settings.AccountId == settings.AccountId &&
            b.Settings.Prefix == settings.Prefix)) throw new IOException("This backup changed. Reopen sharing from Explorer.");
        var rootSelected = paths.Any(p => Path.TrimEndingDirectorySeparator(settings.RootPath).Equals(p, StringComparison.OrdinalIgnoreCase));
        var items = rootSelected ? Directory.GetFileSystemEntries(settings.RootPath).Where(p =>
            !PathRules.IsExcluded(Path.GetFileName(p), settings, Directory.Exists(p))).ToArray() : paths.ToArray();
        if (items.Length == 0) throw new IOException("This backup has no shareable items.");
        var selected = items.Select(p => PathRules.ValidateRelative(Path.GetRelativePath(settings.RootPath, p).Replace('\\', '/'))).ToArray();
        progress.Report("Checking cloud versions…");
        var location = backup.Location;
        var (session, owner) = await OpenTransferSessionAsync(location.Provider, location.AccountId, ct);
        using var lease = owner;
        var endpoint = session?.OpenEndpoint(location) ?? throw new IOException("Reconnect this connector in Cloud services.");
        var scope = session is IConnectorFolderScope scoped
            ? await scoped.GetFolderScopeAsync(location, ct)
            : new TransferFolderScope(settings.AccountId, location.Path);
        var prefix = scope.Path.Trim('/');
        var fullPaths = selected.Select(p => prefix.Length == 0 ? p : prefix + "/" + p).ToArray();
        var storage = backup.ConnectorRoot?.StorageIdentity ?? WebStorageScope.Id(location.Provider, scope.AccountScope, location.ContainerId);
        progress.Report("Checking available sharing permissions…");
        var gateway = await Web.FindShareGatewayAsync(storage, fullPaths, ct);
        if (options.Days == 0 && gateway?.CanSharePermanently != true)
            throw new IOException("Permanent links require storage access until disconnected. Choose a shorter duration.");
        var reviewed = backup.FolderJob is { } job
            ? await ReviewFolderJobForShare(job, endpoint, settings, items, progress, ct)
            : await ReviewWindowsBackupForShare(backup, items, progress, ct, gateway?.Hosted==true);
        var name = paths.Count == 1 ? Path.GetFileName(paths[0]) : $"{paths.Count} items";
        var expires = DateTimeOffset.UtcNow.AddDays(options.Days);
        NativeTarget Target(string relative) => new(relative, Directory.Exists(PathRules.FullPath(settings.RootPath, relative)));
        if (gateway is not null)
        {
            var grant = await Web.ReviewGatewayAsync(gateway, prefix, selected, reviewed, ct);
            if (options.Edit && !grant.CanEdit) throw new IOException("This connector gateway allows viewing only. Turn off editing to share.");
            var gatewayTargets = selected.Select(p => Target(p) with { Path = string.Join("/", new[] { prefix, p }.Where(s => s.Length > 0))[gateway.Prefix.Length..].Trim('/') }).ToArray();
            return await Web.CreateShareAsync(name, options, [], gateway, grant.Selection, options.Days == 0 ? null : expires, gatewayTargets, settings.BucketName, null, null, ct);
        }
        if (options.Edit) throw new IOException("Editing needs a connected gateway with text editing enabled for this location. Turn off editing to share a read-only link.");
        if (endpoint is not IWebReadGrantEndpoint grants)
            throw new IOException("Update the connector in Cloud services or connect a gateway for this backup.");
        var aliases = new Dictionary<string, string>(StringComparer.Ordinal);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in selected)
        {
            var leaf = path.Split('/')[^1];
            var alias = leaf;
            var counter = 1;
            while (!names.Add(alias)) alias = $"{Path.GetFileNameWithoutExtension(leaf)} ({++counter}){Path.GetExtension(leaf)}";
            aliases.Add(path, alias);
        }
        var entries = new List<WebFile>(reviewed.Count);
        var requestedExpiry = expires;
        foreach (var entry in reviewed)
        {
            ct.ThrowIfCancellationRequested();
            var parent = entry.RelativePath;
            while (!aliases.ContainsKey(parent)) parent = parent[..parent.LastIndexOf('/')];
            var path = aliases[parent] + entry.RelativePath[parent.Length..];
            var grant = entry.IsFolder ? null : await grants.CreateReadGrantAsync(entry, requestedExpiry, ct);
            if (!entry.IsFolder && (grant is null || !grant.Url.IsAbsoluteUri || grant.Url.Scheme != "https" ||
                grant.Url.UserInfo.Length + grant.Url.Fragment.Length != 0 || string.IsNullOrWhiteSpace(grant.Version) ||
                grant.ExpiresAt <= DateTimeOffset.UtcNow || grant.ExpiresAt > requestedExpiry))
                throw new InvalidDataException("The connector did not return a valid permission for this file version.");
            if (grant is not null && grant.ExpiresAt < expires) expires = grant.ExpiresAt;
            var id = WebWorkspace.Base64Url(SHA256.HashData(Encoding.UTF8.GetBytes(entry.RelativePath)));
            entries.Add(new(id, path, entry.Size, grant?.Version ?? entry.Version, entry.IsFolder, entry.ModifiedUtc, grant?.Url.AbsoluteUri, grant?.ExpiresAt));
            if (entries.Count == 1 || entries.Count % 25 == 0)
                progress.Report($"Preparing cloud permissions · {entries.Count:N0} of {reviewed.Count:N0}");
        }
        var targets = selected.Select(p => Target(p) with { Alias = aliases[p] }).ToArray();
        var registered = Web.Load()!.Folders.Where(f => f.ConnectionId is not null && f.Location.Provider == location.Provider &&
            f.Location.ContainerId == location.ContainerId && (f.Location.AccountId == location.AccountId || UsesBackupBucket(f.Location)))
            .OrderByDescending(f => f.Location.Path.Length).FirstOrDefault(f => fullPaths.All(path => f.Location.Path.Trim('/') is var parent &&
                (parent.Length == 0 || path == parent || path.StartsWith(parent + "/", StringComparison.Ordinal))));
        if (registered is not null && registered.Location.FolderId != location.FolderId && location.Provider != "b2") registered = null;
        var preferred = registered is null ? null : selected.Select((p, i) => Target(p) with { Path = fullPaths[i][registered.Location.Path.Trim('/').Length..].Trim('/') }).ToArray();
        return await Web.CreateShareAsync(name, options, entries, null, [], expires, targets, settings.BucketName, registered?.ConnectionId, preferred, ct);
    }
}
