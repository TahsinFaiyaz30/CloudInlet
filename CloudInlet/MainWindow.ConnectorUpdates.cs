using CloudInlet.Core.Connectors;
using CloudInlet.Views;
using Microsoft.UI.Xaml;

namespace CloudInlet;

public sealed partial class MainWindow
{
    private void RenderConnectorUpdates()
    {
        if (_settingsRoute != "about" || ConnectorUpdateTitle is null || _controller is null) return;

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
        ConnectorUpdateTitle.Text = title;
        if (FluentIcons.KindOf(ConnectorUpdateIcon) != icon)
        {
            ConnectorUpdateIcon.IconSource = FluentIcons.Source(icon);
            ConnectorUpdateIcon.Tag = icon;
        }
        ConnectorUpdateDescription.Text = installed == 0 ? "Browse cloud services to install your first connector."
            : subscribed.Length == 0 ? "Enable a catalog connector to receive updates. Local imports update by importing a newer pack."
            : $"{installed:N0} {(installed == 1 ? "connector" : "connectors")} installed";

        var notices = new List<string>();
        if (!_checkingConnectorCatalog && missing > 0)
            notices.Add(missing == 1 ? "Catalog information is missing for one connector." : $"Catalog information is missing for {missing:N0} connectors.");
        if (!_checkingConnectorCatalog && incompatible > 0)
            notices.Add(incompatible == 1 ? "One connector has a newer version that cannot be installed with this setup." :
                $"{incompatible:N0} connectors have newer versions that cannot be installed with this setup.");
        if (state.Installed.Keys.Any(Manager.NeedsRestart)) notices.Add("Restart CloudInlet to activate installed changes.");
        ConnectorUpdateFeedback.Text = string.Join(" ", notices);
        ConnectorUpdateFeedback.Visibility = notices.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        ReviewConnectorUpdates.Visibility = updates.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        ReviewConnectorUpdates.IsEnabled = !_connectorBusy;
        ConnectorUpdateActions.Visibility = subscribed.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        CheckConnectorUpdates.IsEnabled = !_connectorBusy;
        AutoConnectorUpdates.IsOn = state.Automatic;
        AutoConnectorUpdates.IsEnabled = !_connectorBusy;
        ManageUpdateConnectors.Content = installed == 0 ? "Browse cloud services" : "Manage installed connectors";
    }

    private void OpenServiceFilter(ServiceFilter filter)
    {
        _servicesPage = 0;
        ConnectorSearch.Text = "";
        ConnectorFilter.SelectedIndex = (int)filter;
        RequestNavigationRoute("services");
    }

    private void ReviewConnectorUpdates_Click(object sender, RoutedEventArgs args) => OpenServiceFilter(ServiceFilter.Updates);
    private void ManageUpdateConnectors_Click(object sender, RoutedEventArgs args) =>
        OpenServiceFilter(Manager.Snapshot.Installed.Count == 0 ? ServiceFilter.All : ServiceFilter.Installed);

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
