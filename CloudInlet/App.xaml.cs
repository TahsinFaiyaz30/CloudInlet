using CloudInlet.Application;
using CloudInlet.Core;
using CloudInlet.Core.Updates;
using Microsoft.UI.Xaml;
using CloudInlet.Views;
using CloudInlet.Windows;
using System.IO.Pipes;
using System.Security.Principal;
using System.Text;
using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace CloudInlet;

public partial class App : Microsoft.UI.Xaml.Application
{
    public static MainWindow? MainWindow { get; private set; }
    private ClientController? _controller;
    private string _clientDataDirectory = BuildInfo.DefaultDataDirectory;
    private StartupIssueWindow? _startupIssue;
    private UpdateCoordinator? _updates;
    private TrayWindow? _trayWindow;
    private TrayContextMenuWindow? _trayContextMenu;
    private TrayIconActions? _trayActions;
    private TrayIcon? _trayIcon;
    private Mutex? _singleInstance;
    private CancellationTokenSource _lifetime = new();
    private string _pipeName = "";
    private bool _exiting;
    private int _trayUpdatePending;
    private int _isolatedFailurePending;
    private bool _isUiSmoke;
    private bool _isUiLive;
    private bool _startupCompleted;
    private string? _smokeTheme;
    private string _startupStage = "Initialize application";
    private readonly DateTimeOffset _startupUtc = DateTimeOffset.UtcNow;

    public App()
    {
        InitializeComponent();
        UnhandledException += (_, args) =>
        {
            args.Handled = true;
            if (_isUiSmoke || _isUiLive)
            {
                _ = FailIsolatedStartupAsync(args.Exception, _startupCompleted ? "Unhandled UI exception" : _startupStage);
                return;
            }
            // A failed secondary launch has no window or controller to surface an
            // exception. Do not leave a headless shutdown helper running forever.
            if (MainWindow is null) { Environment.ExitCode = 1; Exit(); return; }
            _controller?.Pause();
            MainWindow?.ShowWindow();
            if (MainWindow?.Content is FrameworkElement content)
                content.DispatcherQueue.TryEnqueue(async () =>
                {
                    var dialog = new Microsoft.UI.Xaml.Controls.ContentDialog { Title = "CloudInlet needs attention",
                        Content = args.Message, CloseButtonText = "Close", XamlRoot = content.XamlRoot };
                    try { await dialog.ShowAsync(); } catch { }
                });
        };
    }

    protected override async void OnLaunched(LaunchActivatedEventArgs args)
    {
        var commandLine = Environment.GetCommandLineArgs();
        if (commandLine.FirstOrDefault(value => value.StartsWith("--wait-for-exit=", StringComparison.Ordinal)) is { } waitArgument)
        {
            var fields = waitArgument[16..].Split(',');
            if (fields.Length != 2 || !int.TryParse(fields[0], out var parentId) || !long.TryParse(fields[1], out var parentStart))
            { Environment.ExitCode = 64; Exit(); return; }
            try
            {
                using var parent = Process.GetProcessById(parentId);
                if (parent.StartTime.ToUniversalTime().Ticks == parentStart)
                    await parent.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(60));
            }
            catch (ArgumentException) { /* The reviewed parent has already exited. */ }
            catch (Exception) { Environment.ExitCode = 1; Exit(); return; }
        }
        var isSmoke = commandLine.Contains("--ui-smoke");
        var backupPreview = isSmoke && commandLine.Contains("--backup-preview");
        var activityPreview = isSmoke && (backupPreview || commandLine.Contains("--activity-preview"));
        var connectorLab = commandLine.Contains("--connector-lab");
        var labId = connectorLab ? Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(AppContext.BaseDirectory.ToUpperInvariant())))[..16] : "";
        var isLive = connectorLab || commandLine.Contains("--ui-live");
        var smokeTheme = commandLine.FirstOrDefault(arg => arg.StartsWith("--ui-smoke-theme=", StringComparison.Ordinal))?[17..]
            ?? (activityPreview ? "Dark" : null);
        _isUiSmoke = isSmoke;
        _isUiLive = isLive;
        _smokeTheme = smokeTheme;
        if (commandLine.Contains("--store-parity-probe"))
        {
            Environment.ExitCode = await StoreParityValidation.RunAsync(commandLine);
            Exit(); return;
        }
        if (commandLine.Contains("--unregister-notifications"))
        {
            Environment.ExitCode = await WindowsNotifications.RemoveRegistrationAsync() ? 0 : 1;
            Exit(); return;
        }
        if (commandLine.Contains("--notification-smoke"))
        {
            var output = commandLine.FirstOrDefault(value => value.StartsWith("--validation-output=", StringComparison.Ordinal))?[20..]
                ?? Path.Combine(Environment.CurrentDirectory, "Evidence");
            try { Environment.ExitCode = await NativeNotificationValidation.RunAsync(output) ? 0 : 1; }
            catch (Exception) { Environment.ExitCode = 1; }
            Exit(); return;
        }
        if (commandLine.Contains("--store-runtime-smoke"))
        {
            var directory = commandLine.FirstOrDefault(argument => argument.StartsWith("--validation-output=", StringComparison.Ordinal))?[20..]
                ?? Path.Combine(Environment.CurrentDirectory, "artifacts", "store-runtime-smoke");
            Directory.CreateDirectory(directory);
            try
            {
                if (!UpdateInstallation.IsPackaged || UpdateInstallation.Load().Identity.InstallerKind != UpdateInstallerKind.Store)
                    throw new InvalidOperationException("The Store test must run with Windows package identity.");
                RegisterNotifications();
                if (_notificationRegistrationWarning is not null)
                    throw new InvalidOperationException("The packaged Windows notification registration failed.");
                var package = global::Windows.ApplicationModel.Package.Current;
                var startup = await global::Windows.ApplicationModel.StartupTask.GetAsync(BuildInfo.StartupTaskId);
                var installed = Path.TrimEndingDirectorySeparator(Path.GetFullPath(package.InstalledLocation.Path));
                if (!installed.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(AppContext.BaseDirectory)), StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("The Windows package location does not match the executing application.");
                var verifyConnectors = commandLine.Contains("--verify-connectors");
                if (verifyConnectors)
                {
                    if (package.Id.Name != "CloudInlet.LocalValidation") throw new InvalidOperationException("A separate test package identity is required.");
                    var expected = Path.Combine(global::Windows.Storage.ApplicationData.Current.LocalFolder.Path, "ProviderPacks", BuildInfo.Flavor);
                    if (ClientController.ProfileConnectorDirectory != expected || Path.Exists(expected))
                        throw new InvalidOperationException("A fresh package-local connector directory is required.");
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
                    await Validation.ConnectorAcquisitionCheck.RunAsync(ClientController.ProfileConnectorManager, expected, timeout.Token);
                }
                await File.WriteAllTextAsync(Path.Combine(directory, "complete.json"), JsonSerializer.Serialize(new
                {
                    version = BuildInfo.Version, packageName = package.Id.Name, packageFamilyName = package.Id.FamilyName,
                    installerKind = "Store", startupTaskId = startup.TaskId, startupState = startup.State.ToString(),
                    notificationRegistration = true, connectorLifecycleVerified = verifyConnectors,
                    activation = Microsoft.Windows.AppLifecycle.AppInstance.GetCurrent().GetActivatedEventArgs().Kind.ToString(),
                    completedUtc = DateTimeOffset.UtcNow
                }));
                Environment.ExitCode = 0;
            }
            catch (Exception error)
            {
                Environment.ExitCode = 1;
                await File.WriteAllTextAsync(Path.Combine(directory, "failure.txt"), error.ToString());
            }
            if (_notifications is not null) await _notifications.DisposeAsync();
            Exit(); return;
        }
        if (isSmoke && commandLine.Contains("--tray-focus-smoke"))
        {
            try
            {
                Environment.ExitCode = await TrayFocusValidation.RunAsync(Path.Combine(Environment.CurrentDirectory, "artifacts", "tray-focus-smoke")) ? 0 : 1;
            }
            catch (Exception error)
            {
                var output = Path.Combine(Environment.CurrentDirectory, "artifacts", "tray-focus-smoke");
                Directory.CreateDirectory(output);
                await File.WriteAllTextAsync(Path.Combine(output, "failure.txt"), DescribeIsolatedFailure(error, "Validate native tray focus"));
                Environment.ExitCode = 1;
            }
            Exit();
            return;
        }
        if (isSmoke && smokeTheme is not (null or "Dark" or "Light"))
        {
            Environment.ExitCode = 64;
            Exit();
            return;
        }
        if (isSmoke && commandLine.Contains("--picker-smoke"))
        {
            try
            {
                var passed = await NativePickerValidation.RunAsync(Path.Combine(Environment.CurrentDirectory, "artifacts", "picker-smoke"));
                Environment.ExitCode = passed ? 0 : 1;
            }
            catch (Exception error)
            {
                var output = Path.Combine(Environment.CurrentDirectory, "artifacts", "picker-smoke");
                Directory.CreateDirectory(output);
                await File.WriteAllTextAsync(Path.Combine(output, "failure.txt"), DescribeIsolatedFailure(error, "Validate native chooser"));
                Environment.ExitCode = 1;
            }
            Exit();
            return;
        }
        if (isSmoke && smokeTheme is null)
        {
            await RunUiSmokeSuiteAsync(commandLine.Contains("--ui-smoke-tray"));
            Exit();
            return;
        }
        if (!(isSmoke || isLive))
        {
            try
            {
                var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                var relative = BuildInfo.Flavor == "Debug" ? Path.Combine("Debug", "Client", "Updates") : Path.Combine("Client", "Updates");
                if (new[] { "CloudBay", "CloudInlet" }.Any(brand => WindowsUpdateInstaller.IsInstallationInProgress(Path.Combine(local, brand, relative))))
                { Exit(); return; }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            { /* An unavailable update cache must not prevent normal backup startup. */ }
        }
        var isolationSuffix = backupPreview ? ".BackupPreview" : activityPreview ? ".ActivityPreview" : isSmoke ? ".UiSmoke." + smokeTheme : connectorLab ? ".ConnectorLab." + labId : isLive ? ".UiLive" : BuildInfo.PipeSuffix;
        var sid = WindowsIdentity.GetCurrent().User?.Value ?? Environment.UserName;
        // Keep the published CloudBay instance identity so old installers stop this client safely,
        // and old/new apphosts cannot run competing engines against the same saved sync roots.
        _pipeName = "CloudBay.Client." + sid + isolationSuffix;
        if (commandLine.Contains("--shutdown"))
        {
            Environment.ExitCode = ClientActivation.ExitCode(await ClientActivation.SendAsync(_pipeName, "quit"));
            Exit(); return;
        }
        string? shareCommand = null;
        global::Windows.ApplicationModel.DataTransfer.ShareTarget.ShareOperation? shareOperation = null;
        if (!(isSmoke || isLive))
        {
            try { (shareCommand, shareOperation) = await ReadShareActivationAsync(commandLine); }
            catch (Exception error)
            {
                _startupIssue = new StartupIssueWindow();
                try { await _startupIssue.ShowErrorAsync(error); }
                finally { Exit(); }
                return;
            }
        }
        _singleInstance = new Mutex(true, @"Local\CloudBay.Client." + sid + isolationSuffix, out var first);
        if (!first)
        {
            if (!(isSmoke || isLive) && commandLine.Any(value => value.StartsWith("----AppNotificationActivated:", StringComparison.Ordinal)))
            {
                RegisterNotifications();
                ReadNotificationLifecycleActivation();
                try
                {
                    var notification = await _firstNotification.Task.WaitAsync(TimeSpan.FromSeconds(5));
                    Environment.ExitCode = ClientActivation.ExitCode(await ClientActivation.SendAsync(_pipeName,
                        CloudInlet.Core.Notifications.NotificationCommandCodec.Encode(notification)));
                }
                catch (TimeoutException) { Environment.ExitCode = 2; }
                if (_notifications is not null) await _notifications.DisposeAsync();
                Exit(); return;
            }
            var activation = shareCommand ?? ClientLaunchPolicy.SecondaryCommand(commandLine);
            Environment.ExitCode = ClientActivation.ExitCode(await ClientActivation.SendAsync(_pipeName, activation, timeout: TimeSpan.FromSeconds(15)));
            if (shareOperation is not null)
            {
                if (Environment.ExitCode == 0) shareOperation.ReportCompleted();
                else shareOperation.ReportError("Restart CloudInlet and try sharing again.");
            }
            Exit(); return;
        }
        try
        {
            if (!(isSmoke || isLive))
            {
                _startupStage = "Open saved profile";
                _clientDataDirectory = SavedProfileLocation.Resolve(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    BuildInfo.Flavor, UpgradeBaseline.Require);
                RegisterNotifications();
                ReadNotificationLifecycleActivation();
            }
            _startupStage = "Initialize client state";
            // Validation/live tools share this private legacy path and pipe protocol across apphost aliases.
            var isolatedStorage = connectorLab ? new ClientStorage(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "CloudInlet", "ConnectorLabs", labId)) : isSmoke || isLive ? new ClientStorage(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "CloudBay", isSmoke ? "UiValidation" : "UiLive", isSmoke ? Guid.NewGuid().ToString("N") : "Client")) : new ClientStorage(_clientDataDirectory);
            _controller = new ClientController(isolatedStorage, manageStartup: !(isSmoke || isLive));
            _startupStage = "Create main window";
            MainWindow = new MainWindow(_controller);
            if (!(isSmoke || isLive))
            {
                try
                {
                    var installation = UpdateInstallation.Load();
                    var updateDirectory = Path.Combine(_clientDataDirectory, "Updates");
                    var installer = installation.CanInstall ? new WindowsUpdateInstaller(installation, updateDirectory,
                        ReadRestartPreferenceAsync,
                        () => MainWindow.DispatcherQueue.TryEnqueue(() => _ = QuitAsync())) : null;
                    _updates = new UpdateCoordinator(installation.Identity, updateDirectory, installer,
                        verifyMaintenance: () => WindowsUpdateInstaller.EnsureRecoveryAllowsCleanup(updateDirectory, BuildInfo.Flavor));
                    _updates.CheckConnectorUpdates = _controller.CheckAutomaticConnectorsAsync;
                    _notificationCanInstallUpdates = installation.CanInstall;
                    _updates.Changed += Updates_NotificationChanged;
                    MainWindow.AttachUpdates(_updates, installation, updateDirectory);
                    _ = StartUpdatesAsync();
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
                { _updatesInitialized.TrySetResult(); MainWindow.ShowUpdateInitializationError(error.Message); }
            }
            _startupStage = "Create tray window";
            _trayWindow = new TrayWindow(_controller, () => { MainWindow.ShowSettings(); MainWindow.ShowWindow(); }, () => _ = RequestQuitAsync());
            _startupStage = "Register notification icon";
            var trayActions = new TrayIconActions(MainWindow.ShowWindow, () => _controller.LaunchFolder(),
                    () => _ = MainWindow.ShowExplorerShareAsync([]),
                    () => { if (_controller.IsTransferPauseActive) _controller.Resume(); else _controller.Pause(); },
                    () => { MainWindow.ShowSettings(); MainWindow.ShowWindow(); }, () => _ = RequestQuitAsync())
                {
                    Availability = () => new(_controller.Settings.IsConfigured, _controller.CanPauseTransfers,
                        _controller.IsTransferPauseActive),
                    BeforeMenuOpen = () => _trayWindow.AppWindow.Hide(),
                    ShowContextMenu = point => ShowTrayContextMenu(point),
                    Error = error => _ = ShowTrayCommandErrorAsync(error)
                };
            _trayActions = trayActions;
            _trayIcon = new TrayIcon(WinRT.Interop.WindowNative.GetWindowHandle(MainWindow),
                Path.Combine(AppContext.BaseDirectory, "Assets", BuildInfo.IconFileName),
                () => { _trayContextMenu?.Hide(); _trayWindow.ShowAtTray(trayIconBounds: _trayIcon?.GetBounds()); }, MainWindow.ShowWindow, trayActions,
                (UpdateInstallation.IsPackaged ? global::Windows.ApplicationModel.Package.Current.Id.FamilyName : AppContext.BaseDirectory) + isolationSuffix);
            _trayIcon.Update(_controller.Snapshot);
            _controller.Changed += Controller_Changed;
            _ = ListenForActivationAsync();
            StartNotificationPolicy();
            var notificationActivation = commandLine.Any(value => value.StartsWith("----AppNotificationActivated:", StringComparison.Ordinal)) ||
                _firstNotification.Task.IsCompleted;
            var shareActivation = shareCommand is not null || (isSmoke && commandLine.Contains("--ui-smoke-share"));
            if (!shareActivation && commandLine.Contains("--show-services")) MainWindow.ShowCloudServices();
            else if (ShouldShowLaunchWindow(commandLine, notificationActivation, shareActivation: shareActivation)) MainWindow.ShowWindow();
            _startupStage = "Start client controller";
            var clientStartup = _controller.StartAsync();
            _notificationCommandsReady = true;
            DrainNotificationCommands();
            if (isLive && !connectorLab)
            {
                if (MainWindow.AppWindow.IsVisible)
                {
                    _startupStage = "Restore main window navigation";
                    await MainWindow.InitialNavigationReady.WaitAsync(TimeSpan.FromSeconds(30));
                }
                _startupStage = "Publish live preview readiness";
                await WriteLiveReadinessAsync();
            }
            _startupStage = "Start client controller";
            await clientStartup;
            _startupCompleted = true;
            QueueLocalCopyDecision();
            if (ExplorerShareSelection.TryDecode(shareCommand, out var sharedPaths))
            {
                _ = MainWindow.ShowExplorerShareAsync(sharedPaths);
                shareOperation?.ReportCompleted();
            }
            if (activityPreview)
            {
                _startupStage = "Open Activity preview";
                MainWindow.AppWindow.Closing += (_, _) =>
                {
                    if (!MainWindow.AllowClose) MainWindow.DispatcherQueue.TryEnqueue(() => _ = QuitAsync());
                };
                _trayWindow.SetPreview(await MainWindow.ShowActivityPreviewAsync(smokeTheme == "Light" ? ElementTheme.Light : ElementTheme.Dark));
                if (backupPreview) MainWindow.ShowBackupSettings();
                if (commandLine.Contains("--ui-smoke-tray"))
                    _trayWindow.ShowAtTray(keepOpenForInspection: true);
                return;
            }
        }
        catch (Exception error) when (isSmoke || isLive)
        {
            await FailIsolatedStartupAsync(error, _startupStage);
            return;
        }
        catch (Exception error)
        {
            _startupIssue ??= new StartupIssueWindow();
            try { await _startupIssue.ShowErrorAsync(error); }
            finally { await QuitAsync(); }
            return;
        }
        if (commandLine.Contains("--ui-smoke"))
        {
            var output = UiSmokeOutput;
            Directory.CreateDirectory(output);
            // These markers belong only to this isolated capture run. Retain
            // previous images for comparison, but never reuse their success.
            var completionPath = Path.Combine(output, $"complete-{smokeTheme}.txt");
            var failurePath = Path.Combine(output, $"failure-{smokeTheme}.txt");
            File.Delete(completionPath);
            File.Delete(failurePath);
            try
            {
                if (commandLine.Contains("--ui-smoke-home"))
                    await MainWindow.ValidateHomeAsync(output, smokeTheme ?? "Dark");
                else if (commandLine.Contains("--ui-smoke-share"))
                    await MainWindow.ValidateShareAsync(output, smokeTheme ?? "Dark");
                else if (commandLine.Contains("--ui-smoke-activity"))
                {
                    await MainWindow.ValidateSyncActivityAsync(_trayWindow, output, smokeTheme == "Light" ? ElementTheme.Light : ElementTheme.Dark);
                    await ApprovalWindow.ValidateAsync(MainWindow, output, smokeTheme ?? "Dark");
                }
                else if (commandLine.Contains("--ui-smoke-drives")) await MainWindow.RunDriveUiValidationAsync(output);
                else if (commandLine.Contains("--ui-smoke-backup")) await MainWindow.RunBackupUiValidationAsync(output);
                else if (commandLine.Contains("--ui-smoke-web")) await MainWindow.RunWebWorkspaceUiValidationAsync(output);
                else if (commandLine.Contains("--ui-smoke-connectors")) await MainWindow.RunConnectorUiValidationAsync(output);
                else if (commandLine.Contains("--ui-smoke-updates")) await MainWindow.RunUpdateOnlyUiValidationAsync(output);
                else if (commandLine.Contains("--ui-smoke-layout"))
                {
                    await MainWindow.RunResponsiveUiValidationAsync(output);
                    await _trayWindow.CheckStatusMotionAsync(output, smokeTheme == "Light" ? ElementTheme.Light : ElementTheme.Dark);
                }
                else
                {
                    if (!commandLine.Contains("--ui-smoke-tray")) await MainWindow.RunUiSmokeAsync(output);
                    await _trayWindow.RunUiSmokeAsync(output);
                    var menu = GetTrayContextMenu();
                    await menu.RunUiValidationAsync(output);
                    await _trayWindow.RunQuickSettingsAlignmentValidationAsync(menu, output);
                }
                await File.WriteAllTextAsync(completionPath, $"{smokeTheme} {(commandLine.Contains("--ui-smoke-tray") ? "tray" : "UI")} capture completed");
            }
            catch (Exception error)
            {
                Environment.ExitCode = 1;
                await File.WriteAllTextAsync(failurePath, DescribeIsolatedFailure(error, "Capture UI"));
            }
            finally { await QuitAsync(); }
        }
    }

    private static string LiveStateDirectory => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "CloudBay", "UiLive", "Client");
    private static string UiSmokeOutput => Path.Combine(Environment.CurrentDirectory, "artifacts",
        Environment.GetCommandLineArgs().Contains("--ui-smoke-home") ? "ui-smoke-home" :
        Environment.GetCommandLineArgs().Contains("--ui-smoke-share") ? "ui-smoke-share" :
        Environment.GetCommandLineArgs().Contains("--ui-smoke-activity") ? "ui-smoke-activity" :
        Environment.GetCommandLineArgs().Contains("--ui-smoke-web") ? "ui-smoke-web" :
        Environment.GetCommandLineArgs().Contains("--ui-smoke-connectors") ? "ui-smoke-connectors" :
        Environment.GetCommandLineArgs().Contains("--ui-smoke-updates") ? "ui-smoke-updates" :
        Environment.GetCommandLineArgs().Contains("--ui-smoke-tray") ? "ui-smoke-tray" : "ui-smoke");

    private async Task WriteLiveReadinessAsync()
    {
        Directory.CreateDirectory(LiveStateDirectory);
        var temporary = Path.Combine(LiveStateDirectory, $"ui-ready-{Environment.ProcessId}.tmp");
        await File.WriteAllTextAsync(temporary, JsonSerializer.Serialize(new
        {
            processId = Environment.ProcessId,
            startupUtc = _startupUtc,
            trayReady = _trayIcon is not null,
            controllerReady = true,
            navigationReady = MainWindow?.InitialNavigationReady.IsCompletedSuccessfully == true,
            visibleRoute = MainWindow?.CurrentRoute,
            pageTitle = MainWindow?.CurrentPageTitle
        }));
        File.Move(temporary, Path.Combine(LiveStateDirectory, "ui-ready.json"), overwrite: true);
    }

    private async Task FailIsolatedStartupAsync(Exception error, string stage)
    {
        if (Interlocked.Exchange(ref _isolatedFailurePending, 1) != 0) return;
        Environment.ExitCode = 1;
        try
        {
            var diagnostic = DescribeIsolatedFailure(error, stage);
            if (_isUiSmoke)
            {
                var output = UiSmokeOutput;
                Directory.CreateDirectory(output);
                await File.WriteAllTextAsync(Path.Combine(output, _smokeTheme is null ? "failure.txt" : $"failure-{_smokeTheme}.txt"), diagnostic);
            }
            if (_isUiLive)
            {
                Directory.CreateDirectory(LiveStateDirectory);
                await File.WriteAllTextAsync(Path.Combine(LiveStateDirectory, $"ui-startup-failure-{Environment.ProcessId}.txt"), diagnostic);
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        try { await QuitAsync(); }
        catch { Exit(); }
    }

    private static string DescribeIsolatedFailure(Exception error, string stage)
    {
        // Exception messages and source paths can contain account credentials
        // or personal file names. Keep useful type/HRESULT/stack diagnostics
        // without persisting those values in preview or capture output.
        var diagnostic = new StringBuilder().AppendLine($"Stage: {stage}")
            .AppendLine($"Process: {Environment.ProcessId}")
            .AppendLine($"UTC: {DateTimeOffset.UtcNow:O}");
        for (Exception? current = error; current is not null; current = current.InnerException)
        {
            diagnostic.AppendLine($"Exception: {current.GetType().FullName}")
                .AppendLine($"HRESULT: 0x{current.HResult:X8}");
            if (current.StackTrace is { } stack)
                diagnostic.AppendLine(Regex.Replace(stack, @" in [^\r\n]+:line \d+", ""));
        }
        return diagnostic.ToString();
    }

    private static async Task RunUiSmokeSuiteAsync(bool trayOnly)
    {
        var output = UiSmokeOutput;
        Directory.CreateDirectory(output);
        var sid = WindowsIdentity.GetCurrent().User?.Value ?? Environment.UserName;
        using var suiteGate = new Semaphore(1, 1, @"Local\CloudBay.UIValidation.Suite." + sid);
        if (!suiteGate.WaitOne(0))
        {
            Environment.ExitCode = 2;
            await File.WriteAllTextAsync(Path.Combine(output, $"failure-concurrent-{Environment.ProcessId}.txt"), "Another isolated UI validation suite is already running.");
            return;
        }
        File.Delete(Path.Combine(output, "complete.txt"));
        File.Delete(Path.Combine(output, "failure.txt"));
        try
        {
            // Fresh native windows/render contexts per theme prevent a prior
            // ContentDialog capture from leaving stale RenderTargetBitmap
            // bounds when the window resizes and its theme changes together.
            foreach (var theme in new[] { "Dark", "Light" })
            {
                File.Delete(Path.Combine(output, $"complete-{theme}.txt"));
                File.Delete(Path.Combine(output, $"failure-{theme}.txt"));
                var launch = new ProcessStartInfo(Environment.ProcessPath!)
                {
                    WorkingDirectory = Environment.CurrentDirectory,
                    UseShellExecute = true,
                    WindowStyle = ProcessWindowStyle.Hidden
                };
                launch.ArgumentList.Add("--ui-smoke");
                launch.ArgumentList.Add($"--ui-smoke-theme={theme}");
                if (trayOnly) launch.ArgumentList.Add("--ui-smoke-tray");
                if (Environment.GetCommandLineArgs().Contains("--ui-smoke-updates")) launch.ArgumentList.Add("--ui-smoke-updates");
                if (Environment.GetCommandLineArgs().Contains("--ui-smoke-layout")) launch.ArgumentList.Add("--ui-smoke-layout");
                if (Environment.GetCommandLineArgs().Contains("--ui-smoke-backup")) launch.ArgumentList.Add("--ui-smoke-backup");
                if (Environment.GetCommandLineArgs().Contains("--ui-smoke-connectors")) launch.ArgumentList.Add("--ui-smoke-connectors");
                var initialPage = Environment.GetCommandLineArgs().FirstOrDefault(arg => arg.StartsWith("--page=", StringComparison.Ordinal));
                if (initialPage is not null) launch.ArgumentList.Add(initialPage);
                using var process = Process.Start(launch) ?? throw new InvalidOperationException("Could not launch the isolated UI validation process.");
                using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
                try { await process.WaitForExitAsync(timeout.Token); }
                catch (OperationCanceledException)
                {
                    try
                    {
                        await using var pipe = new NamedPipeClientStream(".", "CloudBay.Client." + sid + ".UiSmoke." + theme, PipeDirection.Out);
                        await pipe.ConnectAsync(2000);
                        await pipe.WriteAsync(Encoding.UTF8.GetBytes("quit"));
                        using var shutdownTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                        await process.WaitForExitAsync(shutdownTimeout.Token);
                    }
                    catch (Exception error) when (error is IOException or TimeoutException or OperationCanceledException)
                    {
                        if (!process.HasExited) process.Kill(entireProcessTree: true);
                    }
                    throw new TimeoutException($"The isolated {theme} UI capture exceeded three minutes.");
                }
                if (process.ExitCode != 0 || !File.Exists(Path.Combine(output, $"complete-{theme}.txt")))
                    throw new InvalidOperationException($"The fresh {theme} UI capture failed. See failure-{theme}.txt.");
            }
            await File.WriteAllTextAsync(Path.Combine(output, "complete.txt"), $"Fresh Dark and Light {(trayOnly ? "tray" : "UI")} captures completed");
        }
        catch (Exception error)
        {
            Environment.ExitCode = 1;
            await File.WriteAllTextAsync(Path.Combine(output, "failure.txt"), DescribeIsolatedFailure(error, "Run isolated theme suite"));
        }
        finally { suiteGate.Release(); }
    }

    private bool ShouldShowLaunchWindow(IReadOnlyCollection<string> commandLine, bool notificationActivation = false, bool isSecondaryLaunch = false, bool shareActivation = false)
    {
        if (_controller is null) return false;
        var hasServiceAccount = false;
        if (!_controller.Settings.IsConfigured)
        {
            try { hasServiceAccount = _controller.Connectors.AvailableProviders().Any(p => _controller.ServiceAccounts(p).Count > 0); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or System.Security.Cryptography.CryptographicException)
            {
                // An unreadable account vault needs recovery, even if an account was previously connected.
                return ClientLaunchPolicy.ShouldShowWindow(_controller.Settings, false, ClientState.Attention, commandLine, notificationActivation, isSecondaryLaunch, shareActivation);
            }
        }
        return ClientLaunchPolicy.ShouldShowWindow(_controller.Settings, hasServiceAccount, _controller.Snapshot.State, commandLine, notificationActivation, isSecondaryLaunch, shareActivation);
    }

    private async Task ListenForActivationAsync()
    {
        try
        {
            while (!_lifetime.IsCancellationRequested)
            {
                await using var server = new NamedPipeServerStream(_pipeName, PipeDirection.In, 1,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await server.WaitForConnectionAsync(_lifetime.Token);
                using var readDeadline = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
                readDeadline.CancelAfter(TimeSpan.FromSeconds(3));
                string? command;
                try { command = await ClientActivation.ReadCommandAsync(server, readDeadline.Token); }
                catch (OperationCanceledException) when (!_lifetime.IsCancellationRequested) { continue; }
                catch (IOException) { continue; }
                if (command == "launch")
                    MainWindow?.DispatcherQueue.TryEnqueue(() =>
                    {
                        if (ShouldShowLaunchWindow(Array.Empty<string>(), isSecondaryLaunch: true)) MainWindow.ShowWindow();
                    });
                else if (ExplorerShareSelection.TryDecode(command, out var sharedPaths))
                    MainWindow?.DispatcherQueue.TryEnqueue(() => _ = MainWindow.ShowExplorerShareAsync(sharedPaths));
                else if (command == "show")
                    MainWindow?.DispatcherQueue.TryEnqueue(() => MainWindow.ShowWindow());
                else if (command == "quit")
                    MainWindow?.DispatcherQueue.TryEnqueue(() => _ = QuitAsync());
                else if (_isUiLive && command == "tray")
                    MainWindow?.DispatcherQueue.TryEnqueue(() => _trayWindow?.ShowAtTray(keepOpenForInspection: true));
                else if (CloudInlet.Core.Notifications.NotificationCommandCodec.TryDecode(command, out var notification))
                    QueueNotificationCommand(notification);
            }
        }
        catch (OperationCanceledException) { }
        catch (IOException) { }
    }

    private void Controller_Changed(object? sender, EventArgs args)
    {
        PumpNotifications();
        if (Interlocked.Exchange(ref _trayUpdatePending, 1) != 0) return;
        var window = MainWindow;
        if (window is null || !window.DispatcherQueue.TryEnqueue(() =>
        {
            Interlocked.Exchange(ref _trayUpdatePending, 0);
            if (!_exiting && _controller is not null)
            {
                _trayIcon?.Update(_controller.Snapshot);
                QueueLocalCopyDecision();
            }
        })) Interlocked.Exchange(ref _trayUpdatePending, 0);
    }
    private readonly HashSet<Guid> _offeredLocalDecisions = new();
    private bool _offeringLocalDecision;

    private void QueueLocalCopyDecision()
    {
        if (!_startupCompleted || _exiting || _isUiSmoke || _isUiLive || _confirmingQuit ||
            _controller is null || _offeringLocalDecision) return;
        var pending = _controller.PendingLocalCopyDecisions().ToArray();
        _offeredLocalDecisions.IntersectWith(pending);
        var next = pending.FirstOrDefault(id => !_offeredLocalDecisions.Contains(id));
        if (next != Guid.Empty) _ = OfferLocalCopyDecisionAsync(_controller, next);
    }

    private async Task OfferLocalCopyDecisionAsync(ClientController controller, Guid id)
    {
        _offeringLocalDecision = true;
        try
        {
            // Let a burst of folder changes settle. Only show the current
            // decision once. Decide later leaves it in Activity and the tray.
            await Task.Delay(1500, _lifetime.Token);
            if (_exiting || _confirmingQuit || !controller.PendingLocalCopyDecisions().Contains(id)) return;
            _offeredLocalDecisions.Add(id);
            await ApprovalWindow.ReviewAsync(controller, id);
        }
        catch (OperationCanceledException) when (_exiting) { }
        catch (Exception error)
        {
            // A changing folder invalidates the old decision. Never approve
            // a newer selection in response to the earlier dialog.
            _offeredLocalDecisions.Add(id);
            System.Diagnostics.Trace.TraceWarning("Local copy review remains pending (0x{0:X8}).", error.HResult);
        }
        finally
        {
            _offeringLocalDecision = false;
            QueueLocalCopyDecision();
        }
    }

    private TrayContextMenuWindow GetTrayContextMenu()
    {
        if (_trayContextMenu is not null) return _trayContextMenu;
        if (_trayActions is null || _controller is null) throw new InvalidOperationException("Tray commands are not ready.");
        _trayContextMenu = new TrayContextMenuWindow(_trayActions.Availability!, _trayActions, () => _controller.Settings.Theme)
        {
            ReturnKeyboardFocus = () => _trayIcon?.ReturnKeyboardFocus()
        };
        return _trayContextMenu;
    }

    private void ShowTrayContextMenu(global::Windows.Graphics.PointInt32 point) => GetTrayContextMenu().ShowAt(point);

    private async Task ShowTrayCommandErrorAsync(Exception error)
    {
        if (_exiting || MainWindow?.Content is not FrameworkElement content) return;
        MainWindow.ShowWindow();
        var dialog = new Microsoft.UI.Xaml.Controls.ContentDialog
        {
            Title = "CloudInlet couldn't complete this action",
            Content = error.Message,
            CloseButtonText = "Close",
            XamlRoot = content.XamlRoot
        };
        try { await dialog.ShowAsync(); }
        catch (InvalidOperationException) { /* An existing dialog already owns the window. */ }
    }
    private bool _confirmingQuit;
    private async Task RequestQuitAsync()
    {
        if (_confirmingQuit || _exiting || _controller is null) return;
        _confirmingQuit = true;
        try
        {
            _trayContextMenu?.Hide();
            _trayWindow?.AppWindow.Hide();
            if (await ApprovalWindow.QuitAsync(_controller.Settings.Theme)) await QuitAsync();
        }
        catch (OperationCanceledException) when (_exiting) { }
        finally { _confirmingQuit = false; }
    }

    private async Task QuitAsync()
    {
        if (_exiting) return; _exiting = true;
        ApprovalWindow.DismissAll();
        MainWindow?.CloseShareWindows();
        _lifetime.Cancel();
        if (_controller is not null)
        {
            _controller.Connectors.RegistryChanged -= ConnectorNoticesChanged;
            _controller.Connectors.CatalogChanged -= ConnectorNoticesChanged;
        }
        _notificationTimer?.Dispose();
        if (_notifications is not null) await _notifications.DisposeAsync();
        if (_controller is not null) _controller.Changed -= Controller_Changed;
        _trayIcon?.Dispose();
        _trayContextMenu?.Close();
        if (_updates is not null) { _updates.Changed -= Updates_NotificationChanged; await _updates.DisposeAsync(); }
        if (_controller is not null) await _controller.DisposeAsync();
        _startupIssue?.Finish();
        _trayWindow?.Close();
        if (MainWindow is not null) { MainWindow.AllowClose = true; MainWindow.Close(); }
        _singleInstance?.Dispose();
        Exit();
    }

    private async Task StartUpdatesAsync()
    {
        try
        {
            try
            {
                var failure = await Task.Run(() => WindowsUpdateInstaller.ReadFailureAndPruneHosts(
                    Path.Combine(_clientDataDirectory, "Updates"), BuildInfo.Flavor), _lifetime.Token);
                if (failure is not null) MainWindow?.ShowUpdateInitializationError(failure);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or System.Security.Cryptography.CryptographicException)
            { MainWindow?.ShowUpdateInitializationError("Update maintenance could not finish: " + error.Message); }
            await _updates!.InitializeAsync(_lifetime.Token);
            if (!_exiting) _updates.Start();
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or InvalidOperationException)
        { MainWindow?.ShowUpdateInitializationError(error.Message); }
        finally { _updatesInitialized.TrySetResult(); }
    }

    private Task<bool> ReadRestartPreferenceAsync()
    {
        var result = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (MainWindow is null || !MainWindow.DispatcherQueue.TryEnqueue(() => result.TrySetResult(!MainWindow.AppWindow.IsVisible)))
            result.TrySetException(new IOException("The application is closing. Try installing the update after restarting CloudInlet."));
        return result.Task;
    }
}
