using CloudInlet.Application;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using QRCoder;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage.Streams;

namespace CloudInlet.Views;

internal sealed partial class WebWorkspaceView
{
    private CancellationTokenSource? _pairingWatch;
    private Task _watchCompletion = Task.CompletedTask;
    private DispatcherTimer? _countdown;
    private sealed record PairingDisplay(TextBlock Waiting, Action OnApproval, Action<string> Finish, Action Cancel, Task Ended);
    private void StopCountdown()
    {
        _countdown?.Stop();
        _countdown = null;
    }

    private void StopWatchingPairing()
    {
        StopCountdown();
        _pairingWatch?.Cancel();
        _pairingWatch = null;
    }

    private async Task ShowPairingCode()
    {
        PushPage("Pair a browser");
        await IssueCode(null);
    }

    private async Task IssueCode(WebPairingCode? previous)
    {
        StopWatchingPairing();
        if (previous is not null) await _watchCompletion;
        if (LeftPage) return;
        _body.Children.Clear();
        _body.Children.Add(Command("Get pairing code", () => Run(() => IssueCode(null)), true));
        var pairing = await _controller.Web.CreatePairingCodeAsync(WorkToken);
        Grid stamp;
        try
        {
            WorkToken.ThrowIfCancellationRequested();
            stamp = await PairingQr(pairing.QrPayload);
            WorkToken.ThrowIfCancellationRequested();
        }
        catch { await WithdrawCode(pairing); throw; }
        var display = DisplayCode(pairing, stamp);
        _pairingWatch = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _watchCompletion = WatchPairing(pairing, _pairingWatch, display);
    }

    private PairingDisplay DisplayCode(WebPairingCode pairing, Grid stamp)
    {
        _body.Children.Clear();
        var page = _body;
        var ended = false;
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var used = false;
        var card = new StackPanel { Spacing = 14 };
        var title = SourceImportDialog.Heading("Finish pairing");
        var instructions = SourceImportDialog.Text("Open in browser copies your code. Paste it on the website, then review the browser details on this PC.", true);
        card.Children.Add(title);
        card.Children.Add(instructions);

        var value = new TextBlock { Text = pairing.Code.Insert(5, " "), IsTextSelectionEnabled = true,
            Style = UiStyle("SubtitleTextBlockStyle"), FontFamily = new("Consolas") };
        var copy = SourceImportDialog.ActionButton("Copy code");
        copy.Click += async (_, _) => await Run(CopyCode);
        var open = Command("Open in browser", () => Run(async () =>
        {
            await CopyCode();
            if (!await global::Windows.System.Launcher.LaunchUriAsync(pairing.Website))
                throw new IOException("Open the website using Copy link.");
        }), true);
        var copyLink = SourceImportDialog.ActionButton("Copy link");
        copyLink.Click += async (_, _) => await Run(() =>
        {
            CopyText(pairing.Website.AbsoluteUri);
            copyLink.Content = "Link copied";
            return Task.CompletedTask;
        });
        var cancel = SourceImportDialog.ActionButton("Cancel pairing");
        var label = SourceImportDialog.Text("One-time code", true);
        AutomationProperties.SetLabeledBy(value, label);
        var codeText = new StackPanel { Spacing = 2 }; codeText.Children.Add(label); codeText.Children.Add(value);
        var inset = new Grid { ColumnSpacing = 12 };
        inset.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        inset.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        Grid.SetColumn(copy, 1); inset.Children.Add(codeText); inset.Children.Add(copy);
        inset.RowDefinitions.Add(new() { Height = GridLength.Auto });
        inset.RowDefinitions.Add(new() { Height = GridLength.Auto });
        var metrics = new global::Windows.UI.ViewManagement.UISettings();
        inset.SizeChanged += (_, _) =>
        {
            var narrow = inset.ActualWidth < 300 * metrics.TextScaleFactor;
            Grid.SetColumnSpan(codeText, narrow ? 2 : 1); Grid.SetColumn(copy, narrow ? 0 : 1); Grid.SetRow(copy, narrow ? 1 : 0);
            inset.RowSpacing = narrow ? 6 : 0;
        };
        card.Children.Add(new Border { Child = inset, CornerRadius = new(8), Padding = new(14),
            Background = (Brush)Microsoft.UI.Xaml.Application.Current.Resources["SubtleFillColorSecondaryBrush"] });
        var deadline = SourceImportDialog.Text("", true);
        card.Children.Add(deadline);
        ToolTipService.SetToolTip(open, "Copy the pairing code and open " + pairing.Website.Authority);
        ToolTipService.SetToolTip(copyLink, pairing.Website.AbsoluteUri);
        var controls = Commands(open, copyLink, cancel);
        card.Children.Add(controls);
        var waiting = SourceImportDialog.Text("Waiting for a browser to request access…", true);
        AutomationProperties.SetLiveSetting(waiting, AutomationLiveSetting.Polite);
        var ring = new ProgressRing { Width = 16, Height = 16, IsActive = true };
        var status = new Grid { ColumnSpacing = 8 };
        status.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        status.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        Grid.SetColumn(waiting, 1); status.Children.Add(ring); status.Children.Add(waiting);
        card.Children.Add(status);
        var renew = Command("Generate a new code", () => Run(() => IssueCode(pairing)));
        card.Children.Add(renew);

        var qrCard = new StackPanel { Spacing = 10, HorizontalAlignment = HorizontalAlignment.Center };
        qrCard.Children.Add(SourceImportDialog.Heading("Scan on another device"));
        qrCard.Children.Add(stamp);
        qrCard.Children.Add(SourceImportDialog.Text($"Use your camera or Scan QR code on {pairing.Website.Authority}.", true));
        var left = FormSurface(card); var right = FormSurface(qrCard);
        var layout = new Grid { ColumnSpacing = 12 };
        layout.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        layout.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        layout.RowDefinitions.Add(new() { Height = GridLength.Auto }); layout.RowDefinitions.Add(new() { Height = GridLength.Auto });
        layout.Children.Add(left); layout.Children.Add(right);
        layout.SizeChanged += (_, _) =>
        {
            var narrow = layout.ActualWidth < 760 * metrics.TextScaleFactor;
            right.Width = narrow ? double.NaN : 236 * metrics.TextScaleFactor;
            Grid.SetColumn(right, narrow ? 0 : 1); Grid.SetRow(right, narrow ? 1 : 0);
            layout.RowSpacing = narrow ? 12 : 0;
        };
        _body.Children.Add(layout);

        Task CopyCode()
        {
            if (ended || used || DateTimeOffset.UtcNow >= pairing.ExpiresAt) throw new InvalidOperationException("This code expired. Generate a new code.");
            CopyText(pairing.Code); copy.Content = "Copied";
            return Task.CompletedTask;
        }

        void HideQr()
        {
            ring.IsActive = false;
            ring.Visibility = Visibility.Collapsed;
            right.Visibility = Visibility.Collapsed;
            qrCard.Children.Clear();
            Grid.SetColumnSpan(left, 2);
        }

        void OnApproval()
        {
            used = true;
            HideQr();
            value.Text = "—";
            label.Text = "Code used";
            copy.IsEnabled = open.IsEnabled = renew.IsEnabled = false;
            instructions.Visibility = Visibility.Collapsed;
        }

        void Finish(string result)
        {
            if (ended || _closed || !ReferenceEquals(_body, page)) return;
            ended = true;
            completed.TrySetResult();
            StopCountdown();
            HideQr();
            if (page.Children.Count > 1) page.Children.RemoveAt(0);
            value.Text = "—";
            copy.IsEnabled = open.IsEnabled = cancel.IsEnabled = false;
            copy.Content = "Copy code";
            copy.Visibility = controls.Visibility = renew.Visibility = Visibility.Visible;
            title.Visibility = status.Visibility = Visibility.Visible;
            instructions.Visibility = Visibility.Collapsed;
            waiting.Text = result;
            deadline.Text = $"Code inactive · {pairing.Website.Authority}";
            label.Text = "One-time code";
            renew.IsEnabled = true;
            renew.Style = UiStyle("AccentButtonStyle");
            NavigationChanged?.Invoke();
        }

        void Cancel()
        {
            if (ended || !ReferenceEquals(_body, page)) return;
            Finish(DateTimeOffset.UtcNow >= pairing.ExpiresAt ? "This code expired. Generate a new code to try again."
                : "Pairing cancelled. Generate a new code to try again.");
            StopWatchingPairing();
        }

        void RefreshDeadline()
        {
            var remaining = pairing.ExpiresAt - DateTimeOffset.UtcNow;
            if (remaining <= TimeSpan.Zero) { Cancel(); return; }
            var seconds = (int)Math.Ceiling(remaining.TotalSeconds);
            deadline.Text = $"{seconds / 60}:{seconds % 60:00} remaining · Expires at {pairing.ExpiresAt.ToLocalTime():T} · {pairing.Website.Authority}";
        }

        cancel.Click += (_, _) => Cancel();
        _countdown = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        _countdown.Tick += (_, _) => RefreshDeadline();
        _countdown.Start();
        RefreshDeadline();
        return new(waiting, OnApproval, Finish, Cancel, completed.Task);
    }

    internal void LeavePairingPage()
    {
        if (Title == "Pair a browser" && Depth > 0) GoBackTo(Depth - 1);
    }

    private static void NotifyRequest(bool visible) =>
        (Microsoft.UI.Xaml.Application.Current as App)?.PairingNotification(visible);

    private static Grid RequestDetails(WebPairingStatus request, string site, WebPairingAttempt? attempt = null)
    {
        static Grid Group(string title, params (string Name, string? Value)[] fields)
        {
            var grid = new Grid { ColumnSpacing = 14, RowSpacing = 7 };
            grid.ColumnDefinitions.Add(new() { Width = GridLength.Auto, MaxWidth = 148 });
            grid.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
            grid.RowDefinitions.Add(new() { Height = GridLength.Auto });
            var heading = SourceImportDialog.Heading(title);
            Grid.SetColumnSpan(heading, 2);
            grid.Children.Add(heading);
            foreach (var (name, value) in fields)
            {
                int row = grid.RowDefinitions.Count;
                grid.RowDefinitions.Add(new() { Height = GridLength.Auto });
                var label = SourceImportDialog.Text(name, true);
                var detail = SourceImportDialog.Text(value ?? "Not provided");
                detail.IsTextSelectionEnabled = true;
                AutomationProperties.SetLabeledBy(detail, label);
                Grid.SetRow(label, row);
                Grid.SetRow(detail, row);
                Grid.SetColumn(detail, 1);
                grid.Children.Add(label);
                grid.Children.Add(detail);
            }
            return grid;
        }

        var device = Group("Device", ("Name", request.DeviceName ?? $"{request.Browser} on {request.System}"),
            ("Model", request.Model), ("System", $"{request.Device} · {request.System}"),
            ("Browser", request.Browser), ("Language", request.Language), ("Time zone", request.TimeZone));
        var fields = new List<(string, string?)>
        {
            ("Method", attempt?.Method ?? (request.Method == "qr" ? "QR code" : "One-time code")),
            ("Website", site), ("IP address", request.Ip), ("Requested", request.RequestedAt?.ToLocalTime().ToString("G"))
        };
        if (attempt is not null)
        {
            if (request.Username is { } username)
            {
                fields.Add(("Username", username));
                fields.Add(("Password", attempt.PasswordResult));
            }
            else
            {
                fields.Add(("Pairing code", attempt.DisplayCode));
                fields.Add(("Code expiry", attempt.ExpiresAt.ToLocalTime().ToString("G")));
                fields.Add(("Updated", attempt.UpdatedAt.ToLocalTime().ToString("G")));
            }
        }
        return SourceImportDialog.PairedContent(device, Group("Access", fields.ToArray()), 320);
    }

    // Keep request identity attached to the row, including while another browser
    // joins or withdraws. A click must never select a different device by index.
    private sealed class PairingInbox
    {
        private readonly Dictionary<string, Expander> _rows = new(StringComparer.Ordinal);
        private readonly StackPanel _list = new() { Spacing = 6 };
        private readonly TextBlock _heading = SourceImportDialog.Heading("Browser requests");
        private readonly PairingDisplay _display;
        private readonly WebPairingCode _pairing;
        private readonly StackPanel _host;
        private readonly StackPanel _panel = new() { Spacing = 10 };
        private readonly WebWorkspaceView _view;
        private TaskCompletionSource<string?> _choice = NewChoice();

        private static TaskCompletionSource<string?> NewChoice() => new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal Task<string?> Choice => _choice.Task;
        internal TextBlock Status => _display.Waiting;
        internal void Detach() => _host.Children.Remove(_panel);

        internal PairingInbox(WebWorkspaceView view, WebPairingCode pairing, PairingDisplay display)
        {
            _view = view;
            _host = view._body;
            _pairing = pairing;
            _display = display;
            AutomationProperties.SetLiveSetting(_heading, AutomationLiveSetting.Polite);
            _panel.Children.Add(_heading);
            _panel.Children.Add(SourceImportDialog.Text("Check the device details before you approve. Choosing one browser declines all other requests for this code.", true));
            _panel.Children.Add(_list);
            _host.Children.Insert(0, _panel);
        }

        internal void Update(WebPairingStatus[] pending, bool firstForCode)
        {
            var active = pending.Select(item => item.RequestId!).ToHashSet(StringComparer.Ordinal);
            foreach (var id in _rows.Keys.Where(id => !active.Contains(id)).ToArray())
            {
                _list.Children.Remove(_rows[id]);
                _rows.Remove(id);
            }
            if (Choice.IsCompletedSuccessfully && Choice.Result is { } selected && !active.Contains(selected))
            {
                _choice = NewChoice();
                _list.IsHitTestVisible = true;
                foreach (var row in _rows.Values) row.IsEnabled = true;
            }
            // Change the default only on arrival. Repeated polls must leave the
            // user's choice of which browser to inspect alone.
            if (_rows.Count == 1 && pending.Length > 1)
                _rows.Values.Single().IsExpanded = false;
            foreach (var item in pending)
            {
                var id = item.RequestId!;
                if (_rows.ContainsKey(id)) continue;
                var row = CreateRow(item);
                _rows.Add(id, row);
                _list.Children.Add(row);
                if (firstForCode) row.IsExpanded = true;
            }
            _heading.Text = pending.Length == 1 ? "1 browser request" : $"{pending.Length} browser requests";
            if (!Choice.IsCompleted) Status.Text = pending.Length == 1 ? "1 device is waiting for your approval."
                : $"{pending.Length} devices are waiting for your approval.";
        }

        private Expander CreateRow(WebPairingStatus request)
        {
            var name = request.DeviceName ?? $"{request.Browser} on {request.System}";
            var header = new Grid { ColumnSpacing = 12, Padding = new(0, 6, 0, 6) };
            header.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            header.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
            header.Children.Add(new FontIcon { Glyph = request.Device switch { "Phone" => "\uE8EA", "Tablet" => "\uE70A", _ => "\uE7F8" }, FontSize = 22 });
            var summary = new StackPanel { Spacing = 2 };
            summary.Children.Add(SourceImportDialog.Heading(name));
            summary.Children.Add(SourceImportDialog.Text($"{(request.Method == "qr" ? "QR code" : "One-time code")} · {request.Ip} · {request.RequestedAt?.ToLocalTime():T}", true));
            Grid.SetColumn(summary, 1);
            header.Children.Add(summary);
            var row = new Expander { Header = header, HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch };
            AutomationProperties.SetName(row, $"{name}, {request.Ip}, {request.RequestedAt?.ToLocalTime():T}");
            row.Expanding += (_, _) =>
            {
                foreach (var other in _rows.Values)
                    if (!ReferenceEquals(row, other)) other.IsExpanded = false;
                if (row.Content is not null) return;
                var details = new StackPanel { Spacing = 12 };
                details.Children.Add(RequestDetails(request, _pairing.Website.Authority));
                var confirm = Command("Confirm pairing", () =>
                {
                    if (_view._closed || !ReferenceEquals(_host, _view._body) || _host.Children.Count < 2 ||
                        !ReferenceEquals(_host.Children[0], _panel) || !_rows.TryGetValue(request.RequestId!, out var current) ||
                        !ReferenceEquals(row, current) || !row.IsExpanded) return Task.CompletedTask;
                    if (DateTimeOffset.UtcNow >= _pairing.ExpiresAt) { _display.Cancel(); return Task.CompletedTask; }
                    if (_choice.TrySetResult(request.RequestId))
                    {
                        _list.IsHitTestVisible = false;
                        foreach (var peer in _rows.Values) peer.IsEnabled = false;
                        Status.Visibility = Visibility.Visible;
                        Status.Text = $"Approving {name}…";
                    }
                    return Task.CompletedTask;
                }, true);
                AutomationProperties.SetName(confirm, $"Confirm pairing for {name}, {request.Ip}");
                details.Children.Add(confirm);
                row.Content = details;
            };
            return row;
        }

        internal void Approved()
        {
            _display.OnApproval();
            _list.Visibility = Visibility.Collapsed;
            _heading.Text = "Browser approved";
            _panel.Children[1].Visibility = Visibility.Collapsed;
            Status.Text = "Connecting your browser…";
            Status.Visibility = Visibility.Visible;
        }
    }

    internal async Task<string?> PreviewPairingRequest(TimeSpan remaining)
    {
        if (!Environment.GetCommandLineArgs().Contains("--ui-smoke")) throw new InvalidOperationException();
        PushPage("Pair a browser");
        var pairing = new WebPairingCode("fixture", "A3BC5DF7GH", new("https://cloudinlet.example"),
            DateTimeOffset.UtcNow.Add(remaining), "cO2ZMrByjFFLrKZjqgvt1JWbLrrrcbcJI54kJoOn8i8");
        var display = DisplayCode(pairing, await PairingQr(pairing.QrPayload));
        var inbox = new PairingInbox(this, pairing, display);
        inbox.Update([
            new("requested", "phone", Device: "Phone", System: "Android 15", Browser: "Chrome 136.0.7103.31",
                Ip: "192.0.2.1", RequestedAt: DateTimeOffset.Now.AddSeconds(-4), DeviceName: "Chrome on Pixel 8",
                Model: "Pixel 8", Language: "en-BD", TimeZone: "Asia/Dhaka", Method: "qr"),
            new("requested", "laptop", Device: "Computer", System: "Windows 11", Browser: "Microsoft Edge 137",
                Ip: "192.0.2.2", RequestedAt: DateTimeOffset.Now, DeviceName: "Microsoft Edge on Windows",
                Language: "en-US", TimeZone: "Asia/Dhaka")
        ], firstForCode: false);
        NavigationChanged?.Invoke();
        return await Task.WhenAny(inbox.Choice, display.Ended) == inbox.Choice ? await inbox.Choice : null;
    }

    private async Task<WebPairingStatus> WithdrawCode(WebPairingCode pairing)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        return await _controller.Web.ClosePairingAsync(pairing, timeout.Token);
    }

    private async Task WatchPairing(WebPairingCode pairing, CancellationTokenSource watch, PairingDisplay display)
    {
        var status = display.Waiting;
        var token = watch.Token;
        PairingInbox? inbox = null;
        var seen = new Dictionary<string, WebPairingStatus>(StringComparer.Ordinal);
        var recorded = new Dictionary<string, string>(StringComparer.Ordinal);
        string? winner = null;
        bool finished = false, approved = false;

        void Record(string id, string outcome)
        {
            if (recorded.GetValueOrDefault(id) == outcome) return;
            try
            {
                _controller.Web.RecordPairing(pairing, seen[id], outcome);
                recorded[id] = outcome;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException or InvalidOperationException)
            {
                if (!token.IsCancellationRequested) ShowError(new IOException("Windows could not save this request to pairing history.", e));
            }
        }

        void Observe(WebPairingStatus state)
        {
            winner = state.WinnerId ?? winner;
            var arrived = false;
            foreach (var item in state.Candidates)
            {
                var id = item.RequestId!;
                if (seen.TryGetValue(id, out var previous))
                {
                    if (previous with { State = item.State } != item) throw new InvalidDataException("Browser details changed. Start pairing again.");
                }
                else if (item.State == "requested") arrived = true;
                seen[id] = item;
            }
            if (arrived && state.State == "requested" && !token.IsCancellationRequested) NotifyRequest(true);
        }

        void RecordGroup(string outcome)
        {
            foreach (var (id, item) in seen)
                Record(id, item.State == "withdrawn" ? "Cancelled" :
                    winner is not null && winner != id ? "Declined" : outcome);
        }

        void Finish(string message, string outcome)
        {
            finished = true;
            RecordGroup(outcome);
            display.Finish(message);
        }

        try
        {
            while (!token.IsCancellationRequested && DateTimeOffset.UtcNow < pairing.ExpiresAt)
            {
                using var request = CancellationTokenSource.CreateLinkedTokenSource(token);
                request.CancelAfter(TimeSpan.FromSeconds(7));
                try
                {
                    var state = await _controller.Web.PairingStatusAsync(pairing, request.Token);
                    token.ThrowIfCancellationRequested();
                    Observe(state);
                    if (state.State != "paired" && DateTimeOffset.UtcNow >= pairing.ExpiresAt)
                    {
                        display.Cancel();
                        return;
                    }
                    switch (state.State)
                    {
                        case "requested":
                            RecordGroup("Requested");
                            var first = inbox is null;
                            inbox ??= new(this, pairing, display);
                            var pending = state.Candidates.Where(item => item.State == "requested").ToArray();
                            inbox.Update(pending, firstForCode: seen.Count == 1);
                            if (first) NavigationChanged?.Invoke();
                            status = inbox.Status;
                            if (!inbox.Choice.IsCompleted) break;
                            var choice = await inbox.Choice;
                            token.ThrowIfCancellationRequested();
                            if (choice is null) return;
                            // The user selected a specific request. A withdrawn browser cannot
                            // silently hand its approval to another row, even between polls.
                            await _controller.Web.DecidePairingAsync(pairing, choice, true, request.Token);
                            token.ThrowIfCancellationRequested();
                            winner = choice;
                            goto case "approved";
                        case "approved":
                            if (!approved)
                            {
                                approved = true;
                                NotifyRequest(false);
                                inbox?.Approved();
                            }
                            RecordGroup("Approved");
                            status.Text = "Approved. Connecting your browser…";
                            break;
                        case "paired":
                            Finish("Browser paired. You can remove access in Manage devices.", "Paired");
                            return;
                        case "declined":
                            Finish("Pairing declined.", "Declined");
                            return;
                        case "waiting":
                        case "withdrawn" when winner is null && !approved:
                            // The last browser withdrew its request, not the PC's invitation.
                            // Keep polling with the original QR, code and expiry.
                            RecordGroup("Cancelled");
                            if (inbox is not null)
                            {
                                inbox.Detach();
                                inbox = null;
                                NotifyRequest(false);
                                NavigationChanged?.Invoke();
                            }
                            status.Text = "Waiting for a browser to request access…";
                            break;
                        case "withdrawn":
                            // Approval already consumed this code, even if the winner backed out.
                            display.Finish("The browser cancelled this request. Generate a new code to try again.");
                            return;
                        case "inactive":
                            Finish("This pairing is no longer active.", "Cancelled");
                            return;
                    }
                }
                catch (HttpRequestException ex) when (ex.StatusCode == System.Net.HttpStatusCode.Conflict)
                { status.Text = "The request changed. Checking which browsers are still waiting…"; }
                catch (HttpRequestException) { status.Text = "Reconnecting to CloudInlet Web…"; }
                catch (OperationCanceledException) when (!token.IsCancellationRequested) { status.Text = "Reconnecting to CloudInlet Web…"; }
                status.Visibility = string.IsNullOrWhiteSpace(status.Text) ? Visibility.Collapsed : Visibility.Visible;
                var delay = Task.Delay(TimeSpan.FromSeconds(1.5), token);
                if (inbox is { Choice.IsCompleted: false } && !approved) await Task.WhenAny(inbox.Choice, delay);
                else await delay;
            }
            if (!token.IsCancellationRequested) display.Finish("This code expired. Generate a new code to try again.");
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error) { if (!token.IsCancellationRequested) { display.Finish("Pairing stopped."); ShowError(error); } }
        finally
        {
            if (seen.Count > 0 && !approved) NotifyRequest(false);
            if (ReferenceEquals(_pairingWatch, watch)) _pairingWatch = null;
            watch.Dispose();
            if (!finished)
            {
                try
                {
                    var final = await WithdrawCode(pairing);
                    Observe(final);
                    RecordGroup(final.State switch { "paired" => "Paired", "declined" => "Declined",
                        _ => DateTimeOffset.UtcNow >= pairing.ExpiresAt ? "Expired" : "Cancelled" });
                }
                catch (Exception error) when (error is HttpRequestException or OperationCanceledException or InvalidOperationException
                    or IOException or System.Text.Json.JsonException or System.Security.Cryptography.CryptographicException)
                { RecordGroup("Interrupted"); }
            }
        }
    }

    private static void CopyText(string value)
    {
        var data = new DataPackage(); data.SetText(value);
        if (!Clipboard.SetContentWithOptions(data, new ClipboardContentOptions { IsAllowedInHistory = false, IsRoamable = false }))
            throw new InvalidOperationException("The clipboard is busy. Try copying again.");
    }

    private static async Task<Grid> PairingQr(string payload)
    {
        using var code = QRCodeGenerator.GenerateQrCode(payload, QRCodeGenerator.ECCLevel.H);
        var matrix = code.ModuleMatrix;
        var size = matrix.Count;
        const int quiet = 4;
        var far = size - quiet - 7;
        // Preserve the encoder's quiet zone and the 7:5:3 dimensions of the
        // finder patterns. A white perimeter also keeps dark mode scannable.
        var svg = new System.Text.StringBuilder($"<svg xmlns='http://www.w3.org/2000/svg' width='{size * 8}' height='{size * 8}' viewBox='0 0 {size} {size}'>");
        svg.Append("<g fill='#102F49'>");
        for (int y = quiet; y < size - quiet; y++)
        for (int x = quiet; x < size - quiet; x++)
        {
            if (!matrix[y][x] || (y < quiet + 7 && (x < quiet + 7 || x >= far)) || (y >= far && x < quiet + 7)) continue;
            var isolated = !matrix[y][x - 1] && !matrix[y][x + 1] && !matrix[y - 1][x] && !matrix[y + 1][x];
            svg.Append($"<rect x='{x}' y='{y}' width='1' height='1' rx='{(isolated ? ".4" : ".12")}'/>");
        }
        svg.Append("</g>");
        foreach (var (x, y) in new[] { (quiet, quiet), (far, quiet), (quiet, far) })
        {
            svg.Append($"<rect x='{x}' y='{y}' width='7' height='7' rx='1.45' fill='#07577F'/>");
            svg.Append($"<rect x='{x + 1}' y='{y + 1}' width='5' height='5' rx='.8' fill='white'/>");
            svg.Append($"<rect x='{x + 2}' y='{y + 2}' width='3' height='3' rx='.55' fill='#102F49'/>");
        }
        svg.Append("</svg>");
        using var stream = new InMemoryRandomAccessStream();
        using (var writer = new DataWriter(stream))
        {
            writer.WriteString(svg.ToString());
            await writer.StoreAsync();
            writer.DetachStream();
        }
        stream.Seek(0);
        var bitmap = new SvgImageSource { RasterizePixelWidth = size * 8, RasterizePixelHeight = size * 8 };
        if (await bitmap.SetSourceAsync(stream) != SvgImageSourceLoadStatus.Success)
            throw new InvalidDataException("Windows could not display the pairing QR code.");
        var stamp = new Grid { Width = 196, Height = 196, CornerRadius = new(12),
            Background = new SolidColorBrush(Microsoft.UI.Colors.White) };
        AutomationProperties.SetName(stamp, "QR invitation for this one-time code");
        stamp.Children.Add(new Image { Source = bitmap });
        stamp.Children.Add(new Border { Background = new SolidColorBrush(Microsoft.UI.Colors.White), CornerRadius = new(6),
            Width = 26, Height = 26, Padding = new(2), Child = new Image { Source = new BitmapImage(new Uri("ms-appx:///Assets/CloudInlet-32.png")) } });
        return stamp;
    }
}
