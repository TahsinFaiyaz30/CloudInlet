using System.Diagnostics;
using System.Runtime.InteropServices;
using CloudInlet.Application;
using CloudInlet.Core;
using CloudInlet.Core.Sync;
using CloudInlet.ViewModels;
using CloudInlet.Views;
using CloudInlet.Windows;
using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Input;
using Windows.Graphics;
using Windows.UI.ViewManagement;
using SettingsCard = CommunityToolkit.WinUI.Controls.SettingsCard;
using ActivityEvent = CloudInlet.Core.ActivityEvent;
using ActivityKind = CloudInlet.Core.ActivityKind;

namespace CloudInlet;

public sealed partial class MainWindow : Window
{
    private readonly ClientController _controller;
    private const double PageColumnWidth = 1240;
    private string _statusStyleKey = "";
    private readonly StatusIconMotion _statusMotion, _activityMotion;
    private readonly SelectionPillMotion _tabMotion, _backupMotion, _sidebarMotion;
    private readonly ClientViewModel _viewModel;
    private readonly Dictionary<string, ToggleSwitch> _backupSwitches = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, TextBlock> _backupPaths = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string?> _backupAvailability = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _backupMetadataPaths = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _backupDefaultPaths = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, SettingsCard> _backupCards = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, ProgressRing> _backupRings = new(StringComparer.OrdinalIgnoreCase);
    private sealed record BackupUiOperation(bool Enabling, string Status);
    private readonly Dictionary<string, BackupUiOperation> _backupJobs = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _backupResultWarnings = new(StringComparer.OrdinalIgnoreCase);
    private const string CustomAddJobKey = "custom:add";
    private static string CustomStopJobKey(string name) => "custom:stop:" + name;
    private readonly SemaphoreSlim _modalQueue = new(1, 1);
    private readonly CancellationTokenSource _backupUiLifetime = new();
    private ContentDialog? _activeDialog;
    private int _modalUsers, _cloudDiscoveryUsers;
    private bool _backupUiDisposed;
    private string _cloudImportRevision = "";
    private int _cloudImportGeneration;
    private static readonly HashSet<string> CommonBackups = new(StringComparer.OrdinalIgnoreCase) { "Desktop", "Documents", "Pictures", "Downloads" };
    private AppSettings DisplaySettings => _viewModel.Preview?.Settings ?? _controller.Settings;
    private SyncSnapshot DisplaySnapshot => _viewModel.Preview?.Snapshot ?? _controller.Snapshot;
    private string _customBackupRevision = "";
    private string _backupPresentationRevision = "";
    private int _backupMetadataRevision;
    private string _fileScopesRevision = "";
    private string _protectedFoldersRevision = "";
    private bool _refreshingFileScopes;
    private bool _busy;
    private bool _importInProgress;
    private string _importStatus = "";
    private bool _refreshingBackups;
    private bool _loadingPreferences;
    private bool _closed;
    private int _refreshPending;
    private int _activityViewRevision;
    private AppSettings? _loadedSettings;
    private string _versionPath = "";
    private ActivityLocation? _versionLocation;
    private int _activityCloudRevision;
    private string? _activityActionValidationPath;
    private string? _navigationValidationPath;
    private string _currentPage = "overview";
    private string _settingsRoute = "home";
    private string _pendingInitialRoute = "overview";
    private string _restoredInitialRoute = "overview";
    private bool _navigationTemplateReady;
    private bool _applyingNavigationRoute;
    private readonly TaskCompletionSource<bool> _initialNavigationReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _folderIconPixels;
    private Control? _settingsOrigin;
    private readonly UISettings _uiSettings = new();
    private readonly Style? _openFolderAccentStyle;
    private readonly string? _livePagePath = Environment.GetCommandLineArgs().Contains("--ui-live")
        ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CloudInlet", "UiLive", "window-page.txt") : null;

    public bool AllowClose { get; set; }
    public Task InitialNavigationReady => _initialNavigationReady.Task;
    public string CurrentPageTitle => PageTitle.Text;
    public string CurrentRoute => SettingsPage.Visibility == Visibility.Visible
        ? _settingsRoute == "home" ? "settings" : $"settings/{_settingsRoute}"
        : WebPage.Visibility == Visibility.Visible ? "web"
        : ServicesPage.Visibility == Visibility.Visible ? "services"
        : ActivityPage.Visibility == Visibility.Visible ? "activity"
        : BackupPage.Visibility == Visibility.Visible ? "backup"
        : FilesPage.Visibility == Visibility.Visible ? "files" : "overview";

    public MainWindow(ClientController controller)
    {
        _controller = controller;
        // Read restoration before XAML or NavigationView can raise selection
        // events. Its SettingsItem is created when the native template loads.
        _pendingInitialRoute = ReadInitialNavigationRoute();
        InitializeComponent();
        _tabMotion = new(FileSelectionPill);
        _backupMotion = new(BackupSelectionPill);
        _sidebarMotion = new(SidebarPill);
        _statusMotion = new(OverviewStatusIcon, OverviewPreviousStatusIcon);
        _activityMotion = new(ActivityStatusIcon, ActivityPreviousStatusIcon);
        Views.FluentIconMotion.Attach(RootGrid);
        Views.FluentIconMotion.Attach(AddFolderFlyout.Content);
        NavigationSearch.QueryIcon = FluentIcons.Create("search", 20);
        InitializeNavigationSearch();
        AccountCredentialFields.SizeChanged += (_, _) => UpdateResponsiveLayout();
        _openFolderAccentStyle = OpenFolderButton.Style;
        _viewModel = new ClientViewModel(controller);
        ExclusionsEditor.OwnerWindowHandle = WinRT.Interop.WindowNative.GetWindowHandle(this);
        ExclusionsEditor.SaveChangesAsync = async update =>
        {
            if (_viewModel.Preview is not null) return;
            await _controller.UpdatePreferencesAsync(update);
        };
        RootGrid.DataContext = _viewModel;
        RefreshCloudServices();
        _controller.Connectors.Progress += OnConnectorProgress;
        _controller.Connectors.RegistryChanged += OnConnectorRegistryChanged;
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);
        RootGrid.ActualThemeChanged += (_, _) => UpdateCaptionTheme();
        UpdateCaptionTheme();
        AppWindow.Title = BuildInfo.ProductName;
        AppTitleBar.Title = BuildInfo.ProductName;
        VersionCard.Description = $"Version {BuildInfo.Version} · {BuildInfo.Flavor}";
        var workArea = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Nearest).WorkArea;
        var dpiScale = GetDpiForWindow(WinRT.Interop.WindowNative.GetWindowHandle(this)) / 96d;
        if (dpiScale <= 0) dpiScale = 1;
        var margin = (int)Math.Round(32 * dpiScale);
        var initialWidth = Math.Min((int)Math.Round(1080 * dpiScale), Math.Max(1, workArea.Width - margin));
        var initialHeight = Math.Min((int)Math.Round(720 * dpiScale), Math.Max(1, workArea.Height - margin));
        AppWindow.MoveAndResize(new RectInt32(workArea.X + (workArea.Width - initialWidth) / 2,
            workArea.Y + (workArea.Height - initialHeight) / 2, initialWidth, initialHeight));
        InitializeWindowSizeConstraints();
        var icon = Path.Combine(AppContext.BaseDirectory, "Assets", "CloudInlet.ico");
        if (File.Exists(icon)) AppWindow.SetIcon(icon);
        AppWindow.Closing += (_, args) =>
        {
            if (AllowClose) return;
            args.Cancel = true;
            _workspaceView?.LeavePairingPage();
            AppWindow.Hide();
        };
        AppWindow.Changed += (_, change) =>
        {
            if (_closed || _viewModel is null) return;
            if (change.DidVisibilityChange) UpdateStatusMotion();
            RefreshFolderIconSources();
        };
        Closed += (_, _) =>
        {
            _closed = true;
            _uiSettings.AnimationsEnabledChanged -= SelectionAnimationsChanged;
            _tabMotion.Stop();
            _backupMotion.Stop();
            _sidebarMotion.Stop();
            _workspaceView?.Dispose();
            _statusMotion.Dispose();
            _activityMotion.Dispose();
            DisposeWindowSizeConstraints();
            _backupUiLifetime.Cancel();
            _activeDialog?.Hide();
            DisposeBackupUiWhenIdle();
            _initialNavigationReady.TrySetCanceled();
            _controller.Changed -= Controller_Changed;
            _controller.Connectors.Progress -= OnConnectorProgress;
            _controller.Connectors.RegistryChanged -= OnConnectorRegistryChanged;
            _uiSettings.TextScaleFactorChanged -= TextScaleFactor_Changed;
            if (_updates is not null) _updates.Changed -= Updates_Changed;
        };
        CreateBackupRows();
        LoadSettings();
        Refresh();
        RefreshUpdates();
        if (Navigation.SelectedItem is NavigationViewItem { Tag: "backup" }) RefreshBackups(refreshMetadata: true);
        _controller.Changed += Controller_Changed;
        Navigation.Loaded += Navigation_Loaded;
        Navigation.RegisterPropertyChangedCallback(NavigationView.SelectedItemProperty, (_, _) =>
        {
            PositionSidebarPill(selectionChanged: true);
            if (!_initialNavigationReady.Task.IsCompletedSuccessfully) return;
            // A native reset can clear the dependency property after SelectionChanged returns.
            // Restore only if no newer user selection has taken its place.
            DispatcherQueue.TryEnqueue(() =>
            {
                if (!_closed && Navigation.SelectedItem is null) SelectNavigationSection(NavigationItemForRoute(CurrentRoute));
            });
        });
        RootGrid.KeyDown += (_, args) =>
        {
            if (args.Key == global::Windows.System.VirtualKey.GoBack ||
                (args.Key == global::Windows.System.VirtualKey.Left &&
                 Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(global::Windows.System.VirtualKey.Menu).HasFlag(global::Windows.UI.Core.CoreVirtualKeyStates.Down)))
            {
                if (CanNavigateToParent) { NavigateToParent(); args.Handled = true; }
            }
        };
        RootGrid.SizeChanged += (_, _) => UpdateResponsiveLayout();
        ContentLayoutGrid.SizeChanged += (_, _) => UpdateResponsiveLayout();
        ForegroundLayout.SizeChanged += (_, _) => UpdateResponsiveLayout();
        OverviewPage.SizeChanged += (_, _) => UpdateResponsiveLayout();
        BackupPage.SizeChanged += (_, _) => UpdateResponsiveLayout();
        BackupRows.SizeChanged += (_, _) => UpdateFolderCardLayouts();
        MoreBackupRows.SizeChanged += (_, _) => UpdateFolderCardLayouts();
        FilesPage.SizeChanged += (_, _) => UpdateResponsiveLayout();
        SettingsPage.SizeChanged += (_, _) => UpdateResponsiveLayout();
        ActivityPage.SizeChanged += (_, _) => UpdateResponsiveLayout();
        Navigation.DisplayModeChanged += (_, _) => UpdateNavigationLayout();
        Navigation.PaneOpened += (_, _) => UpdateNavigationLayout();
        Navigation.PaneClosed += (_, _) => UpdateNavigationLayout();
        _uiSettings.TextScaleFactorChanged += TextScaleFactor_Changed;
        _uiSettings.AnimationsEnabledChanged += SelectionAnimationsChanged;
        RootGrid.Loaded += (_, _) => { MeasureNavigationPane(); RefreshFolderIconSources(); };

        void UpdateNavigationLayout()
        {
            UpdateResponsiveLayout();
            PositionSidebarPill();
        }
    }

    public void ShowWindow()
    {
        if (_closed) return;
        if (Navigation.SelectedItem is NavigationViewItem { Tag: "backup" }) RefreshBackups(refreshMetadata: true);
        Refresh();
        AppWindow.Show(!Environment.GetCommandLineArgs().Contains("--ui-smoke"));
        if (AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized } presenter) presenter.Restore();
        if (!Environment.GetCommandLineArgs().Contains("--ui-smoke")) Activate();
        FluentIconMotion.PlayEntrance(RootGrid);
    }

    public void ShowSettings()
    {
        RequestNavigationRoute("settings");
        ShowWindow();
    }

    public void ShowAccount()
    {
        _settingsOrigin = SettingsAccountAction;
        RequestNavigationRoute("settings/account");
        ShowWindow();
        FocusSettingsAfterLayout(DisplaySettings.IsConfigured ? ApplicationKeyBox : BucketNameBox, "account");
    }

    public void ShowCloudServices()
    {
        RequestNavigationRoute("services");
        ShowWindow();
    }

    public void ShowActivity()
    {
        ClearActivitySearch();
        RequestNavigationRoute("activity");
        ShowWindow();
        SelectActivityFilter(ActivityFilter.All);
    }

    public void ShowQueuedActivity()
    {
        ClearActivitySearch();
        RequestNavigationRoute("activity");
        ShowWindow();
        SelectActivityFilter(_viewModel.AvailableActivityFilters.FirstOrDefault(kind => kind is ActivityFilter.Queued or ActivityFilter.Paused or ActivityFilter.Retrying));
    }

    public void ShowOverview()
    {
        RequestNavigationRoute("overview");
        ShowWindow();
    }

    private string ReadInitialNavigationRoute()
    {
        var route = Environment.GetCommandLineArgs().FirstOrDefault(arg => arg.StartsWith("--page=", StringComparison.Ordinal))?[7..];
        if (route is null && _livePagePath is not null)
        {
            try { if (File.Exists(_livePagePath)) route = File.ReadAllText(_livePagePath); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        return NormalizeNavigationRoute(route);
    }

    private static string NormalizeNavigationRoute(string? route) => route?.Trim() switch
    {
        "activity" => "activity", "backup" => "backup", "files" => "files", "services" or "connectors" => "services", "web" => "web", "settings" or "settings/home" => "settings",
        string custom when custom.StartsWith("settings/provider-", StringComparison.Ordinal) && CloudInlet.Core.Connectors.ConnectorFormat.ValidId(custom[18..]) => custom,
        "settings/b2-transfer" => "settings/account", "settings/account" => "settings/account", "settings/onedrive" => "settings/onedrive", "settings/sync" => "settings/sync",
        "settings/network" => "settings/network", "settings/appearance" => "settings/appearance",
        "settings/general" => "settings/general", "settings/about" => "settings/about",
        "settings/notifications" => "settings/notifications",
        _ => "overview"
    };

    private void Navigation_Loaded(object sender, RoutedEventArgs args)
    {
        if (_closed || _initialNavigationReady.Task.IsCompleted) return;
        try
        {
            Navigation.ApplyTemplate();
            if (Navigation.SettingsItem is NavigationViewItem settingsItem)
            {
                settingsItem.Style = (Style)Microsoft.UI.Xaml.Application.Current.Resources["CloudInletNavigationItemStyle"];
                settingsItem.Icon = FluentIcons.Create("settings");
            }
            foreach (var item in Navigation.MenuItems.Concat(Navigation.FooterMenuItems)
                         .Append(Navigation.SettingsItem).OfType<NavigationViewItem>().Distinct())
            {
                item.EffectiveViewportChanged += SidebarItem_ViewportChanged;
                item.Unloaded += (_, _) =>
                {
                    if (ReferenceEquals(item, Navigation.SelectedItem)) SidebarPill.Visibility = Visibility.Collapsed;
                };
            }
            _navigationTemplateReady = true;
            ApplyNavigationRoute(_pendingInitialRoute);
            AssertNavigationPresentation(_pendingInitialRoute);
            _restoredInitialRoute = CurrentRoute;
            _initialNavigationReady.TrySetResult(true);
            PersistNavigationRoute();
        }
        catch (Exception error)
        {
            _initialNavigationReady.TrySetException(error);
            throw;
        }
    }

    private void RequestNavigationRoute(string route)
    {
        route = NormalizeNavigationRoute(route);
        RecordNavigationValidation("request-before", route);
        // A tray or activation action may arrive before Loaded. It takes
        // precedence over the captured startup route when restoration runs.
        if (!_initialNavigationReady.Task.IsCompletedSuccessfully) _pendingInitialRoute = route;
        ApplyNavigationRoute(route);
        PersistNavigationRoute();
        RecordNavigationValidation("request-after", route);
    }

    private void ApplyNavigationRoute(string route)
    {
        _applyingNavigationRoute = true;
        try
        {
            var isSettings = route == "settings" || route.StartsWith("settings/", StringComparison.Ordinal);
            var page = isSettings ? "settings" : route;
            if (isSettings) OpenSettingsRoute(route == "settings" ? "home" : route[9..]);
            ShowPage(page);
            if (_navigationTemplateReady)
            {
                var selectedItem = NavigationItemForRoute(route);
                if (selectedItem is null) throw new InvalidOperationException("The loaded navigation template did not create its Settings item.");
                SelectNavigationSection(selectedItem);
            }
        }
        finally { _applyingNavigationRoute = false; }
    }

    private void PersistNavigationRoute()
    {
        if (_livePagePath is null || !_initialNavigationReady.Task.IsCompletedSuccessfully || _applyingNavigationRoute) return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_livePagePath)!);
            File.WriteAllText(_livePagePath, CurrentRoute);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private void AssertNavigationPresentation(string route)
    {
        var settings = route == "settings" || route.StartsWith("settings/", StringComparison.Ordinal);
        var page = settings ? "settings" : route;
        FrameworkElement expectedPage = page switch
        {
            "activity" => ActivityPage, "backup" => BackupPage, "files" => FilesPage,
            "settings" => SettingsPage, "services" => ServicesPage, "web" => WebPage, _ => OverviewPage
        };
        FrameworkElement[] pages = [OverviewPage, ActivityPage, BackupPage, FilesPage, SettingsPage, ServicesPage, WebPage];
        var expectedSelection = NavigationItemForRoute(route);
        if (CurrentRoute != route || expectedSelection is null || !ReferenceEquals(Navigation.SelectedItem, expectedSelection) ||
            pages.Any(item => (item.Visibility == Visibility.Visible) != ReferenceEquals(item, expectedPage)) ||
            string.IsNullOrWhiteSpace(PageTitle.Text) || (settings && PageTitle.Text == "Overview"))
        {
            RecordNavigationValidation("assert-failed", route);
            throw new InvalidOperationException("Restored navigation must select the requested native item and display its actual page and header.");
        }
        if (route == "settings/account" && (AccountSettingsDetail.Visibility != Visibility.Visible ||
            SettingsHub.Visibility != Visibility.Collapsed || SettingsDetail.Visibility != Visibility.Visible || PageTitle.Text != "Account"))
            throw new InvalidOperationException("Restoring Account must display the Account editor and its page header.");
    }

    private void RecordNavigationValidation(string stage, string? requestedRoute = null, object? eventSelection = null)
    {
        if (_navigationValidationPath is null || !Environment.GetCommandLineArgs().Contains("--ui-smoke")) return;
        // Only fixed navigation identifiers and geometry are recorded. Never
        // include row content, account settings, file paths, or credentials.
        string Item(object? item) => item is null ? "none" : ReferenceEquals(item, Navigation.SettingsItem) ? "settings" :
            item is NavigationViewItem { Tag: string tag } ? NormalizeNavigationRoute(tag) : "unknown";
        var pages = new (string Name, FrameworkElement Element)[]
        {
            ("overview", OverviewPage), ("activity", ActivityPage), ("backup", BackupPage),
            ("files", FilesPage), ("settings", SettingsPage), ("services", ServicesPage), ("web", WebPage)
        };
        var selectedFlags = string.Join(",", Navigation.MenuItems.Concat(Navigation.FooterMenuItems)
            .OfType<NavigationViewItem>().Select(item => $"{Item(item)}:{item.IsSelected}"));
        File.AppendAllText(_navigationValidationPath,
            $"{DateTimeOffset.UtcNow:O} stage={stage}; requested={requestedRoute ?? "none"}; current={CurrentRoute}; page={_currentPage}; settings={_settingsRoute}; " +
            $"selected={Item(Navigation.SelectedItem)}; expected={Item(NavigationItemForRoute(requestedRoute ?? CurrentRoute))}; event={Item(eventSelection)}; " +
            $"flags={selectedFlags}; settings-flag={(Navigation.SettingsItem as NavigationViewItem)?.IsSelected}; " +
            $"visible={string.Join(",", pages.Where(page => page.Element.Visibility == Visibility.Visible).Select(page => page.Name))}; " +
            $"title={PageTitle.Text}; applying={_applyingNavigationRoute}; template={_navigationTemplateReady}; ready={_initialNavigationReady.Task.IsCompletedSuccessfully}; " +
            $"mode={Navigation.DisplayMode}; state={DisplaySnapshot.State}{Environment.NewLine}");
    }

    private void Controller_Changed(object? sender, EventArgs e)
    {
        if (Interlocked.Exchange(ref _refreshPending, 1) != 0) return;
        if (!DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Normal, () =>
        {
            Interlocked.Exchange(ref _refreshPending, 0);
            if (!_closed && AppWindow.IsVisible) Refresh();
        })) Interlocked.Exchange(ref _refreshPending, 0);
    }

    private void Refresh()
    {
        if (_closed) return;
        if (_viewModel.Preview is null && MountedDrivesPanel.IsLoaded) RenderMountedDrives();
        RefreshAccountChoices();
        var cloudJobs = _viewModel.Preview is null ? _controller.CloudTransferJobs : _cloudTransferJobsPreview ?? [];
        _viewModel.Refresh(cloudJobs);
        var settings = DisplaySettings;
        var snapshot = DisplaySnapshot;
        var canPauseTransfers = CanPauseDisplayedTransfers;
        var badgeStyle = snapshot.State switch
        {
            ClientState.UpToDate => "CloudInletStatusSuccessIconStyle",
            ClientState.Attention => "CloudInletStatusCautionIconStyle",
            ClientState.Offline or ClientState.Paused => "CloudInletStatusNeutralIconStyle",
            _ => "CloudInletStatusAccentIconStyle"
        };
        if (_statusStyleKey != badgeStyle)
        {
            _statusStyleKey = badgeStyle;
            ActivityStatusIcon.Style = OverviewStatusIcon.Style = (Style)Microsoft.UI.Xaml.Application.Current.Resources[badgeStyle];
        }
        var hasService = canPauseTransfers || HasConnectedService;
        WelcomePanel.Visibility = hasService ? Visibility.Collapsed : Visibility.Visible;
        ConnectedOverview.Visibility = hasService ? Visibility.Visible : Visibility.Collapsed;
        UpdateStatusMotion();
        FilesConnectPanel.Visibility = BackupSettings.IsConfigured ? Visibility.Collapsed : Visibility.Visible;
        FilesConnectedPanel.Visibility = BackupSettings.IsConfigured ? Visibility.Visible : Visibility.Collapsed;
        RecentActivitySection.Visibility = canPauseTransfers && _viewModel.HasActivity ? Visibility.Visible : Visibility.Collapsed;
        PresentActivityFilters();
        CloudTransferAction.IsEnabled = !_busy && _viewModel.Preview is null;
        BackupCloudTransferCard.IsEnabled = CloudTransferAction.IsEnabled;
        RenderScheduledBackups(cloudJobs);
        OverviewStatusDetail.Visibility = _viewModel.HasStatusDetail ? Visibility.Visible : Visibility.Collapsed;
        OverviewLastSync.Visibility = _viewModel.HasLastSync ? Visibility.Visible : Visibility.Collapsed;
        UpdatePageHeader();
        BackupSuggestion.Visibility = settings.IsConfigured && settings.Backups.Count + settings.CustomBackups.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        CancelConnectionButton.Visibility = EditorSettings.IsConfigured || _newBackup is not null ? Visibility.Visible : Visibility.Collapsed;
        TransferProgressPanel.Visibility = _viewModel.IsProgressVisible ? Visibility.Visible : Visibility.Collapsed;
        TransferProgress.IsIndeterminate = _viewModel.IsProgressIndeterminate;
        ActivityReview.Visibility = ReviewDeletionsButton.Visibility = _viewModel.HasReview ? Visibility.Visible : Visibility.Collapsed;
        OpenFolderButton.Style = snapshot.State == ClientState.Attention ? null : _openFolderAccentStyle;
        DisconnectButton.Visibility = EditorSettings.IsConfigured ? Visibility.Visible : Visibility.Collapsed;
        DisconnectAccountCard.Visibility = EditorSettings.IsConfigured ? Visibility.Visible : Visibility.Collapsed;
        RefreshStartupAvailability(HasConnectedService);
        SettingsAccountHeading.Text = "Cloud services";
        SettingsAccountAction.Content = HasConnectedService ? "Manage services" : "Choose service";
        SettingsAccountCard.Description = HasConnectedService ? "Manage your connected services and accounts." : "Choose a provider for backup and cloud transfers.";
        SyncCategory.Description = settings.FilesOnDemand ? "Files on demand is on · Windows manages downloaded files." : "Keep your files downloaded on this PC.";
        AppearanceCategory.Description = settings.Theme == "System" ? "Use your Windows theme." : $"{settings.Theme} theme";
        OpenFolderButton.IsEnabled = _viewModel.IsConfigured;
        OpenBackupWebButton.Visibility = SelectedFileWebButton.Visibility = _controller.Web.IsConfigured ? Visibility.Visible : Visibility.Collapsed;
        OpenFolderButton.Visibility = _viewModel.IsConfigured ? Visibility.Visible : Visibility.Collapsed;
        SyncNowButton.Visibility = _viewModel.IsConfigured && snapshot.State is not (ClientState.Syncing or ClientState.Connecting or ClientState.Attention) ? Visibility.Visible : Visibility.Collapsed;
        DashboardPauseButton.Visibility = canPauseTransfers && (snapshot.State != ClientState.Attention || _viewModel.IsTransferPauseActive) ? Visibility.Visible : Visibility.Collapsed;
        SyncNowButton.IsEnabled = _viewModel.IsConfigured && !_busy;
        DashboardPauseButton.IsEnabled = canPauseTransfers && !_busy;
        RefreshBackups();
        RefreshCustomBackups();
        RefreshFileScopes();
        if (_versionLocation is { } versionLocation && !ActivityLocationResolver.MatchesCurrentRoot(versionLocation, BackupSettings))
        {
            _activityCloudRevision++;
            _versionLocation = null;
            VersionsPanel.Visibility = Visibility.Collapsed;
            VersionsList.ItemsSource = null;
        }
        RestoreVersionButton.IsEnabled = !_busy && CanRestoreSelectedVersion();
        RefreshProtectedFolders();
        ApplyTheme(settings.Theme);
        UpdateFluentLayout();
        if ((!ReferenceEquals(_loadedSettings, settings) || !ReferenceEquals(_loadedEditor, EditorSettings)) && !_busy) LoadSettings();
    }

    private void Navigation_SelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        RecordNavigationValidation(args.IsSettingsSelected ? "selection-settings" : "selection", eventSelection: args.SelectedItem);
        // NavigationView can raise SelectionChanged while InitializeComponent is
        // still wiring the named content panels.
        if (OverviewPage is null || !_navigationTemplateReady || _applyingNavigationRoute ||
            !_initialNavigationReady.Task.IsCompletedSuccessfully) return;
        // WinUI can defer SelectionChanged until a container lays out. A
        // superseded notification must not replace a newer user/tray route.
        if (!ReferenceEquals(args.SelectedItem, sender.SelectedItem)) return;
        if (args.SelectedItem is null)
        {
            // Retemplating may clear native selection without a navigation
            // command. Restore the current section without reloading its page.
            DispatcherQueue.TryEnqueue(() =>
            {
                if (!_closed && Navigation.SelectedItem is null) SelectNavigationSection(NavigationItemForRoute(CurrentRoute));
            });
            return;
        }
        var route = args.IsSettingsSelected ? "settings" : (args.SelectedItem as NavigationViewItem)?.Tag as string ?? "overview";
        // Programmatic selection identifies the current section; it must not
        // replace a nested route with that section's home when WinUI defers it.
        if (ReferenceEquals(args.SelectedItem, NavigationItemForRoute(CurrentRoute))) return;
        RequestNavigationRoute(route);
    }

    private void Navigation_ItemInvoked(NavigationView sender, NavigationViewItemInvokedEventArgs args)
    {
        // Invoking the already selected section does not raise SelectionChanged.
        // Its explicit action still returns from a nested page to that section.
        var route = args.IsSettingsInvoked ? "settings" : (args.InvokedItemContainer as NavigationViewItem)?.Tag as string;
        InvokeNavigationSection(route);
        if (Navigation.DisplayMode != NavigationViewDisplayMode.Expanded) Navigation.IsPaneOpen = false;
    }

    private void InvokeNavigationSection(string? route)
    {
        if (route == "web" && _currentPage == "web" && _workspaceView is { Depth: > 0 } view)
        {
            view.GoBackTo(0);
            return;
        }
        if (_closed || !_navigationTemplateReady || route is null || route == CurrentRoute) return;
        RequestNavigationRoute(route);
    }

    private void ShowPage(string page)
    {
        if (page == "web" && _currentPage != "web") _webReturnRoute = CurrentRoute;
        if (page != "settings") OneDriveSettingsDetail.Content = null;
        _currentPage = page;
        FrameworkElement[] pages = [OverviewPage, ActivityPage, BackupPage, FilesPage, SettingsPage, ServicesPage, WebPage];
        foreach (var item in pages) item.Visibility = Visibility.Collapsed;
        var selected = page switch
        {
            "activity" => (FrameworkElement)ActivityPage,
            "backup" => BackupPage,
            "files" => FilesPage,
            "settings" => SettingsPage,
            "services" => ServicesPage, "web" => WebPage,
            _ => OverviewPage
        };
        selected.Visibility = Visibility.Visible;
        UpdateStatusMotion();
        UpdatePageHeader();
        if (page == "web") EnterWebPage();
        else if (_workspaceView is not null)
        {
            _workspaceView.Dispose();
            _workspaceView = null;
            WebHost.Content = null;
            _pendingWebShare = null;
        }
        if (page == "services") EnterConnectors();
        if (page == "overview") RefreshConnectorRecovery();
        if (page == "backup") RefreshBackups(refreshMetadata: true);
        if (page is "services" or "overview") RefreshCloudServices();
        if (selected is ScrollViewer viewer) viewer.ChangeView(null, 0, null, true);
        FluentIconMotion.PlayEntrance(RootGrid, selected);
        PersistNavigationRoute();
    }

    private void UpdatePageHeader()
    {
        var settingsDetail = _currentPage == "settings" && _settingsRoute != "home";
        PageTitle.Text = _currentPage switch
        {
            "activity" => "Activity",
            "backup" => "Folder backup",
            "files" => "Storage",
            "services" => "Cloud services",
            "web" => "CloudInlet Web",
            "settings" => _settingsRoute switch
            {
                var route when route.StartsWith("provider-", StringComparison.Ordinal) => Manager.Snapshot.Installed.GetValueOrDefault(route[9..])?.Current.Manifest.Name ?? "Connector accounts",
                "account" => "Account",
                "b2-transfer" => "Connect Backblaze B2",
                "onedrive" => "OneDrive",
                "sync" => "Files and storage",
                "network" => "Transfers and power",
                "appearance" => "Appearance",
                "general" => "Startup",
                "notifications" => "Notifications",
                "about" => "Updates and about",
                _ => "Settings"
            },
            _ => "Home"
        };
        PageTitle.Visibility = PageTitleRow.Visibility = settingsDetail || (_currentPage == "web" && _workspaceView is { Depth: > 0 }) ? Visibility.Collapsed : Visibility.Visible;
        CloudTransferAction.Visibility = _currentPage == "activity" ? Visibility.Visible : Visibility.Collapsed;
        if (_currentPage != "backup") _backupMotion.Stop();
        BackupSections.Visibility = AddBackupAction.Visibility = _currentPage == "backup" ? Visibility.Visible : Visibility.Collapsed;
        if (_currentPage != "files") _tabMotion.Stop();
        FileSections.Visibility = _currentPage == "files" ? Visibility.Visible : Visibility.Collapsed;
        MountDriveButton.Visibility = _currentPage == "files" && VirtualDrivesTab.IsChecked == true
            ? Visibility.Visible : Visibility.Collapsed;
        ReflowPageTitleRow();
        UpdateBreadcrumbNavigation();
        PageDescription.Text = PageDescriptionForRoute();
        PageDescription.Visibility = PageDescription.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        ActivityStatus.Visibility = _currentPage == "activity" ? Visibility.Visible : Visibility.Collapsed;
        ActivityPending.Visibility = _currentPage == "activity" && _viewModel.ActivityStatusSummary.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        UpdateFileStorageSummary();
    }

    private void ApplyTheme(string theme) => RootGrid.RequestedTheme = theme switch
    {
        "Light" => ElementTheme.Light,
        "Dark" => ElementTheme.Dark,
        _ => ElementTheme.Default
    };

    private void LoadSettings(bool reloadAccount = false, bool reloadPreferences = false)
    {
        var settings = DisplaySettings;
        var previous = _loadedSettings;
        _loadedSettings = settings;
        // Backup changes, reconnection, and tray quick settings also replace the
        // settings object. Refresh untouched fields while preserving edits the
        // user has made in this window until their own save succeeds.
        var editor = EditorSettings;
        var priorEditor = _loadedEditor;
        _loadedEditor = editor;
        if (reloadAccount || priorEditor is null || BucketNameBox.Text == priorEditor.BucketName) BucketNameBox.Text = editor.BucketName;
        if (reloadAccount || priorEditor is null || KeyIdBox.Text == priorEditor.KeyId) KeyIdBox.Text = editor.KeyId;
        if (reloadAccount || priorEditor is null || RootPathBox.Text == priorEditor.RootPath) RootPathBox.Text = editor.RootPath;
        if (reloadAccount || priorEditor is null || PrefixBox.Text == priorEditor.Prefix) PrefixBox.Text = editor.Prefix;
        _loadingPreferences = true;
        try
        {
            if (reloadPreferences || previous is null || FilesOnDemandSwitch.IsOn == previous.FilesOnDemand) FilesOnDemandSwitch.IsOn = settings.FilesOnDemand;
            if (reloadPreferences || previous is null || NumberTextMatches(UploadLimitBox, previous.UploadBytesPerSecond / 1024d)) UploadLimitBox.Value = settings.UploadBytesPerSecond / 1024d;
            if (reloadPreferences || previous is null || NumberTextMatches(DownloadLimitBox, previous.DownloadBytesPerSecond / 1024d)) DownloadLimitBox.Value = settings.DownloadBytesPerSecond / 1024d;
            if (reloadPreferences || previous is null || NumberTextMatches(ConcurrencyBox, previous.UploadConcurrency)) ConcurrencyBox.Value = settings.UploadConcurrency;
            if (reloadPreferences || previous is null || NumberTextMatches(DownloadConcurrencyBox, previous.DownloadConcurrency)) DownloadConcurrencyBox.Value = settings.DownloadConcurrency;
            if (reloadPreferences || previous is null || SelectedUploadMode == previous.UploadMode)
                UploadModeBox.SelectedItem = UploadModeBox.Items.Cast<ComboBoxItem>().First(item => (string)item.Tag == settings.UploadMode.ToString());
            if (reloadPreferences || previous is null || MeteredBox.IsOn == previous.PauseOnMetered) MeteredBox.IsOn = settings.PauseOnMetered;
            if (reloadPreferences || previous is null || ReviewRemoteBox.IsOn == previous.ReviewRemoteChanges) ReviewRemoteBox.IsOn = settings.ReviewRemoteChanges;
            if (reloadPreferences || previous is null || PurgeOnDeleteBox.IsOn == previous.PermanentlyDeleteCloudHistory) PurgeOnDeleteBox.IsOn = settings.PermanentlyDeleteCloudHistory;
            if (reloadPreferences || previous is null || BatterySaverBox.IsOn == previous.PauseOnBatterySaver) BatterySaverBox.IsOn = settings.PauseOnBatterySaver;
            if (reloadPreferences || previous is null || StartAtSignInBox.IsOn == previous.StartAtSignIn) StartAtSignInBox.IsOn = settings.StartAtSignIn;
            LoadNotificationPreferences();
            ExclusionsEditor.SetSettings(settings, presentationOnly: _viewModel.Preview is not null);
            if (reloadPreferences || previous is null || (ThemeBox.SelectedItem as ComboBoxItem)?.Tag as string == previous.Theme)
                ThemeBox.SelectedItem = ThemeBox.Items.Cast<ComboBoxItem>().FirstOrDefault(item => (string)item.Tag == settings.Theme) ?? ThemeBox.Items[0];
        }
        finally { _loadingPreferences = false; }
        AccountHeading.Text = "Backblaze B2";
        if (editor.IsConfigured) UseBackupFolder.IsChecked = true;
        else if (reloadAccount) UseBackupFolder.IsChecked = _editingTransferAccount is null;
        UseBackupFolder.IsEnabled = !editor.IsConfigured;
        UseBackupFolder_Changed(this, new RoutedEventArgs());
        LocationLockedHint.Visibility = editor.Backups.Count + editor.CustomBackups.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        ConnectButton.Content = editor.IsConfigured || _editingTransferAccount is not null ? "Update connection" : "Connect account";
        // The sync root identity and key namespace are fixed once registered with
        // Windows. A credential refresh must not silently start another tree.
        BucketNameBox.IsReadOnly = RootPathBox.IsReadOnly = PrefixBox.IsReadOnly = editor.Backups.Count + editor.CustomBackups.Count > 0;
    }

    private void UpdateResponsiveLayout()
    {
        if (Navigation.ActualWidth <= 0) return;
        // A max-width StackPanel inside ScrollViewer can be centered using its
        // natural desired width even when it is arranged wider. Give it the
        // current viewport width explicitly so cards never slide offscreen.
        foreach (var (viewer, content) in new[] { (OverviewPage, OverviewContent), (BackupPage, BackupContent), (FilesPage, FilesContent), (SettingsPage, SettingsContent), (WebPage, WebContent) })
            if (viewer.ActualWidth > 0) content.Width = Math.Min(PageColumnWidth, viewer.ActualWidth);
        var headerWidth = ContentLayoutGrid.ActualWidth - PageHeader.Margin.Left - PageHeader.Margin.Right;
        if (headerWidth > 0) PageHeader.Width = Math.Min(PageColumnWidth, headerWidth);
        if (ForegroundLayout.ActualWidth > 0) ActivityPage.Width = Math.Min(PageColumnWidth, ForegroundLayout.ActualWidth);
        var settingsWidth = SettingsContent.Width - SettingsContent.Padding.Left - SettingsContent.Padding.Right;
        ArrangeTiles(SettingsCategories, settingsWidth >= 576 * Math.Max(1, _uiSettings.TextScaleFactor) ? 2 : 1);
        UpdateSettingsDetailGrids();
        var noticeWidth = Math.Min(PageColumnWidth, headerWidth) - PageHeader.Padding.Left - PageHeader.Padding.Right;
        if (noticeWidth > 0) StatusInfoBar.Width = noticeWidth;
        if (settingsWidth > 0)
        {
            ConnectionPanel.Width = settingsWidth;
            // Keep the secret full width. The shorter account identifiers share
            // a row only when their labels and inputs have comfortable space.
            var paired = AccountCredentialFields.ActualWidth >= 560 * _uiSettings.TextScaleFactor;
            AccountCredentialFields.ColumnSpacing = paired ? 16 : 0;
            AccountCredentialFields.ColumnDefinitions[1].Width = paired ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
            Grid.SetColumn(KeyIdBox, paired ? 1 : 0);
            Grid.SetRow(KeyIdBox, paired ? 0 : 1);
            Grid.SetRow(ApplicationKeyBox, paired ? 1 : 2);
            Grid.SetColumnSpan(ApplicationKeyBox, paired ? 2 : 1);
            while (AccountCredentialFields.RowDefinitions.Count < (paired ? 2 : 3)) AccountCredentialFields.RowDefinitions.Add(new() { Height = GridLength.Auto });
            while (AccountCredentialFields.RowDefinitions.Count > (paired ? 2 : 3)) AccountCredentialFields.RowDefinitions.RemoveAt(AccountCredentialFields.RowDefinitions.Count - 1);
        }
        var backupWidth = BackupContent.Width - BackupContent.Padding.Left - BackupContent.Padding.Right;
        var actionColumns = backupWidth >= 710 * Math.Max(1, _uiSettings.TextScaleFactor) ? 2 : 1;
        ArrangeTiles(BackupRows, 1);
        ArrangeTiles(MoreBackupRows, 1);
        ArrangeTiles(CustomBackupRows, 1);
        ArrangeTiles(BackupJobChoices, actionColumns);
        ArrangeTiles(BackupRelatedActions, actionColumns);
        ArrangeTiles(CloudImportRows, actionColumns);
        UpdateFolderCardLayouts();
        UpdateOverviewLayout();
        UpdateFluentLayout();
    }

    private void TextScaleFactor_Changed(UISettings sender, object args) =>
        DispatcherQueue.TryEnqueue(() => { MeasureNavigationPane(); UpdateResponsiveLayout(); });

    private void MeasureNavigationPane()
    {
        var width = 272d;
        foreach (var item in Navigation.MenuItems.Concat(Navigation.FooterMenuItems).OfType<NavigationViewItem>())
        {
            var text = new TextBlock { Text = item.Content?.ToString(), FontFamily = Navigation.FontFamily, FontSize = 14 };
            text.Measure(new global::Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity));
            width = Math.Max(width, text.DesiredSize.Width + 108);
        }
        Navigation.OpenPaneLength = Math.Ceiling(width);
    }

    private void CreateBackupRows()
    {
        RefreshBackupMetadata();
        foreach (var name in KnownFolderBackup.FolderIds.Keys)
        {
            var glyph = name switch
            {
                "Desktop" => "\uE7F4", "Documents" => "\uE8A5", "Pictures" => "\uEB9F",
                "Music" => "\uE8D6", "Videos" => "\uE714", "Downloads" => "\uE896",
                "Favorites" => "\uE734", "Contacts" => "\uE77B", "Saved Games" => "\uE7FC",
                "Links" => "\uE71B", "Searches" => "\uE721", _ => "\uE8B7"
            };
            var path = new TextBlock { Style = (Style)Microsoft.UI.Xaml.Application.Current.Resources["CloudInletBodySecondaryTextStyle"],
                TextWrapping = TextWrapping.Wrap };
            var location = CreateFolderLocation(_backupMetadataPaths[name]);
            var toggle = new ToggleSwitch { Tag = name, OnContent = "", OffContent = "", Width = 44, Style = (Style)Microsoft.UI.Xaml.Application.Current.Resources["CloudInletToggleStyle"] };
            AutomationProperties.SetName(toggle, $"Back up {name}");
            toggle.Toggled += Backup_Toggled;
            var pendingRing = new ProgressRing { Width = 20, Height = 20, IsActive = false, Visibility = Visibility.Collapsed };
            AutomationProperties.SetName(pendingRing, $"Updating {name} backup");
            var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12, VerticalAlignment = VerticalAlignment.Center };
            actions.Children.Add(pendingRing);
            var stateIcon = new IconSourceElement { Width = 16, Height = 16, VerticalAlignment = VerticalAlignment.Center };
            _backupStateIcons.Add(name, stateIcon);
            var state = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
            state.Children.Add(stateIcon);
            state.Children.Add(path);
            actions.Children.Add(state);
            actions.Children.Add(toggle);
            var folderIcon = GetKnownFolderVisual(name, IconPixels(40));
            var card = new SettingsCard
            {
                Header = CreateFolderTitle(name),
                Description = location,
                HeaderIcon = folderIcon is not null ? new ImageIcon { Source = folderIcon, Width = 32, Height = 32, Tag = "folder" } : FluentIcons.FromGlyph(glyph, 32),
                Content = actions,
                MinHeight = 62,
                Padding = new Thickness(16, 9, 16, 9)
            };
            card.Resources["SettingsCardHeaderIconMaxSize"] = 40d;
            card.Resources["SettingsCardWrapThreshold"] = 0d;
            card.Resources["SettingsCardWrapNoIconThreshold"] = 0d;
            if (CommonBackups.Contains(name)) BackupRows.Children.Add(card);
            else MoreBackupRows.Children.Add(card);
            _backupCards.Add(name, card);
            _backupSwitches.Add(name, toggle);
            _backupPaths.Add(name, path);
            _backupLocations.Add(name, location);
            _backupRings.Add(name, pendingRing);
        }
    }

    private void RefreshBackupMetadata()
    {
        foreach (var name in KnownFolderBackup.FolderIds.Keys)
        {
            try
            {
                _backupMetadataPaths[name] = KnownFolderBackup.GetPath(name);
                _backupDefaultPaths[name] = KnownFolderBackup.GetDefaultPath(name);
                _backupAvailability[name] = KnownFolderBackup.GetRestriction(name);
            }
            catch
            {
                _backupMetadataPaths[name] = "This Windows folder is unavailable on this device";
                _backupDefaultPaths[name] = "";
                _backupAvailability[name] = _backupMetadataPaths[name];
            }
        }
        _backupMetadataRevision++;
    }

    private void RefreshBackups(bool refreshMetadata = false)
    {
        if (refreshMetadata)
        {
            RefreshBackupMetadata();
            _cloudImportRevision = "";
        }
        var settings = BackupSettings;
        var revision = $"{settings.RootPath}|{settings.BucketName}|{settings.Prefix}|{settings.IsConfigured}|{_busy}|{_backupMetadataRevision}|" +
            string.Join('|', settings.Backups.Select(folder => $"{folder.Name}:{folder.DestinationPath}")) + "|" +
            string.Join('|', _viewModel.Preview?.WindowsFolderPaths?.Select(folder => $"{folder.Key}:{folder.Value}") ?? []) + "|" +
            string.Join('|', _backupJobs.Select(job => $"{job.Key}:{job.Value.Enabling}:{job.Value.Status}")) + "|" +
            string.Join('|', _backupResultWarnings.Select(item => $"{item.Key}:{item.Value}"));
        FileAccountPicker.IsEnabled = BackupAccountPicker.IsEnabled = !_busy && !_importInProgress && _backupJobs.Count == 0;
        RefreshCloudImportSources();
        if (_backupPresentationRevision == revision) return;
        _backupPresentationRevision = revision;
        _refreshingBackups = true;
        try
        {
            foreach (var (name, toggle) in _backupSwitches)
            {
                var backup = BackupSettings.Backups.FirstOrDefault(item => item.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
                var card = _backupCards[name];
                var primary = CommonBackups.Contains(name) || backup is not null;
                if (primary != BackupRows.Children.Contains(card))
                {
                    // Remove from the owning collection before promoting an
                    // enabled folder out of the optional Windows folders grid.
                    BackupRows.Children.Remove(card);
                    MoreBackupRows.Children.Remove(card);
                    if (primary) BackupRows.Children.Add(card);
                    else MoreBackupRows.Children.Add(card);
                }
                var currentPath = _viewModel.Preview is not null ? _viewModel.Preview.WindowsFolderPaths?.GetValueOrDefault(name) ??
                    backup?.DestinationPath ?? _backupDefaultPaths[name] : _backupMetadataPaths[name];
                var notice = _viewModel.Preview is not null ? null : _backupAvailability[name];
                var ownsMapping = backup is not null && SameFolderPath(currentPath, backup.DestinationPath);
                var changedMapping = backup is not null && !ownsMapping;
                var externalMapping = backup is null && notice is null && !SameFolderPath(currentPath, _backupDefaultPaths[name]);
                if (changedMapping) notice = "Windows folder location changed. CloudInlet will not overwrite another app's mapping. Restore this folder to its CloudInlet location before stopping backup.";
                toggle.IsOn = ownsMapping;
                var pending = _backupJobs.GetValueOrDefault(name);
                toggle.IsEnabled = settings.IsConfigured && !_busy && pending is null && notice is null;
                _backupRings[name].Visibility = pending is null ? Visibility.Collapsed : Visibility.Visible;
                _backupRings[name].IsActive = pending is not null;
                var caption = _backupPaths[name];
                var resultWarning = _backupResultWarnings.GetValueOrDefault(name);
                caption.Text = pending?.Status ?? (changedMapping ? "Windows folder location changed" : externalMapping ? "Review current Windows location" : notice is not null ? "Unavailable for backup" : resultWarning ?? (ownsMapping ? "Backup on" : "Backup off"));
                var needsAttention = pending is null && (changedMapping || externalMapping || notice is not null || resultWarning is not null);
                caption.Style = (Style)Microsoft.UI.Xaml.Application.Current.Resources[needsAttention ? "CloudInletAttentionTextStyle" : "CloudInletBodySecondaryTextStyle"];
                var stateIcon = _backupStateIcons[name];
                stateIcon.Visibility = pending is null && (needsAttention || ownsMapping) ? Visibility.Visible : Visibility.Collapsed;
                stateIcon.IconSource = new FontIconSource { Glyph = needsAttention ? "\uE7BA" : "\uE73E", FontSize = 15 };
                stateIcon.Style = (Style)Microsoft.UI.Xaml.Application.Current.Resources[needsAttention ? "CloudInletStatusCautionIconStyle" : "CloudInletStatusSuccessIconStyle"];
                _backupLocations[name].Text = currentPath;
                ToolTipService.SetToolTip(_backupLocations[name], currentPath);
                var tooltip = currentPath + (notice is not null ? Environment.NewLine + notice : externalMapping
                    ? Environment.NewLine + "This Windows folder is redirected. Review its current files and new CloudInlet location before enabling backup." : "");
                if (pending is not null) tooltip += Environment.NewLine + pending.Status;
                if (resultWarning is not null) tooltip += Environment.NewLine + resultWarning;
                ToolTipService.SetToolTip(card, tooltip);
                AutomationProperties.SetHelpText(toggle, tooltip);
                if (GetKnownFolderVisual(name, IconPixels(40)) is { } folderIcon)
                    card.HeaderIcon = new ImageIcon { Source = folderIcon, Width = 32, Height = 32, Tag = "folder" };
            }
        }
        finally { _refreshingBackups = false; }
        UpdateBackupSummary();
        UpdateResponsiveLayout();
    }

    private void RefreshCloudImportSources()
    {
        foreach (var card in CloudImportRows.Children.OfType<SettingsCard>()) card.IsEnabled = BackupSettings.IsConfigured && !_busy && !_importInProgress;
        // Keep existing commands in sync, but only probe drives when the shortcuts are visible.
        if (_currentPage != "backup" || BackupToolsTab.IsChecked != true) return;
        var settings = BackupSettings;
        var revision = $"{settings.IsConfigured}|{settings.RootPath}|{_viewModel.Preview is not null}|" +
            string.Join('|', settings.CustomBackups.Select(folder => folder.SourcePath));
        if (revision == _cloudImportRevision) return;
        _cloudImportRevision = revision;
        var generation = ++_cloudImportGeneration;
        CloudImportRows.Children.Clear();
        CloudImportSection.Visibility = Visibility.Collapsed;
        if (!settings.IsConfigured) return;
        if (_viewModel.Preview is not null)
        {
            // Presentation fixtures never inspect real accounts or cloud folders.
            RenderCloudImportSources([
                new("synthetic-personal", "OneDrive", "Microsoft OneDrive", @"C:\Users\Example\OneDrive", "Existing Windows folder"),
                new("synthetic-work", "OneDrive · Work", "Microsoft OneDrive", @"D:\Personal files\OneDrive - Work", "Registered cloud folder")
            ]);
            return;
        }
        _ = DiscoverCloudImportSourcesAsync(settings, generation);
    }

    private async Task DiscoverCloudImportSourcesAsync(AppSettings settings, int generation)
    {
        _cloudDiscoveryUsers++;
        var discovery = Task.Run(() => ImportSourceDiscovery.FindCandidates(settings));
        // Discovery may continue after a timeout on an unavailable mounted drive.
        // Observe its eventual error and retain manual browsing as the fallback.
        _ = discovery.ContinueWith(task => { _ = task.Exception; }, CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        try
        {
            var candidates = await discovery.WaitAsync(TimeSpan.FromSeconds(8), _backupUiLifetime.Token);
            if (_closed || generation != _cloudImportGeneration) return;
            RenderCloudImportSources(candidates);
        }
        catch (Exception)
        {
            // This optional shortcut must never prevent the Windows folder
            // switches or the explicit import chooser from being used.
        }
        finally { _cloudDiscoveryUsers--; DisposeBackupUiWhenIdle(); }
    }

    private void RenderCloudImportSources(IReadOnlyList<ImportSourceCandidate> candidates)
    {
        CloudImportRows.Children.Clear();
        foreach (var candidate in candidates)
        {
            var source = candidate;
            var card = new SettingsCard
            {
                Header = CreateFolderTitle(candidate.DisplayName),
                Description = CreateFolderDescription(candidate.ProviderName, candidate.Path),
                HeaderIcon = FluentIcons.Create("cloud", 28),
                IsClickEnabled = true,
                IsEnabled = BackupSettings.IsConfigured && !_busy && !_importInProgress,
                MinHeight = 88,
                Padding = new Thickness(20, 14, 20, 14),
                Tag = candidate.Path
            };
            AutomationProperties.SetName(card, $"Import from {candidate.DisplayName}");
            AutomationProperties.SetHelpText(card, candidate.Path + ". Choose this whole cloud folder, then review what to copy into CloudInlet.");
            ToolTipService.SetToolTip(card, candidate.Path);
            card.Click += async (_, _) => await OpenSourceImportAsync(source.Path);
            CloudImportRows.Children.Add(card);
        }
        CloudImportSection.Visibility = candidates.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        UpdateResponsiveLayout();
    }

    private void RefreshCustomBackups()
    {
        var settings = BackupSettings;
        var revision = string.Join("|", settings.CustomBackups.Select(folder => $"{folder.Name}:{folder.SourcePath}:{folder.Prefix}")) + $"|{_busy}|" +
            string.Join('|', _backupJobs.Where(job => job.Key.StartsWith("custom:", StringComparison.Ordinal)).Select(job => $"{job.Key}:{job.Value.Status}"));
        AddCustomBackupButton.IsEnabled = settings.IsConfigured && !_busy && !_backupJobs.ContainsKey(CustomAddJobKey);
        BrowsePersonalBackup.IsEnabled = CancelPersonalBackup.IsEnabled = AddCustomBackupButton.IsEnabled;
        PersonalBackupDescription.Text = _backupJobs.GetValueOrDefault(CustomAddJobKey)?.Status ??
            "Keep this folder in its current location. Changes and deletions will sync with " + settings.BucketName + ".";
        ImportFilesCard.IsEnabled = settings.IsConfigured && !_busy && !_importInProgress;
        CustomBackupSection.Visibility = settings.CustomBackups.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (_customBackupRevision == revision) return;
        _customBackupRevision = revision;
        UpdateBackupSummary();
        CustomBackupRows.Children.Clear();
        foreach (var folder in settings.CustomBackups)
        {
            var pending = _backupJobs.GetValueOrDefault(CustomStopJobKey(folder.Name));
            var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
            if (pending is not null)
            {
                var ring = new ProgressRing { Width = 20, Height = 20, IsActive = true };
                AutomationProperties.SetName(ring, $"Updating {folder.Name} backup");
                actions.Children.Add(ring);
            }
            var open = new Button { Content = new FontIcon { Glyph = "\uE838", FontSize = 16 }, Tag = folder.SourcePath, MinHeight = 34, MinWidth = 36 };
            AutomationProperties.SetName(open, $"Open {folder.Name} in File Explorer");
            ToolTipService.SetToolTip(open, "Open folder");
            open.Click += (_, _) =>
            {
                if (_viewModel.Preview is not null) return;
                try { Process.Start(new ProcessStartInfo(folder.SourcePath) { UseShellExecute = true }); }
                catch (Exception error) { ShowError(error); }
            };
            actions.Children.Add(open);
            var stop = new MenuFlyoutItem { Text = "Stop backup", Tag = folder.Name, IsEnabled = !_busy && pending is null, Icon = new FontIcon { Glyph = "\uE711" } };
            stop.Click += RemoveCustomBackup_Click;
            var menu = new MenuFlyout();
            FluentIconMotion.Attach(menu);
            menu.Items.Add(stop);
            var more = new Button { Content = new FontIcon { Glyph = "\uE712", FontSize = 16 }, Flyout = menu, IsEnabled = !_busy && pending is null, MinHeight = 34, MinWidth = 36 };
            AutomationProperties.SetName(more, $"More options for {folder.Name}");
            ToolTipService.SetToolTip(more, "More options");
            actions.Children.Add(more);
            CustomBackupRows.Children.Add(new SettingsCard
            {
                Header = CreateFolderTitle(folder.Name),
                HeaderIcon = GetFolderVisual(folder.SourcePath, IconPixels(40)) is { } folderIcon
                    ? new ImageIcon { Source = folderIcon, Width = 32, Height = 32, Tag = "folder" } : FluentIcons.Create("folder", 32),
                Tag = folder.SourcePath,
                Description = pending is null ? CreateFolderLocation(folder.SourcePath) : CreateFolderDescription(pending.Status, folder.SourcePath),
                Content = actions,
                MinHeight = 62,
                Padding = new Thickness(16, 9, 16, 9)
            });
            ToolTipService.SetToolTip(CustomBackupRows.Children[^1], folder.SourcePath + (pending is null ? "" : Environment.NewLine + pending.Status));
            ((SettingsCard)CustomBackupRows.Children[^1]).Resources["SettingsCardHeaderIconMaxSize"] = 40d;
            ((SettingsCard)CustomBackupRows.Children[^1]).Resources["SettingsCardWrapThreshold"] = 0d;
        }
        UpdateResponsiveLayout();
    }

    private void RefreshProtectedFolders()
    {
        var settings = BackupSettings;
        var revision = $"{settings.IsConfigured}|{_busy}|" + string.Join('|', settings.Backups.Select(folder => $"{folder.Name}:{folder.DestinationPath}")) +
            string.Join('|', settings.CustomBackups.Select(folder => $"{folder.Name}:{folder.SourcePath}"));
        ProtectedFoldersSection.Visibility = settings.IsConfigured && settings.Backups.Count + settings.CustomBackups.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (_protectedFoldersRevision == revision) { UpdateOverviewLayout(); return; }
        _protectedFoldersRevision = revision;
        ProtectedFolderRows.Children.Clear();
        var folders = settings.Backups.Select(folder => new ProtectedFolderLink(folder.Name, false))
            .Concat(settings.CustomBackups.Select(folder => new ProtectedFolderLink(folder.Name, true))).Take(6);
        foreach (var folder in folders)
        {
            var contents = new StackPanel { Spacing = 12, HorizontalAlignment = HorizontalAlignment.Center };
            var customSource = settings.CustomBackups.FirstOrDefault(item => item.Name == folder.Name)?.SourcePath;
            var source = folder.Custom ? GetFolderVisual(customSource, IconPixels(40)) : GetKnownFolderVisual(folder.Name, IconPixels(40));
            contents.Children.Add(source is not null ? new ImageIcon { Source = source, Width = 40, Height = 40, Tag = "folder" } : FluentIcons.Create("folder", 40));
            contents.Children.Add(new TextBlock { Text = folder.Name, TextTrimming = TextTrimming.CharacterEllipsis, TextWrapping = TextWrapping.Wrap,
                MaxLines = 2, TextAlignment = TextAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center,
                Style = (Style)Microsoft.UI.Xaml.Application.Current.Resources["BodyStrongTextBlockStyle"] });
            var button = new Button
            {
                Content = contents, Tag = folder, Padding = new Thickness(20), MinHeight = 100, IsEnabled = !_busy,
                HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Background = new SolidColorBrush(Colors.Transparent), BorderThickness = new Thickness(0)
            };
            AutomationProperties.SetName(button, $"Open {folder.Name} in File Explorer");
            ToolTipService.SetToolTip(button, folder.Name);
            button.Click += ProtectedFolder_Click;
            ProtectedFolderRows.Children.Add(button);
        }
        UpdateOverviewLayout();
    }

    private void ProtectedFolder_Click(object sender, RoutedEventArgs args)
    {
        if (_busy || _viewModel.Preview is not null || sender is not FrameworkElement { Tag: ProtectedFolderLink folder }) return;
        try
        {
            // Resolve against the latest settings; the folder list can change
            // after the shortcut was rendered. Opening does not hydrate files.
            var path = folder.Custom ? BackupController.Settings.CustomBackups.FirstOrDefault(item => item.Name == folder.Name)?.SourcePath :
                BackupController.Settings.Backups.FirstOrDefault(item => item.Name == folder.Name)?.DestinationPath;
            if (path is null) throw new InvalidOperationException("This folder is no longer backed up. Review Folder backup to choose a current folder.");
            SystemIntegration.OpenFolder(path);
        }
        catch (Exception error) { ShowError(error); }
    }

    private void UpdateOverviewLayout()
    {
        var innerWidth = OverviewContent.Width - OverviewContent.Padding.Left - OverviewContent.Padding.Right;
        if (!double.IsFinite(innerWidth) || innerWidth <= 0) return;
        var protectedVisible = ProtectedFoldersSection.Visibility == Visibility.Visible;
        var recentVisible = RecentActivitySection.Visibility == Visibility.Visible;
        var wide = innerWidth >= 820 * _uiSettings.TextScaleFactor && protectedVisible && recentVisible;
        OverviewSections.ColumnSpacing = wide ? 16 : 0;
        OverviewSections.ColumnDefinitions[0].Width = new GridLength(wide ? 3 : 1, GridUnitType.Star);
        OverviewSections.ColumnDefinitions[1].Width = wide ? new GridLength(2, GridUnitType.Star) : new GridLength(0);
        Grid.SetColumn(RecentActivitySection, wide ? 1 : 0);
        Grid.SetRow(RecentActivitySection, !wide && protectedVisible ? 1 : 0);
        var protectedWidth = wide ? (innerWidth - 24) * 3 / 5 : innerWidth;
        var protectedPadding = ProtectedFolderSurface.Padding.Left + ProtectedFolderSurface.Padding.Right;
        ArrangeTiles(ProtectedFolderRows, Math.Clamp((int)((protectedWidth - protectedPadding) / (128 * _uiSettings.TextScaleFactor)), 1, 3));
    }

    private sealed record ProtectedFolderLink(string Name, bool Custom);

    private int IconPixels(double logicalSize) => Math.Clamp((int)Math.Ceiling(logicalSize * GetDpiForWindow(WinRT.Interop.WindowNative.GetWindowHandle(this)) / 96d), 16, 128);

    private ImageSource? GetFolderVisual(string? path, int pixels, string? knownFolderName = null)
    {
        // Presentation fixtures never inspect real user folder metadata.
        if (_viewModel.Preview is not null || string.IsNullOrWhiteSpace(path))
            return knownFolderName is null ? FolderIconProvider.GetCustomFolderIcon(pixels) : FolderIconProvider.GetIcon(knownFolderName, pixels);
        return FolderIconProvider.GetFolderIcon(path, pixels, knownFolderName);
    }

    private ImageSource? GetKnownFolderVisual(string name, int pixels)
    {
        var backup = BackupSettings.Backups.FirstOrDefault(item => item.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        var path = backup is not null && Directory.Exists(backup.OriginalPath) ? backup.OriginalPath
            : _backupMetadataPaths.GetValueOrDefault(name) ?? backup?.DestinationPath;
        return GetFolderVisual(path, pixels, name);
    }

    private void RefreshFolderIconSources()
    {
        var pixels = IconPixels(40);
        if (_folderIconPixels == pixels) return;
        _folderIconPixels = pixels;
        foreach (var (name, card) in _backupCards)
            if (GetKnownFolderVisual(name, pixels) is { } source) card.HeaderIcon = new ImageIcon { Source = source, Width = 32, Height = 32, Tag = "folder" };
        foreach (var card in CustomBackupRows.Children.OfType<SettingsCard>())
            if (GetFolderVisual(card.Tag as string, pixels) is { } source) card.HeaderIcon = new ImageIcon { Source = source, Width = 32, Height = 32, Tag = "folder" };
        foreach (var button in ProtectedFolderRows.Children.OfType<Button>())
            if (button.Tag is ProtectedFolderLink folder && button.Content is StackPanel panel && panel.Children[0] is ImageIcon image)
                image.Source = folder.Custom ? GetFolderVisual(BackupSettings.CustomBackups.FirstOrDefault(item => item.Name == folder.Name)?.SourcePath, pixels)
                    : GetKnownFolderVisual(folder.Name, pixels);
        UpdateFileScopeLabels();
    }

    private static bool SameFolderPath(string left, string right)
    {
        if (string.IsNullOrWhiteSpace(left) || string.IsNullOrWhiteSpace(right)) return false;
        try
        {
            return Path.GetFullPath(left).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                .Equals(Path.GetFullPath(right).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar), StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException) { return false; }
    }

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(nint window);

    private async void ChooseCustomBackup_Click(object sender, RoutedEventArgs args) =>
        await RunFolderJobAsync(CustomAddJobKey, true, "Choosing a personal folder…", async token =>
        {
            var folder = await DesktopPickers.PickFolderAsync(WinRT.Interop.WindowNative.GetWindowHandle(this), "Choose backup folder", token);
            if (folder is not null && !_closed) CustomBackupSourceBox.Text = folder;
        });

    private string? SelectedBackupName => (FileScopeBox.SelectedItem as SyncFolderItem)?.BackupName;
    private string SelectedFileRoot => (FileScopeBox.SelectedItem as SyncFolderItem)?.RootPath ?? BackupController.Settings.RootPath;

    private void FileSection_Checked(object sender, RoutedEventArgs args)
    {
        if (FilesPage is null || DrivesSection is null || BackedUpFilesSection is null ||
            sender is not RadioButton tab) return;
        var previous = Grid.GetColumn(FileSelectionPill) == 0 ? BackedUpFilesTab : VirtualDrivesTab;
        if (_currentPage == "files" && tab.IsLoaded && previous.ActualWidth > 0 && tab.ActualWidth > 0)
        {
            var center = previous.TransformToVisual(tab).TransformPoint(new(previous.ActualWidth / 2, 0));
            _tabMotion.MoveFrom(center.X - tab.ActualWidth / 2, _uiSettings.AnimationsEnabled);
        }
        Grid.SetColumn(FileSelection, Grid.GetColumn(tab));
        Grid.SetColumn(FileSelectionPill, Grid.GetColumn(tab));
        var section = tab == VirtualDrivesTab ? DrivesSection : BackedUpFilesSection;
        DrivesSection.Visibility = section == DrivesSection ? Visibility.Visible : Visibility.Collapsed;
        BackedUpFilesSection.Visibility = section == BackedUpFilesSection ? Visibility.Visible : Visibility.Collapsed;
        if (section == DrivesSection && _viewModel.Preview is null) RenderMountedDrives();
        if (_currentPage != "files") return;
        UpdatePageHeader();
        FilesPage.ChangeView(null, 0, null, true);
        FluentIconMotion.PlayEntrance(RootGrid, section);
    }

    private void UpdateFileStorageSummary()
    {
        StorageSummary.Visibility = _viewModel.HasStorageSummary && SelectedBackupName is null &&
            (_viewModel.Preview is not null || BackupController == _controller)
            ? Visibility.Visible : Visibility.Collapsed;
    }

    private void FilePathBox_TextChanged(object sender, TextChangedEventArgs args)
    {
        if (FileActions is null || VersionsPanel is null) return;
        var selected = !string.IsNullOrWhiteSpace(FilePathBox.Text);
        var reveal = selected && FileActions.Visibility != Visibility.Visible;
        FileActions.Visibility = selected ? Visibility.Visible : Visibility.Collapsed;
        FileActionHint.Visibility = selected ? Visibility.Collapsed : Visibility.Visible;
        if (reveal) FluentIconMotion.PlayEntrance(RootGrid, FileActions);
        if (_versionLocation is not { } location || (SelectedBackupName == location.BackupName &&
            FilePathBox.Text.Trim().Replace('\\', '/') == location.RelativePath)) return;
        _activityCloudRevision++;
        _versionLocation = null;
        VersionsPanel.Visibility = Visibility.Collapsed;
        VersionsList.ItemsSource = null;
        RestoreVersionButton.IsEnabled = false;
    }

    private void RefreshFileScopes()
    {
        var settings = BackupSettings;
        FileScopeBox.Visibility = settings.CustomBackups.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        FileFolderName.Visibility = settings.CustomBackups.Count > 0 ? Visibility.Collapsed : Visibility.Visible;
        var revision = $"{settings.AccountId}|{settings.BucketId}|{settings.RootPath}|" + string.Join("|", settings.CustomBackups.Select(folder => $"{folder.Name}:{folder.SourcePath}"));
        if (_fileScopesRevision == revision) return;
        _fileScopesRevision = revision;
        var currentName = SelectedBackupName;
        var choices = new List<SyncFolderItem> { new("CloudInlet folder", null, settings.RootPath) };
        choices.AddRange(settings.CustomBackups.Select(folder => new SyncFolderItem(folder.Name, folder.Name, folder.SourcePath)));
        _refreshingFileScopes = true;
        try
        {
            FileScopeBox.ItemsSource = choices;
            FileScopeBox.SelectedItem = choices.FirstOrDefault(item => item.BackupName == currentName) ?? choices[0];
            UpdateFileScopeLabels();
        }
        finally { _refreshingFileScopes = false; }
        VersionsPanel.Visibility = Visibility.Collapsed;
        VersionsList.ItemsSource = null;
        _versionLocation = null;
        FilePathBox.Text = "";
    }

    private void FileScope_SelectionChanged(object sender, SelectionChangedEventArgs args)
    {
        if (_refreshingFileScopes || FileFolderPath is null) return;
        UpdateFileScopeLabels();
        FilePathBox.Text = "";
        VersionsPanel.Visibility = Visibility.Collapsed;
        VersionsList.ItemsSource = null;
        _versionLocation = null;
    }

    private void UpdateFileScopeLabels()
    {
        if (FileScopeBox.SelectedItem is not SyncFolderItem scope) return;
        UpdateFileStorageSummary();
        FileFolderName.Text = scope.BackupName is null ? "CloudInlet folder" : scope.Name;
        FileFolderPath.Text = scope.RootPath;
        var knownFolderName = BackupSettings.Backups.FirstOrDefault(folder => SameFolderPath(folder.DestinationPath, scope.RootPath))?.Name;
        FileLocationCard.HeaderIcon = GetFolderVisual(scope.RootPath, IconPixels(48), knownFolderName) is { } folderIcon
            ? new ImageIcon { Source = folderIcon, Width = 48, Height = 48, Tag = "folder" } : FluentIcons.Create("folder", 48);
    }

    private void OpenFileFolder_Click(object sender, RoutedEventArgs args)
    {
        if (_viewModel.Preview is not null) return;
        try { BackupController.LaunchFolder(SelectedBackupName); }
        catch (Exception error) { ShowError(error); }
    }

    private async void AddCustomBackup_Click(object sender, RoutedEventArgs args) =>
        await RunFolderJobAsync(CustomAddJobKey, true, "Preparing backup; starts when ready…", async token =>
        {
            var source = CustomBackupSourceBox.Text.Trim();
            if (source.Length == 0) throw new InvalidOperationException("Choose the personal folder you want to back up.");
            var submittedName = CustomBackupNameBox.Text.Trim();
            var name = submittedName;
            if (name.Length == 0) name = new DirectoryInfo(source).Name;
            if (name.Length == 0 || name.Length > 64 || name is "." or ".." || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || name.EndsWith('.') || name.EndsWith(' '))
                throw new InvalidOperationException("Choose a backup name up to 64 characters without slashes or Windows filename symbols.");
            await BackupController.AddCustomBackupAsync(source, name, token);
            if (!_closed)
            {
                // The user can prepare the next folder while this one waits.
                // Completing this job must not erase a newer form draft.
                if (CustomBackupSourceBox.Text.Trim() == source && CustomBackupNameBox.Text.Trim() == submittedName)
                {
                    CustomBackupSourceBox.Text = CustomBackupNameBox.Text = "";
                    PersonalBackupForm.Visibility = Visibility.Collapsed;
                }
                ShowInfo($"{name} is now backed up. Its folder remains in its current location.");
            }
        });

    private async void RemoveCustomBackup_Click(object sender, RoutedEventArgs args)
    {
        if (_busy || _closed || _viewModel.Preview is not null || sender is not FrameworkElement { Tag: string name } || _backupJobs.ContainsKey(CustomStopJobKey(name))) return;
        var folder = BackupController.Settings.CustomBackups.SingleOrDefault(item => item.Name == name);
        if (folder is null) return;
        await RunFolderJobAsync(CustomStopJobKey(name), false, "Waiting for stop review…", async token =>
        {
            var dialog = new ContentDialog
            {
                XamlRoot = RootGrid.XamlRoot,
                RequestedTheme = RootGrid.RequestedTheme,
                Title = $"Stop backing up {name}?",
                Content = $"CloudInlet will download all online-only files in {folder.SourcePath} before removing this folder's sync connection. Your local files and files in Backblaze B2 are retained. Keep CloudInlet running until this finishes.",
                PrimaryButtonText = "Download and stop backup",
                CloseButtonText = "Cancel",
                DefaultButton = ContentDialogButton.Close
            };
            if (await ShowModalAsync(dialog, () => SetFolderBackupStatus(CustomStopJobKey(name), "Reviewing the stop choice…")) != ContentDialogResult.Primary) return;
            token.ThrowIfCancellationRequested();
            SetFolderBackupStatus(CustomStopJobKey(name), "Preparing local files; starts when ready…");
            await BackupController.RemoveCustomBackupAsync(name, token);
            if (!_closed) ShowInfo($"{name} backup stopped. Your local files and B2 files were retained.");
        });
    }

    private async Task RunFolderJobAsync(string key, bool enabling, string status, Func<CancellationToken, Task> operation)
    {
        if (_closed || _busy || _viewModel.Preview is not null || _backupJobs.ContainsKey(key)) return;
        _backupJobs.Add(key, new(enabling, status));
        RefreshBackups();
        RefreshCustomBackups();
        UpdateBackupBusyFooter();
        UpdateFluentLayout();
        try { await operation(_backupUiLifetime.Token); }
        catch (OperationCanceledException) { }
        catch (Exception error) { if (!_closed) ShowError(error); }
        finally
        {
            _backupJobs.Remove(key);
            if (!_closed)
            {
                RefreshBackups(refreshMetadata: true);
                RefreshCustomBackups();
                UpdateBackupBusyFooter();
                Refresh();
            }
            DisposeBackupUiWhenIdle();
        }
    }

    private async void Backup_Toggled(object sender, RoutedEventArgs args)
    {
        if (_refreshingBackups || _busy || _viewModel.Preview is not null || sender is not ToggleSwitch toggle) return;
        var name = (string)toggle.Tag;
        if (_backupJobs.ContainsKey(name)) return;
        var enabling = toggle.IsOn;
        var job = new BackupUiOperation(enabling, "Waiting for choices…");
        _backupResultWarnings.Remove(name);
        _backupJobs.Add(name, job);
        RefreshBackups();
        UpdateBackupBusyFooter();
        var token = _backupUiLifetime.Token;
        try
        {
            // Only this folder is busy. Other folders can be selected while the
            // controller serializes reviewed file transfers in the background.
            var setup = new BackupSetupDialog(BackupController, WinRT.Interop.WindowNative.GetWindowHandle(this), name, stopping: !enabling)
            { XamlRoot = RootGrid.XamlRoot, RequestedTheme = RootGrid.RequestedTheme };
            if (await ShowModalAsync(setup, () => SetFolderBackupStatus(name, "Choosing files and location…")) != ContentDialogResult.Primary) return;
            token.ThrowIfCancellationRequested();
            SetFolderBackupStatus(name, "Queued for review…");
            CloudTransferDialog? cloudChoice = null;
            if (setup.DirectCloudTransferRequested)
            {
                var endpoint = enabling
                    ? BackupController.GetB2TransferRoot(BackupSettings.BucketId, BackupSettings.BucketName, BackupSettings.Prefix + name + "/")
                    : BackupController.GetBackupTransferLocation(name);
                cloudChoice = await PickCloudTransferAsync(enabling ? null : endpoint, enabling ? endpoint : null,
                    cloudDestinationOnly: !enabling);
                if (cloudChoice is null) return;
                if (enabling)
                {
                    SetFolderBackupStatus(name, "Cloud transfer running · see Activity…");
                    var transferId = await _controller.StartCloudTransferAsync(cloudChoice.Source!, cloudChoice.Destination!,
                        cloudChoice.Operation, cloudChoice.Conflicts, cloudChoice.Exclusions, token, cloudChoice.IncludeDestinationContents);
                    await _controller.WaitForCloudTransferAsync(transferId, token);
                }
            }
            if (enabling)
            {
                var review = await BackupController.PreviewBackupAsync(name, setup.SourcePath, setup.TransferMode, setup.IncludeCurrentFiles, token);
                token.ThrowIfCancellationRequested();
                var dialog = new BackupReviewDialog(review) { XamlRoot = RootGrid.XamlRoot, RequestedTheme = RootGrid.RequestedTheme };
                SetFolderBackupStatus(name, "Waiting for review…");
                if (await ShowModalAsync(dialog, () => SetFolderBackupStatus(name, "Reviewing the backup choice…")) != ContentDialogResult.Primary) return;
                SetFolderBackupStatus(name, "Queued to turn backup on…");
                var warning = await BackupController.EnableReviewedBackupAsync(review, token, BackupProgress(name));
                if (!_closed)
                {
                    if (warning is not null)
                    {
                        _backupResultWarnings[name] = warning;
                        ShowWarning($"{name} backup is on", warning);
                    }
                    else ShowInfo($"{name} backup is on. Windows now opens it in CloudInlet.");
                }
            }
            else
            {
                var review = await BackupController.PreviewStopBackupAsync(name, setup.DestinationPath, setup.TransferMode, token);
                token.ThrowIfCancellationRequested();
                var dialog = new BackupReviewDialog(review, setup.FreeLocalSpace) { XamlRoot = RootGrid.XamlRoot, RequestedTheme = RootGrid.RequestedTheme };
                SetFolderBackupStatus(name, "Waiting for review…");
                if (await ShowModalAsync(dialog, () => SetFolderBackupStatus(name, "Reviewing the stop choice…")) != ContentDialogResult.Primary) return;
                SetFolderBackupStatus(name, "Queued to turn backup off…");
                var warning = cloudChoice is null
                    ? await BackupController.DisableReviewedBackupAsync(review, token, BackupProgress(name), setup.FreeLocalSpace)
                    : null;
                if (cloudChoice is not null)
                    await BackupController.StopBackupAndStartCloudTransferAsync(review, cloudChoice.Source!, cloudChoice.Destination!,
                        cloudChoice.Operation, cloudChoice.Conflicts, cloudChoice.Exclusions, token, cloudChoice.IncludeDestinationContents);
                if (!_closed)
                {
                    if (warning is not null)
                    {
                        _backupResultWarnings[name] = warning;
                        ShowWarning($"{name} backup is off", warning);
                    }
                    else ShowInfo(cloudChoice is null ? $"{name} backup is off. Windows now uses the reviewed location."
                        : $"{name} backup is off. The transfer to your chosen cloud destination is running; view Activity for its progress.");
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception error) { if (!_closed) ShowError(error); }
        finally
        {
            _backupJobs.Remove(name);
            if (!_closed)
            {
                RefreshBackups(refreshMetadata: true);
                UpdateBackupBusyFooter();
                Refresh();
            }
            DisposeBackupUiWhenIdle();
        }
    }

    private IProgress<string> BackupProgress(string name) => new Progress<string>(status =>
        DispatcherQueue.TryEnqueue(() => { if (!_closed && _backupJobs.ContainsKey(name)) SetFolderBackupStatus(name, status); }));

    private void SetFolderBackupStatus(string name, string status)
    {
        if (!_backupJobs.TryGetValue(name, out var job)) return;
        _backupJobs[name] = job with { Status = status };
        RefreshBackups();
        if (name.StartsWith("custom:", StringComparison.Ordinal)) RefreshCustomBackups();
        UpdateBackupBusyFooter();
    }

    private void UpdateBackupBusyFooter()
    {
        if (_closed) return;
        ConnectButton.IsEnabled = DisconnectButton.IsEnabled = !_busy && _backupJobs.Count == 0 && !_importInProgress;
        if (_busy) return;
        var folders = _backupJobs.Count;
        var pending = folders + (_importInProgress ? 1 : 0);
        BusyFooter.Visibility = pending > 0 ? Visibility.Visible : Visibility.Collapsed;
        BusyRing.IsActive = pending > 0;
        BusyRing.Visibility = pending > 0 ? Visibility.Visible : Visibility.Collapsed;
        FooterStatus.Text = _importInProgress
            ? folders == 0 ? _importStatus + " You can choose another Windows folder." :
                $"1 import and {folders:N0} folder {(folders == 1 ? "change" : "changes")} in progress. File transfers start in turn."
            : pending == 1 ? "1 folder change in progress. You can choose another folder." :
                pending > 1 ? $"{pending:N0} folder changes in progress. Choices and file transfers are queued safely." : "";
    }

    private async Task<ContentDialogResult> ShowModalAsync(ContentDialog dialog, Action? opening = null)
    {
        if (_closed) throw new OperationCanceledException();
        _modalUsers++;
        var entered = false;
        try
        {
            await _modalQueue.WaitAsync(_backupUiLifetime.Token);
            entered = true;
            _backupUiLifetime.Token.ThrowIfCancellationRequested();
            _activeDialog = dialog;
            opening?.Invoke();
            Views.FluentIconMotion.Attach(dialog);
            return await dialog.ShowAsync();
        }
        finally
        {
            if (entered) { _activeDialog = null; _modalQueue.Release(); }
            _modalUsers--;
            DisposeBackupUiWhenIdle();
        }
    }

    private void DisposeBackupUiWhenIdle()
    {
        if (!_closed || _backupUiDisposed || _backupJobs.Count > 0 || _importInProgress || _modalUsers > 0 || _cloudDiscoveryUsers > 0) return;
        _backupUiDisposed = true;
        _backupUiLifetime.Dispose();
        _modalQueue.Dispose();
    }

    private async void ImportFiles_Click(object sender, RoutedEventArgs args) => await OpenSourceImportAsync();

    private async Task OpenSourceImportAsync(string? sourcePath = null)
    {
        if (_closed || _busy || _importInProgress || _viewModel.Preview is not null) return;
        _importInProgress = true;
        _importStatus = "Waiting for import choices.";
        RefreshBackups();
        RefreshCustomBackups();
        UpdateBackupBusyFooter();
        var token = _backupUiLifetime.Token;
        var directCloudTransferRequested = false;
        try
        {
            var dialog = new SourceImportDialog(BackupController, WinRT.Interop.WindowNative.GetWindowHandle(this), initialSourcePath: sourcePath)
            { XamlRoot = RootGrid.XamlRoot, RequestedTheme = RootGrid.RequestedTheme };
            if (await ShowModalAsync(dialog, () =>
            {
                _importStatus = "Reviewing files to import.";
                UpdateBackupBusyFooter();
            }) != ContentDialogResult.Primary) return;
            token.ThrowIfCancellationRequested();
            if (dialog.DirectCloudTransferRequested)
            {
                directCloudTransferRequested = true;
            }
            else
            {
                _importStatus = "Import in progress; transfers start when ready.";
                UpdateBackupBusyFooter();
                if (dialog.ResumeCloudId is { } id) await BackupController.ResumeCloudImportAsync(id, token);
                else if (dialog.CloudPlan is { } cloud) await BackupController.ImportCloudAsync(cloud, token);
                else if (dialog.FolderPlan is { } folder) await BackupController.ImportFolderAsync(folder, token);
                else return;
                if (!_closed) ShowInfo("Import completed. The original source files were retained.");
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception error) { if (!_closed) ShowError(error); }
        finally
        {
            _importInProgress = false;
            _importStatus = "";
            if (!_closed)
            {
                RefreshBackups();
                RefreshCustomBackups();
                UpdateBackupBusyFooter();
                Refresh();
            }
            DisposeBackupUiWhenIdle();
        }
        // Release the source import's connection guard before the independent
        // transfer workflow can wait on its B2 or OneDrive connection page.
        if (directCloudTransferRequested) await OpenCloudTransferAsync();
    }

    private async void Connect_Click(object sender, RoutedEventArgs args)
    {
        if (_backupJobs.Count > 0 || _importInProgress)
        {
            ShowInfo("Finish or cancel the pending import and folder backup changes before updating this connection.");
            return;
        }
        if (_controller.Connectors.Issue("b2") is not null && !await InstallRequiredAsync("b2")) return;
        var syncFolder = UseBackupFolder.IsChecked == true;
        await RunAsync("Connecting securely to Backblaze B2…", async () =>
        {
            if (string.IsNullOrWhiteSpace(ApplicationKeyBox.Password)) throw new InvalidOperationException("Enter your B2 application key to connect.");
            if (!syncFolder)
            {
                await _controller.SaveB2TransferAccountAsync(_editingTransferAccount, KeyIdBox.Text.Trim(), ApplicationKeyBox.Password,
                    ConnectorToken, BucketNameBox.Text.Trim());
                ApplicationKeyBox.Password = "";
                _editingTransferAccount = null; _editingBackup = null; _newBackup = null;
                LoadSettings(reloadAccount: true);
                if (_returnToTransfer is null) RequestNavigationRoute("services");
                return;
            }
            var selected = _newBackup is not null ? null : _editingBackup ?? BackupController;
            _editingBackup = await _controller.SaveBackupAccountAsync(selected, KeyIdBox.Text.Trim(), ApplicationKeyBox.Password,
                BucketNameBox.Text.Trim(), RootPathBox.Text.Trim(), PrefixBox.Text.Trim(), ConnectorToken, _editingTransferAccount);
            _editingTransferAccount = null;
            _newBackup = null;
            _selectedBackup = _editingBackup;
            _accountsRevision = null;
            ApplicationKeyBox.Password = "";
            LoadSettings(reloadAccount: true);
        }, syncFolder ? "Your Backblaze B2 bucket is connected." : "This B2 account is ready for virtual drives and transfers.");
    }

    private async void Preference_Toggled(object sender, RoutedEventArgs args)
    {
        if (_loadingPreferences || _busy || _viewModel is null || _viewModel.Preview is not null) return;
        var update = sender switch
        {
            ToggleSwitch toggle when ReferenceEquals(toggle, FilesOnDemandSwitch) => new PreferenceUpdate { FilesOnDemand = toggle.IsOn },
            ToggleSwitch toggle when ReferenceEquals(toggle, MeteredBox) => new PreferenceUpdate { PauseOnMetered = toggle.IsOn },
            ToggleSwitch toggle when ReferenceEquals(toggle, ReviewRemoteBox) => new PreferenceUpdate { ReviewRemoteChanges = toggle.IsOn },
            ToggleSwitch toggle when ReferenceEquals(toggle, PurgeOnDeleteBox) => new PreferenceUpdate { PermanentlyDeleteCloudHistory = toggle.IsOn },
            ToggleSwitch toggle when ReferenceEquals(toggle, BatterySaverBox) => new PreferenceUpdate { PauseOnBatterySaver = toggle.IsOn },
            ToggleSwitch toggle when ReferenceEquals(toggle, StartAtSignInBox) => new PreferenceUpdate { StartAtSignIn = toggle.IsOn },
            _ => null
        };
        if (update is not null) await SavePreferenceAsync(update);
    }

    private async void Theme_SelectionChanged(object sender, SelectionChangedEventArgs args)
    {
        if (_loadingPreferences || _busy || _viewModel is null || _viewModel.Preview is not null || ThemeBox.SelectedItem is not ComboBoxItem { Tag: string theme }) return;
        ApplyTheme(theme);
        await SavePreferenceAsync(new() { Theme = theme });
    }

    private async Task SavePreferenceAsync(PreferenceUpdate update)
    {
        await RunAsync("Applying your preference…", async () =>
        {
            await _controller.UpdatePreferencesAsync(update);
        });
        // A failed immediate toggle returns to its actual persisted value. Keep
        // numeric and exclusion drafts untouched, including invalid input.
        _loadingPreferences = true;
        try
        {
            FilesOnDemandSwitch.IsOn = DisplaySettings.FilesOnDemand;
            MeteredBox.IsOn = DisplaySettings.PauseOnMetered;
            ReviewRemoteBox.IsOn = DisplaySettings.ReviewRemoteChanges;
            PurgeOnDeleteBox.IsOn = DisplaySettings.PermanentlyDeleteCloudHistory;
            BatterySaverBox.IsOn = DisplaySettings.PauseOnBatterySaver;
            StartAtSignInBox.IsOn = DisplaySettings.StartAtSignIn;
            ThemeBox.SelectedItem = ThemeBox.Items.Cast<ComboBoxItem>().First(item => (string)item.Tag == DisplaySettings.Theme);
            ApplyTheme(DisplaySettings.Theme);
        }
        finally { _loadingPreferences = false; }
    }

    private UploadMode SelectedUploadMode => Enum.TryParse<UploadMode>((UploadModeBox.SelectedItem as ComboBoxItem)?.Tag as string, out var mode) ? mode : UploadMode.Intelligent;

    private void UploadMode_SelectionChanged(object sender, SelectionChangedEventArgs args)
    {
        if (ManualConcurrencyCard is null || ManualDownloadConcurrencyCard is null || UploadPerformanceCard is null) return;
        var mode = SelectedUploadMode;
        ManualConcurrencyCard.Visibility = ManualDownloadConcurrencyCard.Visibility = mode == UploadMode.Manual ? Visibility.Visible : Visibility.Collapsed;
        if (NetworkCapacityGrid is not null) NetworkCapacityGrid.Visibility = ManualConcurrencyCard.Visibility;
        UpdateSettingsDetailGrids();
        UploadPerformanceCard.Description = mode switch
        {
            UploadMode.MaximumThroughput => "Prioritizes speed with more parallel transfers. Uses more system resources.",
            UploadMode.Manual => "Set upload and download slots below. Shared across your connected accounts.",
            _ => "Recommended · Automatically balances speed and system resources."
        };
    }

    private bool _updatingActivity;
    private ActivityFilter[] _renderedActivityFilters = [];

    private void UpdateStatusMotion()
    {
        _statusMotion.Update(DisplaySnapshot.State, _viewModel.StatusGlyph,
            AppWindow.IsVisible && OverviewPage.Visibility == Visibility.Visible && ConnectedOverview.Visibility == Visibility.Visible);
        _activityMotion.Update(DisplaySnapshot.State, _viewModel.StatusGlyph,
            AppWindow.IsVisible && ActivityPage.Visibility == Visibility.Visible);
    }

    private void PresentActivityFilters()
    {
        if (_updatingActivity || _viewModel is null) return;
        _updatingActivity = true;
        try
        {
            if (!_renderedActivityFilters.SequenceEqual(_viewModel.AvailableActivityFilters))
            {
                _renderedActivityFilters = _viewModel.AvailableActivityFilters.ToArray();
                ActivityFilterBox.ItemsSource = _renderedActivityFilters.Select(ActivityFilters.Label).ToArray();
            }
            ActivityFilterBox.SelectedIndex = Array.IndexOf(_renderedActivityFilters, _viewModel.SelectedActivityFilter);
            ActivityFeed.Visibility = _viewModel.HasActivityRows ? Visibility.Visible : Visibility.Collapsed;
            ActivityEmpty.Visibility = _viewModel.HasActivityRows ? Visibility.Collapsed : Visibility.Visible;
            ActivityEmptyLabel.Text = _viewModel.ActivityQuery.Length > 0 ? "No matching activity" :
                _viewModel.SelectedActivityFilter == ActivityFilter.All ? "No activity yet" : "No entries in this view";
            ActivityQueueCoverage.Visibility = _viewModel.QueueCoverage.Length > 0 &&
                _viewModel.SelectedActivityFilter is ActivityFilter.Queued or ActivityFilter.Paused or ActivityFilter.Retrying or ActivityFilter.All ? Visibility.Visible : Visibility.Collapsed;
        }
        finally { _updatingActivity = false; }
    }

    private void ActivityFilter_SelectionChanged(object sender, SelectionChangedEventArgs args)
    {
        var index = ActivityFilterBox.SelectedIndex;
        if (!_updatingActivity && index >= 0 && index < _renderedActivityFilters.Length)
            SelectActivityFilter(_renderedActivityFilters[index]);
    }

    private void ClearActivitySearch()
    {
        if (ActivitySearch.Text.Length == 0 && _viewModel.ActivityQuery.Length == 0) return;
        ActivitySearch.Text = "";
        _viewModel.SetActivityQuery("");
        PresentActivityFilters();
        ResetActivityScroll();
    }

    private void FindActivity_Invoked(Microsoft.UI.Xaml.Input.KeyboardAccelerator sender, Microsoft.UI.Xaml.Input.KeyboardAcceleratorInvokedEventArgs args)
    {
        if (ActivityPage.Visibility != Visibility.Visible) return;
        ActivitySearch.Focus(FocusState.Keyboard);
        ActivitySearch.SelectAll();
        args.Handled = true;
    }

    private void ActivitySearch_KeyDown(object sender, Microsoft.UI.Xaml.Input.KeyRoutedEventArgs args)
    {
        if (args.Key != global::Windows.System.VirtualKey.Escape) return;
        ClearActivitySearch();
        args.Handled = true;
    }

    private void SelectActivityFilter(ActivityFilter filter)
    {
        _viewModel.SelectActivityFilter(filter);
        PresentActivityFilters();
        ResetActivityScroll();
    }

    private void ResetActivityScroll()
    {
        var revision = ++_activityViewRevision;
        DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
        {
            if (_closed || revision != _activityViewRevision || _viewModel.ActivityRows.Count == 0) return;
            ActivityList.ScrollIntoView(_viewModel.ActivityRows[0], ScrollIntoViewAlignment.Leading);
        });
    }

    private void ActivitySearch_TextChanged(object sender, TextChangedEventArgs args)
    {
        if (_viewModel is null) return;
        _viewModel.SetActivityQuery(ActivitySearch.Text);
        PresentActivityFilters();
        ResetActivityScroll();
    }


    private async void ApplyNetwork_Click(object sender, RoutedEventArgs args) =>
        await RunAsync("Applying transfer settings…", async () =>
        {
            var upload = ReadWholeNumber(UploadLimitBox, "Upload limit", 0, 1048576);
            var download = ReadWholeNumber(DownloadLimitBox, "Download limit", 0, 1048576);
            var concurrency = SelectedUploadMode == UploadMode.Manual
                ? ReadWholeNumber(ConcurrencyBox, "Upload slots", 1, 16) : DisplaySettings.UploadConcurrency;
            var downloadConcurrency = SelectedUploadMode == UploadMode.Manual
                ? ReadWholeNumber(DownloadConcurrencyBox, "Download slots", 1, 16) : DisplaySettings.DownloadConcurrency;
            await _controller.UpdatePreferencesAsync(new()
            {
                UploadBytesPerSecond = upload * 1024L,
                DownloadBytesPerSecond = download * 1024L,
                UploadMode = SelectedUploadMode,
                UploadConcurrency = concurrency,
                DownloadConcurrency = downloadConcurrency
            });
        }, "Transfer settings are applied.");

    private async void Disconnect_Click(object sender, RoutedEventArgs args)
    {
        if (_busy) return;
        if (_backupJobs.Count > 0 || _importInProgress)
        {
            ShowInfo("Finish or cancel the pending import and folder backup changes before disconnecting this account.");
            return;
        }
        await RunAsync("Preparing your files before disconnecting…", async () =>
        {
            var dialog = new DisconnectReviewDialog
            {
                XamlRoot = RootGrid.XamlRoot,
                RequestedTheme = RootGrid.RequestedTheme,
            };
            if (await ShowModalAsync(dialog) != ContentDialogResult.Primary) return;
            var selectedMode = dialog.Mode;
            var account = _editingBackup ?? BackupController;
            var outcome = await _controller.DisconnectBackupAccountAsync(account, selectedMode, ConnectorToken);
            _accountsRevision = null; _editingBackup = null; _newBackup = null; _editingTransferAccount = null;
            ApplicationKeyBox.Password = "";
            RefreshAccountChoices();
            LoadSettings(reloadAccount: true, reloadPreferences: true);
            RefreshBackups(refreshMetadata: true);
            if (outcome?.RetentionWarning is { } retained) ShowWarning("Account disconnected", retained);
            else ShowInfo(selectedMode switch
            {
                DisconnectMode.DisconnectOnly => "The account is disconnected. Local files were retained without downloading; online-only files need reconnection.",
                DisconnectMode.RemoveLocalCopyAndDisconnect => $"The account is disconnected. {outcome!.RemovedFileCount:N0} verified local copies removed; other personal files and all B2 files were retained.",
                _ => "The account is disconnected. Downloaded local files and all B2 files were retained."
            });
        });
    }

    private static int ReadWholeNumber(NumberBox box, string name, int min, int max)
    {
        if (!double.TryParse(box.Text, System.Globalization.NumberStyles.Number, System.Globalization.CultureInfo.CurrentCulture, out var value) ||
            !double.IsFinite(value) || value < min || value > max || value != Math.Truncate(value))
            throw new InvalidOperationException($"{name} must be a whole number between {min:N0} and {max:N0}.");
        return (int)value;
    }

    private static bool NumberTextMatches(NumberBox box, double value) =>
        double.TryParse(box.Text, System.Globalization.NumberStyles.Number, System.Globalization.CultureInfo.CurrentCulture, out var displayed) && displayed == value;

    private async void SyncNow_Click(object sender, RoutedEventArgs args) =>
        await RunAsync("Checking for file changes…", () => _controller.SyncNowAsync());

    private void Pause_Click(object sender, RoutedEventArgs args)
    {
        if (_busy || _viewModel.Preview is not null) return;
        try
        {
            if (_controller.IsTransferPauseActive) _controller.Resume();
            else _controller.Pause();
            Refresh();
        }
        catch (Exception error) { ShowError(error); }
    }

    private void OpenFolder_Click(object sender, RoutedEventArgs args)
    {
        if (_viewModel.Preview is not null) return;
        try { BackupController.LaunchFolder(); }
        catch (Exception error) { ShowError(error); }
    }

    private async void ActivityRow_Loaded(object sender, RoutedEventArgs args)
    {
        if (sender is FrameworkElement { DataContext: IActivityActionRow row })
            await row.Actions.RefreshLocalAvailabilityAsync(_viewModel.Preview is not null);
    }


    private async void ActivityOpenFolder_Click(object sender, RoutedEventArgs args)
    {
        if (_viewModel.Preview is not null || sender is not FrameworkElement { DataContext: IActivityActionRow row } || row.Actions.Target is not { } target) return;
        try
        {
            var profile = AccountForLocation(target.Location) ?? throw new IOException("This backup account is no longer connected.");
            var folder = await ActivityRowNavigation.ResolveFolderAsync(target, profile.Settings);
            if (!_closed && AccountForLocation(target.Location) == profile) SystemIntegration.Reveal(folder);
        }
        catch (Exception error) { ShowError(error); }
    }

    private async void ActivityViewCloud_Click(object sender, RoutedEventArgs args)
    {
        if (_viewModel.Preview is not null || sender is not FrameworkElement { DataContext: IActivityActionRow row } || row.Actions.Target is not { CanViewCloud: true } target) return;
        try { await ShowActivityCloudAsync(target); }
        catch (Exception error) { ShowError(error); }
    }

    private ClientController? AccountForLocation(ActivityLocation location) =>
        _controller.BackupProfiles.FirstOrDefault(p => ActivityLocationResolver.MatchesCurrentRoot(location, p.Settings));

    public async Task ShowActivityCloudAsync(ActivityActionTarget target)
    {
        if (_viewModel.Preview is not null || _closed) return;
        var profile = AccountForLocation(target.Location);
        if (!target.CanViewCloud || profile is null)
            throw new IOException("This activity belongs to a backup location that is no longer connected.");
        _selectedBackup = profile;
        _renderedAccountsVersion = -1; _accountsRevision = null;
        RefreshAccountChoices();
        RefreshFileScopes();
        if (FileScopeBox.ItemsSource is not IEnumerable<SyncFolderItem> scopes ||
            scopes.SingleOrDefault(scope => scope.BackupName == target.Location.BackupName) is not { } selected)
            throw new IOException("The activity's backup folder is no longer connected.");
        FileScopeBox.SelectedItem = selected;
        FilePathBox.Text = target.Location.RelativePath;
        BackedUpFilesTab.IsChecked = true;
        var request = ++_activityCloudRevision;
        RequestNavigationRoute("files");
        ShowWindow();
        _versionPath = $"{selected.Name} / {target.Location.RelativePath}";
        _versionLocation = target.Location;
        VersionPathLabel.Text = _versionPath;
        VersionsPanel.Visibility = Visibility.Visible;
        VersionsList.ItemsSource = null;
        VersionsEmptyLabel.Text = "Loading versions from Backblaze B2…";
        VersionsEmptyLabel.Visibility = Visibility.Visible;
        RestoreVersionButton.IsEnabled = false;
        BringActivityVersionsIntoView(request, target.Location);
        // Viewing cloud metadata never reads or downloads local file content.
        // Independent requests keep navigation and folder choices responsive.
        try
        {
            var versions = await profile.GetVersionsAsync(target.Location.RelativePath, target.Location.BackupName);
            if (_closed || request != _activityCloudRevision ||
                !ActivityLocationResolver.MatchesCurrentRoot(target.Location, BackupController.Settings) ||
                SelectedBackupName != target.Location.BackupName || FilePathBox.Text.Trim().Replace('\\', '/') != target.Location.RelativePath) return;
            VersionsList.ItemsSource = versions.OrderByDescending(item => item.ModifiedUtc).Select(item => new VersionItem(item)).ToList();
            VersionsEmptyLabel.Text = "No retained versions found.";
            VersionsEmptyLabel.Visibility = versions.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            BringActivityVersionsIntoView(request, target.Location);
        }
        catch
        {
            if (_closed || request != _activityCloudRevision ||
                !ActivityLocationResolver.MatchesCurrentRoot(target.Location, BackupController.Settings) ||
                SelectedBackupName != target.Location.BackupName || FilePathBox.Text.Trim().Replace('\\', '/') != target.Location.RelativePath) return;
            if (!_closed && request == _activityCloudRevision)
                VersionsEmptyLabel.Text = "Cloud versions could not be loaded. Try Version history again.";
            throw;
        }
    }

    private void BringActivityVersionsIntoView(int request, ActivityLocation location) =>
        DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
        {
            if (_closed || request != _activityCloudRevision || CurrentRoute != "files" ||
                BackedUpFilesTab.IsChecked != true ||
                !ActivityLocationResolver.MatchesCurrentRoot(location, BackupController.Settings) ||
                SelectedBackupName != location.BackupName || FilePathBox.Text.Trim().Replace('\\', '/') != location.RelativePath) return;
            RootGrid.UpdateLayout();
            VersionPathLabel.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = true });
        });

    private void ManageBackup_Click(object sender, RoutedEventArgs args)
    {
        BackupFoldersTab.IsChecked = true;
        RequestNavigationRoute("backup");
    }
    private void ViewActivity_Click(object sender, RoutedEventArgs args) => ShowActivity();
    private void Settings_Click(object sender, RoutedEventArgs args) => ShowAccount();

    private void SettingsAccount_Click(object sender, RoutedEventArgs args) => RequestNavigationRoute("services");

    private void SyncSettings_Click(object sender, RoutedEventArgs args)
    {
        ShowSettings();
        _settingsOrigin = SyncCategory;
        OpenSettingsRoute("sync");
        FocusSettingsAfterLayout(PageBreadcrumb, "sync");
    }

    private void ExclusionsSettings_Click(object sender, RoutedEventArgs args)
    {
        SyncSettings_Click(sender, args);
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_closed || CurrentRoute != "settings/sync") return;
            ExclusionsEditor.StartBringIntoView();
        });
    }

    private void SettingsCategory_Click(object sender, RoutedEventArgs args)
    {
        if (sender is not FrameworkElement { Tag: string route } element) return;
        _settingsOrigin = element as Control;
        OpenSettingsRoute(route);
        FocusSettingsAfterLayout(PageBreadcrumb, route);
    }

    private void ReturnToSettingsHome()
    {
        OpenSettingsRoute("home");
        if (_settingsOrigin is { } origin) FocusSettingsAfterLayout(origin, "home");
    }

    private void FocusSettingsAfterLayout(Control target, string route)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            // Visibility changes must be arranged before native focus can move
            // to a newly exposed control. A later navigation cancels this work.
            if (_closed || _settingsRoute != route || SettingsPage.Visibility != Visibility.Visible) return;
            if (route == "home" && !ReferenceEquals(_settingsOrigin, target)) return;
            RootGrid.UpdateLayout();
            target.Focus(FocusState.Programmatic);
        });
    }

    private void OpenSettingsRoute(string route)
    {
        // Remove the view on navigation so a device-code poll is cancelled by
        // Unloaded. Visibility.Collapsed alone does not unload a WinUI element.
        if (route == "b2-transfer") route = "account";
        if (route != "onedrive") OneDriveSettingsDetail.Content = null;
        else if (OneDriveSettingsDetail.Content is null)
        {
            var connection = new OneDriveConnectionView(_controller, WinRT.Interop.WindowNative.GetWindowHandle(this))
            { InstallConnectorAsync = () => InstallRequiredAsync("onedrive") };
            connection.ConnectionChanged += (_, _) => RefreshCloudServices();
            OneDriveSettingsDetail.Content = connection;
        }
        var routes = new Dictionary<string, FrameworkElement>(StringComparer.Ordinal)
        {
            ["account"] = AccountSettingsDetail, ["onedrive"] = OneDriveSettingsDetail, ["sync"] = SyncSettingsDetail,
            ["network"] = NetworkSettingsDetail, ["appearance"] = AppearanceSettingsDetail,
            ["general"] = GeneralSettingsDetail, ["notifications"] = NotificationSettingsDetail, ["about"] = AboutSettingsDetail
        };
        if (route.StartsWith("provider-", StringComparison.Ordinal))
        {
            routes[route] = TransferAccountDetail;
            RenderProviderAccounts(route[9..]);
        }
        else { TransferAccountDetail.Content = null; TransferAccountDetail.Visibility = Visibility.Collapsed; }
        _settingsRoute = routes.ContainsKey(route) ? route : "home";
        foreach (var panel in routes.Values) panel.Visibility = Visibility.Collapsed;
        SettingsHub.Visibility = _settingsRoute == "home" ? Visibility.Visible : Visibility.Collapsed;
        SettingsDetail.Visibility = _settingsRoute == "home" ? Visibility.Collapsed : Visibility.Visible;
        if (routes.TryGetValue(_settingsRoute, out var detail))
        {
            detail.Visibility = Visibility.Visible;
            if (route == "about") RenderConnectorUpdates();
        }
        SynchronizeSettingsNavigation();
        if (SettingsPage.Visibility == Visibility.Visible) ShowPage("settings");
    }

    private void CancelConnection_Click(object sender, RoutedEventArgs args)
    {
        _newBackup = null; _editingBackup = null; _editingTransferAccount = null;
        ApplicationKeyBox.Password = "";
        LoadSettings(reloadAccount: true);
        Refresh();
    }

    private async void ChooseRoot_Click(object sender, RoutedEventArgs args)
    {
        if (EditorSettings.Backups.Count + EditorSettings.CustomBackups.Count > 0)
        {
            ShowInfo("Turn off system folder backups before changing the account or sync folder.");
            return;
        }
        await RunAsync("Choose a CloudInlet folder…", async () =>
        {
            var folder = await DesktopPickers.PickFolderAsync(WinRT.Interop.WindowNative.GetWindowHandle(this), "Choose CloudInlet folder");
            if (folder is not null && !_closed) RootPathBox.Text = folder;
        });
    }

    private async void BrowseFile_Click(object sender, RoutedEventArgs args) =>
        await RunAsync("Choose a file in CloudInlet…", async () =>
        {
            var root = SelectedFileRoot;
            var file = await DesktopPickers.PickFileAsync(WinRT.Interop.WindowNative.GetWindowHandle(this), "Choose file");
            if (file is null || _closed || !SameFolderPath(root, SelectedFileRoot)) return;
            var relative = Path.GetRelativePath(root, file);
            ValidateRelativePath(relative);
            FilePathBox.Text = relative;
        });

    private string SelectedFilePath()
    {
        if (!BackupController.Settings.IsConfigured) throw new InvalidOperationException("Connect your Backblaze B2 bucket first.");
        var path = FilePathBox.Text.Trim().Replace('\\', '/');
        ValidateRelativePath(path);
        return path;
    }

    private static void ValidateRelativePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || Path.IsPathRooted(path) || path.Split(['/', '\\']).Any(part => part is ".." or "."))
            throw new InvalidOperationException("Select a file inside the selected sync folder, or enter its relative path.");
    }

    private async void PinFile_Click(object sender, RoutedEventArgs args) =>
        await RunAsync("Making your file available offline…", () => BackupController.SetPinAsync(SelectedFilePath(), PinMode.AlwaysAvailable, SelectedBackupName), "This file is set to always stay on this device.");

    private async void FreeSpace_Click(object sender, RoutedEventArgs args) =>
        await RunAsync("Freeing downloaded file space…", () => BackupController.FreeSpaceAsync(SelectedFilePath(), SelectedBackupName), "Downloaded content was released. Your cloud copy is still available.");

    private async void Versions_Click(object sender, RoutedEventArgs args) =>
        await RunAsync("Loading retained B2 versions…", async () =>
        {
            var path = SelectedFilePath();
            var backupName = SelectedBackupName;
            var settings = BackupController.Settings;
            var custom = backupName is null ? null : settings.CustomBackups.Single(folder => folder.Name == backupName);
            var location = new ActivityLocation(custom?.SourcePath ?? settings.RootPath, backupName, path, settings.BucketId, custom?.Prefix ?? settings.Prefix);
            var request = ++_activityCloudRevision;
            var versions = await BackupController.GetVersionsAsync(path, backupName);
            if (_closed || request != _activityCloudRevision || SelectedBackupName != backupName || FilePathBox.Text.Trim().Replace('\\', '/') != path ||
                !ActivityLocationResolver.MatchesCurrentRoot(location, BackupController.Settings)) return;
            VersionsEmptyLabel.Text = "No retained versions found.";
            _versionPath = $"{FileFolderName.Text} / {path}";
            _versionLocation = location;
            VersionPathLabel.Text = _versionPath;
            VersionsList.ItemsSource = versions.OrderByDescending(item => item.ModifiedUtc).Select(item => new VersionItem(item)).ToList();
            VersionsEmptyLabel.Visibility = versions.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            VersionsPanel.Visibility = Visibility.Visible;
            RestoreVersionButton.IsEnabled = false;
        });

    private void VersionsList_SelectionChanged(object sender, SelectionChangedEventArgs args) =>
        RestoreVersionButton.IsEnabled = !_busy && CanRestoreSelectedVersion();

    private bool CanRestoreSelectedVersion() => _versionLocation is { } location &&
        ActivityLocationResolver.MatchesCurrentRoot(location, BackupController.Settings) &&
        VersionsList.SelectedItem is VersionItem { File.Action: "upload" } selected &&
        selected.File.Key.Equals(location.Prefix + location.RelativePath, StringComparison.Ordinal);

    private async void RestoreVersion_Click(object sender, RoutedEventArgs args)
    {
        if (_busy || !CanRestoreSelectedVersion() || _versionLocation is not { } location || VersionsList.SelectedItem is not VersionItem version) return;
        await RunAsync("Restoring the selected version…", async () =>
        {
            var dialog = new ContentDialog
            {
                XamlRoot = RootGrid.XamlRoot,
                Title = "Restore this version?",
                Content = $"Restore {_versionPath} from {version.Modified}? This becomes the current file in CloudInlet and syncs to Backblaze B2.",
                PrimaryButtonText = "Restore",
                CloseButtonText = "Cancel",
                DefaultButton = ContentDialogButton.Close,
                RequestedTheme = RootGrid.RequestedTheme
            };
            if (await ShowModalAsync(dialog) != ContentDialogResult.Primary) return;
            if (!ActivityLocationResolver.MatchesCurrentRoot(location, BackupController.Settings))
                throw new IOException("The backup location changed. Load its version history again before restoring.");
            await BackupController.RestoreVersionAsync(version.File, location.BackupName);
            ShowInfo("The selected version was restored.");
        });
    }

    private async void StorageSense_Click(object sender, RoutedEventArgs args) =>
        await RunAsync("Opening Windows Storage Sense…", async () =>
        {
            if (!await global::Windows.System.Launcher.LaunchUriAsync(new Uri("ms-settings:storagepolicies")))
                throw new InvalidOperationException("Windows could not open Storage Sense. Open Settings → System → Storage instead.");
        });

    private async void ReviewDeletions_Click(object sender, RoutedEventArgs args)
    {
        if (_viewModel.Preview is not null) return;
        try { await ApprovalWindow.ReviewAsync(_controller); }
        catch (Exception error) { ShowError(error); }
    }

    private async void ActivityIssue_Click(object sender, RoutedEventArgs args)
    {
        if (_viewModel.Preview is not null || sender is not FrameworkElement { DataContext: IActivityActionRow row }
            || row.Actions.IssueId is not { } id) return;
        try
        {
            if (row.Actions.IsReview) await ApprovalWindow.ReviewAsync(_controller, id);
            else if (_controller.RetryActivity(id)) ShowInfo("Retry requested for this sync folder.");
            if (!_closed) Refresh();
        }
        catch (Exception error) { ShowError(error); }
    }

    private void Diagnostics_Click(object sender, RoutedEventArgs args)
    {
        if (_viewModel.Preview is not null) return;
        try
        {
            var path = _controller.DiagnosticsPath;
            var directory = Directory.Exists(path) ? path : Path.GetDirectoryName(path)!;
            Directory.CreateDirectory(directory);
            Process.Start(new ProcessStartInfo(directory) { UseShellExecute = true });
        }
        catch (Exception error) { ShowError(error); }
    }

    private async Task RunAsync(string message, Func<Task> operation, string? success = null)
    {
        if (_viewModel.Preview is not null) return;
        if (_busy) return;
        _busy = true;
        SetBusy(true, message);
        try
        {
            await operation();
            if (success is not null && !_closed) ShowInfo(success);
        }
        catch (OperationCanceledException) { if (!_closed) ShowInfo("The operation was canceled."); }
        catch (Exception error) { if (!_closed) ShowError(error); }
        finally
        {
            _busy = false;
            if (!_closed)
            {
                SetBusy(false, "CloudInlet continues working in the background");
                UpdateBackupBusyFooter();
                Refresh();
                RestoreVersionButton.IsEnabled = CanRestoreSelectedVersion();
            }
        }
    }

    private void SetBusy(bool busy, string message)
    {
        _busy = busy;
        BusyFooter.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        BusyRing.IsActive = busy;
        BusyRing.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        FooterStatus.Text = message;
        SettingsPage.IsEnabled = FilesPage.IsEnabled = !busy;
        FileSections.IsHitTestVisible = !busy;
        BackedUpFilesTab.IsEnabled = VirtualDrivesTab.IsEnabled = !busy;
        MountDriveButton.IsEnabled = !busy && DriveProgress.Visibility != Visibility.Visible && _controller.DriveSettingsError is null;
        CustomBackupSourceBox.IsEnabled = CustomBackupNameBox.IsEnabled = !busy;
        SyncNowButton.IsEnabled = !busy && _controller.Settings.IsConfigured;
        DashboardPauseButton.IsEnabled = !busy && CanPauseDisplayedTransfers;
        RefreshStartupAvailability(HasConnectedService);
        RefreshBackups();
        RefreshCustomBackups();
        UpdateBackupBusyFooter();
        UpdateFluentLayout();
    }


    private void ShowError(Exception error)
    {
        var message = string.IsNullOrWhiteSpace(error.Message)
            ? "Windows could not complete this action. Try again or reopen CloudInlet."
            : error.Message;
        StatusInfoBar.Title = "CloudInlet needs your attention";
        StatusInfoBar.Message = message;
        StatusInfoBar.Severity = InfoBarSeverity.Error;
        StatusInfoBar.ActionButton = message.Contains("OneDrive", StringComparison.OrdinalIgnoreCase) ? CreateWindowsBackupSettingsButton() : null;
        StatusInfoBar.Visibility = Visibility.Visible;
        StatusInfoBar.IsOpen = true;
    }

    private void ShowInfo(string message)
    {
        StatusInfoBar.Title = "CloudInlet";
        StatusInfoBar.Message = message;
        StatusInfoBar.Severity = InfoBarSeverity.Success;
        StatusInfoBar.ActionButton = null;
        StatusInfoBar.Visibility = Visibility.Visible;
        StatusInfoBar.IsOpen = true;
    }

    private void ShowWarning(string title, string message)
    {
        StatusInfoBar.Title = title;
        StatusInfoBar.Message = message;
        StatusInfoBar.Severity = InfoBarSeverity.Warning;
        StatusInfoBar.ActionButton = null;
        StatusInfoBar.Visibility = Visibility.Visible;
        StatusInfoBar.IsOpen = true;
    }

    private void StatusInfoBar_Closed(InfoBar sender, InfoBarClosedEventArgs args) =>
        sender.Visibility = Visibility.Collapsed;

    private Button CreateWindowsBackupSettingsButton()
    {
        var button = new Button { Content = "Windows backup settings" };
        button.Click += async (_, _) => await RunAsync("Opening Windows backup settings…", async () =>
        {
            if (!await global::Windows.System.Launcher.LaunchUriAsync(new Uri("ms-settings:backup")))
                throw new InvalidOperationException("Open Windows Settings → Accounts → Windows backup to review OneDrive folder protection.");
        });
        return button;
    }

    public async Task RunUiSmokeAsync(string outputDirectory)
    {
        _activityActionValidationPath = Path.Combine(outputDirectory, "activity-action-assertions.txt");
        Directory.CreateDirectory(outputDirectory);
        _navigationValidationPath = Path.Combine(outputDirectory, "navigation-state-validation.txt");
        var themeArgument = Environment.GetCommandLineArgs().FirstOrDefault(arg => arg.StartsWith("--ui-smoke-theme=", StringComparison.Ordinal))?[17..];
        if (themeArgument != "Light")
        {
            await File.WriteAllTextAsync(Path.Combine(outputDirectory, "layout.txt"), "");
            await File.WriteAllTextAsync(Path.Combine(outputDirectory, "capture-metrics.txt"), "");
            await File.WriteAllTextAsync(Path.Combine(outputDirectory, "exclusions-validation.txt"), "");
            await File.WriteAllTextAsync(Path.Combine(outputDirectory, "transfers-validation.txt"), "");
        }
        ShowWindow();
        await InitialNavigationReady.WaitAsync(TimeSpan.FromSeconds(3));
        await Task.Delay(300);
        RootGrid.UpdateLayout();
        AssertNavigationPresentation(_restoredInitialRoute);
        if (StatusInfoBar.Visibility != Visibility.Collapsed)
            throw new InvalidOperationException("A closed notice must not reserve space between the heading and page content.");
        ShowInfo("UI validation notice");
        RootGrid.UpdateLayout();
        if (StatusInfoBar.Visibility != Visibility.Visible || StatusInfoBar.ActualHeight <= 0)
            throw new InvalidOperationException("An open notice must remain visible and accessible.");
        StatusInfoBar.IsOpen = false;
        await Task.Delay(100);
        RootGrid.UpdateLayout();
        if (StatusInfoBar.Visibility != Visibility.Collapsed)
            throw new InvalidOperationException("Dismissing a notice must restore the page's normal spacing.");
        await File.AppendAllTextAsync(Path.Combine(outputDirectory, "layout.txt"),
            $"startup-navigation-{themeArgument}: actual route={CurrentRoute}, title={CurrentPageTitle}, selected={Navigation.SelectedItem is NavigationViewItem}{Environment.NewLine}");
        await UiSmokeCapture.SaveAsync(RootGrid, Path.Combine(outputDirectory, $"startup-navigation-{themeArgument?.ToLowerInvariant() ?? "dark"}.png"));
        foreach (var earlyRoute in new[] { "settings", "settings/account" })
        {
            // Exercise the real native window/template lifecycle. A tray
            // action before Loaded must override the captured startup route.
            var earlyWindow = new MainWindow(_controller);
            try
            {
                if (earlyRoute == "settings/account") earlyWindow.ShowAccount(); else earlyWindow.ShowSettings();
                await earlyWindow.InitialNavigationReady.WaitAsync(TimeSpan.FromSeconds(3));
                earlyWindow.AssertNavigationPresentation(earlyRoute);
                await File.AppendAllTextAsync(Path.Combine(outputDirectory, "layout.txt"),
                    $"preload-navigation-{themeArgument}: requested={earlyRoute}, actual={earlyWindow.CurrentRoute}, title={earlyWindow.CurrentPageTitle}{Environment.NewLine}");
            }
            finally { earlyWindow.AllowClose = true; earlyWindow.Close(); }
        }
        var title = FindDescendant<TextBlock>(AppTitleBar, item => item.Text == BuildInfo.ProductName);
        if (AppTitleBar.Title != BuildInfo.ProductName || title is null || title.ActualWidth <= 0 || title.ActualHeight <= 0)
            throw new InvalidOperationException("The native title bar brand must be visible and laid out.");
        await File.AppendAllTextAsync(Path.Combine(outputDirectory, "layout.txt"),
            $"native-title: title={title.Text}, bounds={title.ActualWidth:0.##}x{title.ActualHeight:0.##}; native Mica/compositor window frame is outside RenderTargetBitmap{Environment.NewLine}");
        // Fixtures affect presentation only. This isolated process never writes
        // account settings, registers Windows roots, or connects to a provider.
        CustomBackupSourceBox.Text = @"C:\CloudInlet UI validation\Personal files";
        CustomBackupNameBox.Text = "Personal files";
        UploadLimitBox.Value = 512;
        RootPathBox.Text = @"C:\CloudInlet UI validation\CloudInlet";
        _viewModel.SetPreview(ClientPreview.Connected());
        Refresh();
        if (UploadLimitBox.Value != 512 ||
            RootPathBox.Text != @"C:\CloudInlet UI validation\CloudInlet" ||
            CustomBackupSourceBox.Text != @"C:\CloudInlet UI validation\Personal files" ||
            CustomBackupNameBox.Text != "Personal files")
            throw new InvalidOperationException("A background settings refresh discarded an unsaved edit.");
        UploadLimitBox.Text = "invalid draft";
        _viewModel.SetPreview(ClientPreview.Connected() with { Settings = ClientPreview.Connected().Settings with { Theme = "Light" } });
        Refresh();
        if (UploadLimitBox.Text != "invalid draft") throw new InvalidOperationException("A refresh discarded an invalid numeric draft.");
        try
        {
            ReadWholeNumber(UploadLimitBox, "Upload limit", 0, 1048576);
            throw new InvalidOperationException("An invalid numeric draft was accepted.");
        }
        catch (InvalidOperationException error) when (error.Message.StartsWith("Upload limit must", StringComparison.Ordinal)) { }
        ShowPage("settings");
        SettingsCategory_Click(SyncCategory, new RoutedEventArgs());
        await Task.Delay(80);
        if (SettingsHub.Visibility != Visibility.Collapsed || SyncSettingsDetail.Visibility != Visibility.Visible ||
            AccountSettingsDetail.Visibility != Visibility.Collapsed || UploadLimitBox.Text != "invalid draft")
            throw new InvalidOperationException("Opening a settings category must retain drafts and expose only its focused detail.");
        ReturnToSettingsHome();
        await WaitForUiAsync(() => SyncCategory.FocusState != FocusState.Unfocused,
            "Back must restore the originating category's keyboard focus.");
        if (SettingsHub.Visibility != Visibility.Visible || SettingsDetail.Visibility != Visibility.Collapsed ||
            SyncCategory.FocusState == FocusState.Unfocused || UploadLimitBox.Text != "invalid draft")
            throw new InvalidOperationException("Back must restore the category, keyboard focus, and unsaved drafts.");
        ShowAccount();
        if (AccountSettingsDetail.Visibility != Visibility.Visible || SettingsHub.Visibility != Visibility.Collapsed || UploadLimitBox.Text != "invalid draft")
            throw new InvalidOperationException("Connect account must open Account directly and preserve other drafts.");
        await WaitForUiAsync(() => ApplicationKeyBox.FocusState != FocusState.Unfocused,
            "Manage account must open and focus the application key editor directly.");
        if (ConnectionPanel.Visibility != Visibility.Visible || UploadLimitBox.Text != "invalid draft")
            throw new InvalidOperationException("Managing the account must retain other preference drafts.");
        Refresh();
        ReturnToSettingsHome();
        await WaitForUiAsync(() => SettingsAccountAction.FocusState != FocusState.Unfocused,
            "Back from a direct Account action must restore its home action focus.");
        ShowSettings();
        if (SettingsHub.Visibility != Visibility.Visible || SettingsDetail.Visibility != Visibility.Collapsed)
            throw new InvalidOperationException("All settings must open the Settings home.");
        CustomBackupSourceBox.Text = CustomBackupNameBox.Text = "";
        _viewModel.SetPreview(null);
        LoadSettings(reloadAccount: true, reloadPreferences: true);
        Refresh();

        await RunAuditRegressionValidationAsync(outputDirectory, themeArgument == "Light" ? ElementTheme.Light : ElementTheme.Dark);

        var states = new[] { ClientState.NotConnected, ClientState.Connecting, ClientState.UpToDate, ClientState.Syncing,
            ClientState.Paused, ClientState.Offline, ClientState.Attention };
        var themes = themeArgument == "Light" ? new[] { ElementTheme.Light } : new[] { ElementTheme.Dark };
        foreach (var theme in themes)
        {
            var suffix = theme == ElementTheme.Light ? "-light" : "";
            SetPresentation(ClientPreview.Connected(), theme);
            await RunUpdateUiValidationAsync(outputDirectory, suffix);
            await RunNotificationUiValidationAsync(outputDirectory, suffix);
            var initialHistory = ClientPreview.ActivityActions();
            SetPresentation(initialHistory, theme);
            for (var round = 0; round < 4; round++)
            {
                RequestNavigationRoute("settings");
                await Task.Delay(20);
                RequestNavigationRoute("settings/account");
                RequestNavigationRoute("activity");
                await Task.Delay(100);
                RootGrid.UpdateLayout();
                AssertNavigationPresentation("activity");
            }
            await File.AppendAllTextAsync(Path.Combine(outputDirectory, "navigation-assertions.txt"),
                $"PASS {theme}: rapid Settings/Account/Activity requests retain the latest native selection, heading and exclusive page after queued events.{Environment.NewLine}");
            SelectActivityFilter(ActivityFilter.Uploaded);
            var retainedHistoryRow = _viewModel.Activity[0];
            var retainedHistorySource = _viewModel.ActivityRows;
            var newEvent = initialHistory.Activity[0] with { Time = initialHistory.Activity[0].Time.AddSeconds(1), Path = "Pictures/New screenshot.png",
                Location = initialHistory.Activity[0].Location! with { RelativePath = "Pictures/New screenshot.png" } };
            SetPresentation(initialHistory with { Activity = new[] { newEvent }.Concat(initialHistory.Activity).ToArray() }, theme);
            if (!ReferenceEquals(retainedHistoryRow, _viewModel.Activity[1]) ||
                !ReferenceEquals(retainedHistoryRow, _viewModel.RecentActivity[1]) ||
                !ReferenceEquals(retainedHistorySource, _viewModel.ActivityRows))
                throw new InvalidOperationException("Adding one completed activity must retain existing history rows and the list's scroll source.");
            foreach (var width in new[] { 800, 1300 })
            {
                AppWindow.Resize(new SizeInt32(width, 840));
                SetPresentation(ClientPreview.ActivityActions(), theme);
                SelectActivityFilter(ActivityFilter.Uploaded);
                await CapturePageAsync("activity", $"activity-row-actions-{width}{suffix}");
                for (var index = 0; index < _viewModel.Activity.Count; index++)
                {
                    var row = _viewModel.Activity[index];
                    await RevealActivityRowAsync(row);
                    AssertActivityActions(row, openFolder: index < 3, cloud: index < 2);
                }
                var historyCapture = Path.Combine(outputDirectory, $"activity-row-actions-history-{width}{suffix}.png");
                await UiSmokeCapture.SaveAsync(RootGrid, historyCapture);
                await AssertCapturedActivityInkAsync(historyCapture);
                await File.AppendAllTextAsync(Path.Combine(outputDirectory, "activity-action-assertions.txt"),
                    $"PASS: {theme} {width}px exact main/custom file rows offer local folder and B2-version actions; folder rows offer only local actions; old-account/untagged history has no guessed target; actions stay inside their row and leave filenames visible.{Environment.NewLine}");
            }
            AppWindow.Resize(new SizeInt32(1100, 840));
            var transferPreview = ClientPreview.TransferQueue();
            SetPresentation(transferPreview, theme);
            if (_viewModel.ActiveTransfers.Count != 3 || _viewModel.QueuedTransfers.Count != 253 ||
                _viewModel.RecentTransfers.Count != 3 || !_viewModel.QueueCoverage.Contains("360", StringComparison.Ordinal) ||
                !_viewModel.ActiveTransfers.All(row => _viewModel.AvailableActivityFilters.Contains(ActivityFilters.For(row))))
                throw new InvalidOperationException("Active files must be reachable by state and the queue must disclose its reported window.");
            var retainedTransferRow = _viewModel.ActiveTransfers[0];
            var progressedTransfers = transferPreview.Snapshot.Transfers.Select((transfer, index) =>
                index == 0 ? transfer with { Bytes = transfer.Bytes + 1048576 } : transfer).ToArray();
            SetPresentation(transferPreview with { Snapshot = transferPreview.Snapshot with { Transfers = progressedTransfers } }, theme);
            if (!ReferenceEquals(retainedTransferRow, _viewModel.ActiveTransfers[0]))
                throw new InvalidOperationException("A progress refresh must update its existing row rather than rebuild the transfer list.");
            await RevealActivityRowAsync(_viewModel.ActiveTransfers[0]);
            await CapturePageAsync("activity", $"activity-transferring{suffix}");
            AssertVisibleActivityRow(_viewModel.ActiveTransfers[0]);
            AssertActivityActions(_viewModel.ActiveTransfers[0], openFolder: true, cloud: false);
            if (ActivityPending.Visibility != Visibility.Visible ||
                ActivityPending.Text != _viewModel.ActivityStatusSummary ||
                !ActivityPending.Text.Contains("MiB/s", StringComparison.Ordinal) ||
                !ActivityPending.Text.Contains("KiB/s", StringComparison.Ordinal))
                throw new InvalidOperationException("Activity must render measured aggregate speeds in both directions.");
            foreach (var transfer in _viewModel.ActiveTransfers)
            {
                await RevealActivityRowAsync(transfer);
                if (transfer.Transfer.Phase == TransferPhase.Downloading) AssertActivityActions(transfer, true, true);
                var label = FindDescendant<TextBlock>((DependencyObject)ActivityList.ContainerFromItem(transfer),
                    item => item.Name == "ActivityFileStatus");
                if (label?.Text != transfer.StatusLine || !label.Text.Contains(transfer.SpeedText, StringComparison.Ordinal))
                    throw new InvalidOperationException("Each file must show its measured transfer status.");
                if (transfer.ProgressLabel.Length > 0 && (label is not { ActualHeight: > 0, Visibility: Visibility.Visible } ||
                    !label.Text.Contains(transfer.ProgressLabel, StringComparison.Ordinal) || !label.Text.Contains('%') || !label.Text.Contains(" of ", StringComparison.Ordinal)))
                    throw new InvalidOperationException("Activity must visibly show measured percentage and both sizes beside each determinate progress bar.");
                if (transfer.IsIndeterminate && label?.Text.Contains('%') == true)
                    throw new InvalidOperationException("Unmeasured preparation must not claim a completion percentage.");
            }
            foreach (var mixedState in new[] { ClientState.Attention, ClientState.Offline })
            {
                SetPresentation(transferPreview with { Snapshot = transferPreview.Snapshot with
                {
                    State = mixedState,
                    Message = "Another sync folder needs attention while these files continue transferring."
                } }, theme);
                await CapturePageAsync("activity", $"activity-transferring-{mixedState.ToString().ToLowerInvariant()}{suffix}");
                if (ActivityPending.Visibility != Visibility.Visible || ActivityPending.Text != _viewModel.ActivityStatusSummary ||
                    !ActivityPending.Text.Contains("MiB/s", StringComparison.Ordinal) || !ActivityPending.Text.Contains("KiB/s", StringComparison.Ordinal) ||
                    _viewModel.ActiveTransfers.Count(row => row.SpeedVisibility == Visibility.Visible) != 2)
                    throw new InvalidOperationException("A root needing attention or waiting for a connection must not hide another root's measured live transfer rates.");
            }
            SetPresentation(transferPreview with { Snapshot = transferPreview.Snapshot with { State = ClientState.Paused } }, theme);
            if (ActivityPending.Text.Contains("/s", StringComparison.Ordinal) ||
                _viewModel.ActiveTransfers.Any(row => row.SpeedVisibility == Visibility.Visible || row.StatusLine.Contains("/s", StringComparison.Ordinal)))
                throw new InvalidOperationException("Global pause must suppress both aggregate and per-file wire rates even if a native request still retains its transfer phase.");
            SetPresentation(transferPreview, theme);
            await RevealActivityRowAsync(_viewModel.QueuedTransfers[0]);
            if (_viewModel.ActivityRows.Count != _viewModel.QueuedTransfers.Count ||
                ActivityQueueCoverage.Visibility != Visibility.Visible || !ActivityQueueCoverage.Text.Contains("360"))
                throw new InvalidOperationException("The queue must give access to all reported files and disclose the total.");
            await CapturePageAsync("activity", $"activity-queue{suffix}");
            AssertVisibleActivityRow(_viewModel.QueuedTransfers[0]);
            if (_viewModel.QueuedTransfers.Any(row => row.SpeedVisibility != Visibility.Collapsed))
                throw new InvalidOperationException("Queued files must not display transfer speeds.");
            await RevealActivityRowAsync(_viewModel.QueuedTransfers[^1]);
            if (FindDescendant<ScrollViewer>(ActivityList) is not { ScrollableHeight: > 0, VerticalOffset: > 0 })
                throw new InvalidOperationException("The queue must allow continuous scrolling to the final file.");
            AssertVisibleActivityRow(_viewModel.QueuedTransfers[^1]);
            var queueCapture = Path.Combine(outputDirectory, $"activity-queue-bottom{suffix}.png");
            await UiSmokeCapture.SaveAsync(RootGrid, queueCapture);
            await AssertCapturedActivityInkAsync(queueCapture);
            SelectActivityFilter(ActivityFilter.Uploaded);
            if (!_viewModel.ActivityRows.SequenceEqual(_viewModel.Activity.Where(row => ActivityFilters.For(row) == ActivityFilter.Uploaded)))
                throw new InvalidOperationException("Completed uploads must retain their chronological order.");
            await CapturePageAsync("activity", $"activity-history-filter{suffix}");
            var pausedPreview = transferPreview with { Snapshot = transferPreview.Snapshot with
            {
                State = ClientState.Paused, ActiveTransfers = 0, QueuedTransfers = 363,
                Transfers = transferPreview.Snapshot.Transfers.Select(transfer => transfer with { Phase = TransferPhase.Paused }).ToArray()
            } };
            SetPresentation(pausedPreview, theme);
            if (_viewModel.HasTransfers || _viewModel.ActiveTransfers.Count != 0 ||
                _viewModel.AvailableActivityFilters.Contains(ActivityFilter.Uploading))
                throw new InvalidOperationException("Paused files must remain pending without appearing to be actively transferring.");
            SelectActivityFilter(ActivityFilter.Paused);
            if (_viewModel.ActivityRows.Count != 256 || !_viewModel.QueueCoverage.Contains("363", StringComparison.Ordinal))
                throw new InvalidOperationException("Paused files must retain their pending status and honest queue count.");
            await CapturePageAsync("activity", $"activity-paused{suffix}");
            if (ActivityPending.Text.Contains("/s", StringComparison.Ordinal) ||
                _viewModel.QueuedTransfers.Any(row => row.SpeedVisibility != Visibility.Collapsed || row.StatusLine.Contains("/s", StringComparison.Ordinal)))
                throw new InvalidOperationException("Paused files and the paused Activity header must not display stale transfer speeds.");
            SetPresentation(transferPreview, theme);
            OpenSettingsRoute("network");
            UploadModeBox.SelectedIndex = 2;
            ConcurrencyBox.Value = 7;
            DownloadConcurrencyBox.Value = 3;
            _viewModel.SetPreview(transferPreview with { Settings = transferPreview.Settings with { Theme = theme.ToString(), PauseOnMetered = false } });
            LoadSettings(reloadAccount: true, reloadPreferences: false);
            Refresh();
            if (SelectedUploadMode != UploadMode.Manual || ManualConcurrencyCard.Visibility != Visibility.Visible ||
                ManualDownloadConcurrencyCard.Visibility != Visibility.Visible || ConcurrencyBox.Value != 7 || DownloadConcurrencyBox.Value != 3)
                throw new InvalidOperationException("A background refresh must retain manual transfer mode and both concurrency drafts.");
            await CapturePageAsync("settings", $"settings-transfers-manual{suffix}", "network");
            UploadModeBox.SelectedIndex = 1;
            if (ManualConcurrencyCard.Visibility != Visibility.Collapsed || ManualDownloadConcurrencyCard.Visibility != Visibility.Collapsed)
                throw new InvalidOperationException("Automatic transfer modes must hide irrelevant manual controls.");
            await CapturePageAsync("settings", $"settings-transfers-maximum{suffix}", "network");
            UploadModeBox.SelectedIndex = 0;
            LoadSettings(reloadPreferences: true);
            await File.AppendAllTextAsync(Path.Combine(outputDirectory, "transfers-validation.txt"),
                $"PASS: {theme} rendered live upload/download rows precede history, measured per-file and aggregate directional speeds are visible, queued/paused rates are hidden, filtered queue first/last filenames intersect the viewport, progress reuses containers, and transfer mode preserves both manual drafts.{Environment.NewLine}");
            await RunCloudJobProgressUiValidationAsync(outputDirectory, theme, suffix);
            foreach (var width in new[] { 1300, 1100, 800 })
            {
                AppWindow.Resize(new SizeInt32(width, 840));
                foreach (var state in states)
                {
                    SetPresentation(ClientPreview.ForState(state), theme);
                    ValidatePresentation(state);
                    await CapturePageAsync("overview", $"overview-{state}-{width}{suffix}");
                }
                SetPresentation(ClientPreview.Connected(), theme);
                if (BackupRows.Children.Count != 5 || BackupRows.Children.Count + MoreBackupRows.Children.Count != KnownFolderBackup.FolderIds.Count)
                    throw new InvalidOperationException("Common and enabled folders must remain visible, with all other Windows folders accessible.");
                foreach (var page in new[] { "activity", "backup", "files", "settings" })
                    await CapturePageAsync(page, $"{page}-{width}{suffix}");
                var longHistory = Enumerable.Range(0, 180).Select(index => new ActivityEvent(DateTimeOffset.UtcNow.AddMinutes(-index),
                    ActivityKind.Upload, $"Documents/Project {index:D3}/A document with a longer file name {index:D3}.docx", "Uploaded", 184320)).ToArray();
                SetPresentation(ClientPreview.Connected() with { Activity = longHistory }, theme);
                await CapturePageAsync("activity", $"activity-history-{width}{suffix}");
                await RevealActivityRowAsync(_viewModel.Activity[^1]);
                AssertVisibleActivityRow(_viewModel.Activity[^1]);
                if (FindDescendant<ScrollViewer>(ActivityList) is not { ScrollableHeight: > 0, VerticalOffset: > 0 })
                    throw new InvalidOperationException("A single scrolling list must reach the oldest matching event.");
                var bottomCapture = Path.Combine(outputDirectory, $"activity-history-bottom-{width}{suffix}.png");
                await UiSmokeCapture.SaveAsync(RootGrid, bottomCapture);
                await AssertCapturedActivityInkAsync(bottomCapture);
                SetPresentation(ClientPreview.Connected(), theme);
                MoreWindowsFolders.IsChecked = true;
                await CapturePageAsync("backup", $"backup-all-folders-{width}{suffix}");
                BackupPage.ChangeView(null, BackupPage.ScrollableHeight, null, true);
                await Task.Delay(180);
                await UiSmokeCapture.SaveAsync(RootGrid, Path.Combine(outputDirectory, $"backup-bottom-{width}{suffix}.png"));
                MoreWindowsFolders.IsChecked = false;
                ShowPersonalBackup_Click(AddBackupAction, new RoutedEventArgs());
                await CapturePageAsync("backup", $"backup-custom-{width}{suffix}");
                BackupPage.ChangeView(null, BackupPage.ScrollableHeight, null, true);
                await Task.Delay(180);
                await UiSmokeCapture.SaveAsync(RootGrid, Path.Combine(outputDirectory, $"backup-custom-bottom-{width}{suffix}.png"));
                CancelPersonalBackup_Click(AddBackupAction, new RoutedEventArgs());
                foreach (var route in new[] { "account", "sync", "network", "appearance", "general", "about" })
                    await CapturePageAsync("settings", $"settings-{route}-{width}{suffix}", route);
                await CapturePageAsync("settings", $"settings-sync-expanded-{width}{suffix}", "sync");
                SettingsPage.ChangeView(null, SettingsPage.ScrollableHeight, null, true);
                await Task.Delay(180);
                await UiSmokeCapture.SaveAsync(RootGrid, Path.Combine(outputDirectory, $"settings-sync-bottom-{width}{suffix}.png"));
                await CapturePageAsync("settings", $"settings-network-expanded-{width}{suffix}", "network");
                SettingsPage.ChangeView(null, SettingsPage.ScrollableHeight, null, true);
                await Task.Delay(180);
                await UiSmokeCapture.SaveAsync(RootGrid, Path.Combine(outputDirectory, $"settings-network-bottom-{width}{suffix}.png"));
                SetPresentation(ClientPreview.ForState(ClientState.NotConnected), theme);
                await CapturePageAsync("settings", $"settings-connect-{width}{suffix}", "account");
                await CapturePageAsync("settings", $"settings-home-disconnected-{width}{suffix}");
            }
            AppWindow.Resize(new SizeInt32(1600, 840));
            SetPresentation(ClientPreview.Connected(), theme);
            await CapturePageAsync("settings", $"settings-home-1600{suffix}");
            AppWindow.Resize(new SizeInt32(1100, 840));
            SetPresentation(ClientPreview.Connected(), theme);
            Navigation.SelectedItem = Navigation.SettingsItem;
            ShowPage("settings");
            OpenSettingsRoute("sync");
            await Task.Delay(100);
            ExclusionsEditor.StartBringIntoView();
            await ExclusionsEditor.RunUiValidationAsync(outputDirectory, async name =>
            {
                await Task.Delay(100);
                if (name.Contains("save-failure", StringComparison.Ordinal))
                    SettingsPage.ChangeView(null, SettingsPage.ScrollableHeight, null, true);
                await Task.Delay(100);
                await UiSmokeCapture.SaveAsync(RootGrid, Path.Combine(outputDirectory, name + ".png"));
            });
            AppWindow.Resize(new SizeInt32(800, 840));
            var externalPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Another provider", "Desktop");
            SetPresentation(ClientPreview.Connected() with { WindowsFolderPaths = new Dictionary<string, string>
            {
                ["Desktop"] = externalPath,
                ["Documents"] = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Another provider", "Documents")
            } }, theme);
            await CapturePageAsync("backup", $"backup-location-attention-800{suffix}");
            if (_backupSwitches["Desktop"].IsOn || _backupSwitches["Desktop"].IsEnabled || !_backupSwitches["Documents"].IsEnabled ||
                _backupPaths["Desktop"].Text != "Windows folder location changed" || _backupPaths["Documents"].Text != "Review current Windows location" ||
                !AutomationProperties.GetHelpText(_backupSwitches["Desktop"]).Contains(externalPath, StringComparison.Ordinal))
                throw new InvalidOperationException("Changed owned mappings must remain protected; external Windows mappings must expose their actual location for explicit review.");
            foreach (var importWidth in new[] { 800, 1300 })
            {
                AppWindow.Resize(new SizeInt32(importWidth, 840));
                SetPresentation(ClientPreview.Connected(), theme);
                BackupToolsTab.IsChecked = true;
                await CapturePageAsync("backup", $"backup-import-entry-{importWidth}{suffix}");
                if (CloudImportSection.Visibility != Visibility.Visible || CloudImportRows.Children.Count != 2 ||
                    CloudImportRows.Children.OfType<SettingsCard>().Any(card => (card.Tag as string)?.EndsWith("Documents", StringComparison.Ordinal) == true))
                    throw new InvalidOperationException("The quick import section must show distinct whole cloud accounts, separate from Windows folder choices.");
                CloudImportSection.StartBringIntoView();
                await Task.Delay(180);
                await UiSmokeCapture.SaveAsync(RootGrid, Path.Combine(outputDirectory, $"backup-cloud-accounts-{importWidth}{suffix}.png"));
                BackupFoldersTab.IsChecked = true;
                // No controller operation or Windows mapping changes occur in
                // these fixtures. They prove that a queued second folder and an
                // active first folder do not disable unrelated folder switches.
                _backupJobs["Desktop"] = new(false, "Copying and verifying files…");
                _backupJobs["Documents"] = new(true, "Queued for review…");
                try
                {
                    RefreshBackups();
                    UpdateBackupBusyFooter();
                    await CapturePageAsync("backup", $"backup-per-folder-queue-{importWidth}{suffix}");
                    if (_backupSwitches["Desktop"].IsEnabled || _backupSwitches["Documents"].IsEnabled ||
                        !_backupSwitches["Pictures"].IsEnabled || !_backupSwitches["Downloads"].IsEnabled ||
                        !_backupSwitches["Desktop"].IsOn || _backupSwitches["Documents"].IsOn ||
                        !_backupRings["Desktop"].IsActive || !_backupRings["Documents"].IsActive ||
                        _backupPaths["Documents"].Text != "Queued for review…")
                        throw new InvalidOperationException("Folder changes must keep effective backup state until committed and leave unrelated folders selectable.");
                }
                finally
                {
                    _backupJobs.Clear();
                    RefreshBackups();
                    UpdateBackupBusyFooter();
                }
                _importInProgress = true;
                _importStatus = "Import in progress; transfers start when ready.";
                try
                {
                    RefreshBackups();
                    RefreshCustomBackups();
                    UpdateBackupBusyFooter();
                    await CapturePageAsync("backup", $"backup-import-does-not-block-folders-{importWidth}{suffix}");
                    if (_busy || !_backupSwitches["Desktop"].IsEnabled || !_backupSwitches["Documents"].IsEnabled ||
                        !_backupSwitches["Pictures"].IsEnabled || !_backupSwitches["Downloads"].IsEnabled ||
                        ImportFilesCard.IsEnabled || CloudImportRows.Children.OfType<SettingsCard>().Any(card => card.IsEnabled) ||
                        ConnectButton.IsEnabled || DisconnectButton.IsEnabled || BusyFooter.Visibility != Visibility.Visible)
                        throw new InvalidOperationException("A background import must block duplicate imports and connection changes while leaving unrelated Windows folder choices available.");
                }
                finally
                {
                    _importInProgress = false;
                    _importStatus = "";
                    RefreshBackups();
                    RefreshCustomBackups();
                    UpdateBackupBusyFooter();
                }
                var customFixture = DisplaySettings.CustomBackups.Single();
                var customFixtureKey = CustomStopJobKey(customFixture.Name);
                _backupJobs[customFixtureKey] = new(false, "Preparing local files; starts when ready…");
                try
                {
                    RefreshBackups();
                    RefreshCustomBackups();
                    UpdateBackupBusyFooter();
                    await CapturePageAsync("backup", $"backup-custom-stop-does-not-block-folders-{importWidth}{suffix}");
                    var customCard = CustomBackupRows.Children.OfType<SettingsCard>().Single(card =>
                        card.Tag as string == customFixture.SourcePath);
                    var actions = (StackPanel)customCard.Content;
                    var more = actions.Children.OfType<Button>().Single(button => button.Flyout is MenuFlyout);
                    if (_busy || !_backupSwitches["Desktop"].IsEnabled || !_backupSwitches["Documents"].IsEnabled ||
                        !_backupSwitches["Pictures"].IsEnabled || !_backupSwitches["Downloads"].IsEnabled ||
                        more.IsEnabled || ((MenuFlyout)more.Flyout).Items.OfType<MenuFlyoutItem>().Any(item => item.IsEnabled) ||
                        !AddCustomBackupButton.IsEnabled || !ImportFilesCard.IsEnabled)
                        throw new InvalidOperationException("A pending custom-folder stop must disable only that row's stop actions while unrelated folder and import choices remain available.");
                    _backupJobs[CustomAddJobKey] = new(true, "Preparing backup; starts when ready…");
                    RefreshBackups();
                    RefreshCustomBackups();
                    UpdateBackupBusyFooter();
                    if (AddCustomBackupButton.IsEnabled || !_backupSwitches["Pictures"].IsEnabled || !ImportFilesCard.IsEnabled)
                        throw new InvalidOperationException("A custom-folder setup must block duplicate adds without blocking unrelated Windows folders or imports.");
                    CustomBackupSection.StartBringIntoView();
                    await Task.Delay(180);
                    await UiSmokeCapture.SaveAsync(RootGrid, Path.Combine(outputDirectory, $"backup-custom-folder-queue-{importWidth}{suffix}.png"));
                }
                finally
                {
                    _backupJobs.Remove(customFixtureKey);
                    _backupJobs.Remove(CustomAddJobKey);
                    RefreshBackups();
                    RefreshCustomBackups();
                    UpdateBackupBusyFooter();
                }
                var candidates = new ImportSourceCandidate[]
                {
                    new("synthetic-onedrive", "OneDrive · Documents", "Microsoft OneDrive", @"C:\Users\Example\OneDrive\Documents", "Registered cloud folder"),
                    new("synthetic-existing", "OneDrive - Work", "Microsoft OneDrive", @"D:\Personal files\OneDrive - Work", "Existing Windows folder")
                };
                var source = new SourceImportDialog(_controller, WinRT.Interop.WindowNative.GetWindowHandle(this), presentationCandidates: candidates)
                { XamlRoot = RootGrid.XamlRoot, RequestedTheme = theme };
                await CaptureImportDialogAsync(source, $"import-source-chooser-{importWidth}{suffix}");
                var existing = new SourceImportDialog(_controller, WinRT.Interop.WindowNative.GetWindowHandle(this), presentationCandidates: candidates)
                { XamlRoot = RootGrid.XamlRoot, RequestedTheme = theme };
                await existing.ShowExistingFoldersAsync();
                await CaptureImportDialogAsync(existing, $"import-existing-folders-{importWidth}{suffix}");
                var providers = new SourceImportDialog(_controller, WinRT.Interop.WindowNative.GetWindowHandle(this), presentationCandidates: candidates)
                { XamlRoot = RootGrid.XamlRoot, RequestedTheme = theme };
                providers.ShowProviders();
                await CaptureImportDialogAsync(providers, $"import-cloud-providers-{importWidth}{suffix}");
                var buckets = new SourceImportDialog(_controller, WinRT.Interop.WindowNative.GetWindowHandle(this), presentationCandidates: candidates)
                { XamlRoot = RootGrid.XamlRoot, RequestedTheme = theme };
                buckets.ShowB2Configuration([new("synthetic-source-bucket", "Personal archive")]);
                if (!buckets.IsPrimaryButtonEnabled) throw new InvalidOperationException("An accessible bucket and destination must allow cloud import review.");
                await CaptureImportDialogAsync(buckets, $"import-b2-bucket-{importWidth}{suffix}");
                var cloudPlan = new CloudInlet.Core.Sync.CloudImportPlan(Guid.NewGuid().ToString("N"), "synthetic-source-bucket", "Documents/",
                    @"C:\Users\Example\CloudInlet\Imported B2 files", [new("report.pdf", new("immutable-source-version", "Documents/report.pdf", 42_017,
                        "a94a8fe5ccb19ba61c4c0873d391e987982fbbd3", DateTimeOffset.UtcNow))], 1, 42_017);
                var cloudReview = new SourceImportDialog(_controller, WinRT.Interop.WindowNative.GetWindowHandle(this), presentationCandidates: candidates)
                { XamlRoot = RootGrid.XamlRoot, RequestedTheme = theme };
                cloudReview.ShowCloudReview(cloudPlan, bucketName: "Personal archive");
                if (cloudReview.CloudPlan != cloudPlan || !cloudReview.IsPrimaryButtonEnabled)
                    throw new InvalidOperationException("A cloud review must retain its immutable source versions and exact destination plan.");
                await CaptureImportDialogAsync(cloudReview, $"import-b2-review-{importWidth}{suffix}");
                var directReview = new CloudTransferDialog(_controller, WinRT.Interop.WindowNative.GetWindowHandle(this),
                    new("onedrive", "synthetic-account", "synthetic-drive", "synthetic-folder", "Documents", "OneDrive · Personal"),
                    new("b2", "synthetic-b2", "synthetic-bucket", "", "Cloud archive/Documents/", "Backblaze B2 · Personal archive"))
                { XamlRoot = RootGrid.XamlRoot, RequestedTheme = theme };
                await directReview.ShowReviewPresentationAsync();
                if (!directReview.IsPrimaryButtonEnabled || directReview.Source?.Provider != "onedrive" || directReview.Destination?.Provider != "b2")
                    throw new InvalidOperationException("A direct cloud review must retain provider locations without creating a local destination.");
                await CaptureImportDialogAsync(directReview, $"cloud-transfer-review-{importWidth}{suffix}");
                var localTransferLocation = CloudInlet.Core.Transfers.LocalTransferEndpoint.ForFolder(@"C:\Users\Example\CloudInlet\Transfer", "This PC · Transfer");
                foreach (var pair in new[]
                {
                    (localTransferLocation, directReview.Destination!), (directReview.Destination!, localTransferLocation),
                    (localTransferLocation, directReview.Source!), (directReview.Source!, localTransferLocation),
                    (directReview.Destination!, directReview.Source!),
                    (directReview.Destination!, directReview.Destination! with { Path = "Archives/" })
                })
                {
                    var fixedReview = new CloudTransferDialog(_controller, WinRT.Interop.WindowNative.GetWindowHandle(this), pair.Item1, pair.Item2)
                    { XamlRoot = RootGrid.XamlRoot, RequestedTheme = theme };
                    await fixedReview.ShowReviewPresentationAsync();
                    if (!fixedReview.IsPrimaryButtonEnabled || fixedReview.Source != pair.Item1 || fixedReview.Destination != pair.Item2)
                        throw new InvalidOperationException("Each transfer direction must retain both reviewed locations.");
                }
                using (var purge = new CloudPurgeDialog(_controller, WinRT.Interop.WindowNative.GetWindowHandle(this), CancellationToken.None)
                    { XamlRoot = RootGrid.XamlRoot, RequestedTheme = theme })
                {
                    if (purge.IsPrimaryButtonEnabled || purge.DefaultButton != ContentDialogButton.Close)
                        throw new InvalidOperationException("Purge requires a configured cloud location and an explicit selection.");
                    await CaptureImportDialogAsync(purge, $"cloud-purge-accounts-{importWidth}{suffix}");
                }
                foreach (var advanced in new[] { false, true })
                {
                    var signInPresentation = new CloudTransferDialog(_controller, WinRT.Interop.WindowNative.GetWindowHandle(this))
                    { XamlRoot = RootGrid.XamlRoot, RequestedTheme = theme };
                    signInPresentation.ShowSignInPresentation(advanced);
                    await CaptureImportDialogAsync(signInPresentation, $"onedrive-signin-{(advanced ? "advanced" : "normal")}-{importWidth}{suffix}");
                }
                var disconnectReview = new DisconnectReviewDialog { XamlRoot = RootGrid.XamlRoot, RequestedTheme = theme };
                if (disconnectReview.Mode != DisconnectMode.DisconnectOnly || disconnectReview.PrimaryButtonText != "Disconnect only")
                    throw new InvalidOperationException("Disconnect only must be the visible default in the account disconnect review.");
                await CaptureImportDialogAsync(disconnectReview, $"disconnect-options-{importWidth}{suffix}");
                var syntheticPlan = new CloudInlet.Core.Sync.FolderImportPlan(@"C:\Users\Example\OneDrive\Documents",
                    @"C:\Users\Example\CloudInlet\Documents", "presentation-only", 1248, 2_742_910_976L, 128_849_018_880L, true);
                var review = new SourceImportDialog(_controller, WinRT.Interop.WindowNative.GetWindowHandle(this), presentationCandidates: candidates)
                { XamlRoot = RootGrid.XamlRoot, RequestedTheme = theme };
                review.ShowFolderReview(syntheticPlan, "Documents");
                if (review.FolderPlan != syntheticPlan || !review.IsPrimaryButtonEnabled)
                    throw new InvalidOperationException("An import review must retain the exact plan its user sees.");
                await CaptureImportDialogAsync(review, $"import-folder-review-{importWidth}{suffix}");
                var matchingCandidates = new ImportSourceCandidate[]
                {
                    new("synthetic-personal-documents", "OneDrive · Documents", "Microsoft OneDrive", @"C:\Users\Example\OneDrive\Documents", "Windows folder"),
                    new("synthetic-work-documents", "OneDrive · Work · Documents", "Microsoft OneDrive", @"D:\Personal files\OneDrive - Work\Documents", "Windows folder")
                };
                var fixtureSettings = DisplaySettings with { RootPath = @"C:\Users\Example\CloudInlet", Backups = [], CustomBackups = [] };
                foreach (var mode in new[] { BackupTransferMode.Copy, BackupTransferMode.Move, BackupTransferMode.None })
                {
                    var modeName = mode.ToString().ToLowerInvariant();
                    var setup = new BackupSetupDialog(_controller, WinRT.Interop.WindowNative.GetWindowHandle(this), "Documents",
                        presentationSettings: fixtureSettings, presentationCandidates: matchingCandidates)
                    { XamlRoot = RootGrid.XamlRoot, RequestedTheme = theme };
                    setup.SetPresentationChoice(mode, mode == BackupTransferMode.None ? null : matchingCandidates[0].Path);
                    if (setup.TransferMode != mode || (mode == BackupTransferMode.None ? setup.IncludeCurrentFiles :
                        setup.SourcePath != matchingCandidates[0].Path || setup.IncludeCurrentFiles))
                        throw new InvalidOperationException("Setup must keep the exact selected source separate from unselected current Windows files.");
                    await CaptureImportDialogAsync(setup, $"backup-setup-{modeName}-{importWidth}{suffix}");
                    setup.ValidateVisibleSelection();
                    if (setup.TransferMode != mode || (mode == BackupTransferMode.None ? setup.IncludeCurrentFiles :
                        setup.SourcePath != matchingCandidates[0].Path || setup.IncludeCurrentFiles))
                        throw new InvalidOperationException("The rendered backup setup must preserve the source and mode that its controls visibly selected.");
                    var nativeReview = new BackupReviewDialog(new BackupSourceReview("Documents", @"C:\Users\Example\Documents",
                        syntheticPlan with { SourcePath = @"C:\Users\Example\Documents", FileCount = 0, TotalBytes = 0 },
                        mode == BackupTransferMode.None ? null : syntheticPlan, false, mode, false))
                    { XamlRoot = RootGrid.XamlRoot, RequestedTheme = theme };
                    await CaptureImportDialogAsync(nativeReview, $"backup-source-review-{modeName}-{importWidth}{suffix}");
                    var folder = new BackupFolder("Documents", @"C:\Users\Example\Documents", syntheticPlan.DestinationPath);
                    var stopSetup = new BackupSetupDialog(_controller, WinRT.Interop.WindowNative.GetWindowHandle(this), "Documents", stopping: true,
                        presentationSettings: fixtureSettings with { Backups = [folder] }, presentationCandidates: matchingCandidates)
                    { XamlRoot = RootGrid.XamlRoot, RequestedTheme = theme };
                    stopSetup.SetPresentationChoice(mode, mode == BackupTransferMode.None ? null : matchingCandidates[1].Path,
                        freeLocalSpace: mode == BackupTransferMode.None);
                    if (stopSetup.TransferMode != mode || stopSetup.DestinationPath !=
                        (mode == BackupTransferMode.None ? folder.OriginalPath : matchingCandidates[1].Path) ||
                        stopSetup.FreeLocalSpace != (mode == BackupTransferMode.None))
                        throw new InvalidOperationException("Stopping backup must retain the chosen Windows destination, transfer mode, and optional local-space choice.");
                    await CaptureImportDialogAsync(stopSetup, $"backup-stop-setup-{modeName}-{importWidth}{suffix}");
                    stopSetup.ValidateVisibleSelection();
                    if (stopSetup.TransferMode != mode || stopSetup.DestinationPath !=
                        (mode == BackupTransferMode.None ? folder.OriginalPath : matchingCandidates[1].Path) ||
                        stopSetup.FreeLocalSpace != (mode == BackupTransferMode.None))
                        throw new InvalidOperationException("The rendered stop setup must preserve its visible Windows destination, transfer mode, and local-space choice.");
                    var stopDestination = mode == BackupTransferMode.None ? folder.OriginalPath : matchingCandidates[1].Path;
                    var restorePlan = mode == BackupTransferMode.None ? null : syntheticPlan with
                    { SourcePath = folder.DestinationPath, DestinationPath = stopDestination };
                    var stopReview = new BackupReviewDialog(new BackupRestoreReview(folder, stopDestination, mode, restorePlan),
                        freeLocalSpace: mode == BackupTransferMode.None)
                    { XamlRoot = RootGrid.XamlRoot, RequestedTheme = theme };
                    await CaptureImportDialogAsync(stopReview, $"backup-stop-review-{modeName}-{importWidth}{suffix}");
                }
                await CaptureImportHistoryAsync(candidates, importWidth, theme, suffix);
            }
            AppWindow.Resize(new SizeInt32(600, 840));
            SetPresentation(ClientPreview.Connected(), theme);
            await CapturePageAsync("overview", $"overview-minimal-600{suffix}");
            await CapturePageAsync("settings", $"settings-minimal-600{suffix}");
            AppWindow.Resize(new SizeInt32(1100, 840));
            SetPresentation(ClientPreview.Connected() with { Activity = [] }, theme);
            await CapturePageAsync("overview", $"overview-quiet-1100{suffix}");
            if (RecentActivitySection.Visibility != Visibility.Collapsed)
                throw new InvalidOperationException("An empty activity history must not take space on Overview.");
            SetBusy(true, "Preparing your files before disconnecting…");
            await CapturePageAsync("settings", $"settings-busy-1100{suffix}");
            if (BusyFooter.Visibility != Visibility.Visible || !BusyRing.IsActive)
                throw new InvalidOperationException("A running operation must expose its progress status.");
            SetBusy(false, "");
            SetPresentation(ClientPreview.Connected(), theme);
        }
        _viewModel.SetPreview(null);
        LoadSettings(reloadAccount: true, reloadPreferences: true);
        Refresh();
        ShowPage("overview");

        void SetPresentation(ClientPreview preview, ElementTheme theme)
        {
            _viewModel.SetPreview(preview with { Settings = preview.Settings with { Theme = theme.ToString() } });
            LoadSettings(reloadAccount: true, reloadPreferences: true);
            Refresh();
        }

        void ValidatePresentation(ClientState state)
        {
            if ((WelcomePanel.Visibility == Visibility.Visible) != (state == ClientState.NotConnected) ||
                (TransferProgressPanel.Visibility == Visibility.Visible) != (state is ClientState.Syncing or ClientState.Connecting && _viewModel.ProgressLabel.Length > 0) ||
                (ReviewDeletionsButton.Visibility == Visibility.Visible) != (state == ClientState.Attention))
                throw new InvalidOperationException($"The {state} overview exposed controls from another state.");
            if (state is ClientState.Syncing or ClientState.Connecting &&
                (_viewModel.ProgressLabel.Contains('%') != (_viewModel.Preview!.Snapshot.TransferTotalKnown && _viewModel.Preview.Snapshot.TransferTotalBytes > 0) ||
                 Microsoft.UI.Xaml.Automation.AutomationProperties.GetName(TransferProgress) != _viewModel.ProgressLabel))
                throw new InvalidOperationException("Overview progress must expose measured percentage and sizes, or a truthful unknown-size status.");
        }

        async Task CaptureImportDialogAsync(ContentDialog dialog, string name)
        {
            var showing = dialog.ShowAsync();
            try
            {
                await Task.Delay(350);
                dialog.UpdateLayout();
                if (dialog.ActualWidth <= 0 || dialog.ActualHeight <= 0 || dialog.ActualWidth > RootGrid.ActualWidth + 1)
                    throw new InvalidOperationException("The import dialog must fit the live window and expose visible bounds.");
                await UiSmokeCapture.SaveAsync(dialog, Path.Combine(outputDirectory, name + ".png"));
            }
            finally { dialog.Hide(); await showing; }
        }

        async Task CaptureImportHistoryAsync(IReadOnlyList<ImportSourceCandidate> candidates, int width, ElementTheme theme, string suffix)
        {
            // Presentation records never read a checkpoint, touch a source folder,
            // or call a provider. Mixed timestamps prove that interrupted work
            // remains reachable even when newer completed work spans several pages.
            var now = DateTimeOffset.UtcNow;
            const string fixtureRoot = @"C:\Users\Example\CloudInlet";
            var folders = Enumerable.Range(0, 12).Select(index =>
            {
                var destination = Path.Combine(fixtureRoot, $"Local import {index + 1:00}");
                var plan = new CloudInlet.Core.Sync.FolderImportPlan(@"D:\Previous cloud\Archive " + index,
                    destination, new string('a', 64), 120 + index, 2_742_910_976L, 128_849_018_880L, index == 0);
                return new FolderImportRecord(Guid.NewGuid().ToString("N"), index == 11 ? now.AddDays(-120) : now.AddHours(-index),
                    plan, "presentation-only", index < 3 ? "Needs review" : "Completed",
                    index < 3 ? "The copy was interrupted. The source and verified destination files were retained." : null);
            }).ToArray();
            var clouds = Enumerable.Range(0, 12).Select(index =>
            {
                var id = Guid.NewGuid().ToString("N");
                var plan = new CloudInlet.Core.Sync.CloudImportPlan(id, "synthetic-source-bucket", "Previous files/",
                    Path.Combine(fixtureRoot, $"Cloud import {index + 1:00}"),
                    [new("report.pdf", new("immutable-source-" + index, "Previous files/report.pdf", 42_017,
                        "a94a8fe5ccb19ba61c4c0873d391e987982fbbd3", now))], 1, 42_017);
                return new CloudInlet.Core.Sync.CloudImportRecord(id, index == 0 ? now.AddDays(-90) : now.AddHours(-index - 12),
                    plan, "presentation-only", index == 0 ? "Needs review" : "Completed", new Dictionary<string, CloudObject>(),
                    index == 0 ? "The cloud import was interrupted. Completed versions were retained." : null);
            }).ToArray();
            var history = new SourceImportDialog(_controller, WinRT.Interop.WindowNative.GetWindowHandle(this), presentationCandidates: candidates)
            { XamlRoot = RootGrid.XamlRoot, RequestedTheme = theme };
            history.ShowHistoryPresentation(folders, clouds, issues: 1);
            var oldestPending = clouds[0].Plan.DestinationPath;
            var oldestCompleted = folders[^1].Plan.DestinationPath;
            if (!history.IsHistoryDestinationDisplayed(oldestPending) ||
                folders.Take(3).Any(item => !history.IsHistoryDestinationDisplayed(item.Plan.DestinationPath)) ||
                history.IsHistoryDestinationDisplayed(oldestCompleted) || !history.CanAdvanceHistoryPage)
                throw new InvalidOperationException("Import history must merge source kinds, prioritize every interrupted fixture job, and expose paging for completed work.");
            var showing = history.ShowAsync();
            try
            {
                await Task.Delay(350);
                history.UpdateLayout();
                if (history.ActualWidth <= 0 || history.ActualWidth > RootGrid.ActualWidth + 1)
                    throw new InvalidOperationException("Import history must fit the live window.");
                if (FindDescendant<InfoBar>(history, item => item.IsOpen && item.Message?.Contains("damaged or unreadable", StringComparison.Ordinal) == true) is null)
                    throw new InvalidOperationException("Unreadable import checkpoints must expose a visible review warning.");
                history.ShowHistoryDestinationInViewport(oldestPending);
                await Task.Delay(250);
                AssertHistoryDestinationVisible(oldestPending);
                await UiSmokeCapture.SaveAsync(history, Path.Combine(outputDirectory, $"import-history-first-{width}{suffix}.png"));
                var pages = 1;
                while (history.CanAdvanceHistoryPage)
                {
                    if (++pages > 4) throw new InvalidOperationException("Synthetic import history paging failed to terminate.");
                    history.NavigateHistoryPage(1);
                    await Task.Delay(100);
                }
                if (pages != 3 || !history.IsHistoryDestinationDisplayed(oldestCompleted) || history.IsHistoryDestinationDisplayed(oldestPending))
                    throw new InvalidOperationException("Every mixed import history page must be reachable, including its oldest completed record.");
                history.ShowHistoryDestinationInViewport(oldestCompleted);
                await Task.Delay(250);
                AssertHistoryDestinationVisible(oldestCompleted);
                await UiSmokeCapture.SaveAsync(history, Path.Combine(outputDirectory, $"import-history-last-{width}{suffix}.png"));
                for (var page = 1; page < pages; page++) history.NavigateHistoryPage(-1);
                await Task.Delay(100);
                if (!history.IsHistoryDestinationDisplayed(oldestPending) || !history.CanAdvanceHistoryPage)
                    throw new InvalidOperationException("Previous must return from the oldest import page to interrupted work.");
                await File.AppendAllTextAsync(Path.Combine(outputDirectory, "imports-validation.txt"),
                    $"PASS: {theme} {width}px import history merges 24 local/cloud records across {pages} reachable pages; old interrupted cloud work remains on page one; damaged checkpoints are visible; oldest completed record intersects the scroll viewport; Previous returns to pending work.{Environment.NewLine}");
            }
            finally { history.Hide(); await showing; }

            void AssertHistoryDestinationVisible(string destination)
            {
                history.UpdateLayout();
                var row = FindDescendant<SettingsCard>(history, item => item.Tag as string == destination) ??
                    throw new InvalidOperationException("The selected history record has no rendered row.");
                var viewer = FindDescendant<ScrollViewer>(history, item => ReferenceEquals(item.Content, history.CaptureContent)) ??
                    throw new InvalidOperationException("Import history must retain its scroll viewport.");
                var position = row.TransformToVisual(viewer).TransformPoint(new global::Windows.Foundation.Point());
                if (row.ActualWidth <= 0 || row.ActualHeight <= 0 || position.X + row.ActualWidth <= 0 || position.X >= viewer.ActualWidth ||
                    position.Y + row.ActualHeight <= 0 || position.Y >= viewer.ActualHeight)
                    throw new InvalidOperationException("The selected import record must intersect the visible scroll viewport.");
            }
        }

        static async Task WaitForUiAsync(Func<bool> condition, string message)
        {
            // Native focus and AutoSuggestBox changes can follow the current dispatcher
            // work item, including when text is assigned programmatically.
            var timeout = Stopwatch.StartNew();
            while (!condition())
            {
                if (timeout.Elapsed > TimeSpan.FromSeconds(3)) throw new InvalidOperationException(message);
                await Task.Delay(20);
            }
        }

        async Task CapturePageAsync(string page, string fileName, string settingsRoute = "home")
        {
            var requestedRoute = page == "settings" && settingsRoute != "home" ? "settings/" + settingsRoute : page;
            RecordNavigationValidation("capture-before:" + fileName, requestedRoute);
            RequestNavigationRoute(requestedRoute);
            await Task.Delay(500);
            RootGrid.UpdateLayout();
            RecordNavigationValidation("capture-after:" + fileName, requestedRoute);
            AssertNavigationPresentation(requestedRoute);
            // Verify the native NavigationView content layer at runtime. Its
            // rounded surface contains both the fixed header and task content;
            // there must not be another painted shell around the account form.
            DependencyObject? surface = VisualTreeHelper.GetParent(ContentLayoutGrid);
            while (surface is not null && surface is not Grid { Name: "ContentGrid" })
                surface = VisualTreeHelper.GetParent(surface);
            if (surface is Grid measuredContent)
            {
                var fill = measuredContent.Background is SolidColorBrush solid ? solid.Color.ToString() : measuredContent.Background?.GetType().Name ?? "none";
                await File.AppendAllTextAsync(Path.Combine(outputDirectory, "layout.txt"),
                    $"{fileName}: native content surface fill={fill}, border={measuredContent.BorderThickness}, mode={Navigation.DisplayMode}{Environment.NewLine}");
            }
            if (surface is not Grid nativeContent || nativeContent.Background is not SolidColorBrush { Color.A: > 0 } ||
                !nativeContent.BorderThickness.Equals(new Thickness(0)) ||
                !nativeContent.CornerRadius.Equals(new CornerRadius(8, 0, 0, 0)))
                throw new InvalidOperationException("The native content layer must paint a single foreground surface with its rounded upper-left corner.");
            // These values belong to the pinned WinUI runtime's normal theme
            // dictionaries. Comparing every channel catches an alias frozen
            // to the prior theme even though its opacity remains nonzero.
            var lightTheme = RootGrid.ActualTheme == ElementTheme.Light;
            var expectedSurfaceColor = lightTheme ? global::Windows.UI.Color.FromArgb(0x80, 0xFF, 0xFF, 0xFF)
                : global::Windows.UI.Color.FromArgb(0x4C, 0x3A, 0x3A, 0x3A);
            if (!((SolidColorBrush)nativeContent.Background).Color.Equals(expectedSurfaceColor))
                throw new InvalidOperationException("The native content brush must follow the current window theme after a theme change.");
            await File.AppendAllTextAsync(Path.Combine(outputDirectory, "layout.txt"),
                $"{fileName}: native surface background={nativeContent.Background?.GetType().Name ?? "none"}, margin={nativeContent.Margin}, corners={nativeContent.CornerRadius}, mode={Navigation.DisplayMode}{Environment.NewLine}");
            var foregroundPosition = nativeContent.TransformToVisual(RootGrid).TransformPoint(new global::Windows.Foundation.Point());
            if (foregroundPosition.X < -1 || foregroundPosition.Y < AppTitleBar.ActualHeight - 1 ||
                foregroundPosition.X + nativeContent.ActualWidth > RootGrid.ActualWidth + 1 ||
                foregroundPosition.Y + nativeContent.ActualHeight > RootGrid.ActualHeight + 1)
                throw new InvalidOperationException("The native content layer must remain within the Mica window.");
            var headerPosition = PageHeader.TransformToVisual(RootGrid).TransformPoint(new global::Windows.Foundation.Point());
            var selectedPage = page switch
            {
                "activity" => (FrameworkElement)ActivityPage, "backup" => BackupPage,
                "files" => FilesPage, "settings" => SettingsPage, _ => OverviewPage
            };
            var pagePosition = selectedPage.TransformToVisual(RootGrid).TransformPoint(new global::Windows.Foundation.Point());
            var contentPosition = ForegroundLayout.TransformToVisual(RootGrid).TransformPoint(new global::Windows.Foundation.Point());
            if (headerPosition.Y < AppTitleBar.ActualHeight - 1 ||
                contentPosition.Y + 1 < headerPosition.Y + PageHeader.ActualHeight ||
                pagePosition.Y + 1 < contentPosition.Y || !IsWithin(PageTitle, PageHeader) ||
                !IsWithin(PageHeader, nativeContent) || !IsWithin(selectedPage, nativeContent) ||
                IsWithin(PageTitle, selectedPage) || !IsWithin(selectedPage, ForegroundLayout) ||
                PageHeader.ActualWidth > ContentLayoutGrid.ActualWidth + 1 ||
                ForegroundLayout.Background is SolidColorBrush { Color.A: > 0 } ||
                ConnectionPanel.Background is not null || !ConnectionPanel.BorderThickness.Equals(new Thickness(0)))
                throw new InvalidOperationException("The fixed header and scrolling pages must share the native foreground layer without a second shell around the content or account form.");
            if ((PageBreadcrumb.Visibility == Visibility.Visible) != (page == "settings" && _settingsRoute != "home"))
                throw new InvalidOperationException("Nested settings pages must expose their breadcrumb path.");
            await File.AppendAllTextAsync(Path.Combine(outputDirectory, "layout.txt"),
                $"{fileName}: page header y={headerPosition.Y}, height={PageHeader.ActualHeight}, content host y={contentPosition.Y}, task content y={pagePosition.Y}, title={PageTitle.Text}{Environment.NewLine}");
            if (page != "activity")
            {
                var viewer = page switch { "backup" => BackupPage, "files" => FilesPage, "settings" => SettingsPage, _ => OverviewPage };
                var content = (FrameworkElement)viewer.Content;
                var position = content.TransformToVisual(RootGrid).TransformPoint(new global::Windows.Foundation.Point());
                var viewportPosition = viewer.TransformToVisual(RootGrid).TransformPoint(new global::Windows.Foundation.Point());
                await File.AppendAllTextAsync(Path.Combine(outputDirectory, "layout.txt"),
                    $"{fileName}: root={RootGrid.ActualWidth}, viewport={viewer.ActualWidth}, content={content.ActualWidth}, x={position.X}{Environment.NewLine}");
                if (position.X < viewportPosition.X - 1 || position.X + content.ActualWidth > viewportPosition.X + viewer.ActualWidth + 1)
                    throw new InvalidOperationException($"The {page} page extends beyond its visible area.");
                if (page == "settings" && _settingsRoute == "home")
                {
                    var headerLeft = headerPosition.X + PageHeader.Padding.Left;
                    var headerRight = headerPosition.X + PageHeader.ActualWidth - PageHeader.Padding.Right;
                    var contentLeft = position.X + SettingsContent.Padding.Left;
                    var contentRight = position.X + SettingsContent.ActualWidth - SettingsContent.Padding.Right;
                    if (Math.Abs(headerLeft - contentLeft) > 1 || Math.Abs(headerRight - contentRight) > 1)
                        throw new InvalidOperationException("The page header and Settings home must share their inner gutters, including at the maximum content width.");
                    await File.AppendAllTextAsync(Path.Combine(outputDirectory, "layout.txt"),
                        $"{fileName}: aligned header/content gutters left={headerLeft:0.##}/{contentLeft:0.##}, right={headerRight:0.##}/{contentRight:0.##}, content width={SettingsContent.ActualWidth:0.##}, theme={RootGrid.ActualTheme}{Environment.NewLine}");
                }
                if (page == "backup" && BackupFoldersTab.IsChecked == true && _uiSettings.TextScaleFactor <= 1.01)
                {
                    foreach (var name in CommonBackups)
                    {
                        if (_backupCards[name].Header is not TextBlock label) continue;
                        var natural = new TextBlock { Text = label.Text, FontFamily = label.FontFamily, FontSize = label.FontSize, FontWeight = label.FontWeight };
                        natural.Measure(new global::Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity));
                        if (label.ActualWidth + 1 < natural.DesiredSize.Width || label.ActualHeight > natural.DesiredSize.Height + 1)
                            throw new InvalidOperationException($"The {name} folder name must fit on one line at normal text size.");
                    }
                }
            }
            else
            {
                var position = ActivityPage.TransformToVisual(RootGrid).TransformPoint(new global::Windows.Foundation.Point());
                if (position.X < -1 || position.X + ActivityPage.ActualWidth > RootGrid.ActualWidth + 1)
                    throw new InvalidOperationException("The activity page extends beyond its visible area.");
                if (_viewModel.ActivityRows.Count > 0 && !_viewModel.ActivityRows.Any(IsActivityRowVisible))
                    throw new InvalidOperationException("A nonempty Activity view must render at least one actual filename inside its viewport.");
            }
            await UiSmokeCapture.SaveAsync(RootGrid, Path.Combine(outputDirectory, $"{fileName}.png"));
            if (page == "activity" && _viewModel.HasActivityRows)
                await AssertCapturedActivityInkAsync(Path.Combine(outputDirectory, $"{fileName}.png"));
        }
    }

    private static T? FindDescendant<T>(DependencyObject parent, Func<T, bool>? predicate = null) where T : DependencyObject
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
        {
            var child = VisualTreeHelper.GetChild(parent, index);
            if (child is T match && (predicate is null || predicate(match))) return match;
            if (FindDescendant<T>(child, predicate) is { } descendant) return descendant;
        }
        return null;
    }

    private async Task AssertCapturedActivityInkAsync(string path)
    {
        var row = _viewModel.ActivityRows.FirstOrDefault(IsActivityRowVisible)
            ?? throw new InvalidOperationException("The captured Activity view must have a visible row.");
        var container = (FrameworkElement)ActivityList.ContainerFromItem(row);
        var label = FindDescendant<TextBlock>(container, item => item.Name == "ActivityFileName")!;
        var position = label.TransformToVisual(RootGrid).TransformPoint(new global::Windows.Foundation.Point());
        var scale = RootGrid.XamlRoot.RasterizationScale;
        var file = await global::Windows.Storage.StorageFile.GetFileFromPathAsync(Path.GetFullPath(path));
        using var stream = await file.OpenAsync(global::Windows.Storage.FileAccessMode.Read);
        var decoder = await global::Windows.Graphics.Imaging.BitmapDecoder.CreateAsync(stream);
        var provider = await decoder.GetPixelDataAsync(global::Windows.Graphics.Imaging.BitmapPixelFormat.Bgra8,
            global::Windows.Graphics.Imaging.BitmapAlphaMode.Straight, new global::Windows.Graphics.Imaging.BitmapTransform(),
            global::Windows.Graphics.Imaging.ExifOrientationMode.IgnoreExifOrientation,
            global::Windows.Graphics.Imaging.ColorManagementMode.DoNotColorManage);
        var pixels = provider.DetachPixelData();
        var left = Math.Clamp((int)Math.Floor(position.X * scale), 0, (int)decoder.PixelWidth);
        var top = Math.Clamp((int)Math.Floor(position.Y * scale), 0, (int)decoder.PixelHeight);
        var right = Math.Clamp((int)Math.Ceiling((position.X + label.ActualWidth) * scale), left, (int)decoder.PixelWidth);
        var bottom = Math.Clamp((int)Math.Ceiling((position.Y + label.ActualHeight) * scale), top, (int)decoder.PixelHeight);
        var lowest = 255;
        var highest = 0;
        var opaque = 0;
        for (var y = top; y < bottom; y++)
            for (var x = left; x < right; x++)
            {
                var index = checked((y * (int)decoder.PixelWidth + x) * 4);
                if (pixels[index + 3] < 128) continue;
                opaque++;
                var tone = (pixels[index] + pixels[index + 1] + pixels[index + 2]) / 3;
                lowest = Math.Min(lowest, tone);
                highest = Math.Max(highest, tone);
            }
        if (_activityActionValidationPath is not null)
            await File.AppendAllTextAsync(_activityActionValidationPath,
                $"PIXELS: {Path.GetFileName(path)}; label={label.Text}; roi={left},{top}-{right},{bottom}; opaque={opaque}; tone={lowest}-{highest}{Environment.NewLine}");
        // Geometry alone can stay valid while a native virtualized container
        // loses its render state. Validate text ink in the saved PNG itself,
        // against either light or dark backgrounds, before accepting it.
        if (opaque < 16 || highest - lowest < 64)
            throw new InvalidOperationException("The captured Activity row has layout bounds but its file name was not rendered into the image.");
    }

    private bool IsActivityRowVisible(object row)
    {
        if (ActivityList.ContainerFromItem(row) is not FrameworkElement { IsLoaded: true, ActualWidth: > 0, ActualHeight: > 0 } container ||
            FindDescendant<TextBlock>(container, label => label.Name == "ActivityFileName") is not
                { ActualWidth: > 0, ActualHeight: > 0, Visibility: Visibility.Visible } fileName) return false;
        var expected = row switch { TransferItem transfer => transfer.FileName, ActivityItem history => history.FileName, _ => "" };
        if (expected.Length == 0 || fileName.Text != expected) return false;
        var position = fileName.TransformToVisual(ActivityList).TransformPoint(new global::Windows.Foundation.Point());
        return position.X < ActivityList.ActualWidth && position.X + fileName.ActualWidth > 0 &&
            position.Y < ActivityList.ActualHeight && position.Y + fileName.ActualHeight > 0;
    }

    private void AssertVisibleActivityRow(object row)
    {
        if (!IsActivityRowVisible(row))
            throw new InvalidOperationException($"The Activity row '{row}' must render its filename inside the visible list viewport.");
    }

    private void AssertActivityActions(object row, bool openFolder, bool cloud)
    {
        AssertVisibleActivityRow(row);
        var container = (FrameworkElement)ActivityList.ContainerFromItem(row);
        foreach (var (name, expected) in new[] { ("ActivityOpenFolder", openFolder), ("ActivityViewCloud", cloud) })
        {
            var button = FindDescendant<Button>(container, item => item.Name == name)
                ?? throw new InvalidOperationException("An Activity row is missing its direct action.");
            if ((button.Visibility == Visibility.Visible) != expected)
                throw new InvalidOperationException($"{name} in {row} was {button.Visibility}, expected visible={expected}.");
            if (!expected) continue;
            var expectedGlyph = openFolder && name == "ActivityOpenFolder" ? "\uE8B7" : "\uE753";
            if (FindDescendant<FontIcon>(button) is not { ActualWidth: > 0, ActualHeight: > 0 } icon || icon.Glyph != expectedGlyph)
                throw new InvalidOperationException($"{name} must visibly show its action icon beside its label.");
            var bounds = button.TransformToVisual(ActivityList).TransformBounds(new global::Windows.Foundation.Rect(0, 0, button.ActualWidth, button.ActualHeight));
            if (bounds.X < 0 || bounds.Right > ActivityList.ActualWidth + 1 || bounds.Width < 70 || bounds.Height < 32)
                throw new InvalidOperationException($"{name} in {row} at {bounds} does not fit the visible list width {ActivityList.ActualWidth}.");
        }
    }

    private static void ArrangeTiles(Grid grid, int columns)
    {
        if (grid.ColumnDefinitions.Count != columns)
        {
            grid.ColumnDefinitions.Clear();
            for (var index = 0; index < columns; index++) grid.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        }
        var rows = (grid.Children.Count + columns - 1) / columns;
        while (grid.RowDefinitions.Count > rows) grid.RowDefinitions.RemoveAt(grid.RowDefinitions.Count - 1);
        while (grid.RowDefinitions.Count < rows) grid.RowDefinitions.Add(new() { Height = GridLength.Auto });
        for (var index = 0; index < grid.Children.Count; index++)
        {
            ((FrameworkElement)grid.Children[index]).VerticalAlignment = VerticalAlignment.Stretch;
            Grid.SetRow((FrameworkElement)grid.Children[index], index / columns);
            Grid.SetColumn((FrameworkElement)grid.Children[index], index % columns);
        }
    }

    private static bool IsWithin(DependencyObject child, DependencyObject ancestor)
    {
        for (var current = child; current is not null; current = VisualTreeHelper.GetParent(current))
            if (ReferenceEquals(current, ancestor)) return true;
        return false;
    }
}
