using CloudInlet.Views;
using CloudInlet.Core.Connectors;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;

namespace CloudInlet;

public sealed partial class MainWindow
{
    internal async Task RunConnectorUiValidationAsync(string output)
    {
        if (!Environment.GetCommandLineArgs().Contains("--ui-smoke") ||
            Manager.Snapshot.Installed.Count != 0 || Manager.Sources.Length == 0 || Manager.Sources.Any(s => !new Uri(s.Location).IsFile))
            throw new InvalidOperationException("Connector UI validation requires fresh isolated storage and a local signed fixture catalog.");
        await InitialNavigationReady.WaitAsync(TimeSpan.FromSeconds(30));
        var theme = Environment.GetCommandLineArgs().Contains("--ui-smoke-theme=Light") ? ElementTheme.Light : ElementTheme.Dark;
        await _controller.UpdatePreferencesAsync(new() { Theme = theme.ToString() });
        async Task Until(Func<bool> condition, [System.Runtime.CompilerServices.CallerArgumentExpression(nameof(condition))] string? stage = null)
        {
            var timer = System.Diagnostics.Stopwatch.StartNew();
            while (!condition())
            {
                if (timer.Elapsed > TimeSpan.FromSeconds(15))
                {
                    // Only record the source expression. Provider messages may contain account information.
                    await File.WriteAllTextAsync(Path.Combine(output, $"timeout-{theme}.txt"), stage ?? "Unknown step");
                    throw new TimeoutException($"Connector UI did not reach {stage}. {_connectorMessage}");
                }
                await Task.Delay(40);
            }
        }
        static void Invoke(FrameworkElement element) =>
            ((IInvokeProvider)FrameworkElementAutomationPeer.CreatePeerForElement(element).GetPattern(PatternInterface.Invoke)).Invoke();
        Button? Action(DependencyObject parent, string label) => FindDescendant<Button>(parent, b => ButtonText(b) == label && b.IsEnabled);
        async Task SelectOptionAsync(string service, string option)
        {
            // Closing a modal or changing the filter can replace the service row.
            // Wait for a live flyout anchored to the current row before invoking an action once.
            MenuFlyoutItem? command = null;
            var nextOpen = DateTime.MinValue;
            await Until(() =>
            {
                if (_connectorBusy || _activeDialog is not null) return false;
                var more = FindDescendant<Button>(AvailableServiceRows, b =>
                    AutomationProperties.GetName(b) == "More options for " + service);
                if (more is not { IsLoaded: true, IsEnabled: true, ActualWidth: > 0, Flyout: MenuFlyout menu }) return false;
                if (!menu.IsOpen && DateTime.UtcNow >= nextOpen)
                {
                    more.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = false });
                    menu.ShowAt(more);
                    nextOpen = DateTime.UtcNow.AddMilliseconds(500);
                }
                command = menu.Items.OfType<MenuFlyoutItem>().SingleOrDefault(item => item.Text == option);
                return menu.IsOpen && command is { IsLoaded: true, IsEnabled: true };
            }, "Open " + service + " menu for " + option);
            Invoke(command!);
        }
        async Task CheckPickerAsync(string side, bool hasB2)
        {
            var dialog = new CloudTransferDialog(_controller, PickerOwner) { XamlRoot = RootGrid.XamlRoot };
            var open = dialog.ShowAsync();
            try
            {
                await Until(() => Action(dialog, "Choose " + side) is not null);
                Invoke(Action(dialog, "Choose " + side)!);
                bool Has(string service) => FindDescendant<Button>(dialog, b =>
                    AutomationProperties.GetName(b).Contains(": " + service + ".", StringComparison.Ordinal)) is not null;
                await Until(() => Has("This PC"));
                if (Has("Backblaze B2") != hasB2 || Has("OneDrive"))
                    throw new InvalidOperationException($"The {side} picker listed a provider inconsistent with the installed packs.");
                if (hasB2 && FindDescendant<Button>(dialog, b => AutomationProperties.GetName(b).EndsWith("Backblaze B2. Not connected", StringComparison.Ordinal)) is null)
                    throw new InvalidOperationException("An installed B2 connector without an account must offer connection.");
            }
            finally { dialog.Hide(); await open; }
        }
        RequestNavigationRoute("overview");
        await Until(() => RootGrid.ActualTheme == theme);
        if (WelcomePanel.Visibility != Visibility.Visible || Action(WelcomePanel, "Open Cloud services") is null)
            throw new InvalidOperationException("Home must offer one provider-neutral way to get started.");
        Invoke(Action(WelcomePanel, "Open Cloud services")!);
        await Until(() => ConnectorWelcome.Visibility == Visibility.Visible && BrowseFirstConnector.ActualWidth > 0);
        if (ConnectorList.Visibility == Visibility.Visible) throw new InvalidOperationException("The empty library exposed catalog rows.");
        await Task.Delay(350); // Let WinUI decode the shell and welcome artwork on the first frame.
        await UiSmokeCapture.SaveAsync(RootGrid, Path.Combine(output, "empty-services.png"));
        Invoke(BrowseFirstConnector);
        await Until(() => !_connectorBusy && Action(ConnectorRows, "Install") is not null);
        AssertNavigationPresentation("services");
        bool ShowsCatalogArtwork(CloudServiceRow row) => FindDescendant<ImageIcon>(row, i => i.Source is Microsoft.UI.Xaml.Media.Imaging.BitmapImage { PixelWidth: > 0 }) is not null;
        var brandedIds = Manager.Offers.Where(o => o.Manifest.LogoPng is not null).Select(o => o.Manifest.Id).ToHashSet();
        bool LogosMatch(Panel rows) => rows.Children.OfType<CloudServiceRow>().All(row => ShowsCatalogArtwork(row) == brandedIds.Contains((string)row.Tag));
        await Until(() => LogosMatch(ConnectorRows));
        await UiSmokeCapture.SaveAsync(RootGrid, Path.Combine(output, "available-services.png"));
        async Task ChangeView(RadioButton choice, ConnectorLayout layout, string file)
        {
            choice.IsChecked = true;
            await Until(() => AvailableServiceRows.Layout == layout && ConnectorRows.Layout == layout && !_connectorBusy);
            await Task.Delay(350);
            RootGrid.UpdateLayout();
            foreach (var shelf in new[] { AvailableServiceRows, ConnectorRows })
                foreach (var row in shelf.Children.OfType<CloudServiceRow>())
                {
                    var bounds = row.TransformToVisual(shelf).TransformBounds(new(0, 0, row.ActualWidth, row.ActualHeight));
                    if (bounds.Width < 1 || bounds.Right > shelf.ActualWidth + 1 || bounds.Bottom > shelf.ActualHeight + 1)
                        throw new InvalidOperationException("A connector card overflows the current layout.");
                }
            await UiSmokeCapture.SaveAsync(RootGrid, Path.Combine(output, file + ".png"));
            var target = AvailableServiceRows.Children.Concat(ConnectorRows.Children).OfType<CloudServiceRow>()
                .First(r => (string)r.Tag == "b2");
            var requestPreview = target.RequestPreview ?? throw new InvalidOperationException("The connector has no preview.");
            // Keep the physical cursor from replacing a scripted dwell as the window resizes.
            ConnectorList.IsHitTestVisible = ConnectorPreviewLayer.IsHitTestVisible = false;
            var targetBounds = target.TransformToVisual(ServicesPage).TransformBounds(new(0, 0, target.ActualWidth, target.ActualHeight));
            if (targetBounds.Top < 0 || targetBounds.Bottom > ServicesPage.ViewportHeight)
            {
                target.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = false });
                await Task.Delay(300);
            }
            if (file == "gallery-grid")
            {
                var pending = requestPreview();
                LeaveConnectorPreview();
                await pending;
                if (ConnectorPreviewLayer.Children.Count != 0) throw new InvalidOperationException("A cancelled hover opened late.");
                pending = requestPreview();
                await Until(() => _preview is not null);
                if (_preview!.IsOpen || _preview.Frame.Opacity != 0)
                    throw new InvalidOperationException("An incomplete dwell exposed a preview.");
                DismissConnectorPreview();
                await pending;
                if (ConnectorPreviewLayer.Children.Count != 0) throw new InvalidOperationException("A dismissed preview opened late.");
            }
            await requestPreview();
            if (_uiSettings.AnimationsEnabled && file is "gallery-grid" or "gallery-cards" or "gallery-list")
            {
                // Change direction twice before either endpoint. Neither the close callback
                // nor a pending neighbour may remove the frame that the pointer returned to.
                var expanding = _preview ?? throw new InvalidOperationException("Missing opening preview for " + file);
                await Task.Delay(54);
                await UiSmokeCapture.SaveAsync(RootGrid, Path.Combine(output, file + "-opening.png"));
                LeaveConnectorPreview();
                if (_departingPreview != expanding || expanding.IsOpen)
                    throw new InvalidOperationException("Pointer exit discarded the active transition.");
                await Task.Delay(45);
                await requestPreview();
                if (_preview != expanding || !expanding.IsOpen || _departingPreview is not null)
                    throw new InvalidOperationException("Re-entry restarted the dwell instead of reversing the exit.");
            }
            await Task.Delay(330);
            if (ConnectorPreviewLayer.Children.SingleOrDefault() is not Border frame || !frame.IsLoaded ||
                FindDescendant<Button>(frame, b => AutomationProperties.GetName(b) == "View Backblaze B2 details") is null)
            {
                await File.WriteAllTextAsync(Path.Combine(output, "preview-failure.txt"),
                    $"{file}: children={ConnectorPreviewLayer.Children.Count}, active={_previewSource == target}, loaded={target.IsLoaded}, busy={_connectorBusy}, viewport={ServicesPage.ViewportHeight}");
                throw new InvalidOperationException("Missing preview for " + file);
            }
            var expanded = frame.TransformToVisual(ServicesPage).TransformBounds(new(0, 0, frame.ActualWidth, frame.ActualHeight));
            if (expanded.Left < 0 || expanded.Right > ServicesPage.ActualWidth || expanded.Top < 0 || expanded.Bottom > ServicesPage.ActualHeight)
                throw new InvalidOperationException("The preview extends outside the viewport for " + file);
            await UiSmokeCapture.SaveAsync(RootGrid, Path.Combine(output, file + "-hover.png"));
            if (file == "gallery-grid")
            {
                var neighbour = AvailableServiceRows.Children.Concat(ConnectorRows.Children).OfType<CloudServiceRow>()
                    .FirstOrDefault(r => r != target);
                if (neighbour?.RequestPreview is { } next && _uiSettings.AnimationsEnabled)
                {
                    var pending = next();
                    if (_departingPreview?.Frame != frame) throw new InvalidOperationException("Switching tiles cut off the exit.");
                    await Task.Delay(74);
                    await UiSmokeCapture.SaveAsync(RootGrid, Path.Combine(output, file + "-closing.png"));
                    LeaveConnectorPreview();
                    await pending;
                }
                else LeaveConnectorPreview();
                await Until(() => _departingPreview is null && ConnectorPreviewLayer.Children.Count == 0);
            }
            else if (file != "gallery-wide")
            {
                LeaveConnectorPreview();
                await Until(() => _departingPreview is null && ConnectorPreviewLayer.Children.Count == 0);
            }
            ConnectorList.IsHitTestVisible = ConnectorPreviewLayer.IsHitTestVisible = true;
            if (file == "gallery-wide")
            {
                Invoke(Action(frame, "Install")!);
                await Until(() => _activeDialog is ConnectorInstallDialog);
                _activeDialog!.Hide();
                await Until(() => !_connectorBusy && _activeDialog is null);
                if (Manager.Snapshot.Installed.Count > 0) throw new InvalidOperationException("Dismissed review installed a package.");
            }
            if (ConnectorPreviewLayer.Children.Count > 0) throw new InvalidOperationException("The preview did not dismiss.");
        }
        await ChangeView(GridViewChoice, ConnectorLayout.Grid, "gallery-grid");
        await ChangeView(ListViewChoice, ConnectorLayout.List, "gallery-list");
        await ChangeView(CardsViewChoice, ConnectorLayout.Cards, "gallery-cards");
        var originalSize = AppWindow.Size;
        AppWindow.Resize(new(580, 720));
        await ChangeView(GridViewChoice, ConnectorLayout.Grid, "gallery-narrow");
        AppWindow.Resize(originalSize);
        await ChangeView(CardsViewChoice, ConnectorLayout.Cards, "gallery-wide");
        if (Manager.Offers.Select(o => o.Manifest.Id).Distinct().Count() > ServicesPerPage)
        {
            if (ConnectorRows.Children.Count != ServicesPerPage || !NextConnectorPage.IsEnabled)
                throw new InvalidOperationException("Cloud services must limit the number of visible rows.");
            Invoke(NextConnectorPage);
            await Until(() => _servicesPage == 1 && PreviousConnectorPage.IsEnabled);
            var idOnSecondPage = (string)((CloudServiceRow)ConnectorRows.Children[0]).Tag;
            ConnectorSearch.Text = idOnSecondPage;
            await Until(() => _servicesPage == 0 && ConnectorRows.Children.Count == 1 && (string)((CloudServiceRow)ConnectorRows.Children[0]).Tag == idOnSecondPage);
            ConnectorSearch.Text = "";
        }
        if (Manager.Offers.Any(o => o.Manifest.Id == "fixture.dependent"))
        {
            OpenConnectorDetail("fixture.dependent");
            await Until(() => FindDescendant<HyperlinkButton>(ServiceDetail, b => AutomationProperties.GetName(b) == "View Shared Storage Library details") is { IsLoaded: true });
            await Task.Delay(220);
            await UiSmokeCapture.SaveAsync(RootGrid, Path.Combine(output, "dependencies.png"));
            Invoke(FindDescendant<HyperlinkButton>(ServiceDetail, b => AutomationProperties.GetName(b) == "View Shared Storage Library details")!);
            await Until(() => _serviceId == "fixture.shared" && Action(ServiceDetail, "Install") is { IsLoaded: true });
            if (FindDescendant<TextBlock>(ServiceDetail, t => t.Text == "Used by") is not null)
                throw new InvalidOperationException("The detail page must only show forward dependencies.");
            NavigateToParent();
            await Until(() => _serviceId == "fixture.dependent" && Action(ServiceDetail, "Install") is { IsLoaded: true });
            Invoke(Action(ServiceDetail, "Install")!);
            await Until(() => _activeDialog is ConnectorInstallDialog dialog && Action(dialog, "Install") is not null);
            var review = (ConnectorInstallDialog)_activeDialog!;
            if (!review.SelectedPlan.Ordered.Select(o => o.Manifest.Id).SequenceEqual(new[] { "fixture.shared", "fixture.dependent" }))
                throw new InvalidOperationException("Connector review must include only required packages, dependencies first.");
            await Task.Delay(280);
            await UiSmokeCapture.SaveAsync(review, Path.Combine(output, "review-dependencies.png"));
            Invoke(Action(review, "Install")!);
            await Until(() => !_connectorBusy && Manager.Snapshot.Installed.Count == 2 && Manager.Issue("fixture.dependent") is null);
            await Until(() => Action(ServiceDetail, "Connect account") is { IsLoaded: true });
            Invoke(Action(ServiceDetail, "Connect account")!);
            await Until(() => CurrentRoute == "settings/provider-fixture.dependent" && Action(TransferAccountDetail, "Connect account") is { IsLoaded: true });
            await Task.Delay(280);
            await UiSmokeCapture.SaveAsync(RootGrid, Path.Combine(output, "connect-account.png"));
            _controller.ChangeConnector("fixture.dependent", "uninstall");
            _controller.ChangeConnector("fixture.shared", "uninstall");
            OpenServiceFilter(ServiceFilter.All);
            await Until(() => !_connectorBusy && Action(ConnectorRows, "Install") is not null);
        }
        const string remote = "https://example.com/catalog.json";
        var verification = ConnectorPresentation.Verification(new string('0', 64), remote);
        var field = (Grid)((StackPanel)verification.Content).Children[1];
        if (((StackPanel)field.Children[0]).Children[1] is not HyperlinkButton { NavigateUri.AbsoluteUri: remote } ||
            field.Children[1] is not Button copy || AutomationProperties.GetName(copy) != "Copy Catalog")
            throw new InvalidOperationException("The catalog must support both opening and copying.");
        await CheckPickerAsync("source", false);
        await CheckPickerAsync("destination", false);
        if (InstalledServicesSection.Visibility != Visibility.Collapsed ||
            Navigation.MenuItems.OfType<NavigationViewItem>().Any(i => i.Tag as string == "connectors"))
            throw new InvalidOperationException("A fresh profile should have one Cloud services page and no available providers.");
        ConnectorSearch.Text = "Backblaze";
        await Until(() => ConnectorRows.Children.Count == 1 && Action(ConnectorRows, "Install") is not null);
        await UiSmokeCapture.SaveAsync(RootGrid, Path.Combine(output, "catalog.png"));
        Invoke(FindDescendant<Button>(ConnectorRows, b => AutomationProperties.GetName(b) == "View Backblaze B2 details")!);
        await Until(() => ServiceDetail.Visibility == Visibility.Visible && Action(ServiceDetail, "Install") is not null);
        await Task.Delay(300);
        await UiSmokeCapture.SaveAsync(RootGrid, Path.Combine(output, "gallery-details.png"));
        void CheckHover(DependencyObject? source, string? expected)
        {
            if (source is null)
            {
                File.WriteAllText(Path.Combine(output, "hover-error.txt"), $"Missing hover surface for {expected}");
                throw new InvalidOperationException("Missing hover surface for " + expected);
            }
            var icon = FluentIconMotion.ValidateHover(RootGrid, source);
            if ((icon is null ? null : FluentIcons.KindOf(icon)) != expected)
            {
                File.WriteAllText(Path.Combine(output, "hover-error.txt"), $"Expected {expected} for {source.GetType().Name}, got {icon?.Tag}");
                throw new InvalidOperationException("Wrong connector motion target for " + expected);
            }
            FluentIconMotion.ValidateHover(RootGrid, null);
        }
        foreach (var (label, kind) in new[] { ("Files and backup", "folder"), ("Folder backup · Files On-Demand · Browse", "folder"),
                    ("Transfers", "sync"), ("Accounts and web", "globe"), ("Deletion", "delete"),
                    ("Dependencies", "link"), ("No other connectors", "link"), ("Connector information", "info"),
                    ("Windows  ·", "desktop"), ("License", "document") })
            CheckHover(FindDescendant<TextBlock>(ServiceDetail, t => t.Text.StartsWith(label, StringComparison.Ordinal)), kind);
        var changes = FindDescendant<TextBlock>(ServiceDetail, t => t.Text == "What’s new");
        if (changes is not null)
        {
            CheckHover(changes, "history");
            var notes = (StackPanel)((FrameworkElement)((FrameworkElement)changes.Parent).Parent).Parent;
            CheckHover(notes, null);
            foreach (var point in notes.Children.OfType<Grid>())
            {
                CheckHover(point.Children[0], "history");
                CheckHover(point.Children[1], "history");
                CheckHover(point, null);
            }
        }
        Invoke(Action(ServiceDetail, "Install")!);
        await Until(() => _activeDialog is { } dialog && Action(dialog, "Install") is not null);
        await Task.Delay(300);
        await UiSmokeCapture.SaveAsync(_activeDialog!, Path.Combine(output, "publisher-review.png"));
        if (FindDescendant<TextBlock>(_activeDialog!, t => t.Text.StartsWith("file://", StringComparison.OrdinalIgnoreCase)) is not null)
            throw new InvalidOperationException("The package dialog exposed an internal URI.");
        Invoke(Action(_activeDialog!, "Install")!);
        await Until(() => !_connectorBusy && Manager.Snapshot.Installed.ContainsKey("b2"));
        OpenServiceFilter(ServiceFilter.Installed);
        await Until(() => AvailableServiceRows.Children.Count == 1 && Action(AvailableServiceRows, "Connect account") is not null);
        await CheckPickerAsync("source", true);
        await CheckPickerAsync("destination", true);
        await SelectOptionAsync("Backblaze B2", "Connector details");
        await Until(() => ServiceDetail.Visibility == Visibility.Visible &&
            FindDescendant<Expander>(ServiceDetail, _ => true) is not null);
        await Task.Delay(300);
        await UiSmokeCapture.SaveAsync(RootGrid, Path.Combine(output, "installed-details.png"));
        var proof = FindDescendant<Expander>(ServiceDetail, _ => true)!;
        proof.IsExpanded = true;
        await Until(() => FindDescendant<TextBlock>(ServiceDetail, t => t.Text == "Publisher fingerprint") is { IsLoaded: true });
        proof.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = false });
        await Task.Delay(350);
        await UiSmokeCapture.SaveAsync(RootGrid, Path.Combine(output, "verification.png"));
        NavigateToParent();
        await Until(() => !_connectorBusy && ServiceDetail.Visibility == Visibility.Collapsed);
        await SelectOptionAsync("Backblaze B2", "Repair");
        await Until(() => _activeDialog is ConnectorInstallDialog repair && Action(repair, "Repair") is not null);
        await Task.Delay(300);
        await UiSmokeCapture.SaveAsync(_activeDialog!, Path.Combine(output, "repair-review.png"));
        Invoke(Action(_activeDialog!, "Repair")!);
        await Until(() => !_connectorBusy && _activeDialog is null && Manager.Issue("b2") is null);
        await SelectOptionAsync("Backblaze B2", "Disable");
        await Until(() => !_connectorBusy && !Manager.Snapshot.Installed["b2"].Enabled);
        RequestNavigationRoute("settings/about");
        await Until(() => ManageUpdateConnectors.ActualWidth > 0);
        if (FindDescendant<TextBlock>(ConnectorUpdatesPanel, t => t.Text.Contains("Backblaze B2")) is not null)
            throw new InvalidOperationException("The update overview must not enumerate installed providers.");
        Invoke(ManageUpdateConnectors);
        await Until(() => ActiveServiceFilter == ServiceFilter.Installed && Action(AvailableServiceRows, "Enable") is not null);
        Invoke(Action(AvailableServiceRows, "Enable")!);
        await Until(() => _activeDialog is ConnectorInstallDialog enable && Action(enable, "Enable") is not null);
        await Task.Delay(240);
        await UiSmokeCapture.SaveAsync(_activeDialog!, Path.Combine(output, "enable-review.png"));
        Invoke(Action(_activeDialog!, "Cancel")!);
        await Until(() => !_connectorBusy && _activeDialog is null);
        await SelectOptionAsync("Backblaze B2", "Uninstall");
        await Until(() => _activeDialog is { } dialog && Action(dialog, "Uninstall") is not null);
        await Task.Delay(240);
        await UiSmokeCapture.SaveAsync(_activeDialog!, Path.Combine(output, "uninstall-review.png"));
        Invoke(Action(_activeDialog!, "Uninstall")!);
        await Until(() => !_connectorBusy && Manager.Snapshot.Installed.Count == 0 && ConnectorWelcome.ActualWidth > 0);
        if (ConnectorWelcome.Visibility != Visibility.Visible || ConnectorList.Visibility == Visibility.Visible)
            throw new InvalidOperationException("Removing the last connector must restore the gallery invitation.");

        var previous = Manager.Offers.Where(o => o.Manifest.Id is "b2" or "onedrive").GroupBy(o => o.Manifest.Id)
            .Where(group => group.Select(o => o.Manifest.Version).Distinct().Count() > 1)
            .Select(group => group.MinBy(o => ConnectorFormat.VersionOf(o.Manifest.Version))!).ToArray();
        if (previous.Length > 0)
        {
            await Manager.InstallAsync(new ConnectorPlan(previous, []), ConnectorToken);
            OpenServiceFilter(ServiceFilter.Installed);
            await Until(() => ReviewConnectorUpdates.Visibility == Visibility.Visible && ReviewConnectorUpdates.ActualWidth > 40 && CheckConnectorUpdates.ActualWidth > 40);
            ConnectorUpdatesPanel.StartBringIntoView();
            await Task.Delay(250);
            await Until(() => ConnectorUpdatesPanel.ActualTheme == theme);
            await UiSmokeCapture.SaveAsync(RootGrid, Path.Combine(output, "available-connector-updates.png"));
            Invoke(ReviewConnectorUpdates);
            await Until(() => ActiveServiceFilter == ServiceFilter.Updates && AvailableServiceRows.Children.Count == previous.Length && Action(AvailableServiceRows, "Update") is not null);
            await UiSmokeCapture.SaveAsync(RootGrid, Path.Combine(output, "review-connector-updates.png"));
            Invoke(previous.Length > 1 ? UpdateAllConnectors : Action(AvailableServiceRows, "Update")!);
            await Until(() => _activeDialog is { } dialog && Action(dialog, "Update") is not null);
            Invoke(Action(_activeDialog!, "Update")!);
            await Until(() => !_connectorBusy && _controller.AvailableConnectorUpdates(false).Length == 0);
            if (previous.Any(o => Manager.Snapshot.Installed[o.Manifest.Id].Current.Manifest.Version == o.Manifest.Version))
                throw new InvalidOperationException("The reviewed connector updates did not install.");
            foreach (var old in previous) _controller.ChangeConnector(old.Manifest.Id, "uninstall");
        }

        var bothMissing = new CloudTransferDraft(new("onedrive", null, null), new("b2", null, null), 0, 0, []);
        var transfer = new CloudTransferDialog(_controller, PickerOwner, draft: bothMissing) { XamlRoot = RootGrid.XamlRoot };
        var choosing = transfer.ShowAsync();
        try
        {
            await Until(() => Action(transfer, "Install required connectors") is not null);
            if (transfer.IsPrimaryButtonEnabled) throw new InvalidOperationException("A transfer with missing endpoints must remain paused.");
            Invoke(Action(transfer, "Install required connectors")!);
            await choosing.AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally { transfer.Hide(); await choosing; }
        var saved = transfer.CaptureDraft();
        if (transfer.RequestedConnectionProvider is null || saved.Source?.Provider != "onedrive" || saved.Destination?.Provider != "b2")
            throw new InvalidOperationException("The transfer must retain both endpoints while requesting the installation plan.");
        var recovery = InstallRequiredAsync(saved.Source.Provider, saved.Destination.Provider);
        await Until(() => _activeDialog is { } dialog && Action(dialog, "Install") is not null &&
            FindDescendant<TextBlock>(dialog, t => t.Text.StartsWith("Backblaze B2 1.")) is not null &&
            FindDescendant<TextBlock>(dialog, t => t.Text.StartsWith("OneDrive 1.")) is not null);
        await UiSmokeCapture.SaveAsync(_activeDialog!, Path.Combine(output, "required-connectors.png"));
        Invoke(Action(_activeDialog!, "Install")!);
        if (!await recovery || Manager.Issue("b2") is not null || Manager.Issue("onedrive") is not null)
            throw new InvalidOperationException("The reviewed plan must make both transfer connectors available.");
        OpenServiceFilter(ServiceFilter.Installed);
        await Until(() => AvailableServiceRows.Children.Count == 2 && DiscoverServicesSection.Visibility == Visibility.Collapsed);
        await Until(() => LogosMatch(AvailableServiceRows) && !_connectorBusy && CheckConnectorUpdates.IsEnabled);
        await Task.Delay(300);
        await UiSmokeCapture.SaveAsync(RootGrid, Path.Combine(output, "installed-services.png"));
        await ChangeView(GridViewChoice, ConnectorLayout.Grid, "installed-grid");
        if (_controller.LoadServiceViews() is not { Installed: "Grid", Gallery: "Cards" })
            throw new InvalidOperationException("The two connector layouts were not saved independently.");
        await ChangeView(CardsViewChoice, ConnectorLayout.Cards, "installed-cards");
        await ChangeView(ListViewChoice, ConnectorLayout.List, "installed-list");
        OpenServiceFilter(ServiceFilter.Installed);
        await Until(() => ConnectorUpdateTitle.Text == "Your connectors are up to date" && ReviewConnectorUpdates.Visibility == Visibility.Collapsed && CheckConnectorUpdates.ActualWidth > 40);
        ConnectorUpdatesPanel.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = false });
        await Until(() => ConnectorUpdateOptions.IsLoaded && ConnectorUpdateOptions.ActualWidth > 20);
        var bannerHeight = ConnectorUpdatesPanel.ActualHeight;
        ConnectorUpdateOptions.Flyout.ShowAt(ConnectorUpdateOptions);
        await Until(() => AutoConnectorUpdates.IsLoaded && AutoConnectorUpdates.ActualWidth > 40);
        await Task.Delay(300);
        if (Math.Abs(ConnectorUpdatesPanel.ActualHeight - bannerHeight) > 1)
            throw new InvalidOperationException("Update options moved the installed connectors.");
        await UiSmokeCapture.SaveAsync(ConnectorUpdateSettings, Path.Combine(output, "automatic-updates.png"));
        bool automatic = Manager.Snapshot.Automatic;
        AutoConnectorUpdates.IsOn = !automatic;
        await Until(() => Manager.Snapshot.Automatic != automatic);
        AutoConnectorUpdates.IsOn = automatic;
        await Until(() => Manager.Snapshot.Automatic == automatic);
        ConnectorUpdateOptions.Flyout.Hide();
        ConnectorUpdatesPanel.StartBringIntoView();
        await Task.Delay(250);
        await UiSmokeCapture.SaveAsync(RootGrid, Path.Combine(output, "connector-updates.png"));
        if (previous.Length > 0)
        {
            var original = previous.FirstOrDefault(o => o.Manifest.Id == "onedrive") ?? previous[0];
            var provider = original.Manifest;
            _controller.ChangeConnector(provider.Id, "uninstall");
            await Manager.InstallAsync(new ConnectorPlan([original], []), ConnectorToken);
            _ = Manager.Provider(provider.Id);
            await Manager.InstallAsync(Manager.Plan([provider.Id], update: true), ConnectorToken);
            if (!Manager.NeedsRestart(provider.Id)) _controller.ChangeConnector(provider.Id, "rollback");
            await Until(() => !_connectorBusy && RestartConnectors.Visibility == Visibility.Visible &&
                Action(AvailableServiceRows, "Restart CloudInlet") is { IsLoaded: true });
            await Task.Delay(300);
            await UiSmokeCapture.SaveAsync(RootGrid, Path.Combine(output, "pending-restart.png"));
            OpenConnectorDetail(provider.Id);
            await Until(() => Action(ServiceDetail, "Restart CloudInlet") is { IsLoaded: true });
            await Task.Delay(250);
            await UiSmokeCapture.SaveAsync(RootGrid, Path.Combine(output, "restart-details.png"));
            _controller.ChangeConnector(provider.Id, "rollback");
            await Until(() => RestartConnectors.Visibility == Visibility.Collapsed && Action(ServiceDetail, "Restart CloudInlet") is null);
        }
    }
}
