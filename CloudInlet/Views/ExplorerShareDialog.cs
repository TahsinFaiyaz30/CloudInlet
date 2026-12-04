using CloudInlet.Application;
using CloudInlet.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.ApplicationModel.DataTransfer;

namespace CloudInlet.Views;

internal sealed class ExplorerShareDialog : ContentDialog, IDisposable
{
    private readonly CancellationTokenSource _lifetime;
    private readonly StackPanel _body = new() { Spacing = 10 };
    private readonly ContentControl _controls = new() { HorizontalContentAlignment = HorizontalAlignment.Stretch };
    private readonly InfoBar _status = new() { IsClosable = false };
    private readonly ProgressBar _progress = new() { IsIndeterminate = true, Visibility = Visibility.Collapsed };
    private readonly ComboBox _destination = new() { Header = "Backup", HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly ComboBox _audience = new() { Header = "Who can open this link", HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly TextBox _emails = new() { Header = "Invited email addresses", PlaceholderText = "Separate addresses with commas", Visibility = Visibility.Collapsed };
    private readonly CheckBox _protect = new() { Content = "Require a sharing password" };
    private readonly PasswordBox _password = new() { Header = "Sharing password (at least 12 characters)", MaxLength = 1024, Visibility = Visibility.Collapsed };
    private readonly CheckBox _download = new() { Content = "Show download action", IsChecked = true };
    private readonly CheckBox _edit = new() { Content = "Allow editing supported text files", IsEnabled = false };
    private readonly ComboBox _duration = new() { Header = "Link duration", ItemsSource = new[] { "1 day", "7 days", "30 days", "90 days" }, SelectedIndex = 1 };
    private readonly TextBlock _destinationHint = SourceImportDialog.Text("");
    private readonly string[] _source;
    private readonly Dictionary<ShareBackup, string[]> _imports = [];
    private ShareResult? _result;
    private bool _busy, _closed;
    private int _probe;
    private readonly ClientController _controller;

    internal ExplorerShareDialog(ClientController controller, string[] paths, CancellationToken token)
    {
        _controller = controller; _lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        _source = ExplorerShareSelection.Normalize(paths);
        Title = _source.Length == 1 ? "Share " + Path.GetFileName(_source[0]) : $"Share {_source.Length} items";
        PrimaryButtonText = "Create link"; CloseButtonText = "Cancel";
        SourceImportDialog.ConfigureLayout(this, 520);
        var roots = controller.ShareBackups().OrderByDescending(r => r.Settings.RootPath.Length).ToArray();
        var matches = roots.Where(r => _source.All(p => ExplorerShareSelection.Inside(r.Settings.RootPath, p))).ToArray();
        var existing = matches.FirstOrDefault();
        if (matches.Length > 0) roots = matches;
        _destination.ItemsSource = roots; _destination.SelectedItem = existing ?? roots.FirstOrDefault();
        _destination.IsEnabled = roots.Length > 1;
        IsPrimaryButtonEnabled = roots.Length > 0;
        _audience.Items.Add("Anyone with the link"); _audience.SelectedIndex = 0;
        _audience.SelectionChanged += (_, _) => _emails.Visibility = _audience.SelectedIndex == 1 ? Visibility.Visible : Visibility.Collapsed;
        _protect.Checked += (_, _) => _password.Visibility = Visibility.Visible;
        _protect.Unchecked += (_, _) => { _password.Password = ""; _password.Visibility = Visibility.Collapsed; };
        foreach (var control in new UIElement[] { _destination, _destinationHint, _audience, _emails, _protect, _password, _duration, _download, _edit })
            _body.Children.Add(control);
        _body.Children.Add(SourceImportDialog.Text("People who can preview a file can save its contents. Direct file permissions may expire before the selected date."));
        _controls.Content = _body;
        var panel = new StackPanel { Spacing = 10 }; panel.Children.Add(_controls); panel.Children.Add(_progress); panel.Children.Add(_status);
        Content = SourceImportDialog.ScrollContent(panel, 480, 560);
        _destination.SelectionChanged += async (_, _) => await RefreshDestination();
        Loaded += async (_, _) =>
        {
            await RefreshDestination();
            try { if (await controller.Web.EmailInvitesAsync(_lifetime.Token) && !_closed) _audience.Items.Add("Invited email addresses"); }
            catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException) { }
        };
        PrimaryButtonClick += async (_, args) => { args.Cancel = true; await Submit(); };
        Closed += (_, _) => Dispose();
    }

    private async Task RefreshDestination()
    {
        var generation = ++_probe; _edit.IsChecked = false; _edit.IsEnabled = false;
        if (_destination.SelectedItem is not ShareBackup root)
        { _destinationHint.Text = "Set up a Windows backup in Cloud services to share Explorer items."; return; }
        var inside = _source.All(p => ExplorerShareSelection.Inside(root.Settings.RootPath, p));
        _destinationHint.Text = inside ? "CloudInlet will sync pending changes here before creating the link."
            : "Items outside this backup will be copied into its Shared files folder. Your originals stay in place.";
        try
        {
            var paths = _source.Select(p =>
            {
                if (!ExplorerShareSelection.Inside(root.Settings.RootPath, p)) return "Shared files";
                var relative = Path.GetRelativePath(root.Settings.RootPath, p);
                return relative == "." ? "" : relative.Replace('\\', '/');
            }).ToArray();
            var route = await root.Profile.ShareGatewayForBackupAsync(root, paths, _lifetime.Token);
            if (!_closed && generation == _probe) _edit.IsEnabled = route?.CanEdit == true;
        }
        catch (Exception) { /* The selected connector is rechecked when the owner creates the link. */ }
    }

    private async Task Submit()
    {
        if (_busy || _closed) return;
        _busy = true; _controls.IsEnabled = false; IsPrimaryButtonEnabled = false;
        var ct = _lifetime.Token;
        try
        {
            if (_result is not null)
            {
                var data = new DataPackage(); data.SetText(_result.Link.AbsoluteUri); Clipboard.SetContent(data); Clipboard.Flush();
                _status.Title = "Link copied"; return;
            }
            if (_destination.SelectedItem is not ShareBackup root) return;
            var password = _protect.IsChecked == true ? _password.Password : "";
            if (_protect.IsChecked == true && password.Length < 12) throw new ArgumentException("Use at least 12 characters for the sharing password.");
            var emails = _audience.SelectedIndex == 1 ? _emails.Text.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries) : [];
            if (_audience.SelectedIndex == 1 && (emails.Length is < 1 or > 20 || emails.Any(s => !System.Net.Mail.MailAddress.TryCreate(s, out var m) || m.Address != s)))
                throw new ArgumentException("Enter 1–20 email addresses separated by commas.");
            var options = new ShareOptions(new[] { 1, 7, 30, 90 }[_duration.SelectedIndex], _download.IsChecked == true, _edit.IsChecked == true, emails, password);
            _status.Title = ""; _status.Severity = InfoBarSeverity.Informational; _status.IsOpen = true; _progress.Visibility = Visibility.Visible;
            var progress = new Progress<string>(s => { if (!_closed && _result is null) _status.Message = s; });
            if (!_imports.TryGetValue(root, out var selection))
            {
                var outside = _source.Where(s => !ExplorerShareSelection.Inside(root.Settings.RootPath, s)).ToArray();
                var imported = outside.Length == 0 ? [] : await Task.Run(() => ExplorerShareSelection.ImportAsync(root.Settings, outside, progress, ct), ct);
                selection = _source.Except(outside, StringComparer.OrdinalIgnoreCase).Concat(imported).ToArray();
                _imports[root] = selection;
            }
            _result = await root.Profile.ShareFromExplorerAsync(root, selection, options, progress, ct);
            if (_closed) return;
            _password.Password = ""; _body.Children.Clear();
            _body.Children.Add(new TextBox { Header = "Share link", IsReadOnly = true, Text = _result.Link.AbsoluteUri, TextWrapping = TextWrapping.Wrap });
            _status.Severity = InfoBarSeverity.Success; _status.Title = "Link ready"; _status.Message = $"Expires {_result.Expires.LocalDateTime:g}.";
            PrimaryButtonText = "Copy link"; CloseButtonText = "Done";
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception error) { if (!_closed) { _status.Severity = InfoBarSeverity.Error; _status.IsOpen = true; _status.Title = "Sharing"; _status.Message = error.GetBaseException().Message; } }
        finally { _busy = false; if (!_closed) { _controls.IsEnabled = true; IsPrimaryButtonEnabled = true; _progress.Visibility = Visibility.Collapsed; } }
    }

    public void Dispose()
    {
        if (_closed) return;
        _closed = true; _lifetime.Cancel(); _lifetime.Dispose();
    }
}
