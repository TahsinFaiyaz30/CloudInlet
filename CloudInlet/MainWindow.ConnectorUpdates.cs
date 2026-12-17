using CloudInlet.Core.Connectors;
using CloudInlet.Views;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace CloudInlet;

public sealed partial class MainWindow
{
    private void ConnectorSummary_SizeChanged(object sender, SizeChangedEventArgs args)
    {
        if (ConnectorUpdateActions?.Parent is not Grid grid || grid.ActualWidth <= 0) return;
        // Use the natural button widths so a wrapped row never changes the breakpoint.
        var width = 0d;
        foreach (var button in ConnectorUpdateActions.Children.Where(c => c.Visibility == Visibility.Visible))
        {
            button.Measure(new(double.PositiveInfinity, double.PositiveInfinity));
            width += button.DesiredSize.Width + ConnectorUpdateActions.Spacing;
        }
        var stacked = grid.ActualWidth < 320 * Math.Max(1, _uiSettings.TextScaleFactor) + width;
        Grid.SetColumnSpan(ConnectorUpdateInfo, stacked ? 2 : 1);
        Grid.SetRow(ConnectorUpdateActions, stacked ? 1 : 0);
        Grid.SetColumn(ConnectorUpdateActions, stacked ? 0 : 1);
        Grid.SetColumnSpan(ConnectorUpdateActions, stacked ? 2 : 1);
        grid.RowSpacing = stacked && width > 0 ? 12 : 0;
    }

    private void RenderConnectorUpdates()
    {
        if (ConnectorUpdateTitle is null || _controller is null) return;

        var state = Manager.Snapshot;
        var installed = state.Installed.Count;
        var updates = _controller.AvailableConnectorUpdates(false).ToHashSet(StringComparer.Ordinal);
        var offers = Manager.Offers.ToLookup(o => (o.Manifest.Id, o.Source, o.Manifest.PublicKey));
        var subscribed = state.Installed.Values.Where(i => i.Enabled && i.Current.Source != ConnectorManager.Local).ToArray();
        int missing = 0, incompatible = 0;
        foreach (var item in subscribed)
        {
            var current = item.Current;
            var candidates = offers[(current.Manifest.Id, current.Source, current.Manifest.PublicKey)];
            if (!candidates.Any()) missing++;
            else if (!updates.Contains(current.Manifest.Id) && candidates.Any(o =>
                ConnectorFormat.VersionOf(o.Manifest.Version) > ConnectorFormat.VersionOf(current.Manifest.Version)))
                incompatible++;
        }

        var (title, icon) = (_checkingConnectorCatalog, installed, subscribed.Length, updates.Count, missing, incompatible) switch
        {
            (true, _, _, _, _, _) => ("Checking for updates…", "sync"),
            (_, 0, _, _, _, _) => ("No connectors installed", "apps"),
            (_, _, 0, _, _, _) => ("No catalog updates to check", "apps"),
            (_, _, _, 1, _, _) => ("1 connector update available", "download"),
            (_, _, _, > 1, _, _) => ($"{updates.Count:N0} connector updates available", "download"),
            (_, _, _, _, > 0, _) => ("Update information unavailable", "info"),
            (_, _, _, _, _, > 0) => ("No compatible updates available", "info"),
            _ => ("Your connectors are up to date", "checkmark")
        };
        var restart = state.Installed.Keys.Any(Manager.NeedsRestart);
        if (Manager.CatalogIncomplete && updates.Count == 0 && subscribed.Length > 0 && !_checkingConnectorCatalog)
            (title, icon) = ("Update check incomplete", "info");
        if (restart) (title, icon) = ("Restart to finish updating", "sync");
        ConnectorUpdateTitle.Text = title;
        ConnectorUpdateLink.Description = title;
        RestartConnectors.Visibility = restart ? Visibility.Visible : Visibility.Collapsed;
        RestartConnectors.IsEnabled = !_connectorBusy;
        CheckConnectorUpdates.Visibility = subscribed.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        ConnectorUpdateOptions.Visibility = CheckConnectorUpdates.Visibility;
        if (subscribed.Length == 0) ConnectorUpdateOptions.Flyout.Hide();
        if (FluentIcons.KindOf(ConnectorUpdateIcon) != icon)
        {
            ConnectorUpdateIcon.IconSource = FluentIcons.Source(icon);
            ConnectorUpdateIcon.Tag = icon;
        }
        ConnectorUpdateDescription.Text = installed == 0 ? "Browse cloud services to install your first connector."
            : subscribed.Length == 0 ? "Enable a catalog connector to receive updates. Local imports update by importing a newer pack."
            : $"{installed:N0} {(installed == 1 ? "connector" : "connectors")} installed";

        if (Manager.LastCatalogCheck is { } last && subscribed.Length > 0)
            ConnectorUpdateDescription.Text += $"  ·  Checked {last.ToLocalTime():g}";
        var notices = new List<string>();
        if (Manager.CatalogIncomplete) notices.Add("Some sources could not be checked. Try again when connected.");
        if (!_checkingConnectorCatalog && missing > 0)
            notices.Add(missing == 1 ? "Catalog information is missing for one connector." : $"Catalog information is missing for {missing:N0} connectors.");
        if (!_checkingConnectorCatalog && incompatible > 0)
            notices.Add(incompatible == 1 ? "One connector has a newer version that cannot be installed with this setup." :
                $"{incompatible:N0} connectors have newer versions that cannot be installed with this setup.");
        ConnectorUpdateFeedback.Text = string.Join(" ", notices);
        ConnectorUpdateFeedback.Visibility = notices.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        ReviewConnectorUpdates.Visibility = updates.Count > 0 && ActiveServiceFilter != ServiceFilter.Updates ? Visibility.Visible : Visibility.Collapsed;
        ReviewConnectorUpdates.IsEnabled = !_connectorBusy;
        ConnectorUpdateActions.Visibility = Visibility.Visible;
        CheckConnectorUpdates.IsEnabled = !_connectorBusy;
        var automaticStatus = state.Automatic ? "On" : "Off";
        ToolTipService.SetToolTip(ConnectorUpdateOptions, "Automatic updates · " + automaticStatus);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetItemStatus(ConnectorUpdateOptions, automaticStatus);
        AutoConnectorUpdates.IsOn = state.Automatic;
        AutoConnectorUpdates.IsEnabled = !_connectorBusy;
        ManageUpdateConnectors.Content = "Open Cloud services";
    }

    private void OpenServiceFilter(ServiceFilter filter)
    {
        _serviceTrail.Clear();
        _serviceId = null;
        _galleryOpen = filter == ServiceFilter.All;
        _servicesPage = 0;
        ConnectorSearch.Text = "";
        ConnectorFilter.SelectedIndex = _galleryOpen ? 0 : (int)filter;
        if (_currentPage != "services") RequestNavigationRoute("services");
        else
        {
            EnterConnectors();
            ServicesPage.ChangeView(null, 0, null, true);
        }
    }

    private void ReviewConnectorUpdates_Click(object sender, RoutedEventArgs args) => OpenServiceFilter(ServiceFilter.Updates);
    private void ManageUpdateConnectors_Click(object sender, RoutedEventArgs args) =>
        OpenServiceFilter(ServiceFilter.Installed);

    private void ShowGallery_Click(object sender, RoutedEventArgs args) => OpenServiceFilter(ServiceFilter.All);
    private async void RestartConnectors_Click(object sender, RoutedEventArgs args)
    {
        try { await ((App)Microsoft.UI.Xaml.Application.Current).RestartForConnectorsAsync(); }
        catch (Exception error) { ShowError(error); }
    }

    private async void AutoConnectorUpdates_Toggled(object sender, RoutedEventArgs args)
    {
        if (_controller is null || _connectorBusy) return;
        var enabled = AutoConnectorUpdates.IsOn;
        if (enabled == Manager.Snapshot.Automatic) return;
        await RunConnectorActionAsync(() => { Manager.SetAutomatic(enabled); return Task.CompletedTask; });
    }

    private async void UpdateAllConnectors_Click(object sender, RoutedEventArgs args) => await RunConnectorActionAsync(async () =>
    {
        var updates = _controller.AvailableConnectorUpdates(false);
        if (updates.Length > 0) await ReviewInstallAsync(Manager.Plan(updates, update: true), updating: true);
    });
}
