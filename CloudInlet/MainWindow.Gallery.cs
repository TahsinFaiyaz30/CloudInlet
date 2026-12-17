using CloudInlet.Application;
using CloudInlet.Core.Connectors;
using CloudInlet.Views;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace CloudInlet;

public sealed partial class MainWindow
{
    private ClientController.ServiceViews? _serviceViews;
    private bool _selectingServiceView;
    private ConnectorLayout SelectServiceView()
    {
        _serviceViews ??= _controller.LoadServiceViews();
        var saved = _galleryOpen ? _serviceViews.Gallery : _serviceViews.Installed;
        var mode = saved switch { "Grid" => ConnectorLayout.Grid, "Cards" => ConnectorLayout.Cards, _ => ConnectorLayout.List };
        var choice = mode switch { ConnectorLayout.Grid => GridViewChoice, ConnectorLayout.Cards => CardsViewChoice, _ => ListViewChoice };
        _selectingServiceView = true;
        try { choice.IsChecked = true; }
        finally { _selectingServiceView = false; }
        Grid.SetColumn(ViewIndicator, Grid.GetColumn(choice));
        ConnectorRows.Layout = AvailableServiceRows.Layout = mode;
        ConnectorRowsFrame.Style = AvailableServiceRowsFrame.Style = mode == ConnectorLayout.List
            ? (Style)Microsoft.UI.Xaml.Application.Current.Resources["CloudInletSurfaceStyle"] : null;
        return mode;
    }

    private void ConnectorView_Checked(object sender, RoutedEventArgs args)
    {
        if (_selectingServiceView || _serviceViews is null || sender is not RadioButton { Tag: string name }) return;
        _serviceViews = _galleryOpen ? _serviceViews with { Gallery = name } : _serviceViews with { Installed = name };
        try { _controller.SaveServiceViews(_serviceViews); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        { ShowWarning("Layout changed for this session", "CloudInlet could not save the view preference."); }
        RenderConnectors();
        FluentIconMotion.PlayEntrance(RootGrid, ConnectorList);
    }

    private void ConnectorToolbar_SizeChanged(object sender, SizeChangedEventArgs args)
    {
        var stack = args.NewSize.Width < 530 * Math.Max(1, _uiSettings.TextScaleFactor);
        Grid.SetColumnSpan(ConnectorSearch, stack ? 3 : 1);
        foreach (var item in new FrameworkElement[] { ConnectorFilter, ConnectorCatalogMenu })
        {
            Grid.SetRow(item, stack ? 1 : 0);
            Grid.SetColumn(item, stack ? 0 : 1);
            item.HorizontalAlignment = HorizontalAlignment.Left;
        }
        Grid.SetRow(ViewSwitcher, stack ? 1 : 0);
        ConnectorToolbar.RowSpacing = stack ? 8 : 0;
    }

    private void OpenConnectorDetail(string id)
    {
        if (_connectorBusy || _serviceId == id) return;
        if (_serviceId is null) _serviceListOffset = ServicesPage.VerticalOffset;
        else if (_serviceTrail.Contains(id))
        {
            while (_serviceTrail.Pop() != id) { }
        }
        else _serviceTrail.Push(_serviceId);
        _serviceId = id;
        RenderConnectors();
        ServicesPage.ChangeView(null, 0, null, true);
        FluentIconMotion.PlayEntrance(RootGrid, ServiceDetail);
    }

    private void BackFromService()
    {
        if (_serviceId is null) { OpenServiceFilter(ServiceFilter.Installed); return; }
        var returning = _serviceId;
        _serviceId = _serviceTrail.TryPop(out var previous) ? previous : null;
        RenderConnectors();
        ServicesPage.UpdateLayout();
        ServicesPage.ChangeView(null, _serviceId is null ? _serviceListOffset : 0, null, true);
        if (_serviceId is null)
        {
            var row = AvailableServiceRows.Children.Concat(ConnectorRows.Children).OfType<CloudServiceRow>()
                .FirstOrDefault(r => (string)r.Tag == returning);
            row?.FocusDetails();
        }
    }

    private void BuildServiceDetail(CloudServiceRow row, InstalledConnector? installed, ConnectorOffer? offer,
        ConnectorOffer? latest, ConnectorOffer? candidate, ConnectorPlan? plan)
    {
        ServiceDetail.Children.Add(row);
        if (offer is null)
        {
            ServiceDetail.Children.Add(SourceImportDialog.Text("This connector is unavailable. Refresh the catalog to check its source."));
            return;
        }
        var m = offer.Manifest;
        var release = candidate?.Manifest ?? m;
        var state = Manager.Snapshot;
        var catalog = Manager.Offers;
        var features = ConnectorPresentation.Highlights(release);
        if (release.ReleaseNotes.Length > 0)
            ServiceDetail.Children.Add(SourceImportDialog.PairedContent(SourceImportDialog.Surface(features),
                SourceImportDialog.Surface(ConnectorPresentation.WhatsNew(release)), 330));
        else ServiceDetail.Children.Add(SourceImportDialog.Surface(features));

        var requirements = new StackPanel { Spacing = 14 };
        requirements.Children.Add(ConnectorPresentation.Label("link", "Dependencies", out var dependencyIcon));
        void Requirement(FrameworkElement row)
        {
            FluentIconMotion.TrackRow(row, dependencyIcon);
            requirements.Children.Add(row);
        }
        void Link(ConnectorManifest dependency, string status)
        {
            var open = new HyperlinkButton { Content = dependency.Name, Padding = new Thickness(0, 4, 0, 4) };
            FluentIconMotion.TrackRow(open, dependencyIcon);
            AutomationProperties.SetName(open, "View " + dependency.Name + " details");
            open.Click += (_, _) => OpenConnectorDetail(dependency.Id);
            var pair = new StackPanel { Spacing = 2 };
            pair.Children.Add(open);
            pair.Children.Add(SourceImportDialog.Text(status, true));
            Requirement(ConnectorBranding.WithIcon(pair, ConnectorBranding.Icon(dependency.LogoPng, 32)));
        }
        if (release.Dependencies.All(d => d.Optional))
            Requirement(SourceImportDialog.Text("No other connectors required.", true));
        foreach (var dep in release.Dependencies)
        {
            var existing = state.Installed.GetValueOrDefault(dep.Id);
            var local = existing?.Current.Manifest;
            bool Fits(ConnectorManifest item) => item.Id == dep.Id && item.Fingerprint == dep.PublisherKey &&
                dep.Versions.Contains(item.Version) && item.CompatibilityIssue is null;
            var ready = local is not null && existing!.Enabled && Fits(local);
            var selected = plan?.Ordered.FirstOrDefault(o => o.Manifest.Id == dep.Id)?.Manifest;
            var match = selected ?? (ready ? local : catalog.Select(o => o.Manifest).Where(Fits).MaxBy(d => ConnectorFormat.VersionOf(d.Version)));
            var range = $"{dep.Versions.Min} to below {dep.Versions.Max}";
            var status = dep.Optional ? "Optional" : "Required";
            status += ready && (selected is null || selected.Version == local!.Version) ? " · Installed " + local!.Version :
                match is null ? " · Unavailable" : dep.Optional ? " · Separate install" :
                selected is null ? " · Review compatibility" :
                local?.Version == selected.Version ? " · Will be enabled" :
                local is null ? " · Will install " + selected.Version : " · Will update to " + selected.Version;
            if (match is null) Requirement(ConnectorPresentation.Line("apps", dep.Id, $"{status} · {range}"));
            else Link(match, $"{status} · {range}");
        }
        var package = new StackPanel { Spacing = 14 };
        package.Children.Add(ConnectorPresentation.Label("info", "Connector information"));
        package.Children.Add(ConnectorPresentation.Line("person", release.Publisher, ConnectorPresentation.SourceLabel(offer.Source)));
        if (installed is not null && latest is not null && latest.Manifest.Version != m.Version)
            package.Children.Add(ConnectorPresentation.Line("download", "Latest version " + latest.Manifest.Version, latest.Manifest.CompatibilityIssue));
        package.Children.Add(ConnectorPresentation.Line("desktop", "Windows  ·  " + string.Join(", ", release.Architectures),
            $"SDK {release.Sdk.Min} to below {release.Sdk.Max}"));
        package.Children.Add(ConnectorPresentation.Line("document", release.License, "License"));
        if (Uri.TryCreate(release.Documentation, UriKind.Absolute, out var documentation) &&
            documentation.Scheme == Uri.UriSchemeHttps && documentation.UserInfo.Length == 0)
        {
            var link = new HyperlinkButton { Content = "Documentation on " + documentation.Host,
                NavigateUri = documentation, Padding = new Thickness(0, 4, 0, 4) };
            ToolTipService.SetToolTip(link, documentation.AbsoluteUri);
            package.Children.Add(link);
        }
        else package.Children.Add(SourceImportDialog.Text(ConnectorPresentation.ReadableAddress(release.Documentation), true));
        ServiceDetail.Children.Add(SourceImportDialog.PairedContent(SourceImportDialog.Surface(requirements),
            SourceImportDialog.Surface(package), 330));
        var technical = ConnectorPresentation.Verification(m.Fingerprint, offer.Source, hash: offer.Hash);
        ((StackPanel)technical.Content).Children.Add(ConnectorPresentation.CopyField("Connector ID", m.Id));
        ServiceDetail.Children.Add(technical);
    }
}
