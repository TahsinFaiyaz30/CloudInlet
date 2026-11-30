using System.Security.Cryptography;
using System.Text.Json;
using CloudInlet.Connectors;
using CloudInlet.Core;
using CloudInlet.Core.Connectors;
using CloudInlet.Core.Sync;
using CloudInlet.Core.Transfers;

namespace CloudInlet.Application;

internal sealed record PurgeAccount(string Provider, string AccountId, string Label, string? Issue, byte[]? Logo);

public sealed partial class ClientController
{
    internal IReadOnlyList<PurgeAccount> PurgeAccounts()
    {
        var saved = new List<(string Provider, string Id, string Name)>();
        if (Settings.IsConfigured && File.Exists(Path.Combine(_storage.DirectoryPath, "credentials.dpapi")))
            saved.Add(("b2", Settings.AccountId, Settings.BucketName));
        saved.AddRange(_backupProfiles.Values.Where(p => p.Settings.IsConfigured).Select(p => ("b2", p.BackupAccountId, p.Settings.BucketName)));
        saved.AddRange(OneDriveAccounts.Select(a => ("onedrive", a.Id, a.Name)));
        var vault = Path.Combine(_storage.DirectoryPath, "ConnectorAccounts");
        if (Directory.Exists(vault))
            foreach (var file in Directory.EnumerateFiles(vault, "*.dpapi"))
            {
                var id = Path.GetFileNameWithoutExtension(file);
                if (id != "local" && ConnectorFormat.ValidId(id)) saved.AddRange(CustomAccounts(id).Select(a => (id, a.Id, a.Name)));
            }
        return saved.DistinctBy(a => (a.Provider, a.Id)).Select(a =>
        {
            var manifest = Connectors.Snapshot.Installed.GetValueOrDefault(a.Provider)?.Current.Manifest;
            var issue = Connectors.Issue(a.Provider);
            if (issue is null && Connectors.NeedsRestart(a.Provider)) issue = "Restart CloudInlet to use the updated connector.";
            if (issue is null && manifest?.Capabilities.HasFlag(ConnectorCapabilities.Purge) != true) issue = "This connector does not support cloud purge.";
            return new PurgeAccount(a.Provider, a.Id, (manifest?.Name ?? a.Provider) + " · " + AccountLabel(a.Provider, a.Id, a.Name), issue, manifest?.LogoPng);
        }).OrderBy(a => a.Label, StringComparer.CurrentCultureIgnoreCase).ToArray();
    }

    private async Task<(ITransferEndpoint Endpoint, IDisposable? Owner)> OpenPurgeEndpointAsync(TransferLocation scope, CancellationToken token)
    {
        EnsureSettingsHealthy();
        TransferValidation.ValidateLocation(scope);
        var account = PurgeAccounts().SingleOrDefault(a => a.Provider == scope.Provider && a.AccountId == scope.AccountId)
            ?? throw new InvalidOperationException("Select a configured cloud account for purge.");
        if (account.Issue is not null) throw new NotSupportedException(account.Issue);
        var (session, owner) = await OpenTransferSessionAsync(scope.Provider, scope.AccountId, token);
        try
        {
            await ConnectorTransferRoute.GetScopeAsync(session!, scope, token);
            var endpoint = session!.OpenEndpoint(scope);
            if (endpoint.Location != scope || endpoint is not IConnectorPurgeEndpoint)
                throw new NotSupportedException("The connector does not support purge at this location.");
            return (endpoint, owner);
        }
        catch { owner?.Dispose(); throw; }
    }

    private Func<TransferEntry, bool> PurgeBackupProtection(TransferLocation location)
    {
        var roots = BackupProfiles.Where(p => p.UsesBackupBucket(location)).Select(p => p.Settings)
            .SelectMany(s => s.CustomBackups.Select(folder => s with { Prefix = folder.Prefix, RootPath = folder.SourcePath }).Prepend(s)).ToArray();
        var prefix = location.Path.Length == 0 ? "" : location.Path.TrimEnd('/') + "/";
        return entry =>
        {
            var key = prefix + entry.RelativePath.TrimEnd('/');
            return roots.Any(root => key == root.Prefix.TrimEnd('/') || key.StartsWith(root.Prefix, StringComparison.Ordinal) &&
                !PathRules.IsExcluded(key[root.Prefix.Length..], root, entry.IsFolder));
        };
    }

    internal async Task<bool> SupportsVersionPurgeAsync(TransferLocation scope, CancellationToken token)
    {
        var (endpoint, owner) = await OpenPurgeEndpointAsync(scope, token);
        using (owner) return endpoint is IConnectorVersionPurgeEndpoint;
    }

    internal async Task<CloudPurgePreview> PreviewPurgeAsync(TransferLocation scope, IReadOnlyList<CloudPurgeRule> rules, CancellationToken token, bool includeVersions = false)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, _lifetime.Token);
        var (endpoint, owner) = await OpenPurgeEndpointAsync(scope, linked.Token);
        using (owner) return await CloudPurgePreview.CreateAsync(endpoint, rules, PurgeBackupProtection(scope), linked.Token, includeVersions).ConfigureAwait(false);
    }

    internal async Task<CloudPurgeResult> PurgeReviewedAsync(CloudPurgePreview preview, IProgress<long>? progress, CancellationToken token)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, _lifetime.Token);
        await _operations.WaitAsync(linked.Token);
        try
        {
            var (endpoint, owner) = await OpenPurgeEndpointAsync(preview.Location, linked.Token);
            using (owner)
            {
                var protection = PurgeBackupProtection(preview.Location);
                if (UsesBackupBucket(preview.Location))
                {
                    if (_engine is not null) await _engine.WaitForCurrentCycleAsync(linked.Token);
                    foreach (var runtime in _customRoots.Values) await runtime.Engine.WaitForCurrentCycleAsync(linked.Token);
                }
                var result = await preview.ExecuteAsync(endpoint, protection, progress, linked.Token);
                AddActivity(new(DateTimeOffset.UtcNow, ActivityKind.Delete, preview.Location.DisplayName,
                    $"Cloud purge confirmed {result.Removed:N0} removals. Unconfirmed: {result.Unconfirmed:N0}."));
                return result;
            }
        }
        finally { _operations.Release(); }
    }

    private string PurgeRulesPath(TransferLocation scope)
    {
        TransferValidation.ValidateLocation(scope);
        var id = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new[] { scope.Provider, scope.AccountId, scope.ContainerId, scope.FolderId, scope.Path })));
        return Path.Combine(_storage.DirectoryPath, "CloudPurgeRules", id + ".json");
    }
    internal CloudPurgeRule[] LoadPurgeRules(TransferLocation scope)
    {
        var path = PurgeRulesPath(scope);
        return File.Exists(path) ? JsonSerializer.Deserialize<CloudPurgeRule[]>(File.ReadAllBytes(path)) ?? [] : [];
    }
    internal void SavePurgeRules(TransferLocation scope, IReadOnlyList<CloudPurgeRule> rules)
    {
        if (rules.Count > 4096) throw new InvalidDataException("A cloud location supports up to 4,096 purge rules.");
        foreach (var rule in rules) rule.Compile();
        var path = PurgeRulesPath(scope);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        ClientStorage.AtomicWrite(path, JsonSerializer.SerializeToUtf8Bytes(rules));
    }
}
