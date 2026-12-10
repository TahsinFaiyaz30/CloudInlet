using CloudInlet.Application;
using CloudInlet.Connectors;
using CloudInlet.Core.Transfers;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Windowing;
using Windows.ApplicationModel.DataTransfer;
using Windows.Graphics;
using Windows.Storage.Streams;
using QRCoder;

namespace CloudInlet.Views;

internal sealed class WebWorkspaceWindow : Window, IDisposable
{
    private readonly ClientController _controller;
    private readonly nint _owner;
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
    internal string[]? ShareSelection { get; private set; }

    internal WebWorkspaceWindow(ClientController controller, ElementTheme theme, CancellationToken token)
    {
        _controller = controller; _owner = WinRT.Interop.WindowNative.GetWindowHandle(this);
        _lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        Title = "CloudInlet Web";
        SystemBackdrop = new MicaBackdrop();
        AppWindow.Resize(new SizeInt32(670, 740));
        var root = new Grid { RequestedTheme = theme, Padding = new Thickness(24), RowSpacing = 16 };
        root.RowDefinitions.Add(new() { Height = GridLength.Auto });
        root.RowDefinitions.Add(new() { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new() { Height = GridLength.Auto });
        root.Children.Add(new TextBlock { Text = Title, Style = (Style)Microsoft.UI.Xaml.Application.Current.Resources["TitleTextBlockStyle"] });
        _interaction.Content = _body;
        var scroll = new ScrollViewer { Content = _interaction, HorizontalScrollMode = ScrollMode.Disabled, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        Grid.SetRow(scroll, 1); root.Children.Add(scroll);
        var footer = new StackPanel { Spacing = 8 }; footer.Children.Add(_status); footer.Children.Add(_primary);
        Grid.SetRow(footer, 2); root.Children.Add(footer);
        Content = root;
        _primary.Click += async (_, _) => { if (_saveAccess is { } save) await Run(save); };
        Closed += (_, _) => Dispose();
        var profile = controller.Web.Load();
        if (profile is not { WorkspaceId: not null, SetupComplete: true }) Setup(profile);
        else
        {
            AddButton("Load workspace", ReloadHome);
            root.Loaded += async (_, _) => await Run(ReloadHome);
        }
    }

    private void Setup(WebProfile? saved)
    {
        _body.Children.Clear(); _status.IsOpen = false;
        var web = new TextBox
        {
            Header = "CloudInlet website address",
            PlaceholderText = "https://your-cloudinlet-site",
            Text = saved?.WebOrigin ?? Environment.GetEnvironmentVariable("CLOUDINLET_WEB_ORIGIN") ?? "",
            IsReadOnly = saved?.WorkspaceId is not null
        };
        var api = new TextBox
        {
            Header = "API address (optional)",
            PlaceholderText = "Same as the website",
            Text = saved is null || saved.ApiOrigin == saved.WebOrigin ? "" : saved.ApiOrigin,
            IsReadOnly = saved?.WorkspaceId is not null
        };
        _body.Children.Add(SourceImportDialog.Text("Enter the address of your trusted CloudInlet deployment, then choose how to open your library on other devices."));
        _body.Children.Add(web); _body.Children.Add(api);
        AccessControls(new("pairing", null), saved?.WorkspaceId is null ? "Create web workspace" : "Finish web setup", async (username, password, pairing) =>
        {
            await _controller.Web.EnrollAsync(web.Text, api.Text, _lifetime.Token);
            await _controller.Web.SetAccessModeAsync(username, password, _lifetime.Token, pairing);
            if (!_closed) await ReloadHome();
        });
    }

    private void Home(WebProfile profile)
    {
        _picker?.Dispose(); _picker = null; _body.Children.Clear(); _status.IsOpen = false;
        PrimaryButtonText = ""; _saveAccess = null;
        _body.Children.Add(SourceImportDialog.Text(profile.WebOrigin));
        _body.Children.Add(SourceImportDialog.Text(_access.Mode switch
        {
            "both" => $"Pair a device or sign in as {_access.Username}.",
            "password" => $"Sign in as {_access.Username}.",
            _ => "Pair a browser to access this workspace."
        }));
        AddButton("Open CloudInlet Web", () => OpenBrowser(null));
        if (_access.Mode != "password") AddButton("Pair another device", ShowPairingCode);
        AddButton("Share files…", async () =>
        {
            var files = await Windows.DesktopPickers.PickFilesAsync(_owner, "Share files", cancellationToken: _lifetime.Token);
            if (files.Count > 0) { ShareSelection = files.ToArray(); Close(); }
        });
        AddButton("Share a folder…", async () =>
        {
            var folder = await Windows.DesktopPickers.PickFolderAsync(_owner, "Share folder", _lifetime.Token);
            if (folder is not null) { ShareSelection = [folder]; Close(); }
        });
        AddButton("Manage devices", Devices);
        AddButton("Add a cloud folder", () => { PickFolder(); return Task.CompletedTask; });
        AddButton("Change access method", () =>
        {
            _body.Children.Clear(); _status.IsOpen = false;
            AccessControls(_access, "Save access method", async (username, password, pairing) =>
            {
                await _controller.Web.SetAccessModeAsync(username, password, _lifetime.Token, pairing);
                if (!_closed) await ReloadHome();
            });
            AddButton("Back", ReloadHome);
            return Task.CompletedTask;
        });
        if (profile.Folders.Any(f => f.Live && _controller.Connectors.Snapshot.Installed.TryGetValue(f.Location.Provider, out var installed) && installed.Current.Manifest.Version != f.ConnectorVersion))
            AddButton("Retry connector updates", async () => { await _controller.RefreshWebBindingsAsync(_lifetime.Token); await ReloadHome(); });
        foreach (var saved in profile.Folders)
        {
            var location = saved.Location;
            var displayed = location.DisplayName + (location.Path.Length == 0 ? "" : " / " + location.Path);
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
        }
    }

    private async Task OpenBrowser(string? connectionId)
    {
        var target = await _controller.Web.OpenInBrowserAsync(connectionId, _access.Mode is "pairing" or "both", _lifetime.Token);
        if (!_closed && !await global::Windows.System.Launcher.LaunchUriAsync(target))
            throw new IOException("Windows could not open the website.");
    }

    private async Task ShowPairingCode()
    {
        var pairing = await _controller.Web.CreatePairingCodeAsync(_lifetime.Token);
        if (_closed) return;
        _body.Children.Clear();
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
        var value = new PasswordBox { Header = current.Username is null ? "Password (at least 12 characters)" : "New password (leave blank to keep)", MaxLength = 1024 };
        var confirm = new PasswordBox { Header = "Confirm password", MaxLength = 1024 };
        var credentials = new StackPanel { Spacing = 8, Visibility = login.IsChecked == true ? Visibility.Visible : Visibility.Collapsed };
        credentials.Children.Add(username); credentials.Children.Add(value); credentials.Children.Add(confirm);
        login.Checked += (_, _) => credentials.Visibility = Visibility.Visible;
        login.Unchecked += (_, _) => credentials.Visibility = Visibility.Collapsed;
        _body.Children.Add(pairing); _body.Children.Add(login); _body.Children.Add(credentials);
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
        var fields = await _controller.LiveFieldsAsync(location, _lifetime.Token);
        if (_closed) return;
        _body.Children.Clear(); _status.IsOpen = false;
        _body.Children.Add(SourceImportDialog.Text(location.DisplayName + " / " + location.Path));
        var values = new Dictionary<string, Func<string>>();
        foreach (var field in fields)
        {
            if (field.Secret) { var input = new PasswordBox { Header = field.Label }; _body.Children.Add(input); values.Add(field.Id, () => input.Password); }
            else { var input = new TextBox { Header = field.Label }; _body.Children.Add(input); values.Add(field.Id, () => input.Text); }
        }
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
        _busy = true; _interaction.IsEnabled = false; IsPrimaryButtonEnabled = false;
        try { await action(); }
        catch (OperationCanceledException) when (_closed || _lifetime.IsCancellationRequested) { }
        catch (Exception error) { if (!_closed) ShowError(error); }
        finally { _busy = false; if (!_closed) { _interaction.IsEnabled = true; IsPrimaryButtonEnabled = true; } }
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
