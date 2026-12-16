using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;
using CloudInlet.Core;
using CloudInlet.Core.Sync;
using CloudInlet.Core.Transfers;

namespace CloudInlet.Application;

public sealed partial class ClientController
{
    private long _accountsVersion;
    internal long AccountsVersion => Interlocked.Read(ref _accountsVersion);
    private void AccountsChanged()
    {
        Interlocked.Increment(ref _accountsVersion);
        NotifyChanged(force: true);
    }

    private readonly string? _backupProfileId;
    private readonly ClientController? _accountOwner;
    private readonly ConcurrentDictionary<string, ClientController> _backupProfiles = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _accountEdit = new(1, 1);
    internal string BackupAccountId => _backupProfileId ?? Settings.AccountId;
    internal IEnumerable<ClientController> BackupProfiles => _backupProfiles.Values.Prepend(this);
    internal ClientController? FindBackupProfile(string? id) => id is null ? null :
        (_backupProfiles.TryGetValue(id, out var profile) ? profile : id == BackupAccountId ? this : null);
    private string ProfileDirectory => Path.Combine(_storage.DirectoryPath, "BackupAccounts");

    private void LoadBackupProfiles()
    {
        if (!Directory.Exists(ProfileDirectory)) return;
        foreach (var path in Directory.EnumerateDirectories(ProfileDirectory))
        {
            var id = Path.GetFileName(path);
            if (!(Guid.TryParseExact(id, "N", out _) || id.Length == 64 && id.All(Uri.IsHexDigit)) || new DirectoryInfo(path).LinkTarget is not null ||
                !(File.Exists(Path.Combine(path, "settings.json")) || File.Exists(Path.Combine(path, "settings.json.bak")))) continue;
            _backupProfiles[id] = OpenProfile(id, path);
        }
    }

    private ClientController OpenProfile(string id, string path)
    {
        var profile = new ClientController(new ClientStorage(path), _unregisterSyncRoot, false, _cloudPauseReason,
            Connectors, _connectorTransport, id, this);
        profile.Changed += BackupProfileChanged;
        return profile;
    }

    private void BackupProfileChanged(object? sender, EventArgs args)
    {
        if (_lifetime.IsCancellationRequested) return;
        PublishAggregate();
    }

    internal async Task<BackupTransferOutcome?> DisconnectBackupAccountAsync(ClientController profile, DisconnectMode mode, CancellationToken token)
    {
        await _accountEdit.WaitAsync(token);
        try
        {
            var id = profile.BackupAccountId;
            if (CloudTransferJobs.Any(j => j.Plan.IsFolderBackup && j.Plan.Destination.Provider == "b2" && j.Plan.Destination.AccountId == id))
                throw new IOException("Stop the scheduled folder backups using this account before disconnecting.");
            foreach (var job in CloudTransferJobs.Where(j => j.State is TransferJobState.Running or TransferJobState.Discovering &&
                new[] { j.Plan.Source, j.Plan.Destination }.Any(l => l.Provider == "b2" && l.AccountId == id)))
                await PauseCloudTransferAsync(job.Plan.Id);
            var result = await profile.DisconnectAsync(mode, token);
            AccountsChanged();
            return result;
        }
        finally { _accountEdit.Release(); }
    }

    internal async Task<ClientController> SaveBackupAccountAsync(ClientController? selected, string keyId,
        string key, string bucket, string localFolder, string prefix, CancellationToken token, string? transferAccount = null)
    {
        await _accountEdit.WaitAsync(token);
        ClientController? created = null;
        try
        {
            CloudInlet.Connectors.ConnectorAccount? legacy = null;
            if (transferAccount is not null)
            {
                lock (_connectorVaultGate) legacy = ReadAccounts("b2").Single(a => a.Id == transferAccount);
                if (transferAccount.Length != 64 || !transferAccount.All(Uri.IsHexDigit) || string.IsNullOrWhiteSpace(legacy.PhysicalAccountId))
                    throw new IOException("Reconnect this transfer account before enabling folder backups.");
            }
            var target = legacy is null ? (selected ?? _backupProfiles.Values.FirstOrDefault(p => !p.Settings.IsConfigured &&
                Path.TrimEndingDirectorySeparator(p.Settings.RootPath).Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(localFolder)), StringComparison.OrdinalIgnoreCase))
                ?? (!Settings.IsConfigured ? this : null)) : FindBackupProfile(transferAccount);
            if (target is null)
            {
                var id = transferAccount ?? Guid.NewGuid().ToString("N");
                created = target = OpenProfile(id, Path.Combine(ProfileDirectory, id));
            }
            foreach (var other in BackupProfiles.Where(p => p != target && p.Settings.IsConfigured))
                foreach (var path in other.Settings.CustomBackups.Select(f => f.SourcePath).Prepend(other.Settings.RootPath))
                    if (IsNested(localFolder, path) || IsNested(path, localFolder))
                        throw new IOException("Choose a separate local folder for this account. This folder is already used by " + other.Settings.BucketName + ".");
            await target.ConnectAsync(keyId, key, bucket, localFolder, prefix, token, legacy?.PhysicalAccountId);
            if (created is not null)
            {
                _backupProfiles[created.BackupAccountId] = created;
                created = null;
            }
            if (legacy is not null)
                lock (_connectorVaultGate) WriteAccounts("b2", ReadAccounts("b2").Where(a => a.Id != legacy.Id).ToArray());
            AccountsChanged();
            return target;
        }
        finally
        {
            if (created is not null) { created.Changed -= BackupProfileChanged; await created.DisposeAsync(); }
            _accountEdit.Release();
        }
    }

    private sealed record AccountPreference(string Provider, string Account, string Label, bool Default);
    private AccountPreference[]? _accountPreferences;
    private string PreferencesPath => Path.Combine(_storage.DirectoryPath, "account-preferences.json");
    private AccountPreference[] AccountPreferences => _accountPreferences ??= File.Exists(PreferencesPath)
        ? JsonSerializer.Deserialize<AccountPreference[]>(File.ReadAllBytes(PreferencesPath))
            ?? throw new InvalidDataException("Saved account preferences could not be read.") : [];
    internal string AccountLabel(string provider, string account, string fallback)
    {
        lock (_connectorVaultGate) return AccountPreferences.FirstOrDefault(p =>
            p.Provider == provider && p.Account == account && p.Label.Length > 0)?.Label ?? fallback;
    }
    internal string? DefaultAccount(string provider)
    {
        lock (_connectorVaultGate) return AccountPreferences.FirstOrDefault(p => p.Provider == provider && p.Default)?.Account;
    }
    internal async Task UpdateAccountLabelAsync(string provider, string account, string label, bool makeDefault)
    {
        label = label.Trim();
        if (label.Length > 120) throw new ArgumentException("Use an account name of up to 120 characters.");
        lock (_connectorVaultGate)
        {
            var preferences = AccountPreferences.Where(p => p.Provider != provider || p.Account != account)
                .Select(p => makeDefault && p.Provider == provider ? p with { Default = false } : p)
                .Append(new(provider, account, label, makeDefault || DefaultAccount(provider) == account)).ToArray();
            ClientStorage.AtomicWrite(PreferencesPath, JsonSerializer.SerializeToUtf8Bytes(preferences));
            _accountPreferences = preferences;
        }
        AccountsChanged();
        await RefreshAccountDrivesAsync(provider, account);
    }

    internal void ForgetServiceAccount(string provider, string account)
    {
        EnsureDrivesClosed(provider, account);
        if (provider == "b2" && FindBackupProfile(account)?.Settings.IsConfigured == true)
            throw new IOException("Use Disconnect on this account to choose what happens to its local files.");
        if (CloudTransferJobs.Any(j => (j.Plan.IsFolderBackup || j.State is not (TransferJobState.Completed or TransferJobState.Cancelled)) &&
            new[] { j.Plan.Source, j.Plan.Destination }.Any(l => l.Provider == provider && l.AccountId == account)))
            throw new IOException("Finish or cancel the jobs using this account first.");
        if (provider == "onedrive")
        {
            lock (_oneDriveVaultGate)
            {
                _storage.SaveOneDriveConnections(OneDriveAccounts.Where(a => a.Id != account).ToArray());
                _oneDriveClients.TryRemove(account, out _);
            }
        }
        else lock (_connectorVaultGate) WriteAccounts(provider, ReadAccounts(provider).Where(a => a.Id != account).ToArray());
        lock (_connectorVaultGate)
        {
            var remaining = AccountPreferences.Where(a => a.Provider != provider || a.Account != account).ToArray();
            ClientStorage.AtomicWrite(PreferencesPath, JsonSerializer.SerializeToUtf8Bytes(remaining));
            _accountPreferences = remaining;
        }
        AccountsChanged();
    }
}
