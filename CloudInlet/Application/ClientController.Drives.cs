using System.Collections.Concurrent;
using CloudInlet.Connectors;
using CloudInlet.Core.Connectors;
using CloudInlet.Core.Transfers;
using CloudInlet.Windows.Drives;
using Fsp;

namespace CloudInlet.Application;

public sealed partial class ClientController
{
    internal const ConnectorCapabilities DriveCapabilities = ConnectorCapabilities.Browse | ConnectorCapabilities.Read;
    internal sealed record DriveSelection(char Letter, TransferLocation Location, string Account);
    private sealed record Mount(FileSystemHost Host, IDisposable? Session, CancellationTokenSource Lifetime);
    private readonly SemaphoreSlim _driveGate = new(1);
    private readonly ConcurrentDictionary<char, DriveSelection> _driveSelections = new();
    private readonly Dictionary<char, Mount> _mounts = new();
    internal DriveSelection[] VirtualDrives => _driveSelections.Values.OrderBy(x => x.Letter).ToArray();

    internal static bool HasDriveRuntime => DriveRuntime.Installed;

    internal char[] FreeDriveLetters()
    {
        var taken = Environment.GetLogicalDrives().Select(path => char.ToUpperInvariant(path[0])).ToHashSet();
        return "DEFGHIJKLMNOPQRSTUVWXYZ".Where(c => !taken.Contains(c) && !_driveSelections.ContainsKey(c)).ToArray();
    }

    private void EnsureDrivesClosed(string provider, string account)
    {
        foreach (var drive in _driveSelections.Values)
            if (drive.Location.Provider == provider && drive.Location.AccountId == account)
                throw new IOException($"Eject {drive.Letter}: in Files before disconnecting this account.");
    }

    internal async Task MountDriveAsync(char letter, TransferLocation location, CancellationToken token)
    {
        using var operation = CancellationTokenSource.CreateLinkedTokenSource(token, _lifetime.Token);
        await _driveGate.WaitAsync(operation.Token);
        try
        {
            if (!FreeDriveLetters().Contains(letter)) throw new IOException("Choose an available drive letter from D to Z.");
            if (location.Provider == "local") throw new IOException("Choose a connected cloud location.");
            TransferValidation.ValidateLocation(location);
            if (Core.Sync.ConnectorPaths.IsExcluded(location.Path, Array.Empty<string>()))
                throw new IOException("Choose a folder outside CloudInlet's reserved storage.");
            var provider = Connectors.AvailableProviders(DriveCapabilities).SingleOrDefault(p => p.Id == location.Provider)
                ?? throw new IOException("Choose a connected service that supports browsing and reading files.");
            var account = ServiceAccounts(provider).SingleOrDefault(a => a.Id == location.AccountId);
            if (account.Id is null) throw new IOException("Reconnect the selected account in Cloud services.");
            if (!HasDriveRuntime) throw new IOException("Install the WinFsp runtime to mount a virtual drive.");
            var lifetime = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
            _driveSelections[letter] = new(letter, location, account.Name);
            IDisposable? session = null;
            FileSystemHost? host = null;
            try
            {
                var opened = await OpenTransferEndpointAsync(location, operation.Token);
                session = opened.Owner;
                if (opened.Endpoint.Location != location) throw new IOException("The selected cloud location changed. Select it again.");
                var label = location.DisplayName;
                if (label.Length > 32) label = label[..(char.IsHighSurrogate(label[31]) ? 31 : 32)];
                await Task.Run(async () =>
                {
                    var drive = new ReadOnlyCloudDrive(opened.Endpoint, label, lifetime.Token);
                    host = DriveRuntime.Prepare(drive, letter);
                    await drive.CheckRootAsync(operation.Token).ConfigureAwait(false);
                    operation.Token.ThrowIfCancellationRequested();
                    if (host.Mount(letter + ":") < 0) throw new IOException($"Windows could not mount drive {letter}. Check WinFsp and try another letter.");
                }, operation.Token);
                operation.Token.ThrowIfCancellationRequested();
                _mounts.Add(letter, new(host!, session, lifetime));
            }
            catch
            {
                lifetime.Cancel();
                try { if (host is not null) await Task.Run(host.Dispose); }
                finally
                {
                    _driveSelections.TryRemove(letter, out _);
                    lifetime.Dispose();
                    session?.Dispose();
                }
                throw;
            }
        }
        finally { _driveGate.Release(); }
    }

    internal async Task EjectDriveAsync(char letter)
    {
        await _driveGate.WaitAsync();
        try { await UnmountAsync(letter); }
        finally { _driveGate.Release(); }
    }

    private async Task UnmountAsync(char letter)
    {
        if (!_mounts.TryGetValue(letter, out var mount)) return;
        mount.Lifetime.Cancel();
        // Stop the dispatcher and drain callbacks before disposing a private connector session.
        await Task.Run(mount.Host.Dispose);
        _mounts.Remove(letter);
        _driveSelections.TryRemove(letter, out _);
        mount.Lifetime.Dispose();
        mount.Session?.Dispose();
    }

    private async Task EjectAllDrivesAsync()
    {
        await _driveGate.WaitAsync();
        try
        {
            foreach (var letter in _mounts.Keys.ToArray()) await UnmountAsync(letter);
        }
        finally { _driveGate.Release(); }
    }
}
