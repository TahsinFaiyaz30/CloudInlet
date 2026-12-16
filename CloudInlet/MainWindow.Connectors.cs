using CloudInlet.Connectors;
using CloudInlet.Core.Connectors;
using CloudInlet.Views;
using CloudInlet.Windows;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace CloudInlet;

public sealed partial class MainWindow
{
    private bool _connectorBusy, _catalogChecked, _checkingConnectorCatalog;
    private const int ServicesPerPage = 12;
    private int _servicesPage;
    private enum ServiceFilter { Installed, Updates, All }
    private bool _galleryOpen;
    private string? _serviceId;
    private readonly Stack<string> _serviceTrail = new();
    private double _serviceListOffset;
    private string _serviceTitle = "";
    private bool NestedService => _currentPage == "services" && (_serviceId is not null || _galleryOpen);
    private ServiceFilter ActiveServiceFilter => _galleryOpen ? ServiceFilter.All : (ServiceFilter)Math.Max(0, ConnectorFilter.SelectedIndex);
    private string _connectorMessage = "";
    private ConnectorManager Manager => _controller.Connectors;
    private CancellationToken ConnectorToken => _backupUiLifetime.Token;
    private nint PickerOwner => WinRT.Interop.WindowNative.GetWindowHandle(this);

    private void OnConnectorRegistryChanged() => DispatcherQueue.TryEnqueue(() =>
    {
        if (_closed || _connectorBusy) return;
        RefreshCloudServices();
        _renderedAccountsVersion = -1;
        if (CurrentRoute == "services") RenderConnectors();
        if (_settingsRoute == "about") RenderConnectorUpdates();
        RefreshConnectorRecovery();
        Refresh();
    });

    private void OnConnectorProgress(string message) => DispatcherQueue.TryEnqueue(() =>
    {
        if (_closed) return;
        ConnectorStatus.Text = _connectorMessage = message;
        ConnectorStatus.Visibility = string.IsNullOrWhiteSpace(message) ? Visibility.Collapsed : Visibility.Visible;
        if (_settingsRoute == "about") RenderConnectorUpdates();
    });

    private void RefreshConnectorRecovery()
    {
        try { HomeConnectorRecovery.Visibility = _controller.RequiredConnectors().Length > 0 ? Visibility.Visible : Visibility.Collapsed; }
        catch (Exception e) { ShowWarning("Connector recovery", e.Message); }
    }
    private async void RequiredConnectors_Click(object sender, RoutedEventArgs args) => await InstallRequiredAsync([]);
    private async Task<bool> InstallRequiredAsync(params string[] ids)
    {
        bool ready = false;
        await RunConnectorActionAsync(async () =>
        {
            var required = _controller.RequiredConnectors(ids);
            if (required.Length == 0) { ready = true; return; }
            ready = await RecoverConnectorsAsync(required);
        });
        return ready;
    }

    private async Task<bool> RecoverConnectorsAsync(string[] ids)
    {
        ConnectorPlan plan;
        try { plan = Manager.Plan(ids); }
        catch (InvalidDataException) when (Manager.Sources.Length > 0)
        {
            await Manager.RefreshAsync(ConnectorToken);
            plan = Manager.Plan(ids);
        }
        return await ReviewInstallAsync(plan);
    }

    private void EnterConnectors()
    {
        RenderConnectors();
        if (_catalogChecked || Manager.Sources.Length == 0 || (!_galleryOpen && Manager.Snapshot.Installed.Count == 0)) return;
        _catalogChecked = true;
        _ = RunConnectorActionAsync(RefreshCatalogAsync);
    }
    private void ConnectorSearch_Changed(object sender, TextChangedEventArgs args)
        => ResetServicePage();
    private void ConnectorFilter_Changed(object sender, SelectionChangedEventArgs args)
        => ResetServicePage();
    private void ResetServicePage()
    {
        _servicesPage = 0;
        if (ConnectorSourceRows is not null && _controller is not null) RenderConnectors();
    }
    private void PreviousConnectorPage_Click(object sender, RoutedEventArgs args) { _servicesPage--; RenderConnectors(); }
    private void NextConnectorPage_Click(object sender, RoutedEventArgs args) { _servicesPage++; RenderConnectors(); }

    private Button ConnectorButton(string label, Func<Task> action)
    {
        var button = SourceImportDialog.ActionButton(label);
        button.IsEnabled = !_connectorBusy;
        button.Click += async (_, _) => await RunConnectorActionAsync(action);
        return button;
    }
    private void ServiceAction(CloudServiceRow row, string label, Func<Task> action) =>
        row.SetPrimary(label, async (_, _) => await RunConnectorActionAsync(action));

    private async Task RunConnectorActionAsync(Func<Task> action)
    {
        if (_connectorBusy || _closed) return;
        _connectorBusy = true;
        try
        {
            RenderConnectors(); RenderConnectorUpdates();
            await action();
        }
        catch (OperationCanceledException) when (ConnectorToken.IsCancellationRequested) { }
        catch (Exception e)
        { _connectorMessage = e.GetBaseException().Message; if (!_closed) ShowWarning("Connector needs attention", _connectorMessage); }
        finally
        {
            _connectorBusy = false;
            if (!_closed) { RefreshCloudServices(); RenderConnectors(); RenderConnectorUpdates(); RefreshConnectorRecovery(); Refresh(); }
        }
    }

    private async void RefreshCatalog_Click(object sender, RoutedEventArgs args) =>
        await RunConnectorActionAsync(RefreshCatalogAsync);

    private async Task RefreshCatalogAsync()
    {
        _connectorMessage = "";
        _checkingConnectorCatalog = true;
        RenderConnectorUpdates();
        try { await Manager.RefreshAsync(ConnectorToken); }
        finally { _checkingConnectorCatalog = false; }
    }

    private async void ImportConnectorPackages_Click(object sender, RoutedEventArgs args) =>
        await RunConnectorActionAsync(ImportConnectorsAsync);

    private async void AddConnectorSource_Click(object sender, RoutedEventArgs args) =>
        await RunConnectorActionAsync(AddConnectorSourceAsync);

    private void RenderConnectors()
    {
        DismissConnectorPreview();
        AvailableServiceRows.Children.Clear();
        ConnectorRows.Children.Clear();
        ConnectorSourceRows.Children.Clear();
        ConnectorStatus.Text = _connectorMessage;
        ConnectorStatus.Visibility = string.IsNullOrWhiteSpace(_connectorMessage) ? Visibility.Collapsed : Visibility.Visible;
        ConnectorCatalogMenu.IsEnabled = !_connectorBusy;

        var state = Manager.Snapshot;
        var offers = Manager.Offers.ToLookup(o => o.Manifest.Id);
        var providers = Manager.AvailableProviders().ToDictionary(m => m.Id);
        var required = _controller.RequiredConnectors();
        ServicesRecoveryButton.Visibility = required.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        ServicesRecoveryButton.IsEnabled = !_connectorBusy;
        var query = ConnectorSearch.Text.Trim();
        var filter = ActiveServiceFilter;
        var details = _serviceId is not null;
        var layout = details ? ConnectorLayout.Detail : SelectServiceView();
        var home = !details && !_galleryOpen;
        var fresh = home && state.Installed.Count == 0;
        BrowseConnectors.IsEnabled = !_connectorBusy;
        ConnectorWelcome.Visibility = fresh ? Visibility.Visible : Visibility.Collapsed;
        ConnectorUpdatesPanel.Visibility = home && !fresh ? Visibility.Visible : Visibility.Collapsed;
        ConnectorFilter.Visibility = _galleryOpen ? Visibility.Collapsed : Visibility.Visible;
        ConnectorCatalogMenu.Visibility = _galleryOpen ? Visibility.Visible : Visibility.Collapsed;
        GalleryIntro.Visibility = !details && _galleryOpen ? Visibility.Visible : Visibility.Collapsed;
        ConnectorSearch.PlaceholderText = _galleryOpen ? "Search Inlet Gallery" : "Search installed services";
        ConnectorList.Visibility = details || fresh ? Visibility.Collapsed : Visibility.Visible;
        ServiceDetail.Children.Clear();
        ServiceDetail.Visibility = details ? Visibility.Visible : Visibility.Collapsed;
        if (details) ServicesRecoveryButton.Visibility = Visibility.Collapsed;
        RenderConnectorUpdates();
        var updates = filter == ServiceFilter.Updates ? _controller.AvailableConnectorUpdates(false).ToHashSet() : null;
        IEnumerable<string> ids = _serviceId is not null ? [_serviceId] :
            filter == ServiceFilter.All ? offers.Select(g => g.Key).Concat(required).Distinct() :
            filter == ServiceFilter.Installed ? state.Installed.Keys : updates!;
        var matches = ids.Select(id =>
        {
            var installed = state.Installed.GetValueOrDefault(id);
            var latest = offers[id].Where(o =>
                    installed is null || o.Source == installed.Current.Source && o.Manifest.PublicKey == installed.Current.Manifest.PublicKey)
                .MaxBy(o => ConnectorFormat.VersionOf(o.Manifest.Version));
            var m = installed?.Current.Manifest ?? latest?.Manifest;
            var name = m?.Name ?? id;
            var features = m is null ? "" : ConnectorBranding.Features(m);
            return new { Id = id, Installed = installed, Latest = latest, Name = name, Features = features, Publisher = m?.Publisher };
        }).Where(s => details || (s.Name + " " + s.Id + " " + s.Features + " " + s.Publisher).Contains(query, StringComparison.OrdinalIgnoreCase))
          .OrderBy(s => s.Installed is not null).ThenBy(s => s.Name, StringComparer.CurrentCultureIgnoreCase).ThenBy(s => s.Id, StringComparer.Ordinal).ToArray();
        if (!details) _servicesPage = Math.Clamp(_servicesPage, 0, Math.Max(0, matches.Length - 1) / ServicesPerPage);
        var offset = details ? 0 : _servicesPage * ServicesPerPage;
        foreach (var match in matches.Skip(offset).Take(ServicesPerPage))
        {
            var (id, installed, latest, name) = (match.Id, match.Installed, match.Latest, match.Name);
            ConnectorPlan? plan = null;
            ConnectorOffer? candidate = null;
            string? planIssue = null;
            if (latest is not null)
            {
                try
                {
                    plan = Manager.Plan([id], update: installed?.Enabled == true);
                    candidate = plan.Ordered.Single(o => o.Manifest.Id == id);
                }
                catch (InvalidDataException e) { planIssue = e.Message; }
            }
            var offer = installed?.Current ?? candidate ?? latest;
            var manifest = offer?.Manifest;

            Panel group = details ? ServiceDetail : installed is null ? ConnectorRows : AvailableServiceRows;
            var logo = manifest?.LogoPng ?? (installed is null ? null : latest?.Manifest.LogoPng);
            var summary = manifest is null ? "Refresh the catalog to find this connector." :
                layout == ConnectorLayout.Grid && manifest.Kind == "provider" && manifest.Capabilities != ConnectorCapabilities.None
                    ? ConnectorBranding.Features(manifest, 1) : ConnectorBranding.Summary(manifest);
            var row = new CloudServiceRow(name, logo, summary, group.Children.Count > 0, layout) { IsEnabled = !_connectorBusy, Tag = id };
            var version = manifest is null ? "Unavailable" : installed is null
                ? $"{manifest.Publisher}  ·  {manifest.Version}"
                : $"{(installed.Enabled ? "Installed" : "Disabled")} {manifest.Version}";
            if (details && installed is not null) version = $"{manifest!.Publisher}  ·  {version}";
            if (installed is not null && candidate is not null && ConnectorFormat.VersionOf(candidate.Manifest.Version) > ConnectorFormat.VersionOf(installed.Current.Manifest.Version))
                version += $"  ·  {candidate.Manifest.Version} available";
            row.ShowDetails(version, details ? null : () => OpenConnectorDetail(id));
            if (!details) row.AddOption("Connector details", () => { OpenConnectorDetail(id); return Task.CompletedTask; });
            var issue = installed?.Enabled == true ? Manager.Issue(id) : null;
            var provider = providers.GetValueOrDefault(id);
            var awaitingRestart = Manager.NeedsRestart(id) || (installed?.Enabled == true && issue is null &&
                manifest?.Kind == "provider" && provider is null);
            row.SetNotice(string.Join("\n", new[] { issue, planIssue }.Where(value => !string.IsNullOrWhiteSpace(value)).Distinct()));
            if (installed is null)
            {
                if (details) row.AddOption("Refresh catalog", () => RunConnectorActionAsync(RefreshCatalogAsync));
                if (candidate is not null)
                    ServiceAction(row, "Install", () => ReviewInstallAsync(Manager.Plan([id])));
            }
            else
                ConfigureInstalledService(row, installed, candidate, provider, issue, awaitingRestart);
            if (details)
            {
                _serviceTitle = name;
                BuildServiceDetail(row, installed, offer, latest, candidate, plan);
            }
            else
            {
                group.Children.Add(row);
                if (manifest is not null && !_connectorBusy)
                    AttachConnectorPreview(row, candidate?.Manifest ?? manifest, layout);
            }
        }

        if (_currentPage == "services") UpdatePageHeader();
        InstalledServicesHeading.Text = filter == ServiceFilter.Updates ? "Available updates" : "Installed services";
        ConnectorPageControls.Visibility = matches.Length > ServicesPerPage ? Visibility.Visible : Visibility.Collapsed;
        PreviousConnectorPage.IsEnabled = _servicesPage > 0;
        NextConnectorPage.IsEnabled = offset + ServicesPerPage < matches.Length;
        ConnectorPageRange.Text = matches.Length == 0 ? "" : $"{offset + 1:N0}–{Math.Min(offset + ServicesPerPage, matches.Length):N0} of {matches.Length:N0}";
        UpdateAllConnectors.Visibility = updates is { Count: > 1 } && query.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        UpdateAllConnectors.IsEnabled = !_connectorBusy;
        InstalledServicesSection.Visibility = AvailableServiceRows.Children.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        DiscoverServicesSection.Visibility = ConnectorRows.Children.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        EmptyServices.Visibility = AvailableServiceRows.Children.Count + ConnectorRows.Children.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        EmptyServices.Text = query.Length > 0 ? $"No services match “{query}”." : filter switch {
            ServiceFilter.Updates => "No compatible updates are listed in the available catalogs.",
            ServiceFilter.Installed => "No connectors installed.",
            _ => "No services found. Open Catalog to refresh or import a connector." };
        ConnectorSources.Visibility = query.Length == 0 && filter == ServiceFilter.All && state.Sources.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        foreach (var source in state.Sources)
        {
            var sourceInfo = new StackPanel { Spacing = 6 };
            sourceInfo.Children.Add(ConnectorPresentation.Line("globe", ConnectorPresentation.SourceLabel(source.Location)));
            sourceInfo.Children.Add(ConnectorPresentation.Verification(ConnectorFormat.Fingerprint(source.PublicKey), source.Location));
            sourceInfo.Children.Add(ConnectorButton("Remove source", () => { Manager.RemoveSource(source.Location); return Task.CompletedTask; }));
            ConnectorSourceRows.Children.Add(sourceInfo);
        }
    }

    private void ConfigureInstalledService(CloudServiceRow row, InstalledConnector installed, ConnectorOffer? candidate,
        ConnectorManifest? provider, string? issue, bool awaitingRestart)
    {
        var manifest = installed.Current.Manifest;
        var id = manifest.Id;
        Task Review() => ReviewInstallAsync(Manager.Plan([id]), verb: installed.Enabled ? "Repair" : "Enable");
        if (!installed.Enabled)
        {
            row.SetStatus("Enable to use this connector");
            ServiceAction(row, "Enable", Review);
        }
        else
        {
            row.SetStatus(manifest.Kind == "component" ? "Shared component" : "Installed");
            if (provider is not null)
            {
                if (id is "b2" or "onedrive" || provider.Capabilities.HasFlag(ConnectorCapabilities.AccountSetup))
                {
                    var accounts = _controller.ServiceAccounts(provider);
                    row.SetStatus(accounts.Count switch { 0 => "No account connected", 1 => accounts[0].Name,
                        _ => $"{accounts.Count} accounts · {accounts[0].Name} and {accounts.Count - 1} more" });

                    ServiceAction(row, accounts.Count == 0 ? "Connect account" : "Manage accounts", () =>
                    {
                        RequestNavigationRoute(ServiceRoute(id));
                        return Task.CompletedTask;
                    });
                }
                else
                {
                    row.SetStatus("Ready to use");
                    if (provider.Capabilities.HasFlag(ConnectorCapabilities.Read) ||
                        provider.Capabilities.HasFlag(ConnectorCapabilities.Write | ConnectorCapabilities.Verify))
                    {
                        row.SetPrimary("Transfer files", CloudTransfer_Click);
                    }
                }
            }
            else if (issue is not null)
                ServiceAction(row, "Repair", Review);

            if (!awaitingRestart && candidate is not null && ConnectorFormat.VersionOf(candidate.Manifest.Version) > ConnectorFormat.VersionOf(manifest.Version))
            {
                Task Update() => ReviewInstallAsync(Manager.Plan([id], true), updating: true);
                ServiceAction(row, "Update", Update);
            }
            if (issue is null && !awaitingRestart)
                row.AddOption("Repair", () => RunConnectorActionAsync(Review));
            row.AddOption("Disable", () => RunConnectorActionAsync(() => { _controller.ChangeConnector(id, "disable"); return Task.CompletedTask; }));
        }
        if (awaitingRestart)
        {
            row.SetStatus("Restart to activate the changes");
            row.SetPrimary("Restart CloudInlet", RestartConnectors_Click);
        }
        if (installed.Current.Source != ConnectorManager.Local)
            row.AddOption(installed.Automatic ? "Turn off automatic updates" : "Allow automatic updates",
                () => RunConnectorActionAsync(() => { Manager.Change(id, "automatic"); return Task.CompletedTask; }));
        if (installed.Previous is not null)
            row.AddOption("Roll back", () => RunConnectorActionAsync(() => { _controller.ChangeConnector(id, "rollback"); return Task.CompletedTask; }));
        row.AddOption("Uninstall", () => RunConnectorActionAsync(() => UninstallConnectorAsync(id, manifest.Name)));
    }

    private async Task UninstallConnectorAsync(string id, string name)
    {
        if (!Manager.Snapshot.Installed.TryGetValue(id, out var current)) return;
        var review = new StackPanel { Spacing = 16 };
        review.Children.Add(ConnectorPresentation.Identity(current.Current.Manifest));
        review.Children.Add(ConnectorPresentation.Line("delete", "Remove connector from this PC", "Reinstall it from Inlet Gallery to use this service again."));
        review.Children.Add(ConnectorPresentation.Line("shield", "Your data stays in place", "Cloud files, accounts, settings and transfer checkpoints are kept."));
        if (!await ConfirmConnectorAsync($"Uninstall {name}?", review, "Uninstall")) return;
        var snapshot = Manager.Snapshot;
        if (snapshot.Installed.GetValueOrDefault(id)?.Current.Hash != current.Current.Hash)
            throw new InvalidOperationException("This connector has changed. Review the installed version before removing it.");
        ConnectorManager.CheckRemoval(snapshot, id, true, _controller.ConnectorInUse);
        if (await StoreConnectorDelivery.RemoveAsync(id, snapshot, PickerOwner, ConnectorToken))
        {
            _controller.ChangeConnector(id, "uninstall");
            if (_currentPage == "services" && (_serviceId == id || Manager.Snapshot.Installed.Count == 0))
                OpenServiceFilter(ServiceFilter.Installed);
        }
    }

    private async Task<bool> ConfirmConnectorAsync(string title, UIElement content, string primary)
    {
        var dialog = new ContentDialog { Title = title, Content = new ScrollViewer { Content = content, MaxHeight = 410 },
            PrimaryButtonText = primary, CloseButtonText = "Cancel", DefaultButton = ContentDialogButton.Close,
            XamlRoot = RootGrid.XamlRoot, RequestedTheme = RootGrid.RequestedTheme };
        return await ShowModalAsync(dialog) == ContentDialogResult.Primary;
    }
    private async Task<bool> ReviewInstallAsync(ConnectorPlan plan, bool updating = false, string? verb = null)
    {
        var delivery = await StoreConnectorDelivery.ReviewAsync(plan, PickerOwner, ConnectorToken);
        var dialog = new ConnectorInstallDialog(plan, Manager.Snapshot, delivery, updating, verb) { XamlRoot = RootGrid.XamlRoot, RequestedTheme = RootGrid.RequestedTheme };
        if (await ShowModalAsync(dialog) != ContentDialogResult.Primary) return false;
        var selected = dialog.SelectedPlan;
        var files = await delivery.AcquireAsync(selected, true, ConnectorToken);
        await Task.Run(() => Manager.InstallAsync(selected, ConnectorToken, storeFiles: files), ConnectorToken);
        if (_currentPage == "services" && _galleryOpen && _serviceId is null) OpenServiceFilter(ServiceFilter.Installed);
        await _controller.StartAsync();
        await _controller.RefreshWebBindingsAsync(ConnectorToken);
        return true;
    }
    private static Dictionary<string, Func<string>> AddConnectionFields(CloudInlet.Connectors.IConnectorAccountSetup setup, StackPanel panel)
    {
        var fields = new Dictionary<string, Func<string>>();
        foreach (var field in setup.Fields)
        {
            if (field.Secret)
            {
                var password = new PasswordBox { Header = field.Label };
                panel.Children.Add(password); fields.Add(field.Id, () => password.Password);
            }
            else
            {
                var text = new TextBox { Header = field.Label };
                panel.Children.Add(text); fields.Add(field.Id, () => text.Text);
            }
        }
        return fields;
    }

    private static string ServiceRoute(string id) => id switch
    {
        "b2" => "settings/account", "onedrive" => "settings/onedrive", _ => "settings/provider-" + id
    };

    private void RenderProviderAccounts(string id, bool add = false)
    {
        var body = new StackPanel { Spacing = 12 };
        TransferAccountDetail.Content = body;
        if (!Manager.Snapshot.Installed.TryGetValue(id, out var installed) || Manager.Issue(id) is not null ||
            Manager.Provider(id) is not IConnectorAccountSetup setup)
        {
            body.Children.Add(SourceImportDialog.Text("Enable this connector in Cloud services to manage its accounts."));
            return;
        }
        body.Children.Add(ConnectorPresentation.Identity(installed.Current.Manifest, "Manage connected accounts"));
        var accounts = _controller.ServiceAccounts(installed.Current.Manifest);
        foreach (var account in accounts)
            body.Children.Add(AccountManagementRow.Create(_controller, id, account.Id, account.Name,
                () => RenderProviderAccounts(id), e => ShowError(e)));
        if (accounts.Count > 0 && !add)
        {
            var another = SourceImportDialog.ActionButton("Add another account");
            another.Click += (_, _) => RenderProviderAccounts(id, true);
            body.Children.Add(another); return;
        }
        var form = new StackPanel { Spacing = 14 };
        form.Children.Add(ConnectorPresentation.Label("person", "Connect an account"));
        body.Children.Add(SourceImportDialog.Surface(form));
        var fields = AddConnectionFields(setup, form);
        var connect = SourceImportDialog.ActionButton("Connect account");
        connect.Click += async (_, _) =>
        {
            connect.IsEnabled = false;
            try
            {
                await _controller.ConnectCustomAccountAsync(id, fields.ToDictionary(f => f.Key, f => f.Value()), ConnectorToken);
                if (_settingsRoute == "provider-" + id) RenderProviderAccounts(id);
            }
            catch (OperationCanceledException) { }
            catch (Exception error) { if (!_closed) ShowError(error); }
            finally { connect.IsEnabled = true; }
        };
        connect.Style = (Style)Microsoft.UI.Xaml.Application.Current.Resources["AccentButtonStyle"];
        form.Children.Add(connect);
    }
    private async Task ImportConnectorsAsync()
    {
        var files = await DesktopPickers.PickFilesAsync(PickerOwner, "Review packages", [".cipack"], ConnectorToken);
        if (files.Count == 0) return;
        var imports = await Task.Run(() => files.Select(ConnectorManager.InspectLocal).ToArray(), ConnectorToken);
        await ReviewInstallAsync(Manager.Plan(imports.Select(o => o.Manifest.Id), true, imports));
    }
    private async Task AddConnectorSourceAsync()
    {
        var address = new TextBox { Header = "Signed catalog URL or local catalog file", PlaceholderText = "https://…/catalog.json" };
        var panel = new StackPanel { Spacing = 8 };
        panel.Children.Add(ConnectorPresentation.Line("globe", "Use a signed catalog", "Enter a catalog URL or choose a file on this PC."));
        panel.Children.Add(address);
        var choose = SourceImportDialog.ActionButton("Choose catalog file…");
        choose.Click += async (_, _) =>
        {
            try { var path = await DesktopPickers.PickFileAsync(PickerOwner, "Choose catalog", [".json"], ConnectorToken);
                if (path is not null) address.Text = path; }
            catch (Exception e) { ShowWarning("Could not select the catalog", e.Message); }
        };
        panel.Children.Add(choose);
        if (!await ConfirmConnectorAsync("Add connector source", panel, "Inspect publisher")) return;
        var pathOrUrl = address.Text.Trim();
        if (Path.IsPathFullyQualified(pathOrUrl)) pathOrUrl = new Uri(pathOrUrl).AbsoluteUri;
        var (source, offers) = await ConnectorCatalogReader.ReadAsync(pathOrUrl, null, ConnectorToken);
        var publishers = string.Join(", ", offers.Select(o => o.Manifest.Publisher).Distinct());
        var review = new StackPanel { Spacing = 16 };
        review.Children.Add(ConnectorPresentation.Line("person", publishers, ConnectorPresentation.SourceLabel(source.Location)));
        review.Children.Add(ConnectorPresentation.Line("shield", "Check the publisher before adding this source",
            "Compare the fingerprint with the one supplied by the publisher. Future updates will use this signature."));
        var proof = ConnectorPresentation.Verification(ConnectorFormat.Fingerprint(source.PublicKey), source.Location);
        proof.IsExpanded = true;
        review.Children.Add(proof);
        if (await ConfirmConnectorAsync("Trust this catalog publisher?", review, "Trust source"))
            await Manager.SubscribeAsync(source, ConnectorToken);
    }
}
