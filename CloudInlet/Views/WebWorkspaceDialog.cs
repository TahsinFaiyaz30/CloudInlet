using CloudInlet.Application;
using CloudInlet.Connectors;
using CloudInlet.Core.Transfers;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.ApplicationModel.DataTransfer;

namespace CloudInlet.Views;

internal sealed class WebWorkspaceDialog : ContentDialog, IDisposable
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
    internal string[]? ShareSelection { get; private set; }

    internal WebWorkspaceDialog(ClientController controller, nint owner, CancellationToken token)
    {
        _controller = controller; _owner = owner; _lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        Title = "CloudInlet Web"; CloseButtonText = "Close";
        SourceImportDialog.ConfigureLayout(this, 720);
        var panel = new StackPanel { Spacing = 12 };
        _interaction.Content = _body;
        panel.Children.Add(_interaction); panel.Children.Add(_status);
        Content = SourceImportDialog.ScrollContent(panel, 620, 680);
        PrimaryButtonClick += async (_, args) =>
        {
            args.Cancel = true;
            if (_saveAccess is { } save) await Run(save);
        };
        Closed += (_, _) => Dispose();
        var profile = controller.Web.Load();
        if (profile is not { WorkspaceId: not null, SetupComplete: true }) Setup(profile);
        else
        {
            AddButton("Load workspace", ReloadHome);
            Loaded += async (_, _) => await Run(ReloadHome);
        }
    }

    private void Setup(WebProfile? saved)
    {
        _body.Children.Clear(); _status.IsOpen = false;
        var web = new TextBox { Header = "CloudInlet website address", PlaceholderText = "https://your-cloudinlet-site",
            Text = saved?.WebOrigin ?? Environment.GetEnvironmentVariable("CLOUDINLET_WEB_ORIGIN") ?? "", IsReadOnly = saved?.WorkspaceId is not null };
        var api = new TextBox { Header = "API address (optional)", PlaceholderText = "Same as the website",
            Text = saved is null || saved.ApiOrigin == saved.WebOrigin ? "" : saved.ApiOrigin, IsReadOnly = saved?.WorkspaceId is not null };
        _body.Children.Add(SourceImportDialog.Text("Enter the address of your trusted CloudInlet deployment, then choose how to open your library on other devices."));
        _body.Children.Add(web); _body.Children.Add(api);
        AccessControls(new("pairing", null), saved?.WorkspaceId is null ? "Create web workspace" : "Finish web setup", async (username, password) =>
        {
            await _controller.Web.EnrollAsync(web.Text, api.Text, _lifetime.Token);
            await _controller.Web.SetAccessModeAsync(username, password, _lifetime.Token);
            if (!_closed) await ReloadHome();
        });
    }

    private void Home(WebProfile profile)
    {
        _picker?.Dispose(); _picker = null; _body.Children.Clear(); _status.IsOpen = false;
        PrimaryButtonText = ""; _saveAccess = null;
        _body.Children.Add(SourceImportDialog.Text(profile.WebOrigin));
        _body.Children.Add(SourceImportDialog.Text(_access.Mode == "pairing"
            ? "Pair a browser with a one-use link. Open it on your own device within five minutes."
            : "Sign in on any device as " + _access.Username + "."));
        AddButton(_access.Mode == "pairing" ? "Pair this browser" : "Open CloudInlet Web", () => OpenBrowser(null));
        if (_access.Mode == "pairing") AddButton("Copy pairing link for another device", async () =>
        {
            var link = await _controller.Web.CreatePairingAsync(_lifetime.Token);
            if (_closed) return;
            var data = new DataPackage(); data.SetText(link.AbsoluteUri);
            if (!Clipboard.SetContentWithOptions(data, new ClipboardContentOptions { IsAllowedInHistory = false, IsRoamable = false }))
                throw new IOException("Windows could not copy the pairing link. Try again.");
            _status.Message = "Pairing link copied. Open it on your device within five minutes.";
            _status.Severity = InfoBarSeverity.Success; _status.IsOpen = true;
        });
        AddButton("Share files…", async () =>
        {
            var files = await Windows.DesktopPickers.PickFilesAsync(_owner, "Share files", cancellationToken: _lifetime.Token);
            if (files.Count > 0) { ShareSelection = files.ToArray(); Hide(); }
        });
        AddButton("Share a folder…", async () =>
        {
            var folder = await Windows.DesktopPickers.PickFolderAsync(_owner, "Share folder", _lifetime.Token);
            if (folder is not null) { ShareSelection = [folder]; Hide(); }
        });
        AddButton("Manage devices", Devices);
        AddButton("Add a cloud folder", () => { PickFolder(); return Task.CompletedTask; });
        AddButton("Change access method", () =>
        {
            _body.Children.Clear(); _status.IsOpen = false;
            AccessControls(_access, "Save access method", async (username, password) =>
            {
                await _controller.Web.SetAccessModeAsync(username, password, _lifetime.Token);
                if (!_closed) await ReloadHome();
            });
            AddButton("Back", ReloadHome);
            return Task.CompletedTask;
        });
        foreach (var saved in profile.Folders)
        {
            var location = saved.Location;
            var displayed = location.DisplayName + (location.Path.Length == 0 ? "" : " / " + location.Path);
            if (saved.ConnectionId is { } connectionId)
                AddButton("Open " + displayed + " on the web", () => OpenBrowser(connectionId));
            AddButton("Refresh " + displayed, () => Publish(location));
        }
    }

    private async Task OpenBrowser(string? connectionId)
    {
        var target = await _controller.Web.OpenInBrowserAsync(connectionId, _access.Mode == "pairing", _lifetime.Token);
        if (!_closed && !await global::Windows.System.Launcher.LaunchUriAsync(target))
            throw new IOException("Windows could not open the website.");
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

    private void AccessControls(WebAccessMode current, string action, Func<string?, string?, Task> save)
    {
        var mode = new ComboBox { Header = "Access method", ItemsSource = new[] { "Pair trusted browsers (recommended)", "Username and password" },
            SelectedIndex = current.Mode == "password" ? 1 : 0 };
        var username = new TextBox { Header = "Username", Text = current.Username ?? "", MaxLength = 64 };
        var value = new PasswordBox { Header = "Password (at least 12 characters)", MaxLength = 1024 };
        var confirm = new PasswordBox { Header = "Confirm password", MaxLength = 1024 };
        var credentials = new StackPanel { Spacing = 8, Visibility = mode.SelectedIndex == 1 ? Visibility.Visible : Visibility.Collapsed };
        credentials.Children.Add(username); credentials.Children.Add(value); credentials.Children.Add(confirm);
        mode.SelectionChanged += (_, _) => credentials.Visibility = mode.SelectedIndex == 1 ? Visibility.Visible : Visibility.Collapsed;
        _body.Children.Add(mode); _body.Children.Add(credentials);
        PrimaryButtonText = action;
        _saveAccess = async () =>
        {
            if (mode.SelectedIndex == 1)
            {
                WebWorkspace.ValidatePasswordLogin(username.Text, value.Password);
                if (value.Password != confirm.Password) throw new ArgumentException("The passwords must match.");
            }
            await save(mode.SelectedIndex == 1 ? username.Text : null, mode.SelectedIndex == 1 ? value.Password : null);
            value.Password = confirm.Password = "";
        };
    }

    private void PickFolder()
    {
        _body.Children.Clear(); _status.IsOpen = false;
        _body.Children.Add(SourceImportDialog.Text("Publish an encrypted directory of the versions in this folder. File contents stay with the provider. Refresh here to include changes or renew temporary access."));
        var publish = SourceImportDialog.ActionButton("Enable this folder");
        publish.IsEnabled = false;
        _picker = new(_controller, _owner, "Folder for web access", _lifetime.Token,
            () => publish.IsEnabled = _picker is { IsWorking: false, Location: not null }, ShowError,
            connect: null,
            () => ConnectorCapabilities.Browse | ConnectorCapabilities.Read | ConnectorCapabilities.WebReadGrant, cloudOnly: true);
        _body.Children.Add(_picker.Surface);
        _body.Children.Add(SourceImportDialog.Text("Choose a saved account with an up-to-date direct-web connector. If OneDrive provides a temporary address without a verifiable expiry, use your OneDrive account through an always-on connector gateway in CloudInlet Web."));
        publish.Click += async (_, _) => { if (_picker?.Location is { } location) await Run(() => Publish(location)); };
        _body.Children.Add(publish);
        AddButton("Back", () => { Home(_controller.Web.Load()!); return Task.CompletedTask; });
    }

    private async Task Publish(TransferLocation location)
    {
        void ProgressText(int count) { if (!_closed) { _status.Severity = InfoBarSeverity.Informational;
            _status.Message = $"Preparing {count:N0} file and folder entries…"; _status.IsOpen = true; } }
        var progress = new Progress<int>(ProgressText);
        ProgressText(0);
        var count = await _controller.PublishWebFolderAsync(location, DateTimeOffset.UtcNow.AddDays(1), progress, _lifetime.Token);
        if (_closed) return;
        Home(_controller.Web.Load()!);
        _status.Message = $"Published {count:N0} entries. Direct permissions last up to one day and can expire earlier. Refresh this folder here to renew them.";
        _status.Severity = InfoBarSeverity.Success; _status.IsOpen = true;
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
