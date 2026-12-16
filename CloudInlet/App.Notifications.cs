using System.Collections.Concurrent;
using CloudInlet.Core;
using CloudInlet.Core.Notifications;
using CloudInlet.Windows;
using Microsoft.Windows.AppLifecycle;
using Microsoft.Windows.AppNotifications;

namespace CloudInlet;

public partial class App
{
    private readonly ConnectorNotifications _connectorNotices = new();
    private int _catalogDirty = 1;
    private NotificationPreferences? _connectorPreferences;
    private void ConnectorNoticesChanged()
    {
        Interlocked.Exchange(ref _catalogDirty, 1);
        PumpNotifications();
    }

    internal async Task RestartForConnectorsAsync()
    {
        if (_controller is null || MainWindow is null || _exiting || _isUiSmoke) return;
        if (_updates?.Snapshot.State == Core.Updates.UpdateState.Installing)
            throw new InvalidOperationException("Wait for the CloudInlet update to finish before restarting.");
        var manager = _controller.Connectors;
        if (!manager.Snapshot.Installed.Keys.Any(manager.NeedsRestart))
        {
            MainWindow.ShowCloudServices();
            return;
        }
        using var current = System.Diagnostics.Process.GetCurrentProcess();
        var launch = new System.Diagnostics.ProcessStartInfo(Environment.ProcessPath!)
        {
            UseShellExecute = false,
            ArgumentList = { $"--wait-for-exit={current.Id},{current.StartTime.ToUniversalTime().Ticks}", "--show-services" }
        };
        if (_isUiLive)
            launch.ArgumentList.Add(Environment.GetCommandLineArgs().Contains("--connector-lab") ? "--connector-lab" : "--ui-live");
        using var child = System.Diagnostics.Process.Start(launch) ?? throw new IOException("CloudInlet could not restart.");
        await QuitAsync();
    }

    private WindowsNotifications? _notifications;
    private NotificationPolicy? _notificationPolicy;
    private bool _notificationCanInstallUpdates;
    private readonly ConcurrentQueue<NotificationCommand> _notificationCommands = new();
    private readonly TaskCompletionSource<NotificationCommand> _firstNotification = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _updatesInitialized = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Timer? _notificationTimer;
    private int _notificationPumpPending;
    private int _notificationPumpAgain;
    private bool _notificationCommandsReady;
    private string? _notificationRegistrationWarning;
    private string? _lastNotificationCommand;
    private DateTimeOffset _lastNotificationCommandUtc;
    private readonly object _notificationActivationGate = new();

    internal void PairingNotification(bool requested)
    {
        if (!_isUiSmoke && !_isUiLive && !_exiting && _notifications is { } notifications)
            _ = notifications.PublishAsync(NotificationPolicy.Pairing(requested));
    }

    private void RegisterNotifications()
    {
        try
        {
            _notifications = new WindowsNotifications(QueueNotificationCommand, message =>
            {
                _notificationRegistrationWarning = message;
                MainWindow?.ShowNotificationStatus(message);
            }, () => _controller?.Settings.Notifications ?? new());
            _notifications.Register();
        }
        catch (Exception)
        { _notificationRegistrationWarning = "Windows notifications are unavailable. Backup and updates will continue."; }
    }

    private void QueueNotificationCommand(NotificationCommand command)
    {
        if (_exiting || _isUiSmoke || _isUiLive) return;
        lock (_notificationActivationGate)
        {
            // The lifecycle and COM event can deliver the same startup invocation.
            var encoded = NotificationCommandCodec.Encode(command);
            var now = DateTimeOffset.UtcNow;
            if (_lastNotificationCommand == encoded && now - _lastNotificationCommandUtc < TimeSpan.FromSeconds(2)) return;
            _lastNotificationCommand = encoded; _lastNotificationCommandUtc = now;
            if (_notificationCommands.Count < 8) _notificationCommands.Enqueue(command);
            _firstNotification.TrySetResult(command);
        }
        DrainNotificationCommands();
    }

    private void DrainNotificationCommands()
    {
        if (!_notificationCommandsReady || MainWindow is not { } window || _exiting) return;
        window.DispatcherQueue.TryEnqueue(async () =>
        {
            while (!_exiting && _notificationCommands.TryDequeue(out var command))
                await RunNotificationCommandAsync(command);
        });
    }

    private async Task RunNotificationCommandAsync(NotificationCommand command)
    {
        if (_controller is null || MainWindow is null || _exiting) return;
        try
        {
            switch (command.Action)
            {
                case NotificationAction.ViewPairing: MainWindow.ShowWindow(); break;
                case NotificationAction.ViewActivity: MainWindow.ShowActivity(); MainWindow.ShowWindow(); break;
                case NotificationAction.ManageBackup: MainWindow.ShowBackupSettings(); break;
                case NotificationAction.OpenFolder:
                    MainWindow.ShowWindow();
                    if (_controller.Settings.IsConfigured) _controller.LaunchFolder();
                    else MainWindow.ShowBackupSettings();
                    break;
                case NotificationAction.RetrySync:
                    MainWindow.ShowActivity(); MainWindow.ShowWindow();
                    if (_controller.Settings.IsConfigured)
                    { await _controller.StartAsync(); await _controller.SyncNowAsync(); }
                    break;
                case NotificationAction.ViewConnectors: MainWindow.ShowCloudServices(); break;
                case NotificationAction.RestartConnectors: await RestartForConnectorsAsync(); break;
                case NotificationAction.ViewUpdates: MainWindow.ShowUpdates(); break;
                case NotificationAction.DownloadUpdate:
                case NotificationAction.InstallUpdate:
                    MainWindow.ShowUpdates();
                    await _updatesInitialized.Task.WaitAsync(_lifetime.Token);
                    if (!_exiting) await MainWindow.RunNotificationUpdateAsync(command.Action == NotificationAction.InstallUpdate, command.Version!);
                    break;
            }
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception) { MainWindow?.ShowNotificationStatus("This notification action could not finish. Review the current activity or update page and try again."); }
    }

    private void StartNotificationPolicy()
    {
        if (_notifications is null || _controller is null) return;
        _controller.Connectors.CatalogChanged += ConnectorNoticesChanged;
        _controller.Connectors.RegistryChanged += ConnectorNoticesChanged;
        _notificationPolicy = new(_controller.Snapshot, _controller.Activity);
        if (_notificationRegistrationWarning is { } warning) MainWindow?.ShowNotificationStatus(warning);
        _notificationTimer = new Timer(_ => PumpNotifications(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        PumpNotifications();
    }

    private void PumpNotifications()
    {
        if (_exiting || _notificationPolicy is null) return;
        if (Interlocked.Exchange(ref _notificationPumpPending, 1) != 0)
        { Interlocked.Exchange(ref _notificationPumpAgain, 1); return; }
        if (MainWindow is not { } window || !window.DispatcherQueue.TryEnqueue(async () =>
        {
            try
            {
                if (!_exiting && _controller is { } controller && _notifications is { } service && _notificationPolicy is { } policy)
                {
                    var preferences = controller.Settings.Notifications;
                    var batch = policy.Observe(controller.Snapshot, controller.Activity, _updates?.Snapshot, preferences, DateTimeOffset.UtcNow, _notificationCanInstallUpdates);
                    if (Interlocked.Exchange(ref _catalogDirty, 0) != 0 || _connectorPreferences != preferences)
                    {
                        _connectorPreferences = preferences;
                        var manager = controller.Connectors;
                        var available = controller.AvailableConnectorUpdates(false).ToHashSet();
                        var states = manager.Snapshot.Installed.Select(pair =>
                        {
                            var m = pair.Value.Current.Manifest;
                            string? next = null;
                            if (available.Contains(m.Id))
                            {
                                try { next = manager.Plan([m.Id], true).Ordered.FirstOrDefault(o => o.Manifest.Id == m.Id)?.Manifest.Version; }
                                catch (InvalidDataException) { /* Catalog changed while the list was open. */ }
                            }
                            return new ConnectorNoticeState(m.Id, m.Name, m.Version, next, manager.NeedsRestart(m.Id));
                        }).ToArray();
                        var connectors = _connectorNotices.Observe(states, preferences);
                        batch = new([.. batch.Notices, .. connectors.Notices], [.. batch.ClearGroups, .. connectors.ClearGroups]);
                    }
                    await service.PublishAsync(batch);
                    if (!_exiting) _notificationTimer?.Change(policy.HasPending ? TimeSpan.FromSeconds(3) : Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
                }
            }
            finally
            {
                Interlocked.Exchange(ref _notificationPumpPending, 0);
                if (Interlocked.Exchange(ref _notificationPumpAgain, 0) != 0) PumpNotifications();
            }
        })) Interlocked.Exchange(ref _notificationPumpPending, 0);
    }

    private void ReadNotificationLifecycleActivation()
    {
        try
        {
            var activation = AppInstance.GetCurrent().GetActivatedEventArgs();
            if (activation.Kind == ExtendedActivationKind.AppNotification && activation.Data is AppNotificationActivatedEventArgs arguments &&
                NotificationCommandCodec.TryDecode(arguments.Argument, out var command)) QueueNotificationCommand(command);
        }
        catch (Exception) { /* Registration or lifecycle support must not prevent normal backup startup. */ }
    }

    private void Updates_NotificationChanged(CloudInlet.Core.Updates.UpdateSnapshot snapshot) => PumpNotifications();
}
