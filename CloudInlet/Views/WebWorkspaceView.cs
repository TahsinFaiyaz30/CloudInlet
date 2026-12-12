using CloudInlet.Application;
using CloudInlet.Connectors;
using CloudInlet.Core.Transfers;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using SettingsCard = CommunityToolkit.WinUI.Controls.SettingsCard;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Input;

namespace CloudInlet.Views;

internal sealed partial class WebWorkspaceView : UserControl, IDisposable
{
    private readonly ClientController _controller;
    private readonly nint _owner;
    private readonly Func<string[], Task> _share;
    private readonly Action _configured;
    private readonly ProgressBar _progress = new() { IsIndeterminate = true, Visibility = Visibility.Collapsed };
    private readonly CancellationTokenSource _lifetime;
    private StackPanel _body = new() { Spacing = 16 };
    private sealed record Pane(string Title, StackPanel Body, CloudLocationPicker? Picker, string Primary, Func<Task>? Save);
    private readonly List<Pane> _parents = [];
    internal string Title { get; private set; } = "CloudInlet Web";
    internal IEnumerable<string> Trail => _parents.Select(p => p.Title).Append(Title);
    internal int Depth => _parents.Count;
    private CancellationTokenSource? _operation;
    private CancellationToken WorkToken => _operation?.Token ?? _lifetime.Token;
    private bool LeftPage => _closed || WorkToken.IsCancellationRequested;
    internal event Action? NavigationChanged;
    private readonly ContentControl _interaction = new() { HorizontalContentAlignment = HorizontalAlignment.Stretch };
    private readonly InfoBar _status = new() { IsClosable = false };
    private CloudLocationPicker? _picker;
    private WebAccessMode _access = new("pairing", null);
    private Func<Task>? _saveAccess;
    private bool _busy, _closed;
    private readonly Button _primary = new() { Name = "PrimaryButton", Visibility = Visibility.Collapsed };
    internal Grid Surface => (Grid)Content;
    private string PrimaryButtonText { get => _primary.Content as string ?? ""; set { _primary.Content = value; _primary.Visibility = value.Length == 0 ? Visibility.Collapsed : Visibility.Visible; } }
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
            _body.Children.Add(SourceImportDialog.Text("Opening your workspace…", true));
            AddButton("Refresh workspace", ReloadHome);
            Loaded += async (_, _) => { if (!_closed) await Run(ReloadHome); };
        }
    }

    private void PushPage(string title)
    {
        _parents.Add(new(Title, _body, _picker, PrimaryButtonText, _saveAccess));
        _picker = null;
        Title = title;
        _body = new StackPanel { Spacing = 16 };
        _interaction.Content = _body;
        _saveAccess = null;
        PrimaryButtonText = "";
        _status.IsOpen = false;
        NavigationChanged?.Invoke();
    }

    internal void GoBackTo(int depth)
    {
        if (_closed || depth < 0 || depth >= Depth) return;
        _operation?.Cancel();
        StopWatchingPairing();
        while (Depth > depth)
        {
            _picker?.Dispose();
            var parent = _parents[^1];
            _parents.RemoveAt(Depth - 1);
            (Title, _body, _picker, PrimaryButtonText, _saveAccess) = (parent.Title, parent.Body, parent.Picker, parent.Primary, parent.Save);
        }
        _interaction.Content = _body;
        _status.IsOpen = false;
        NavigationChanged?.Invoke();
    }

    private void Heading(string title) => _body.Children.Add(SourceImportDialog.Heading(title));

    private static Button Command(string title, Func<Task> action, bool accent = false)
    {
        var button = SourceImportDialog.ActionButton(title);
        if (accent) button.Style = UiStyle("AccentButtonStyle");
        button.Click += async (_, _) => await action();
        return button;
    }

    private static StackPanel Commands(params Button[] buttons)
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        foreach (var button in buttons) panel.Children.Add(button);
        panel.SizeChanged += (_, _) =>
        {
            var width = buttons.Sum(button =>
            {
                button.Measure(new global::Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity));
                return button.DesiredSize.Width;
            }) + 8 * (buttons.Length - 1);
            var orientation = panel.ActualWidth < width ? Orientation.Vertical : Orientation.Horizontal;
            if (panel.Orientation != orientation) panel.Orientation = orientation;
        };
        return panel;
    }

    private static StackPanel Section(string title)
    {
        var section = new StackPanel { Spacing = 6 };
        section.Children.Add(SourceImportDialog.Heading(title));
        return section;
    }

    private void Card(string icon, string title, string description, Func<Task> action, StackPanel? section = null)
    {
        var card = new SettingsCard
        {
            Header = title, Description = description, HeaderIcon = FluentIcons.Create(icon),
            Style = UiStyle("CloudInletCategoryStyle"), IsClickEnabled = true,
            MinHeight = 56, Padding = new Thickness(14, 9, 14, 9)
        };
        var command = new XamlUICommand();
        command.ExecuteRequested += async (_, _) => await Run(action);
        card.Command = command;
        (section ?? _body).Children.Add(card);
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
        Heading("Website");
        var service = new StackPanel { Spacing = 12 };
        service.Children.Add(SourceImportDialog.Text("Use the hosted CloudInlet website or enter the address of your own deployment.", true));
        service.Children.Add(web);
        service.Children.Add(new Expander { Header = "Use a separate API server", HorizontalAlignment = HorizontalAlignment.Stretch, Content = api });
        _body.Children.Add(FormSurface(service));
        Heading("Sign-in methods");
        AccessControls(new("pairing", null), saved?.WorkspaceId is null ? "Create web workspace" : "Finish web setup", async (username, password, pairing) =>
        {
            await _controller.Web.EnrollAsync(web.Text, api.Text, WorkToken);
            await _controller.Web.SetAccessModeAsync(username, password, WorkToken, pairing);
            if (!LeftPage) { await ReloadHome(); _configured(); }
        });
    }

    private void Home(WebProfile profile)
    {
        StopWatchingPairing();
        _picker?.Dispose(); _picker = null;
        foreach (var pane in _parents) pane.Picker?.Dispose();
        _parents.Clear();
        Title = "CloudInlet Web";
        _body = new StackPanel { Spacing = 20 };
        _interaction.Content = _body;
        _status.IsOpen = false; PrimaryButtonText = ""; _saveAccess = null;
        var connected = profile.Folders.Where(f => f.ConnectionId is not null).ToArray();
        var host = new Uri(profile.WebOrigin).Authority;
        var intro = new StackPanel { Spacing = 14 };
        var identity = new Grid { ColumnSpacing = 12 };
        identity.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        identity.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        identity.Children.Add(new Image { Width = 42, Height = 42, Source = new BitmapImage(new Uri("ms-appx:///Assets/CloudInlet-32.png")) });
        var details = new StackPanel { Spacing = 2 };
        details.Children.Add(new TextBlock { Text = host, Style = UiStyle("SubtitleTextBlockStyle"), TextWrapping = TextWrapping.Wrap });
        details.Children.Add(SourceImportDialog.Text(connected.Length switch {
            0 => "Connect a storage location to open your files on the web.",
            1 => "1 connected storage location",
            _ => $"{connected.Length} connected storage locations"
        }, true));
        Grid.SetColumn(details, 1); identity.Children.Add(details);
        intro.Children.Add(identity);
        var actions = new List<Button>();
        if (connected.Length > 0) {
            actions.Add(Command("Open website", () => Run(() => OpenBrowser(null)), true));
            if (_access.Mode != "password") actions.Add(Command("Pair a browser", () => Run(ShowPairingCode)));
        } else actions.Add(Command("Connect storage", () => { PickFolder(); return Task.CompletedTask; }, true));
        intro.Children.Add(Commands(actions.ToArray()));
        _body.Children.Add(FormSurface(intro));

        var storage = Section("Storage locations");
        foreach (var saved in profile.Folders)
        {
            var path = saved.Location.Path.Trim('/');
            Card("folder", saved.Location.DisplayName + (path.Length > 0 ? " / " + path : ""),
                LocationAccess(saved), () => { LocationActions(saved); return Task.CompletedTask; }, storage);
        }
        foreach (var candidate in _controller.ShareBackups().Select(b => b.Location).Distinct()
                     .Where(l => !profile.Folders.Any(f => WebWorkspace.SameLocation(f.Location, l))))
            Card("cloud", candidate.DisplayName, "Connect this backup to the web", () => ConfigureLocation(candidate), storage);
        if (connected.Length > 0)
            Card("add", "Add a location", "Browse your connected cloud accounts.", () => { PickFolder(); return Task.CompletedTask; }, storage);
        if (profile.Folders.Any(f => f.Live && _controller.Connectors.Snapshot.Installed.TryGetValue(f.Location.Provider, out var installed) && installed.Current.Manifest.Version != f.ConnectorVersion))
            Card("sync", "Update connectors", "Apply available changes to your web locations.", async () => { await _controller.RefreshWebBindingsAsync(WorkToken); await ReloadHome(); }, storage);
        if (storage.Children.Count > 1) _body.Children.Add(storage);

        var access = Section("Browser access");
        Card("desktop", "Manage devices", "View and remove trusted browsers.", Devices, access);
        Card("history", "Pairing history", "Search pairing requests and password sign-ins, or revoke browser access.", ShowPairingHistory, access);
        Card("shield", "Sign-in methods", _access.Mode switch { "both" => "Pairing and password", "password" => "Username and password", _ => "Browser pairing" }, () =>
        {
            PushPage("Sign-in methods");
            AccessControls(_access, "Save changes", async (username, password, pairing) =>
            {
                await _controller.Web.SetAccessModeAsync(username, password, WorkToken, pairing);
                if (!LeftPage) await ReloadHome();
            });
            return Task.CompletedTask;
        }, access);
        if (connected.Length > 0)
        {
            var sharing = Section("Sharing");
            Card("document", "Share files", "Choose files and set link permissions.", async () =>
            {
                var files = await Windows.DesktopPickers.PickFilesAsync(_owner, "Share files", cancellationToken: WorkToken);
                if (!LeftPage && files.Count > 0) await _share(files.ToArray());
            }, sharing);
            Card("folder", "Share a folder", "Create a link to an entire folder.", async () =>
            {
                var folder = await Windows.DesktopPickers.PickFolderAsync(_owner, "Share folder", WorkToken);
                if (!LeftPage && folder is not null) await _share([folder]);
            }, sharing);
            _body.Children.Add(SourceImportDialog.PairedContent(access, sharing, 290));
        }
        else _body.Children.Add(access);
        NavigationChanged?.Invoke();
    }

    private static string LocationAccess(WebFolder saved) => saved.Live
        ? (saved.Writable ? "Can edit" : "Can view") + (saved.Until is { } until ? " · Until " + until.ToLocalTime().ToString("d") : " · Until disconnected")
        : "Published file links";

    private void LocationActions(WebFolder saved)
    {
        var location = saved.Location;
        PushPage(location.DisplayName);
        var intro = new StackPanel { Spacing = 8 };
        intro.Children.Add(SourceImportDialog.Heading(location.Path.Trim('/') is { Length: > 0 } path ? path : "Storage location"));
        intro.Children.Add(SourceImportDialog.Text(LocationAccess(saved), true));
        if (saved.ConnectionId is { } id) intro.Children.Add(Command("Open in browser", () => Run(() => OpenBrowser(id)), true));
        _body.Children.Add(FormSurface(intro));
        var settings = Section("Location settings");
        Card("shield", saved.Live ? "Manage access" : "Connect live storage", "Set permissions and access duration.", () => ConfigureLocation(location), settings);
        if (saved.Live && saved.Protocol != "gateway-v1")
            Card("sync", "Instant notifications", saved.Notifications ? "Review provider event delivery." : "Receive changes from this storage provider.", async () =>
            {
                var config = await _controller.Web.NotificationSetupAsync(saved, WorkToken);
                if (LeftPage) return;
                PushPage("Instant notifications");
                var form = new StackPanel { Spacing = 12 };
                form.Children.Add(SourceImportDialog.Text("Register storage events for this location. Your provider may meter event deliveries.", true));
                form.Children.Add(new TextBox { Header = "Notification receiver", Text = config.Receiver.AbsoluteUri, IsReadOnly = true });
                form.Children.Add(new PasswordBox { Header = "Webhook signing secret", Password = config.Secret });
                form.Children.Add(Command("Enable notifications", () => Run(async () =>
                {
                    await _controller.EnableRemoteNotificationsAsync(saved, config.Receiver, config.Secret, WorkToken);
                    if (!LeftPage) await ReloadHome();
                }), true));
                _body.Children.Add(FormSurface(form));
            }, settings);
        _body.Children.Add(settings);
        if (saved.ConnectionId is not null) Card("link", "Disconnect location", "Remove web access and sharing links for this location.", () =>
        {
            PushPage("Disconnect location");
            var form = new StackPanel { Spacing = 12 };
            form.Children.Add(SourceImportDialog.Heading("Disconnect " + location.DisplayName + "?"));
            form.Children.Add(SourceImportDialog.Text("Browsers will lose access to this location and its shared links will stop working."));
            form.Children.Add(Commands(Command("Cancel", () => { GoBackTo(Depth - 1); return Task.CompletedTask; }, true),
                Command("Disconnect", () => Run(async () => { await _controller.Web.DisconnectAsync(saved, WorkToken); if (!LeftPage) await ReloadHome(); }))));
            _body.Children.Add(FormSurface(form));
            return Task.CompletedTask;
        });
    }

    private async Task OpenBrowser(string? connectionId)
    {
        var target = _controller.Web.BrowserUri(connectionId);
        if (!LeftPage && !await global::Windows.System.Launcher.LaunchUriAsync(target))
            throw new IOException("Windows could not open the website.");
    }

    private async Task Devices()
    {
        var devices = await _controller.Web.DevicesAsync(WorkToken);
        if (LeftPage) return;
        if (Title != "Manage devices") PushPage("Manage devices");
        _body.Children.Clear();
        var section = Section("Trusted browsers");
        foreach (var device in devices.Where(device => !device.IsRevoked))
        {
            var revoke = Command("Remove access", () => Run(async () =>
            {
                await _controller.Web.RevokeDeviceAsync(device.Id, WorkToken);
                if (!LeftPage) await Devices();
            }));
            AutomationProperties.SetName(revoke, "Remove access for " + device.Name);
            section.Children.Add(new SettingsCard { Header = device.Name, HeaderIcon = FluentIcons.Create("desktop"),
                Description = "Paired browser", Content = revoke });
        }
        if (devices.All(d => d.IsRevoked)) section.Children.Add(SourceImportDialog.Surface(
            SourceImportDialog.Text("Browsers appear here after you finish pairing or sign in with a password.", true)));
        _body.Children.Add(section);
    }

    private async Task ReloadHome()
    {
        WorkToken.ThrowIfCancellationRequested();
        _access = await _controller.Web.AccessModeAsync(WorkToken);
        if (!LeftPage) Home(_controller.Web.Load()!);
    }

    private void AccessControls(WebAccessMode current, string action, Func<string?, string?, bool, Task> save)
    {
        var pairing = new CheckBox { Content = "Pair trusted browsers", IsChecked = current.Mode != "password" };
        var login = new CheckBox { Content = "Sign in with username and password", IsChecked = current.Mode != "pairing" };
        var username = new TextBox { Header = "Username", Text = current.Username ?? "", MaxLength = 64 };
        var value = new PasswordBox { Header = current.Username is null ? $"Password (at least {WebWorkspace.MinimumPasswordLength} characters)" : "New password (leave blank to keep)", MaxLength = 1024 };
        var confirm = new PasswordBox { Header = "Confirm password", MaxLength = 1024 };
        var credentials = new StackPanel { Spacing = 12, Visibility = login.IsChecked == true ? Visibility.Visible : Visibility.Collapsed };
        credentials.Children.Add(username);
        credentials.Children.Add(SourceImportDialog.PairedContent(value, confirm, 220));
        login.Checked += (_, _) => credentials.Visibility = Visibility.Visible;
        login.Unchecked += (_, _) => credentials.Visibility = Visibility.Collapsed;
        var pairMethod = new SettingsCard { Header = pairing, HeaderIcon = FluentIcons.Create("link"),
            Description = "Use a one-time code or scan a QR code from this PC." };
        var passwordMethod = new SettingsCard { Header = login, HeaderIcon = FluentIcons.Create("lock"),
            Description = "Allow browsers to sign in using the credentials you set here." };
        var methods = new StackPanel { Spacing = 6 };
        methods.Children.Add(pairMethod); methods.Children.Add(passwordMethod);
        _body.Children.Add(methods);
        _body.Children.Add(credentials);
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
        PushPage("Add a location");
        _body.Children.Add(SourceImportDialog.Text("Select cloud storage for this workspace. Devices access the provider through the configured connector."));
        var select = SourceImportDialog.ActionButton("Continue");
        select.IsEnabled = false;
        _picker = new(_controller, _owner, "Cloud location", _lifetime.Token,
            () => select.IsEnabled = _picker is { IsWorking: false, Location: not null }, ShowError, null,
            () => ConnectorCapabilities.Browse | ConnectorCapabilities.Read, cloudOnly: true);
        _body.Children.Add(_picker.Surface);
        select.Click += async (_, _) => { if (_picker?.Location is { } location) await Run(() => ConfigureLocation(location)); };
        _body.Children.Add(select);
    }

    private async Task ConfigureLocation(TransferLocation location)
    {
        var (fields, advice) = await _controller.LiveFieldsAsync(location, WorkToken);
        if (LeftPage) return;
        PushPage("Storage access");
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
        var rights = Section("Access to cloud files");
        rights.Children.Add(writable); rights.Children.Add(expiry);
        _body.Children.Add(FormSurface(rights));
        AddButton("Connect live storage", async () =>
        {
            int[] days = [0, 7, 30, 90];
            await _controller.ConnectLiveAsync(location, values.ToDictionary(x => x.Key, x => x.Value()), writable.IsChecked == true,
                expiry.SelectedIndex == 4 ? previous?.Until : expiry.SelectedIndex > 0 ? DateTimeOffset.UtcNow.AddDays(days[expiry.SelectedIndex]) : null, WorkToken);
            if (!LeftPage) { await ReloadHome(); _status.Message = "Live storage connected."; _status.Severity = InfoBarSeverity.Success; _status.IsOpen = true; }
        });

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
        using var operation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _operation = operation;
        _busy = true; _progress.Visibility = Visibility.Visible; _interaction.IsEnabled = false; IsPrimaryButtonEnabled = false;
        try { await action(); }
        catch (OperationCanceledException) when (operation.IsCancellationRequested) { }
        catch (Exception error) { if (!LeftPage) ShowError(error); }
        finally { _operation = null; _busy = false; if (!_closed) { _progress.Visibility = Visibility.Collapsed; _interaction.IsEnabled = true; IsPrimaryButtonEnabled = true; } }
    }
    private void ShowError(Exception error)
    {
        if (_closed) return;
        _status.Message = error.Message; _status.Severity = InfoBarSeverity.Error; _status.IsOpen = true;
    }
    public void Dispose()
    {
        if (_closed) return;
        _closed = true; StopWatchingPairing();
        foreach (var pane in _parents) pane.Picker?.Dispose();
        _parents.Clear(); _picker?.Dispose(); _lifetime.Cancel(); _lifetime.Dispose();
    }
}
