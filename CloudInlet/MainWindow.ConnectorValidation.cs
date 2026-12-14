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
        await Until(() => !_connectorBusy && Action(ConnectorRows, "Install") is not null);
        AssertNavigationPresentation("services");
        bool ShowsCatalogArtwork(CloudServiceRow row) => FindDescendant<ImageIcon>(row, i => i.Source is Microsoft.UI.Xaml.Media.Imaging.BitmapImage { PixelWidth: > 0 }) is not null;
        var brandedIds = Manager.Offers.Where(o => o.Manifest.LogoPng is not null).Select(o => o.Manifest.Id).ToHashSet();
        bool LogosMatch(Panel rows) => rows.Children.OfType<CloudServiceRow>().All(row => ShowsCatalogArtwork(row) == brandedIds.Contains((string)row.Tag));
        await Until(() => LogosMatch(ConnectorRows));
        await UiSmokeCapture.SaveAsync(RootGrid, Path.Combine(output, "available-services.png"));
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
        await CheckPickerAsync("source", false);
        await CheckPickerAsync("destination", false);
        if (InstalledServicesSection.Visibility != Visibility.Collapsed ||
            Navigation.MenuItems.OfType<NavigationViewItem>().Any(i => i.Tag as string == "connectors"))
            throw new InvalidOperationException("A fresh profile should have one Cloud services page and no available providers.");
        ConnectorSearch.Text = "Backblaze";
        await Until(() => ConnectorRows.Children.Count == 1 && Action(ConnectorRows, "Install") is not null);
        await UiSmokeCapture.SaveAsync(RootGrid, Path.Combine(output, "catalog.png"));
        Invoke(Action(ConnectorRows, "Install")!);
        await Until(() => _activeDialog is { } dialog && Action(dialog, "Install") is not null);
        await UiSmokeCapture.SaveAsync(_activeDialog!, Path.Combine(output, "publisher-review.png"));
        Invoke(Action(_activeDialog!, "Install")!);
        await Until(() => !_connectorBusy && Manager.Snapshot.Installed.ContainsKey("b2"));
        await Until(() => AvailableServiceRows.Children.Count == 1 && Action(AvailableServiceRows, "Connect account") is not null);
        await CheckPickerAsync("source", true);
        await CheckPickerAsync("destination", true);
        await SelectOptionAsync("Backblaze B2", "Connector details");
        await Until(() => _activeDialog is { } dialog && FindDescendant<TextBlock>(dialog, t => t.Text == "Publisher fingerprint") is not null);
        _activeDialog!.Hide();
        await Until(() => !_connectorBusy);
        await SelectOptionAsync("Backblaze B2", "Disable");
        await Until(() => !_connectorBusy && !Manager.Snapshot.Installed["b2"].Enabled);
        RequestNavigationRoute("settings/about");
        await Until(() => ConnectorUpdateTitle.Text == "No catalog updates to check");
        if (FindDescendant<TextBlock>(ConnectorUpdatesPanel, t => t.Text.Contains("Backblaze B2")) is not null)
            throw new InvalidOperationException("The update overview must not enumerate installed providers.");
        Invoke(ManageUpdateConnectors);
        await Until(() => ActiveServiceFilter == ServiceFilter.Installed && Action(AvailableServiceRows, "Enable") is not null);
        await SelectOptionAsync("Backblaze B2", "Uninstall");
        await Until(() => _activeDialog is { } dialog && Action(dialog, "Uninstall") is not null);
        Invoke(Action(_activeDialog!, "Uninstall")!);
        await Until(() => !_connectorBusy && Manager.Snapshot.Installed.Count == 0);

        var previous = Manager.Offers.Where(o => o.Manifest.Id is "b2" or "onedrive").GroupBy(o => o.Manifest.Id)
            .Where(group => group.Select(o => o.Manifest.Version).Distinct().Count() > 1)
            .Select(group => group.MinBy(o => ConnectorFormat.VersionOf(o.Manifest.Version))!).ToArray();
        if (previous.Length > 0)
        {
            await Manager.InstallAsync(new ConnectorPlan(previous, []), ConnectorToken);
            RequestNavigationRoute("settings/about");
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
        await Until(() => LogosMatch(AvailableServiceRows));
        await UiSmokeCapture.SaveAsync(RootGrid, Path.Combine(output, "installed-services.png"));
        RequestNavigationRoute("settings/about");
        await Until(() => ConnectorUpdateTitle.Text == "Your connectors are up to date" && ReviewConnectorUpdates.Visibility == Visibility.Collapsed && CheckConnectorUpdates.ActualWidth > 40);
        bool automatic = Manager.Snapshot.Automatic;
        AutoConnectorUpdates.IsOn = !automatic;
        await Until(() => Manager.Snapshot.Automatic != automatic);
        AutoConnectorUpdates.IsOn = automatic;
        await Until(() => Manager.Snapshot.Automatic == automatic);
        ConnectorUpdatesPanel.StartBringIntoView();
        await Task.Delay(250);
        await UiSmokeCapture.SaveAsync(RootGrid, Path.Combine(output, "connector-updates.png"));
    }
}
