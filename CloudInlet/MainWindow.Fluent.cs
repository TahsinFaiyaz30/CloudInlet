using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using CloudInlet.Views;

namespace CloudInlet;

public sealed partial class MainWindow
{
    private void UpdateCaptionTheme()
    {
        // Caption buttons belong to AppWindow, not the XAML requested theme.
        // Keep them legible when the app theme differs from the Windows theme.
        var foreground = new global::Windows.UI.ViewManagement.AccessibilitySettings().HighContrast
            ? _uiSettings.GetColorValue(global::Windows.UI.ViewManagement.UIColorType.Foreground)
            : RootGrid.ActualTheme == ElementTheme.Dark ? Microsoft.UI.Colors.White : Microsoft.UI.Colors.Black;
        AppWindow.TitleBar.ButtonForegroundColor = foreground;
        AppWindow.TitleBar.ButtonInactiveForegroundColor = foreground;
        AppWindow.TitleBar.ButtonBackgroundColor = Microsoft.UI.Colors.Transparent;
        AppWindow.TitleBar.ButtonInactiveBackgroundColor = Microsoft.UI.Colors.Transparent;
    }

    private bool _hasServiceAccount;
    private bool HasConnectedService => _viewModel.Preview is { } preview
        ? DisplaySettings.IsConfigured || preview.ConnectedOneDriveAccounts > 0
        : DisplaySettings.IsConfigured || _hasServiceAccount;

    private void RefreshCloudServices()
    {
        try
        {
            var providers = Manager.AvailableProviders();
            _hasServiceAccount = providers.Any(m => _controller.ServiceAccounts(m).Count > 0);
            HomeServiceHint.Text = providers.Length == 0 ? "Install a connector, then connect an account to back up folders or transfer files."
                : "Choose an installed service and connect an account to start backing up files.";
            RefreshStartupAvailability(HasConnectedService);
        }
        catch (Exception error) { ShowError(error); }
    }

    private void RefreshStartupAvailability(bool hasConnectedAccount)
    {
        StartAtSignInBox.IsEnabled = hasConnectedAccount && !_busy;
        StartupSettingsCard.Description = hasConnectedAccount ? "Start CloudInlet automatically when you sign in." : "Connect an account to use automatic startup.";
    }

    private sealed record NavigationDestination(string Title, string Route, string Keywords)
    {
        public override string ToString() => Title;
    }

    // This index contains destinations only. Searching never reads file names,
    // account secrets, or cloud contents and never executes a transfer.
    private static readonly NavigationDestination[] NavigationDestinations =
    [
        new("Home", "overview", "overview status sync pause recent"),
        new("Activity", "activity", "transfer queue progress history speed copy move files resume cancel"),
        new("Folder backup", "backup", "desktop documents pictures downloads windows folders personal custom back up in place"),
        new("Backup jobs", "backup/jobs", "folder backup one-way two-way sync cloud recurring connector"),
        new("Backup tools and settings", "backup/tools", "folder backup import transfer cleanup purge cloud files exclusions"),
        new("Storage", "files", "backed-up files explorer versions restore download pin free space"),
        new("Virtual drives", "files/drives", "storage files explorer mount eject disk letter accounts"),
        new("CloudInlet Web", "web", "website web access pairing trusted browsers storage locations password devices share sharing"),
        new("Cloud services", "services", "providers connect accounts install connectors catalog packages source publisher private"),
        new("Files and storage", "settings/sync", "on demand exclusions exclude filters storage sense disk"),
        new("Transfers and power", "settings/network", "network bandwidth upload download limits speed concurrency metered battery"),
        new("Appearance", "settings/appearance", "theme light dark system"),
        new("Startup", "settings/general", "start Windows sign in tray launch"),
        new("Notifications", "settings/notifications", "alerts banners sound problems"),
        new("Updates and about", "settings/about", "version update install release diagnostics logs"),
        new("Settings", "settings", "preferences options backup capabilities compatibility connection modes")
    ];

    private IEnumerable<NavigationDestination> FindDestinations(string query)
    {
        var words = query.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var services = Manager.AvailableProviders().Select(m => new NavigationDestination(m.Name, m.Id switch
        {
            "b2" => "settings/account", "onedrive" => "settings/onedrive", _ => "services"
        }, m.Id + " cloud service account " + m.Publisher));
        return NavigationDestinations.Concat(services).Where(item => words.All(word =>
            (item.Title + " " + item.Keywords).Contains(word, StringComparison.OrdinalIgnoreCase)))
            .OrderByDescending(item => item.Route == "files" && query.Trim().Equals("files", StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(item => item.Title.Contains(query.Trim(), StringComparison.OrdinalIgnoreCase));
    }

    private void QuickNavigate_Click(object sender, RoutedEventArgs args)
    {
        if (sender is FrameworkElement { Tag: string route }) RequestNavigationRoute(route);
    }

    private object? NavigationItemForRoute(string route) => route switch
    {
        var custom when custom.StartsWith("settings/provider-", StringComparison.Ordinal) => ServicesNavigationItem,
        "settings/b2-transfer" or "settings/account" or "settings/onedrive" => ServicesNavigationItem,
        "settings" => Navigation.SettingsItem,
        _ when route.StartsWith("settings/", StringComparison.Ordinal) => Navigation.SettingsItem,
        _ => Navigation.MenuItems.OfType<NavigationViewItem>().FirstOrDefault(item => (string)item.Tag == route)
    };

    private void SynchronizeSettingsNavigation()
    {
        if (!_navigationTemplateReady || _applyingNavigationRoute || _currentPage != "settings") return;
        _applyingNavigationRoute = true;
        try { SelectNavigationSection(NavigationItemForRoute(_settingsRoute == "home" ? "settings" : "settings/" + _settingsRoute)); }
        finally { _applyingNavigationRoute = false; }
    }

    private void SelectNavigationSection(object? selected)
    {
        if (selected is not NavigationViewItem selectedItem) return;
        // Keep a single selection change, including navigation from the tray.
        if (!ReferenceEquals(Navigation.SelectedItem, selectedItem))
            Navigation.SelectedItem = selectedItem;

        // Retemplating can leave a stale container even on the same subpage.
        // Repair only those flags that WinUI didn't already update.
        foreach (var item in Navigation.MenuItems.Concat(Navigation.FooterMenuItems).OfType<NavigationViewItem>())
            if (item.IsSelected && !ReferenceEquals(item, selectedItem)) item.IsSelected = false;
        if (Navigation.SettingsItem is NavigationViewItem { IsSelected: true } settings && !ReferenceEquals(settings, selectedItem))
            settings.IsSelected = false;
        if (!selectedItem.IsSelected) selectedItem.IsSelected = true;
    }

    private void SelectionAnimationsChanged(global::Windows.UI.ViewManagement.UISettings sender, object args) =>
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_closed || _uiSettings.AnimationsEnabled) return;
            DismissConnectorPreview();
            _tabMotion.Stop();
            _sidebarMotion.Stop();
        });

    private void SidebarItem_ViewportChanged(FrameworkElement sender, EffectiveViewportChangedEventArgs args)
    {
        if (ReferenceEquals(sender, Navigation.SelectedItem)) PositionSidebarPill(args.EffectiveViewport);
    }

    // A single pill can cross intervening rows. Per-item indicators are clipped
    // at each container's edges. Follow the selected row through scroll and reflow.
    private void PositionSidebarPill(global::Windows.Foundation.Rect? viewport = null, bool selectionChanged = false)
    {
        if (Navigation.SelectedItem is not NavigationViewItem { IsLoaded: true, ActualHeight: > 0 } item ||
            (Navigation.DisplayMode == NavigationViewDisplayMode.Minimal && !Navigation.IsPaneOpen) ||
            (viewport is { } clip && (clip.Width <= 0 || clip.Top > item.ActualHeight / 2 || clip.Bottom < item.ActualHeight / 2)))
        {
            _sidebarMotion.Stop();
            SidebarPill.Visibility = Visibility.Collapsed;
            return;
        }
        var origin = item.TransformToVisual(Navigation).TransformPoint(new(0, item.ActualHeight / 2));
        var top = origin.Y - SidebarPill.Height / 2;
        if (selectionChanged)
            _sidebarMotion.MoveFrom(SidebarPill.Margin.Top - top,
                SidebarPill.Visibility == Visibility.Visible && _uiSettings.AnimationsEnabled);
        else if (Math.Abs(SidebarPill.Margin.Top - top) > 0.5)
            _sidebarMotion.Stop();
        SidebarPill.Margin = new Thickness(origin.X + 4, top, 0, 0);
        SidebarPill.Visibility = Visibility.Visible;
    }

    private string PageDescriptionForRoute() => _currentPage switch
    {
        "overview" => "Your files, folders, and cloud activity at a glance.",
        "activity" => "",
        "backup" => "",
        "files" => "",
        "web" => _workspaceView is { Depth: > 0 } ? "" : "Manage your workspace, storage locations and browser access.",
        "services" => "",
        "settings" => _settingsRoute switch
        {
            "b2-transfer" => "Add an application key to use this account for cloud transfers.",
            "account" => "Connect your Backblaze B2 bucket and manage its connection.",
            var provider when provider.StartsWith("provider-", StringComparison.Ordinal) => "Manage the accounts you use for transfers and folder backups.",
            "onedrive" => "Manage the accounts you use for transfers and folder backups.",
            "sync" => "Choose how files are stored and what stays out of your backup.",
            "network" => "Balance transfer speed, bandwidth, and battery life.",
            "appearance" => "Choose a look that feels at home on your desktop.",
            "general" => "Keep CloudInlet ready when you sign in to Windows.",
            "notifications" => "Stay informed about the things that matter to you.",
            "about" => "Keep CloudInlet up to date and find app information.",
            _ => "Make CloudInlet work the way you do."
        },
        _ => ""
    };

    private void HomeHero_Entered(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs args) => HomeArt.Play();

    private async void HomeShare_Click(object sender, RoutedEventArgs args)
    {
        if (_viewModel.Preview is null) await ShowExplorerShareAsync([]);
    }

    private void UpdateFluentLayout()
    {
        if (HomeQuickActions is null || _viewModel is null) return;
        var scale = Math.Max(1, _uiSettings.TextScaleFactor);
        ArrangeThemeChoices(ThemeChoiceGrid.ActualWidth);
        var homeWidth = OverviewContent.Width - OverviewContent.Padding.Left - OverviewContent.Padding.Right;
        if (double.IsFinite(homeWidth) && homeWidth > 0)
        {
            ArrangeTiles(HomeQuickActions, homeWidth >= 824 * scale ? 4 : homeWidth >= 414 * scale ? 2 : 1);
            ArrangeTiles(HomeMetrics, homeWidth >= 474 * scale ? 3 : 1);
            var art = homeWidth >= 664 * scale && !new global::Windows.UI.ViewManagement.AccessibilitySettings().HighContrast;
            HomeArt.Visibility = HomeTint.Visibility = art ? Visibility.Visible : Visibility.Collapsed;
            HomeArt.Width = homeWidth >= 820 * scale ? 242 : 175;
            HomeHeroLayout.ColumnSpacing = art ? 16 : 0;
            HomeHeroLayout.Padding = new Thickness(homeWidth < 520 ? 16 : 22, 18, 16, 18);
        }
        HomeShare.IsEnabled = !_busy;
        WebPage.IsEnabled = !_busy && _viewModel.Preview is null;
        ServicesPage.IsEnabled = !_busy && _viewModel.Preview is null;

        NavigationStatusCard.Visibility = Navigation.IsPaneOpen && Navigation.DisplayMode == NavigationViewDisplayMode.Expanded && _viewModel.IsConfigured
            ? Visibility.Visible : Visibility.Collapsed;
        if (RootGrid.ActualWidth > 0)
        {
            // Reserve space for navigation, the app title, caption buttons and
            // a draggable gap without reducing the search to a clipped label.
            NavigationSearch.Width = Math.Clamp(RootGrid.ActualWidth - 420, 240, 520);
            NavigationSearch.Visibility = RootGrid.ActualWidth >= 600 ? Visibility.Visible : Visibility.Collapsed;
        }

        ReflowPageTitleRow();
    }

    private void PageTitleRow_SizeChanged(object sender, SizeChangedEventArgs args) => ReflowPageTitleRow();

    private void ReflowPageTitleRow()
    {
        if (PageTitleRow.ActualWidth <= 0) return;
        var backup = AddBackupAction.Visibility == Visibility.Visible;
        var action = backup ? AddBackupAction : BrowseConnectors?.Visibility == Visibility.Visible ? BrowseConnectors : MountDriveButton?.Visibility == Visibility.Visible ? MountDriveButton : CloudTransferAction;
        var unconstrained = new global::Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity);
        PageTitle.Measure(unconstrained);
        var width = PageTitleRow.ActualWidth;
        var titleWidth = PageTitle.DesiredSize.Width;
        double actionWidth = 0;
        if (action.Visibility == Visibility.Visible)
        {
            action.Measure(unconstrained);
            actionWidth = action.DesiredSize.Width + PageTitleRow.ColumnSpacing;
        }
        var stack = width < titleWidth + actionWidth && actionWidth > 0;
        var sections = FileSections;
        var hasSections = sections.Visibility == Visibility.Visible;
        if (hasSections)
        {
            // Reserve the drive action on all views so switching never shifts the tabs.
            var scale = Math.Max(1, _uiSettings.TextScaleFactor);
            sections.Width = Math.Min(width, Math.Ceiling(292 * scale));
            var below = width < titleWidth + sections.Width + 2 * PageTitleRow.ColumnSpacing +
                Math.Max(130 * scale, action.DesiredSize.Width);
            Grid.SetRow(sections, below ? stack ? 2 : 1 : 0);
            Grid.SetColumn(sections, below ? 0 : 1);
            Grid.SetColumnSpan(sections, below ? 3 : 1);
            sections.Margin = new Thickness(0, below ? 10 : 0, 0, 0);
        }
        Grid.SetColumnSpan(PageTitle, hasSections && Grid.GetRow(sections) == 0 ? 1 : 2);
        PageTitleRow.RowSpacing = stack ? 6 : 0;
        Grid.SetColumn(action, stack ? 0 : 2);
        Grid.SetColumnSpan(action, stack ? 3 : 1);
        Grid.SetRow(action, stack ? 1 : 0);
        action.HorizontalAlignment = stack ? HorizontalAlignment.Left : HorizontalAlignment.Right;
    }

    private sealed record PageCrumb(string Label, string Route, double Opacity = 1)
    {
        public override string ToString() => Label;
    }

    private string _breadcrumbRoute = "";
    private bool CanNavigateToParent => NestedService || _currentPage == "web" || (_currentPage == "settings" && _settingsRoute != "home");

    private void UpdateBreadcrumbNavigation()
    {
        if (PageBreadcrumb is null) return;
        AppTitleBar.IsBackButtonEnabled = CanNavigateToParent;
        if (NestedService)
        {
            PageBreadcrumb.Visibility = Visibility.Visible;
            var key = $"service/{_galleryOpen}/{_serviceId}/{_serviceTitle}";
            if (_breadcrumbRoute == key) return;
            _breadcrumbRoute = key;
            var trail = new List<PageCrumb> { new("Cloud services", "service:home", 0.65) };
            if (_galleryOpen) trail.Add(new("Inlet Gallery", "service:gallery", _serviceId is null ? 1 : 0.65));
            if (_serviceId is not null) trail.Add(new(_serviceTitle, CurrentRoute));
            PageBreadcrumb.ItemsSource = trail.ToArray();
            return;
        }
        if (_currentPage == "web")
        {
            var view = _workspaceView;
            PageBreadcrumb.Visibility = view is { Depth: > 0 } ? Visibility.Visible : Visibility.Collapsed;
            var labels = view?.Trail.ToArray() ?? [];
            var key = "web/" + string.Join('\n', labels);
            if (_breadcrumbRoute != key)
            {
                _breadcrumbRoute = key;
                PageBreadcrumb.ItemsSource = labels.Select((name, i) => new PageCrumb(name, $"web:{i}", i + 1 < labels.Length ? 0.65 : 1)).ToArray();
            }
            return;
        }
        PageBreadcrumb.Visibility = CanNavigateToParent ? Visibility.Visible : Visibility.Collapsed;
        if (_breadcrumbRoute == CurrentRoute) return;
        _breadcrumbRoute = CurrentRoute;
        PageBreadcrumb.ItemsSource = !CanNavigateToParent ? Array.Empty<PageCrumb>() : _settingsRoute is "account" or "onedrive" || _settingsRoute.StartsWith("provider-", StringComparison.Ordinal)
            ? new[] { new PageCrumb("Cloud services", "services", 0.65), new PageCrumb(_settingsRoute == "account" ? "Backblaze B2" : PageTitle.Text, CurrentRoute) }
            : new[] { new PageCrumb("Settings", "settings", 0.65), new PageCrumb(PageTitle.Text, CurrentRoute) };
    }

    private void PageBreadcrumb_ItemClicked(BreadcrumbBar sender, BreadcrumbBarItemClickedEventArgs args)
    {
        if (args.Item is PageCrumb crumb && crumb.Route != CurrentRoute)
        {
            if (_currentPage == "web" && crumb.Route.StartsWith("web:", StringComparison.Ordinal) && int.TryParse(crumb.Route.AsSpan(4), out var level))
                _workspaceView?.GoBackTo(level);
            else if (crumb.Route == "service:home") OpenServiceFilter(ServiceFilter.Installed);
            else if (crumb.Route == "service:gallery") { _serviceTrail.Clear(); if (_serviceId is not null) BackFromService(); }
            else if (crumb.Route == "settings") ReturnToSettingsHome();
            else RequestNavigationRoute(crumb.Route);
        }
    }

    private void NavigateToParent()
    {
        if (!CanNavigateToParent) return;
        if (NestedService) { BackFromService(); return; }
        if (_currentPage == "web")
        {
            if (_workspaceView is { Depth: > 0 } view) view.GoBackTo(view.Depth - 1);
            else RequestNavigationRoute(string.IsNullOrEmpty(_webReturnRoute) ? "overview" : _webReturnRoute);
            return;
        }
        if (_settingsRoute is "account" or "onedrive" || _settingsRoute.StartsWith("provider-", StringComparison.Ordinal)) RequestNavigationRoute("services");
        else ReturnToSettingsHome();
    }

    private void ShellBackRequested(object sender, object args) => NavigateToParent();

    private void ShellPaneToggleRequested(object sender, object args) => Navigation.IsPaneOpen = !Navigation.IsPaneOpen;
}
