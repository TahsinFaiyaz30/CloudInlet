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
    private enum ServiceFilter { All, Installed, Updates }
    private ServiceFilter ActiveServiceFilter => (ServiceFilter)Math.Max(0, ConnectorFilter.SelectedIndex);
    private string _connectorMessage = "";
    private ConnectorManager Manager => _controller.Connectors;
    private CancellationToken ConnectorToken => _backupUiLifetime.Token;
    private nint PickerOwner => WinRT.Interop.WindowNative.GetWindowHandle(this);

    private void OnConnectorRegistryChanged() => DispatcherQueue.TryEnqueue(() =>
    {
        if (_closed || _connectorBusy) return;
        RefreshCloudServices();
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
        if (_catalogChecked || Manager.Sources.Length == 0) return;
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

    private static readonly (ConnectorCapabilities Capability, string Label)[] ConnectorFeatures =
    [
        (ConnectorCapabilities.Browse, "Browse folders"), (ConnectorCapabilities.Read, "Download"),
        (ConnectorCapabilities.Write, "Upload"), (ConnectorCapabilities.DeleteExactVersion, "Delete verified file versions"),
        (ConnectorCapabilities.Verify, "Verify transfers"), (ConnectorCapabilities.ResumableUpload, "Resume uploads"),
        (ConnectorCapabilities.ServerCopy, "Server-side copy"), (ConnectorCapabilities.FolderBackup, "Folder backup"),
        (ConnectorCapabilities.ObjectKeys, "Object keys"), (ConnectorCapabilities.HierarchicalFolders, "Folder hierarchy"),
        (ConnectorCapabilities.Checksums, "Checksums"), (ConnectorCapabilities.AccountSetup, "Connect accounts"),
        (ConnectorCapabilities.Purge, "Purge reviewed cloud files")
    ];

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
        var updates = filter == ServiceFilter.Updates ? _controller.AvailableConnectorUpdates(false).ToHashSet() : null;
        IEnumerable<string> ids = filter == ServiceFilter.All ? offers.Select(g => g.Key).Concat(state.Installed.Keys).Concat(required).Distinct() :
            filter == ServiceFilter.Installed ? state.Installed.Keys : updates!;
        var matches = ids.Select(id =>
        {
            var installed = state.Installed.GetValueOrDefault(id);
            var latest = offers[id].Where(o =>
                    installed is null || o.Source == installed.Current.Source && o.Manifest.PublicKey == installed.Current.Manifest.PublicKey)
                .MaxBy(o => ConnectorFormat.VersionOf(o.Manifest.Version));
            var m = installed?.Current.Manifest ?? latest?.Manifest;
            var name = m?.Name ?? id;
            var features = m is null ? "" : string.Join(" · ", ConnectorFeatures.Where(f => m.Capabilities.HasFlag(f.Capability)).Select(f => f.Label));
            return new { Id = id, Installed = installed, Latest = latest, Name = name, Features = features, Publisher = m?.Publisher };
        }).Where(s => (s.Name + " " + s.Id + " " + s.Features + " " + s.Publisher).Contains(query, StringComparison.OrdinalIgnoreCase))
          .OrderBy(s => s.Installed is null).ThenBy(s => s.Name, StringComparer.CurrentCultureIgnoreCase).ThenBy(s => s.Id, StringComparer.Ordinal).ToArray();
        _servicesPage = Math.Clamp(_servicesPage, 0, Math.Max(0, matches.Length - 1) / ServicesPerPage);
        var offset = _servicesPage * ServicesPerPage;
        foreach (var match in matches.Skip(offset).Take(ServicesPerPage))
        {
            var (id, installed, latest, name, features) = (match.Id, match.Installed, match.Latest, match.Name, match.Features);
            ConnectorOffer? candidate = null;
            string? planIssue = null;
            if (latest is not null)
            {
                try { candidate = Manager.Plan([id], update: true).Ordered.Single(o => o.Manifest.Id == id); }
                catch (InvalidDataException e) { planIssue = e.Message; }
            }
            var offer = installed?.Current ?? candidate ?? latest;
            var manifest = offer?.Manifest;

            var group = installed is null ? ConnectorRows : AvailableServiceRows;
            var logo = manifest?.LogoPng ?? (installed is null ? null : latest?.Manifest.LogoPng);
            var summary = id switch
            {
                "b2" => "Back up folders and transfer files to a B2 bucket.",
                "onedrive" => "Connect a personal, work, or school OneDrive.",
                _ => manifest?.Publisher ?? "Refresh the catalog to find this connector."
            };
            var row = new CloudServiceRow(name, logo, summary, group.Children.Count > 0) { IsEnabled = !_connectorBusy, Tag = id };
            row.AddOption("Connector details", () => RunConnectorActionAsync(() =>
                ShowConnectorDetailsAsync(name, installed, offer, latest, candidate, features)));
            var issue = installed?.Enabled == true ? Manager.Issue(id) : null;
            var provider = providers.GetValueOrDefault(id);
            var awaitingRestart = Manager.NeedsRestart(id) || (installed?.Enabled == true && issue is null &&
                manifest?.Kind == "provider" && provider is null);
            var notice = awaitingRestart ? "Restart CloudInlet to activate this change." : issue;
            row.SetNotice(string.Join("\n", new[] { notice, planIssue }.Where(value => !string.IsNullOrWhiteSpace(value)).Distinct()));
            if (installed is null)
            {
                if (candidate is not null)
                    row.SetPrimary(ConnectorButton("Install", () => ReviewInstallAsync(Manager.Plan([id]))));
            }
            else
                ConfigureInstalledService(row, installed, candidate, provider, issue, filter == ServiceFilter.Updates);
            group.Children.Add(row);
        }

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
            ServiceFilter.Installed => "No connectors installed. Select All services to browse.",
            _ => "No services found. Open Catalog to refresh or import a connector." };
        ConnectorSources.Visibility = query.Length == 0 && filter == ServiceFilter.All && state.Sources.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        foreach (var source in state.Sources)
        {
            var details = new StackPanel { Spacing = 6 };
            details.Children.Add(SourceImportDialog.Text(source.Location));
            details.Children.Add(SourceImportDialog.Text(ConnectorFormat.Fingerprint(source.PublicKey), true));
            details.Children.Add(ConnectorButton("Remove source", () => { Manager.RemoveSource(source.Location); return Task.CompletedTask; }));
            ConnectorSourceRows.Children.Add(details);
        }
    }

    private void ConfigureInstalledService(CloudServiceRow row, InstalledConnector installed, ConnectorOffer? candidate,
        ConnectorManifest? provider, string? issue, bool reviewingUpdates)
    {
        var manifest = installed.Current.Manifest;
        var id = manifest.Id;
        Task Review() => ReviewInstallAsync(Manager.Plan([id]));
        if (!installed.Enabled)
        {
            row.SetStatus("Disabled");
            row.SetPrimary(ConnectorButton("Enable", Review));
        }
        else
        {
            row.SetStatus("Installed");
            if (provider is not null)
            {
                if (id is "b2" or "onedrive" || provider.Capabilities.HasFlag(ConnectorCapabilities.AccountSetup))
                {
                    var accounts = _controller.ServiceAccounts(provider);
                    row.SetStatus(accounts.Count == 0 ? "No account connected" : string.Join(" · ", accounts.Select(a => a.Name)));
                    var accountSetup = provider.Capabilities.HasFlag(ConnectorCapabilities.AccountSetup);
                    var label = accounts.Count == 0 ? "Connect" : accountSetup ? "Connect another account" : "Manage connection";
                    row.SetPrimary(ConnectorButton(label, async () =>
                    {
                        if (id == "b2" && accountSetup) RequestNavigationRoute("settings/b2-transfer");
                        else if (accountSetup) await ConnectCustomAsync(id);
                        else if (id == "b2") ShowAccount();
                        else if (id == "onedrive") RequestNavigationRoute("settings/onedrive");
                    }));
                    if (id == "b2" && accountSetup)
                        row.AddOption("Folder backup connection", () => { ShowAccount(); return Task.CompletedTask; });
                }
                else
                {
                    row.SetStatus("Ready to use");
                    if (provider.Capabilities.HasFlag(ConnectorCapabilities.Read) ||
                        provider.Capabilities.HasFlag(ConnectorCapabilities.Write | ConnectorCapabilities.Verify))
                    {
                        var transfer = SourceImportDialog.ActionButton("Transfer files");
                        transfer.Click += CloudTransfer_Click;
                        row.SetPrimary(transfer);
                    }
                }
            }
            else if (issue is not null)
                row.SetPrimary(ConnectorButton("Repair", Review));

            if (candidate is not null && ConnectorFormat.VersionOf(candidate.Manifest.Version) > ConnectorFormat.VersionOf(manifest.Version))
            {
                Task Update() => ReviewInstallAsync(Manager.Plan([id], true), updating: true);
                if (reviewingUpdates)
                {
                    row.SetStatus($"{manifest.Version} → {candidate.Manifest.Version}");
                    row.SetPrimary(ConnectorButton("Update", Update));
                }
                else row.AddOption("Update", () => RunConnectorActionAsync(Update));
            }
            row.AddOption("Disable", () => RunConnectorActionAsync(() => { _controller.ChangeConnector(id, "disable"); return Task.CompletedTask; }));
        }
        if (installed.Current.Source != ConnectorManager.Local)
            row.AddOption(installed.Automatic ? "Turn off automatic updates" : "Allow automatic updates",
                () => RunConnectorActionAsync(() => { Manager.Change(id, "automatic"); return Task.CompletedTask; }));
        if (installed.Previous is not null)
            row.AddOption("Roll back", () => RunConnectorActionAsync(() => { _controller.ChangeConnector(id, "rollback"); return Task.CompletedTask; }));
        row.AddOption("Uninstall", () => RunConnectorActionAsync(() => UninstallConnectorAsync(id, manifest.Name)));
    }

    private async Task ShowConnectorDetailsAsync(string name, InstalledConnector? installed, ConnectorOffer? offer,
        ConnectorOffer? latest, ConnectorOffer? candidate, string features)
    {
        var panel = new StackPanel { Spacing = 12 };
        void Detail(string label, string value)
        {
            var field = new StackPanel { Spacing = 2 };
            field.Children.Add(SourceImportDialog.Text(label, true));
            var text = SourceImportDialog.Text(value);
            text.IsTextSelectionEnabled = true;
            field.Children.Add(text);
            panel.Children.Add(field);
        }
        if (offer is null)
            panel.Children.Add(SourceImportDialog.Text("Refresh the catalog to see this connector’s details."));
        else
        {
            var m = offer.Manifest;
            Detail("Publisher", m.Publisher);
            Detail("Version", string.Join(" · ", new[] {
                installed is null ? null : $"Installed {installed.Current.Manifest.Version}",
                latest is null ? null : $"Latest {latest.Manifest.Version}" }.OfType<string>()));
            if (candidate is not null && candidate.Manifest.Version != latest?.Manifest.Version)
                Detail("Compatible version", $"{candidate.Manifest.Version}  {latest?.Manifest.CompatibilityIssue}".TrimEnd());
            var release = candidate?.Manifest ?? latest?.Manifest ?? m;
            if (!string.IsNullOrWhiteSpace(release.ReleaseNotes)) Detail($"Release notes · {release.Version}", release.ReleaseNotes);
            if (latest?.Manifest.CompatibilityIssue is { } incompatible && candidate is null) Detail("Compatibility notice", incompatible);
            if (features.Length > 0) Detail("Features", features);
            Detail("Compatibility", $"SDK [{m.Sdk.Min}, {m.Sdk.Max}) · {string.Join(", ", m.Platforms)} {string.Join(", ", m.Architectures)}");
            Detail("Source", offer.Source);
            Detail("Publisher fingerprint", m.Fingerprint);
        }
        await ShowModalAsync(new ContentDialog
        {
            Title = name, Content = new ScrollViewer { Content = panel, MaxHeight = 410 },
            CloseButtonText = "Close", DefaultButton = ContentDialogButton.Close,
            XamlRoot = RootGrid.XamlRoot, RequestedTheme = RootGrid.RequestedTheme
        });
    }

    private async Task UninstallConnectorAsync(string id, string name)
    {
        if (!await ConfirmConnectorAsync($"Uninstall {name}?", SourceImportDialog.Text("Remove this connector's code. CloudInlet retains its accounts, settings and transfer checkpoints."), "Uninstall")) return;
        var snapshot = Manager.Snapshot;
        ConnectorManager.CheckRemoval(snapshot, id, true, _controller.ConnectorInUse);
        if (await StoreConnectorDelivery.RemoveAsync(id, snapshot, PickerOwner, ConnectorToken))
            _controller.ChangeConnector(id, "uninstall");
    }

    private async Task<bool> ConfirmConnectorAsync(string title, UIElement content, string primary)
    {
        var dialog = new ContentDialog { Title = title, Content = new ScrollViewer { Content = content, MaxHeight = 410 },
            PrimaryButtonText = primary, CloseButtonText = "Cancel", DefaultButton = ContentDialogButton.Close,
            XamlRoot = RootGrid.XamlRoot, RequestedTheme = RootGrid.RequestedTheme };
        return await ShowModalAsync(dialog) == ContentDialogResult.Primary;
    }
    private async Task<bool> ReviewInstallAsync(ConnectorPlan plan, bool updating = false)
    {
        var delivery = await StoreConnectorDelivery.ReviewAsync(plan, PickerOwner, ConnectorToken);
        var dialog = new ConnectorInstallDialog(plan, delivery, updating) { XamlRoot = RootGrid.XamlRoot, RequestedTheme = RootGrid.RequestedTheme };
        if (await ShowModalAsync(dialog) != ContentDialogResult.Primary) return false;
        var selected = dialog.SelectedPlan;
        var files = await delivery.AcquireAsync(selected, true, ConnectorToken);
        await Task.Run(() => Manager.InstallAsync(selected, ConnectorToken, storeFiles: files), ConnectorToken);
        await _controller.StartAsync();
        return true;
    }
    private FrameworkElement BuildB2TransferAccountPage()
    {
        if (Manager.Issue("b2") is not null || Manager.Provider("b2") is not CloudInlet.Connectors.IConnectorAccountSetup setup)
            return SourceImportDialog.Text("Install and enable the Backblaze B2 connector to add an account.");
        var panel = new StackPanel { Spacing = 14 };
        var fields = AddConnectionFields(setup, panel);
        var connect = SourceImportDialog.ActionButton("Connect account");
        var status = new InfoBar { IsClosable = false, Severity = InfoBarSeverity.Error };
        panel.Children.Add(status); panel.Children.Add(connect);
        connect.Click += async (_, _) =>
        {
            connect.IsEnabled = false; status.IsOpen = false;
            try
            {
                await _controller.ConnectCustomAccountAsync("b2", fields.ToDictionary(f => f.Key, f => f.Value()), ConnectorToken);
                if (!panel.IsLoaded) return;
                foreach (var secret in panel.Children.OfType<PasswordBox>()) secret.Password = "";
                if (_returnToTransfer is not null) _returnToTransfer.TrySetResult(true);
                else RequestNavigationRoute("services");
            }
            catch (OperationCanceledException) when (ConnectorToken.IsCancellationRequested) { }
            catch (Exception error) { status.Message = error.Message; status.IsOpen = true; }
            finally { connect.IsEnabled = true; }
        };
        return SourceImportDialog.Surface(panel);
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

    private async Task<bool> ConnectCustomAsync(string id)
    {
        var setup = (CloudInlet.Connectors.IConnectorAccountSetup)Manager.Provider(id);
        var panel = new StackPanel { Spacing = 10 };
        var fields = AddConnectionFields(setup, panel);
        if (!await ConfirmConnectorAsync("Connect " + Manager.Snapshot.Installed[id].Current.Manifest.Name, panel, "Connect")) return false;
        await _controller.ConnectCustomAccountAsync(id, fields.ToDictionary(f => f.Key, f => f.Value()), ConnectorToken);
        return true;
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
        panel.Children.Add(address);
        var choose = SourceImportDialog.ActionButton("Choose catalog file…");
        choose.Click += async (_, _) =>
        {
            try { var path = await DesktopPickers.PickFileAsync(PickerOwner, "Choose catalog", [".json"], ConnectorToken);
                if (path is not null) address.Text = new Uri(path).AbsoluteUri; }
            catch (Exception e) { _connectorMessage = e.Message; }
        };
        panel.Children.Add(choose);
        if (!await ConfirmConnectorAsync("Add connector source", panel, "Inspect publisher")) return;
        var (source, offers) = await ConnectorCatalogReader.ReadAsync(address.Text.Trim(), null, ConnectorToken);
        var publishers = string.Join(", ", offers.Select(o => o.Manifest.Publisher).Distinct());
        if (await ConfirmConnectorAsync("Trust this catalog publisher?", SourceImportDialog.Text(
            $"{publishers}\n{source.Location}\nSHA-256 publisher fingerprint {ConnectorFormat.Fingerprint(source.PublicKey)}\nVerify this fingerprint with the publisher before trusting future signed updates."), "Trust source"))
            await Manager.SubscribeAsync(source, ConnectorToken);
    }
}
