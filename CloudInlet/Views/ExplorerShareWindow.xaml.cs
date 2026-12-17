using CloudInlet.Application;
using CloudInlet.Core;
using CloudInlet.Windows;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Controls;
using Windows.ApplicationModel.DataTransfer;

namespace CloudInlet.Views;

/// <summary>Windows Share and Explorer can activate this window while the main window stays hidden.</summary>
public sealed partial class ExplorerShareWindow : Window
{
    private readonly MicaWindowFrame _frame;
    private readonly CancellationTokenSource _lifetime;
    private readonly ClientController _controller;
    private readonly Action<string[]> _setup;
    private readonly Action _services;
    private Action? _next;
    private string[] _source;
    private readonly ComboBox _destination = new() { Header = "Backup", HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly ComboBox _audience = new() { Header = "Who can open this link", HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly TextBox _emails = new() { Header = "Invited email addresses", PlaceholderText = "Separate addresses with commas", Visibility = Visibility.Collapsed };
    private readonly CheckBox _protect = new() { Content = "Require a sharing password" };
    private readonly PasswordBox _password = new() { Header = $"Sharing password (at least {WebWorkspace.MinimumPasswordLength} characters)", MaxLength = 1024, Visibility = Visibility.Collapsed };
    private readonly CheckBox _download = new() { Content = "Show download action", IsChecked = true };
    private readonly CheckBox _edit = new() { Content = "Allow editing supported text files", IsEnabled = false };
    private static readonly string[] Durations = ["1 day", "7 days", "30 days", "90 days"];
    private readonly ComboBox _duration = new() { Header = "Link duration", ItemsSource = Durations, SelectedIndex = 1 };
    private readonly TextBlock _durationHint = SourceImportDialog.Text("", true);
    private readonly TextBox _link = new() { IsReadOnly = true, TextWrapping = TextWrapping.Wrap };
    private readonly Button _shorten = new() { Content = "Shorten link" };
    private Uri? _shortLink;
    private readonly TextBlock _destinationHint = SourceImportDialog.Text("");
    private readonly Dictionary<ShareBackup, string[]> _imports = [];
    private ShareResult? _result;
    private bool _busy, _closed;
    private int _probe;
    internal bool Matches(string[] paths) => _source.SequenceEqual(paths, StringComparer.OrdinalIgnoreCase);

    internal ExplorerShareWindow(ClientController controller, string[] paths, CancellationToken token,
        Action<string[]> setup, Action services)
    {
        InitializeComponent();
        _controller = controller;
        _lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        _source = paths;
        _setup = setup;
        _services = services;
        _shorten.Click += Shorten_Click;
        _duration.SelectionChanged += (_, _) => UpdateDurationHint();
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(_link, "Share link");
        Surface.RequestedTheme = controller.Settings.Theme switch
        { "Light" => ElementTheme.Light, "Dark" => ElementTheme.Dark, _ => ElementTheme.Default };
        var icon = Path.Combine(AppContext.BaseDirectory, "Assets", BuildInfo.IconFileName);
        if (File.Exists(icon)) AppWindow.SetIcon(icon);
        _frame = new(this, Surface);
        SetTitleBar(Header);
        FluentIconMotion.Attach(Surface);
        Closed += (_, _) =>
        {
            _closed = true;
            _lifetime.Cancel();
            _lifetime.Dispose();
        };
        if (paths.Length == 0) ShowPicker();
        else Prepare(paths);
        Surface.Loaded += (_, _) =>
        {
            Fit();
            Dismiss.Focus(FocusState.Programmatic);
        };
    }

    private void ShowPicker()
    {
        Heading.Text = "Share with CloudInlet";
        Body.Children.Add(SourceImportDialog.Text("Choose what to share. You can review access before creating a link.", true));
        void AddChoice(string kind, string label, bool folder)
        {
            var button = new Button { Content = ConnectorBranding.WithIcon(SourceImportDialog.Text(label), FluentIcons.Create(kind, 24)),
                Padding = new Thickness(12, 10, 12, 10), HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(button, label);
            button.Click += async (_, _) =>
            {
                if (_closed || _busy) return;
                _busy = true;
                Form.IsEnabled = false;
                Status.IsOpen = false;
                try
                {
                    var ct = _lifetime.Token;
                    string[] selection = folder
                        ? await DesktopPickers.PickFolderAsync(_frame.Handle, "Choose folder", ct) is { } path ? [path] : []
                        : (await DesktopPickers.PickFilesAsync(_frame.Handle, cancellationToken: ct)).ToArray();
                    if (!_closed && selection.Length > 0) Prepare(selection);
                }
                catch (OperationCanceledException) { }
                catch (Exception error) { ShowError(error); }
                finally
                {
                    _busy = false;
                    if (!_closed) { Form.IsEnabled = true; Fit(); }
                }
            };
            Body.Children.Add(button);
        }
        AddChoice("document", "Choose files", false);
        AddChoice("folder", "Choose a folder", true);
        Primary.Visibility = Visibility.Collapsed;
    }

    private void Prepare(string[] paths)
    {
        Body.Children.Clear();
        Primary.Visibility = Visibility.Visible;
        try
        {
            _source = ExplorerShareSelection.Normalize(paths);
            Heading.Text = _source.Length == 1 ? "Share " + Path.GetFileName(_source[0]) : $"Share {_source.Length} items";
            ToolTipService.SetToolTip(Heading, Heading.Text);
            if (_controller.Web.Load() is not { SetupComplete: true })
            {
                Body.Children.Add(SourceImportDialog.Text("Set up CloudInlet Web to create a share link. You’ll review permissions before anything is shared."));
                Primary.Content = "Set up Web";
                _next = () => _setup(_source);
                return;
            }
            var roots = _controller.ShareBackups().OrderByDescending(r => r.Settings.RootPath.Length).ToArray();
            if (roots.Length == 0)
            {
                Body.Children.Add(SourceImportDialog.Text("Connect a Windows backup in Cloud services, then share these items again."));
                Primary.Content = "Cloud services";
                _next = _services;
                return;
            }
            ConfigureForm(roots);
        }
        catch (Exception error)
        {
            Heading.Text = "Share with CloudInlet";
            Primary.Visibility = Visibility.Collapsed;
            Dismiss.Content = "Close";
            ShowError(error);
        }
    }

    private void ConfigureForm(ShareBackup[] roots)
    {
        var matches = roots.Where(r => _source.All(p => ExplorerShareSelection.Inside(r.Settings.RootPath, p))).ToArray();
        var existing = matches.FirstOrDefault();
        if (matches.Length > 0) roots = matches;
        _destination.ItemsSource = roots; _destination.SelectedItem = existing ?? roots.FirstOrDefault();
        _destination.IsEnabled = roots.Length > 1;
        _audience.Items.Add("Anyone with the link"); _audience.SelectedIndex = 0;
        _audience.SelectionChanged += (_, _) => _emails.Visibility = _audience.SelectedIndex == 1 ? Visibility.Visible : Visibility.Collapsed;
        _protect.Checked += (_, _) => _password.Visibility = Visibility.Visible;
        _protect.Unchecked += (_, _) => { _password.Password = ""; _password.Visibility = Visibility.Collapsed; };
        foreach (var control in new UIElement[] { _destination, _destinationHint, _audience, _emails, _protect, _password, _duration, _durationHint, _download, _edit })
            Body.Children.Add(control);
        Body.Children.Add(SourceImportDialog.Text("People who can preview a file can save its contents. Direct file permissions may expire before the selected date."));
        _destination.SelectionChanged += async (_, _) => { if (!_closed) await RefreshDestination(); };
        _ = RefreshDestination();
        _ = LoadInvitesAsync(_lifetime.Token);
    }

    private async Task LoadInvitesAsync(CancellationToken token)
    {
        try
        {
            if (await _controller.Web.EmailInvitesAsync(token) && !_closed)
                _audience.Items.Add("Invited email addresses");
        }
        catch (Exception) { /* Public links remain available when invitation discovery is offline. */ }
    }

    private void Fit()
    {
        if (Surface.XamlRoot is null || _closed) return;
        var area = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Nearest).WorkArea;
        var scale = Surface.XamlRoot.RasterizationScale;
        var width = Math.Min((int)(520 * scale), area.Width - 40);
        Primary.Measure(new(double.PositiveInfinity, double.PositiveInfinity));
        Dismiss.Measure(new(double.PositiveInfinity, double.PositiveInfinity));
        var stacked = Primary.Visibility == Visibility.Visible &&
            width / scale < 48 + 2 * Math.Max(Primary.DesiredSize.Width, Dismiss.DesiredSize.Width);
        Grid.SetRow(Dismiss, stacked ? 1 : 0);
        Grid.SetColumn(Dismiss, stacked ? 0 : 1);
        Grid.SetColumnSpan(Dismiss, stacked ? 2 : 1);
        Grid.SetColumnSpan(Primary, stacked ? 2 : 1);
        Footer.RowSpacing = stacked ? 8 : 0;
        Surface.Measure(new(width / scale, double.PositiveInfinity));
        var height = Math.Min((int)Math.Ceiling(Surface.DesiredSize.Height * scale), area.Height - 48);
        AppWindow.MoveAndResize(new(area.X + (area.Width - width) / 2, area.Y + (area.Height - height) / 2, width, height));
    }

    private async void Primary_Click(object sender, RoutedEventArgs args)
    {
        if (_closed || _busy) return;
        if (_next is null) { await Submit(); return; }
        try { _next(); Close(); }
        catch (Exception error) { ShowError(error); }
    }

    private void ShowError(Exception error)
    {
        if (_closed) return;
        Status.Severity = InfoBarSeverity.Error;
        Status.Title = "Sharing";
        Status.Message = error.GetBaseException().Message;
        Status.IsOpen = true;
        Status.StartBringIntoView();
    }

    internal async Task ValidateAsync(string output, string theme, bool picker)
    {
        await Task.Delay(450);
        _frame.Validate(output, "share", picker ? "picker" : "selection");
        if (_closed || !AppWindow.IsVisible || Surface.ActualTheme.ToString() != theme ||
            Heading.ActualWidth <= 0 || Dismiss.ActualWidth <= 0 || Scroller.ActualHeight <= 0 ||
            (picker ? Primary.Visibility != Visibility.Collapsed || Body.Children.OfType<Button>().Count() != 2 :
                Primary.Content as string != "Set up Web" || Heading.Text != "Share Project notes.txt"))
            throw new InvalidOperationException("The independent sharing window is incomplete.");
        await UiSmokeCapture.SaveAsync(Surface, Path.Combine(output, picker ? "picker.png" : "share.png"));
        if (picker) return;

        var id = new string('a', 32);
        _result = new(new Uri($"https://example.invalid/#share={id}.{new string('b', 43)}"), null, id, "test");
        _next = null;
        PresentLink(_result);
        await Task.Delay(300);
        if (_link.Text != _result.Link.AbsoluteUri || _link.ActualWidth <= 0 || _shorten.ActualWidth <= 0 ||
            Primary.Content as string != "Copy link" || Dismiss.Content as string != "Done")
            throw new InvalidOperationException("The share link or its actions are missing.");
        await UiSmokeCapture.SaveAsync(Surface, Path.Combine(output, "result.png"));
    }

    private void Dismiss_Click(object sender, RoutedEventArgs args) => Close();
    private void Cancel_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        Close();
    }

    private GatewayShare? _route;

    private void UpdateDurationHint()
    {
        _durationHint.Text = _duration.SelectedIndex == 4
            ? "The link works until you revoke it or storage access ends."
            : _route?.AccessUntil is { } until ? $"Links expire no later than {until.LocalDateTime:g}, when storage access ends." : "";
        _durationHint.Visibility = _durationHint.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    private async Task RefreshDestination()
    {
        _route = null;
        var previous = _duration.SelectedIndex;
        _duration.ItemsSource = Durations;
        _duration.SelectedIndex = previous is >= 0 and < 4 ? previous : 1;
        UpdateDurationHint();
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
            if (_closed || generation != _probe || _result is not null) return;
            _route = route;
            _edit.IsEnabled = route?.CanEdit == true;
            if (route?.CanSharePermanently == true)
            {
                var selected = _duration.SelectedIndex;
                _duration.ItemsSource = Durations.Append("Permanent").ToArray();
                _duration.SelectedIndex = selected;
            }
            UpdateDurationHint();
        }
        catch (Exception) { /* The selected connector is rechecked when the owner creates the link. */ }
    }

    private void PresentLink(ShareResult result)
    {
        _password.Password = "";
        Heading.Text = "Link ready";
        ToolTipService.SetToolTip(Heading, null);
        Body.Children.Clear();
        Body.Children.Add(ConnectorPresentation.Line(_protect.IsChecked == true ? "lock" : "link",
            _audience.SelectedIndex == 1 ? "Invited email addresses" : _protect.IsChecked == true ? "Password required" : "Anyone with the link",
            result.Expires is { } expires ? $"Expires {expires.LocalDateTime:g}" : "Permanent · Until revoked or storage access ends"));
        _link.Text = result.Link.AbsoluteUri;
        _link.Header = "Share link";
        Body.Children.Add(_link);
        Body.Children.Add(_shorten);
        if (_protect.IsChecked == true) Body.Children.Add(SourceImportDialog.Text("Send the password separately.", true));
        Status.IsOpen = false;
        Primary.Content = "Copy link";
        Dismiss.Content = "Done";
        Progress.Visibility = Visibility.Collapsed;
        Fit();
    }

    private async void Shorten_Click(object sender, RoutedEventArgs args)
    {
        if (_closed || _busy || _result is null) return;
        _busy = true;
        _shorten.IsEnabled = Primary.IsEnabled = false;
        try
        {
            Status.IsOpen = false;
            var useShort = _link.Text == _result.Link.AbsoluteUri;
            _shorten.Content = "Shortening…";
            _shortLink ??= await _controller.Web.ShortenShareAsync(_result, _lifetime.Token);
            if (_closed) return;
            _link.Text = (useShort ? _shortLink : _result.Link).AbsoluteUri;
            _link.Header = useShort ? "Short link" : "Share link";
            _shorten.Content = useShort ? "Show full link" : "Show short link";
            Primary.Content = "Copy link";
        }
        catch (Exception)
        {
            if (_closed) return;
            _shorten.Content = "Shorten link";
            Status.Title = "Couldn’t shorten the link";
            Status.Message = "You can still copy the full link.";
            Status.Severity = InfoBarSeverity.Warning;
            Status.IsOpen = true;
        }
        finally
        {
            _busy = false;
            if (!_closed) { _shorten.IsEnabled = Primary.IsEnabled = true; Fit(); }
        }
    }

    private async Task CopyLinkAsync(CancellationToken ct)
    {
        Status.IsOpen = false;
        for (var attempt = 0; attempt < 3; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var data = new DataPackage();
                data.SetText(_link.Text);
                if (Clipboard.SetContentWithOptions(data, new ClipboardContentOptions { IsAllowedInHistory = false, IsRoamable = false }))
                {
                    // Persistence is optional. A busy clipboard manager can reject
                    // Flush even though SetContent has already copied the text.
                    try { Clipboard.Flush(); } catch (Exception) { }
                    Primary.Content = "Copied";
                    return;
                }
            }
            catch (Exception) { /* Another app can briefly hold the clipboard. */ }
            await Task.Delay(55 * (attempt + 1), ct);
        }
        if (_closed) return;
        Form.IsEnabled = true;
        _link.Focus(FocusState.Programmatic);
        _link.SelectAll();
        Primary.Content = "Copy link";
        Status.Severity = InfoBarSeverity.Informational;
        Status.Title = "The clipboard is busy";
        Status.Message = "Press Ctrl+C to copy the selected link.";
        Status.IsOpen = true;
        Fit();
    }

    private async Task Submit()
    {
        if (_busy || _closed) return;
        _busy = true; Form.IsEnabled = false; Primary.IsEnabled = false;
        var ct = _lifetime.Token;
        try
        {
            if (_result is not null)
            {
                await CopyLinkAsync(ct);
                return;
            }
            if (_destination.SelectedItem is not ShareBackup root) return;
            var password = _protect.IsChecked == true ? _password.Password : "";
            if (_protect.IsChecked == true) WebWorkspace.ValidateNewPassword(password);
            var emails = _audience.SelectedIndex == 1 ? _emails.Text.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries) : [];
            if (_audience.SelectedIndex == 1 && (emails.Length is < 1 or > 20 || emails.Any(s => !System.Net.Mail.MailAddress.TryCreate(s, out var m) || m.Address != s)))
                throw new ArgumentException("Enter 1–20 email addresses separated by commas.");
            var options = new ShareOptions(new[] { 1, 7, 30, 90, 0 }[_duration.SelectedIndex], _download.IsChecked == true, _edit.IsChecked == true, emails, password);
            Status.Title = ""; Status.Severity = InfoBarSeverity.Informational; Status.IsOpen = true; Progress.Visibility = Visibility.Visible;
            Status.StartBringIntoView();
            var progress = new Progress<string>(s => { if (!_closed && _busy && _result is null) Status.Message = s; });
            if (!_imports.TryGetValue(root, out var selection))
            {
                var outside = _source.Where(s => !ExplorerShareSelection.Inside(root.Settings.RootPath, s)).ToArray();
                var imported = outside.Length == 0 ? [] : await Task.Run(() => ExplorerShareSelection.ImportAsync(root.Settings, outside, progress, ct), ct);
                selection = _source.Except(outside, StringComparer.OrdinalIgnoreCase).Concat(imported).ToArray();
                _imports[root] = selection;
            }
            ct.ThrowIfCancellationRequested();
            _result = await root.Profile.ShareFromExplorerAsync(root, selection, options, progress, ct);
            if (_closed) return;
            PresentLink(_result);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception error) { ShowError(error); }
        finally { _busy = false; if (!_closed) { Form.IsEnabled = true; Primary.IsEnabled = true; Progress.Visibility = Visibility.Collapsed; } }
    }

}
