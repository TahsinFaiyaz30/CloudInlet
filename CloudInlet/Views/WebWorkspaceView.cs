using CloudInlet.Application;
using CloudInlet.Connectors;
using CloudInlet.Core.Transfers;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using SettingsCard = CommunityToolkit.WinUI.Controls.SettingsCard;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage.Streams;
using QRCoder;

namespace CloudInlet.Views;

internal sealed class WebWorkspaceView : UserControl, IDisposable
{
    private readonly ClientController _controller;
    private readonly nint _owner;
    private readonly Func<string[], Task> _share;
    private readonly Action _configured;
    private readonly ProgressBar _progress = new() { IsIndeterminate = true, Visibility = Visibility.Collapsed };
    private readonly CancellationTokenSource _lifetime;
    private readonly StackPanel _body = new() { Spacing = 12 };
    private readonly ContentControl _interaction = new() { HorizontalContentAlignment = HorizontalAlignment.Stretch };
    private readonly InfoBar _status = new() { IsClosable = false };
    private CloudLocationPicker? _picker;
    private WebAccessMode _access = new("pairing", null);
    private Func<Task>? _saveAccess;
    private bool _busy, _closed;
    private readonly Button _primary = new() { Name = "PrimaryButton", Visibility = Visibility.Collapsed };
    internal Grid Surface => (Grid)Content;
    private string PrimaryButtonText { set { _primary.Content = value; _primary.Visibility = value.Length == 0 ? Visibility.Collapsed : Visibility.Visible; } }
    private bool IsPrimaryButtonEnabled { set => _primary.IsEnabled = value; }
    private static Style UiStyle(string name) => (Style)Microsoft.UI.Xaml.Application.Current.Resources[name];

    internal WebWorkspaceView(ClientController controller, nint owner, CancellationToken token, Func<string[], Task> share, Action configured)
    {
        _controller = controller;
        _owner = owner;
        _share = share;
        _configured = configured;
        _lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        _interaction.Content = _body;
        _primary.Style = UiStyle("AccentButtonStyle");
        _primary.HorizontalAlignment = HorizontalAlignment.Left;
        var root = new Grid();
        var surface = new StackPanel { Spacing = 12 };
        surface.Children.Add(_status);
        surface.Children.Add(_progress);
        surface.Children.Add(_interaction);
        surface.Children.Add(_primary);
        root.Children.Add(surface);
        Content = root;
        _primary.Click += async (_, _) => { if (_saveAccess is { } save) await Run(save); };
        var profile = controller.Web.Load();
        if (profile is not { WorkspaceId: not null, SetupComplete: true }) Setup(profile);
        else
        {
            Heading("Workspace");
            _body.Children.Add(SourceImportDialog.Text(profile.WebOrigin));
            AddButton("Refresh workspace", ReloadHome);
            Loaded += async (_, _) => { if (!_closed) await Run(ReloadHome); };
        }
    }

    private void Heading(string title) =>
        _body.Children.Add(new TextBlock { Text = title, Style = UiStyle("CloudInletSectionHeadingStyle") });

    private void Card(string icon, string title, string description, Func<Task> action)
    {
        var card = new SettingsCard
        {
            Header = title, Description = description, HeaderIcon = FluentIcons.Create(icon),
            Style = UiStyle("CloudInletCategoryStyle"), IsClickEnabled = true
        };
        card.Click += async (_, _) => await Run(action);
        _body.Children.Add(card);
    }

    private static Border FormSurface(StackPanel content) =>
        new() { Child = content, Style = UiStyle("CloudInletSurfaceStyle") };

    private void Setup(WebProfile? saved)
    {
        _body.Children.Clear(); _status.IsOpen = false;
        var web = new TextBox
        {
            Header = "CloudInlet website address",
            PlaceholderText = "https://your-cloudinlet-site",
            Text = saved?.WebOrigin ?? Environment.GetEnvironmentVariable("CLOUDINLET_WEB_ORIGIN") ?? "https://cloudinlet-web.onrender.com",
            IsReadOnly = saved?.WorkspaceId is not null
        };
        var api = new TextBox
        {
            Header = "API address (optional)",
            PlaceholderText = "Same as the website",
            Text = saved is null || saved.ApiOrigin == saved.WebOrigin ? "" : saved.ApiOrigin,
            IsReadOnly = saved?.WorkspaceId is not null
        };
        Heading("Set up your workspace");
        var service = new StackPanel { Spacing = 12 };
        service.Children.Add(SourceImportDialog.Text("Choose the service that will connect your browsers to cloud storage."));
        service.Children.Add(web);
        service.Children.Add(new Expander { Header = "Use a separate API server", HorizontalAlignment = HorizontalAlignment.Stretch, Content = api });
        _body.Children.Add(FormSurface(service));
        Heading("Browser sign-in");
        AccessControls(new("pairing", null), saved?.WorkspaceId is null ? "Create web workspace" : "Finish web setup", async (username, password, pairing) =>
        {
            await _controller.Web.EnrollAsync(web.Text, api.Text, _lifetime.Token);
            await _controller.Web.SetAccessModeAsync(username, password, _lifetime.Token, pairing);
            if (!_closed) { await ReloadHome(); _configured(); }
        });
    }

    private void Home(WebProfile profile)
    {
        _picker?.Dispose(); _picker = null; _body.Children.Clear(); _status.IsOpen = false;
        PrimaryButtonText = ""; _saveAccess = null;
        var locations = profile.Folders.Where(f => f.ConnectionId is not null).ToArray();
        Heading("Workspace");
        if (locations.Length > 0)
            Card("globe", "Open CloudInlet Web", new Uri(profile.WebOrigin).Host, () => OpenBrowser(null));
        else
        {
            var intro = new StackPanel { Spacing = 6 };
            intro.Children.Add(new TextBlock { Text = "Connect your first location", Style = UiStyle("SubtitleTextBlockStyle"), TextWrapping = TextWrapping.Wrap });
            intro.Children.Add(SourceImportDialog.Text("Choose a backup below or browse your cloud accounts. Connected locations can be opened while this PC is off.", true));
            intro.Children.Add(SourceImportDialog.Text(new Uri(profile.WebOrigin).Host, true));
            _body.Children.Add(FormSurface(intro));
        }

        Heading("Storage locations");
        foreach (var candidate in _controller.ShareBackups().Select(b => b.Location).Distinct()
                     .Where(l => !locations.Any(f => WebWorkspace.SameLocation(f.Location, l))))
            Card("cloud", "Connect " + candidate.DisplayName, candidate.Path.Trim('/') is { Length: > 0 } path ? path : "Backup location", () => ConfigureLocation(candidate));
        Card("add", "Browse cloud storage", "Choose a folder from a connected account.", () => { PickFolder(); return Task.CompletedTask; });
        if (profile.Folders.Any(f => f.Live && _controller.Connectors.Snapshot.Installed.TryGetValue(f.Location.Provider, out var installed) && installed.Current.Manifest.Version != f.ConnectorVersion))
            AddButton("Retry connector updates", async () => { await _controller.RefreshWebBindingsAsync(_lifetime.Token); await ReloadHome(); });
        foreach (var saved in profile.Folders)
        {
            var location = saved.Location;
            var displayed = location.DisplayName + (location.Path.Length == 0 ? "" : " / " + location.Path);
            Card("folder", displayed, saved.Live ? (saved.Writable ? "Can edit" : "Can view") + (saved.Until is { } until ? " · Until " + until.ToLocalTime().ToString("d") : " · Until disconnected") : "File links", () => { LocationActions(saved); return Task.CompletedTask; });
        }
        Heading("Browser access");
        if (locations.Length > 0 && _access.Mode != "password") Card("link", "Pair a browser", "Scan a QR code or enter a one-time code, then confirm on that device.", ShowPairingCode);
        Card("desktop", "Manage devices", "See authorized browsers and revoke access.", Devices);
        Card("shield", "Sign-in methods", _access.Mode switch { "both" => "Pairing and password", "password" => "Username and password", _ => "Browser pairing" }, () =>
        {
            _body.Children.Clear(); Heading("Sign-in methods"); _status.IsOpen = false;
            AccessControls(_access, "Save sign-in methods", async (username, password, pairing) =>
            {
                await _controller.Web.SetAccessModeAsync(username, password, _lifetime.Token, pairing);
                if (!_closed) await ReloadHome();
            });
            AddButton("Back", ReloadHome);
            return Task.CompletedTask;
        });
        if (locations.Length == 0) return;
        Heading("Sharing");
        Card("document", "Share files", "Choose files and set link permissions.", async () =>
        {
            var files = await Windows.DesktopPickers.PickFilesAsync(_owner, "Share files", cancellationToken: _lifetime.Token);
            if (!_closed && files.Count > 0) await _share(files.ToArray());
        });
        Card("folder", "Share a folder", "Create a link to a folder.", async () =>
        {
            var folder = await Windows.DesktopPickers.PickFolderAsync(_owner, "Share folder", _lifetime.Token);
            if (!_closed && folder is not null) await _share([folder]);
        });
    }

    private void LocationActions(WebFolder saved)
    {
        var location = saved.Location;
        var displayed = location.DisplayName + (location.Path.Length == 0 ? "" : " / " + location.Path.Trim('/'));
        _body.Children.Clear(); Heading(displayed);
        if (saved.ConnectionId is { } connectionId)
            AddButton("Open " + displayed + " on the web", () => OpenBrowser(connectionId));
        AddButton((saved.Live ? "Manage " : "Connect live storage for ") + displayed, () => ConfigureLocation(location));
        if (saved.Live && saved.Protocol != "gateway-v1")
            AddButton((saved.Notifications ? "Check instant notifications for " : "Enable instant notifications for ") + displayed, async () =>
            {
                var config = await _controller.Web.NotificationSetupAsync(saved, _lifetime.Token);
                if (_closed) return;
                _body.Children.Clear();
                _body.Children.Add(SourceImportDialog.Text("CloudInlet can register storage events for this location. Your storage provider may meter event deliveries."));
                _body.Children.Add(new TextBox { Header = "Notification receiver", Text = config.Receiver.AbsoluteUri, IsReadOnly = true });
                var signing = new PasswordBox { Header = "Webhook signing secret", Password = config.Secret };
                _body.Children.Add(signing);
                AddButton("Enable provider notifications", async () =>
                {
                    await _controller.EnableRemoteNotificationsAsync(saved, config.Receiver, config.Secret, _lifetime.Token);
                    if (!_closed) await ReloadHome();
                });
                AddButton("Back", ReloadHome);
            });
        if (saved.ConnectionId is not null) AddButton("Disconnect " + displayed, () =>
        {
            _body.Children.Clear();
            _body.Children.Add(SourceImportDialog.Text("Disconnect " + displayed + " from this workspace? Sharing links to this location will stop working."));
            AddButton("Disconnect location", async () => { await _controller.Web.DisconnectAsync(saved, _lifetime.Token); await ReloadHome(); });
            AddButton("Cancel", ReloadHome);
            return Task.CompletedTask;
        });
        AddButton("Back", ReloadHome);
    }

    private async Task OpenBrowser(string? connectionId)
    {
        var target = _controller.Web.BrowserUri(connectionId);
        if (!_closed && !await global::Windows.System.Launcher.LaunchUriAsync(target))
            throw new IOException("Windows could not open the website.");
    }

    private async Task ShowPairingCode()
    {
        var pairing = await _controller.Web.CreatePairingCodeAsync(_lifetime.Token);
        if (_closed) return;
        _body.Children.Clear();
        Heading("Pair a browser");
        using var code = QRCodeGenerator.GenerateQrCode(pairing.Link.AbsoluteUri, QRCodeGenerator.ECCLevel.H);
        using var png = new PngByteQRCode(code);
        using var stream = new InMemoryRandomAccessStream();
        using (var writer = new DataWriter(stream)) { writer.WriteBytes(png.GetGraphic(6)); await writer.StoreAsync(); writer.DetachStream(); }
        stream.Seek(0);
        var bitmap = new BitmapImage(); await bitmap.SetSourceAsync(stream);
        if (_closed) return;
        var stamp = new Grid { Width = 244, Height = 244, HorizontalAlignment = HorizontalAlignment.Left };
        stamp.Children.Add(new Image { Source = bitmap });
        stamp.Children.Add(new Border
        {
            Background = new SolidColorBrush(Microsoft.UI.Colors.White),
            CornerRadius = new CornerRadius(5),
            Padding = new Thickness(3),
            Width = 32,
            Height = 32,
            Child = new Image { Source = new BitmapImage(new Uri("ms-appx:///Assets/CloudInlet-32.png")) }
        });
        _body.Children.Add(stamp);
        _body.Children.Add(new TextBlock { Text = pairing.Code.Insert(5, " "), FontSize = 26, IsTextSelectionEnabled = true });
        _body.Children.Add(SourceImportDialog.Text("Scan with your phone camera or enter this code on the website. It can be used once within five minutes."));
        AddButton("Generate a new code", ShowPairingCode);
        AddButton("Back", ReloadHome);
    }

    private async Task Devices()
    {
        var devices = await _controller.Web.DevicesAsync(_lifetime.Token);
        if (_closed) return;
        _body.Children.Clear(); _status.IsOpen = false;
        Heading("Authorized browsers");
        foreach (var device in devices.Where(device => !device.IsRevoked))
        {
            _body.Children.Add(SourceImportDialog.Text(device.Name));
            AddButton("Revoke access for " + device.Name, async () =>
            {
                await _controller.Web.RevokeDeviceAsync(device.Id, _lifetime.Token);
                if (!_closed) await Devices();
            });
        }
        if (devices.All(device => device.IsRevoked)) _body.Children.Add(SourceImportDialog.Text("No paired devices."));
        AddButton("Back", () => { Home(_controller.Web.Load()!); return Task.CompletedTask; });
    }

    private async Task ReloadHome()
    {
        _access = await _controller.Web.AccessModeAsync(_lifetime.Token);
        if (!_closed) Home(_controller.Web.Load()!);
    }

    private void AccessControls(WebAccessMode current, string action, Func<string?, string?, bool, Task> save)
    {
        var pairing = new CheckBox { Content = "Pair trusted browsers", IsChecked = current.Mode != "password" };
        var login = new CheckBox { Content = "Sign in with username and password", IsChecked = current.Mode != "pairing" };
        var username = new TextBox { Header = "Username", Text = current.Username ?? "", MaxLength = 64 };
        var value = new PasswordBox { Header = current.Username is null ? $"Password (at least {WebWorkspace.MinimumPasswordLength} characters)" : "New password (leave blank to keep)", MaxLength = 1024 };
        var confirm = new PasswordBox { Header = "Confirm password", MaxLength = 1024 };
        var credentials = new StackPanel { Spacing = 8, Visibility = login.IsChecked == true ? Visibility.Visible : Visibility.Collapsed };
        credentials.Children.Add(username); credentials.Children.Add(value); credentials.Children.Add(confirm);
        login.Checked += (_, _) => credentials.Visibility = Visibility.Visible;
        login.Unchecked += (_, _) => credentials.Visibility = Visibility.Collapsed;
        var methods = new StackPanel { Spacing = 8 };
        methods.Children.Add(pairing); methods.Children.Add(login); methods.Children.Add(credentials);
        _body.Children.Add(FormSurface(methods));
        PrimaryButtonText = action;
        _saveAccess = async () =>
        {
            var pairEnabled = pairing.IsChecked == true;
            if (!pairEnabled && login.IsChecked != true) throw new ArgumentException("Enable at least one sign-in method.");
            var name = login.IsChecked == true ? username.Text : null;
            var password = login.IsChecked == true ? value.Password : null;
            if (name is not null && password == "" && name == current.Username && confirm.Password == "") password = null;
            else if (name is not null)
            {
                WebWorkspace.ValidatePasswordLogin(name, password!);
                if (password != confirm.Password) throw new ArgumentException("The passwords must match.");
            }
            await save(name, password, pairEnabled);
            value.Password = confirm.Password = "";
        };
    }

    private void PickFolder()
    {
        _body.Children.Clear(); _status.IsOpen = false;
        _body.Children.Add(SourceImportDialog.Text("Select cloud storage for this workspace. Devices access the provider through the configured connector."));
        var select = SourceImportDialog.ActionButton("Continue");
        select.IsEnabled = false;
        _picker = new(_controller, _owner, "Cloud location", _lifetime.Token,
            () => select.IsEnabled = _picker is { IsWorking: false, Location: not null }, ShowError, null,
            () => ConnectorCapabilities.Browse | ConnectorCapabilities.Read, cloudOnly: true);
        _body.Children.Add(_picker.Surface);
        select.Click += async (_, _) => { if (_picker?.Location is { } location) await Run(() => ConfigureLocation(location)); };
        _body.Children.Add(select); AddButton("Back", ReloadHome);
    }

    private async Task ConfigureLocation(TransferLocation location)
    {
        var (fields, advice) = await _controller.LiveFieldsAsync(location, _lifetime.Token);
        if (_closed) return;
        _body.Children.Clear(); _status.IsOpen = false;
        Heading(location.DisplayName);
        if (location.Path.Trim('/') is { Length: > 0 } folderPath) _body.Children.Add(SourceImportDialog.Text(folderPath, true));
        var inputs = new StackPanel { Spacing = 12 };
        if (advice is not null) _body.Children.Add(SourceImportDialog.Text(advice.Description));
        var values = new Dictionary<string, Func<string>>();
        foreach (var field in fields)
        {
            if (field.Secret) { var input = new PasswordBox { Header = field.Label }; inputs.Children.Add(input); values.Add(field.Id, () => input.Password); }
            else { var input = new TextBox { Header = field.Label }; inputs.Children.Add(input); values.Add(field.Id, () => input.Text); }
        }
        if (advice?.ParentScopeField is { } scopeField && location.Path.Trim('/').Length > 0)
        {
            var approve = new CheckBox { Content = new TextBlock { Text = advice.ParentScopeLabel, TextWrapping = TextWrapping.Wrap } };
            inputs.Children.Add(approve);
            values.Add(scopeField, () => approve.IsChecked == true ? "true" : "false");
        }
        if (inputs.Children.Count > 0)
            _body.Children.Add(advice?.CredentialsOptional == true
                ? new Expander { Header = "Use an existing web key", Content = inputs, HorizontalAlignment = HorizontalAlignment.Stretch }
                : FormSurface(inputs));
        var previous = _controller.Web.Load()?.Folders.FirstOrDefault(f => f.Live && WebWorkspace.SameLocation(f.Location, location));
        var writable = new CheckBox { Content = "Allow changes to cloud files", IsChecked = previous?.Writable == true };
        var durations = new List<string> { "Until disconnected", "7 days", "30 days", "90 days" };
        if (previous?.Until is { } savedExpiry) durations.Add("Keep expiry on " + savedExpiry.ToLocalTime().ToString("g"));
        var expiry = new ComboBox { Header = "Access duration", ItemsSource = durations, SelectedIndex = durations.Count == 5 ? 4 : 0 };
        _body.Children.Add(writable); _body.Children.Add(expiry);
        AddButton("Connect live storage", async () =>
        {
            int[] days = [0, 7, 30, 90];
            await _controller.ConnectLiveAsync(location, values.ToDictionary(x => x.Key, x => x.Value()), writable.IsChecked == true,
                expiry.SelectedIndex == 4 ? previous?.Until : expiry.SelectedIndex > 0 ? DateTimeOffset.UtcNow.AddDays(days[expiry.SelectedIndex]) : null, _lifetime.Token);
            if (!_closed) { await ReloadHome(); _status.Message = "Live storage connected."; _status.Severity = InfoBarSeverity.Success; _status.IsOpen = true; }
        });
        AddButton("Back", ReloadHome);
    }

    private void AddButton(string text, Func<Task> action)
    {
        var button = SourceImportDialog.ActionButton(text);
        button.Click += async (_, _) => await Run(action);
        _body.Children.Add(button);
    }
    private async Task Run(Func<Task> action)
    {
        if (_busy || _closed) return;
        _busy = true; _progress.Visibility = Visibility.Visible; _interaction.IsEnabled = false; IsPrimaryButtonEnabled = false;
        try { await action(); }
        catch (OperationCanceledException) when (_closed || _lifetime.IsCancellationRequested) { }
        catch (Exception error) { if (!_closed) ShowError(error); }
        finally { _busy = false; if (!_closed) { _progress.Visibility = Visibility.Collapsed; _interaction.IsEnabled = true; IsPrimaryButtonEnabled = true; } }
    }
    private void ShowError(Exception error)
    {
        if (_closed) return;
        _status.Message = error.Message; _status.Severity = InfoBarSeverity.Error; _status.IsOpen = true;
    }
    public void Dispose()
    {
        if (_closed) return;
        _closed = true; _picker?.Dispose(); _lifetime.Cancel(); _lifetime.Dispose();
    }
}
