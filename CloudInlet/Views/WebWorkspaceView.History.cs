using CloudInlet.Application;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;

namespace CloudInlet.Views;

internal sealed partial class WebWorkspaceView
{
    private async Task ShowPairingHistory()
    {
        PushPage("Pairing history");
        var page = _body;
        page.Children.Add(SourceImportDialog.Text("Checking sign-ins and browser access…", true));
        var entries = await ReadHistory();
        if (LeftPage || !ReferenceEquals(page, _body)) return;
        BuildHistory(entries, ReadHistory, _controller.Web.RevokeDeviceAsync, _controller.Web.DeleteHistoryEntries);
    }

    private async Task<List<PairingHistoryEntry>> ReadHistory()
    {
        var token = WorkToken;
        string? notice = null;
        IReadOnlyDictionary<string, WebDevice>? devices = null;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(15));
            if (!await _controller.Web.ImportSignInsAsync(timeout.Token))
                notice = "Password history is unavailable. Check the web service version and its encryption key.";
            devices = (await _controller.Web.DevicesAsync(timeout.Token)).ToDictionary(d => d.Id, StringComparer.Ordinal);
        }
        catch (Exception e) when (!token.IsCancellationRequested && e is HttpRequestException or IOException or OperationCanceledException or System.Text.Json.JsonException)
        {
            notice = "Showing history saved on this PC. Refresh to check new sign-ins and current access.";
        }
        var entries = await Task.Run(() => _controller.Web.PairingHistory().Select(item =>
        {
            token.ThrowIfCancellationRequested();
            return PairingHistoryEntry.Resolve(item, devices);
        }).ToList(), token);
        token.ThrowIfCancellationRequested();
        _status.IsOpen = notice is not null;
        _status.Severity = InfoBarSeverity.Warning;
        _status.Message = notice ?? "";
        return entries;
    }

    private static TextBlock ToolbarIcon(Button button, string label, string description, IconElement icon)
    {
        var text = SourceImportDialog.Text(label);
        var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 7,
            VerticalAlignment = VerticalAlignment.Center, Children = { icon } };
        if (label.Length > 0) content.Children.Add(text);
        button.Content = content;
        button.MinHeight = 34;
        button.Padding = new(10, 4, 10, 4);
        button.VerticalAlignment = VerticalAlignment.Center;
        AutomationProperties.SetName(button, description);
        ToolTipService.SetToolTip(button, description);
        return text;
    }

    private static Button ConfirmHistoryAction(string title, Func<string> message, string confirm, Func<Task> execute)
    {
        var trigger = SourceImportDialog.ActionButton(title);
        ToolbarIcon(trigger, title, title, FluentIcons.Create(title == "Revoke access" ? "shield" : "delete", 16));
        ConfigureConfirmation(trigger, title, message, confirm, execute);
        return trigger;
    }

    private static void ConfigureConfirmation(Button trigger, string title, Func<string> message, string confirm, Func<Task> execute)
    {
        var popup = new Flyout();
        var detail = SourceImportDialog.Text("");
        popup.Opening += (_, _) => detail.Text = message();
        popup.Content = new StackPanel
        {
            MaxWidth = 340, Spacing = 14,
            Children =
            {
                SourceImportDialog.Heading(title + "?"), detail,
                Commands(Command("Cancel", () => { popup.Hide(); return Task.CompletedTask; }, true),
                    Command(confirm, () => { popup.Hide(); return execute(); }))
            }
        };
        trigger.Flyout = popup;
    }

    private void BuildHistory(List<PairingHistoryEntry> entries,
        Func<Task<List<PairingHistoryEntry>>> reload, Func<string, CancellationToken, Task> revoke,
        Action<IEnumerable<WebPairingAttempt>> delete)
    {
        var page = _body;
        page.Children.Clear();
        var search = new TextBox { PlaceholderText = "Search history", Padding = new(35, 5, 10, 5), MinHeight = 34,
            Name = "HistorySearch", IsSpellCheckEnabled = false, IsTextPredictionEnabled = false };
        AutomationProperties.SetName(search, "Search pairing history");
        ToolTipService.SetToolTip(search, "Find a device, username, IP address, code or other detail");
        var magnifier = (AnimatedIcon)FluentIcons.Create("search", 16);
        magnifier.HorizontalAlignment = HorizontalAlignment.Left;
        magnifier.Margin = new(11, 0, 0, 0);
        magnifier.IsHitTestVisible = false;
        var searchBox = new Grid { Children = { search, magnifier }, MaxWidth = 310 };
        searchBox.PointerEntered += (_, _) => AnimatedIcon.SetState(magnifier, "PointerOver");
        searchBox.PointerExited += (_, _) => AnimatedIcon.SetState(magnifier, "Normal");
        search.GotFocus += (_, _) => AnimatedIcon.SetState(magnifier, "Pressed");
        search.LostFocus += (_, _) => AnimatedIcon.SetState(magnifier, "Normal");
        static ComboBox Select(string name, params string[] choices)
        {
            var combo = new ComboBox { Header = name, ItemsSource = choices, SelectedIndex = 0, HorizontalAlignment = HorizontalAlignment.Stretch };
            AutomationProperties.SetName(combo, name);
            return combo;
        }
        var result = Select("Result", "All results", "Approved", "Active", "Revoked", "Declined", "Cancelled", "Expired",
            "Failed", "Blocked", "Interrupted", "Access ended");
        var method = Select("Sign-in method", "All methods", "One-time code", "QR code", "Password");
        var device = Select("Device type", "All devices", "Computer", "Phone", "Tablet", "Unknown device");
        var from = new CalendarDatePicker { PlaceholderText = "From date", MinWidth = 130, HorizontalAlignment = HorizontalAlignment.Stretch };
        var to = new CalendarDatePicker { PlaceholderText = "To date", MinWidth = 130, HorizontalAlignment = HorizontalAlignment.Stretch };
        AutomationProperties.SetName(from, "From date");
        AutomationProperties.SetName(to, "To date");
        var list = new StackPanel { Spacing = 6 };
        var summary = SourceImportDialog.Text("", true);
        AutomationProperties.SetLiveSetting(summary, AutomationLiveSetting.Polite);
        var more = SourceImportDialog.ActionButton("Show more");
        var matches = Array.Empty<PairingHistoryEntry>();
        var resetting = false;
        var oldest = false;
        var filterPopup = new Flyout();
        var filters = new Button { Flyout = filterPopup };
        var filterLabel = ToolbarIcon(filters, "Filter", "Filter pairing history", FluentIcons.Create("filter", 17));
        var sortMenu = new MenuFlyout();
        var sortButton = new Button { Flyout = sortMenu };
        ToolbarIcon(sortButton, "Sort", "Sort by request date", new FontIcon { Glyph = "\uE8CB", FontSize = 16, Tag = "history" });
        var sortNew = new RadioMenuFlyoutItem { Text = "Newest first", IsChecked = true };
        var sortOld = new RadioMenuFlyoutItem { Text = "Oldest first" };
        sortMenu.Items.Add(sortNew);
        sortMenu.Items.Add(sortOld);
        FluentIconMotion.Attach(sortMenu);
        var clear = SourceImportDialog.ActionButton("Clear history");
        var refresh = new Button();
        ToolbarIcon(refresh, "", "Refresh history and current access", FluentIcons.Create("sync", 17));
        ToolbarIcon(clear, "Clear history", "Clear history on this PC", FluentIcons.Create("delete", 17));
        var controls = new ActionWrapPanel { Spacing = 6, Children = { filters, sortButton, refresh, clear } };
        var reset = SourceImportDialog.ActionButton("Reset");
        var popupContent = new StackPanel { Spacing = 12, Width = 300 };
        popupContent.Children.Add(SourceImportDialog.Heading("Filter history"));
        popupContent.Children.Add(result);
        popupContent.Children.Add(method);
        popupContent.Children.Add(device);
        popupContent.Children.Add(SourceImportDialog.Text("Request date"));
        popupContent.Children.Add(SourceImportDialog.PairedContent(from, to, 130));
        popupContent.Children.Add(Commands(Command("Done", () => { filterPopup.Hide(); return Task.CompletedTask; }, true), reset));
        filterPopup.Content = new ScrollViewer { MaxHeight = 480, Content = popupContent, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
        FluentIconMotion.Attach(popupContent);

        var toolbar = new Grid { ColumnSpacing = 12 };
        toolbar.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star), MaxWidth = 310 });
        toolbar.ColumnDefinitions.Add(new() { Width = new(0.5, GridUnitType.Star) });
        toolbar.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        toolbar.RowDefinitions.Add(new() { Height = GridLength.Auto });
        toolbar.RowDefinitions.Add(new() { Height = GridLength.Auto });
        Grid.SetColumn(controls, 2);
        toolbar.Children.Add(searchBox);
        toolbar.Children.Add(controls);
        var scale = new global::Windows.UI.ViewManagement.UISettings();
        toolbar.SizeChanged += (_, _) =>
        {
            var narrow = toolbar.ActualWidth < 575 * scale.TextScaleFactor;
            Grid.SetColumnSpan(searchBox, narrow ? 3 : 1);
            Grid.SetColumn(controls, narrow ? 0 : 2);
            Grid.SetColumnSpan(controls, narrow ? 3 : 1);
            Grid.SetRow(controls, narrow ? 1 : 0);
            toolbar.RowSpacing = narrow ? 8 : 0;
            searchBox.MaxWidth = narrow ? double.PositiveInfinity : 310;
        };
        page.Spacing = 10;
        page.Children.Add(toolbar);
        page.Children.Add(summary);
        page.Children.Add(list);
        page.Children.Add(more);

        ConfigureConfirmation(clear, "Clear history",
            () => $"Delete all {entries.Count} {(entries.Count == 1 ? "entry" : "entries")} for this workspace on this PC, including hidden results? Browsers will keep their access.",
            "Clear all", () => Remove(entries.ToArray()));
        reset.Click += (_, _) =>
        {
            resetting = true;
            method.SelectedIndex = device.SelectedIndex = result.SelectedIndex = 0;
            from.Date = to.Date = null;
            resetting = false;
            Filter();
        };
        sortOld.Click += (_, _) => { oldest = true; Filter(); };
        sortNew.Click += (_, _) => { oldest = false; Filter(); };
        refresh.Click += async (_, _) => await Run(async () =>
        {
            var current = await reload();
            if (LeftPage || !ReferenceEquals(_body, page)) return;
            entries = current;
            Filter();
        });
        foreach (var box in new[] { method, device, result }) box.SelectionChanged += (_, _) => Filter();
        from.DateChanged += (_, _) => Filter();
        to.DateChanged += (_, _) => Filter();
        search.TextChanged += (_, _) => Filter();
        more.Click += (_, _) => LoadPage();
        Filter();

        Task Remove(PairingHistoryEntry[] selection) => Run(async () =>
        {
            var reviewed = selection.Select(e => e.Attempt).ToArray();
            await Task.Run(() => delete(reviewed));
            if (LeftPage || !ReferenceEquals(_body, page)) return;
            var removed = selection.ToHashSet();
            entries.RemoveAll(removed.Contains);
            Filter();
        });

        void Filter()
        {
            if (resetting || _closed || !ReferenceEquals(_body, page)) return;
            var query = search.Text;
            var selected = result.SelectedItem as string ?? "All results";
            var type = device.SelectedItem as string ?? "All devices";
            var via = method.SelectedItem as string ?? "All methods";
            var start = from.Date;
            var end = to.Date;
            var extra = (result.SelectedIndex > 0 ? 1 : 0) + (method.SelectedIndex > 0 ? 1 : 0) + (device.SelectedIndex > 0 ? 1 : 0)
                + (start.HasValue ? 1 : 0) + (end.HasValue ? 1 : 0);
            filterLabel.Text = extra > 0 ? $"Filter ({extra})" : "Filter";
            AutomationProperties.SetName(filters, extra > 0 ? $"Filter history, {extra} applied" : "Filter history");
            var filtered = entries.Where(item => item.Matches(query, selected, type, start, end, via));
            matches = (oldest ? filtered.OrderBy(item => item.Requested)
                : filtered.OrderByDescending(item => item.Requested)).ToArray();
            list.Children.Clear();
            clear.IsEnabled = entries.Count != 0;
            summary.Text = start?.Date > end?.Date ? "Choose a start date on or before the end date." :
                entries.Count == 0 ? "No pairing requests or password sign-ins recorded on this PC." :
                matches.Length == 0 ? "No matches. Change your search or reset the filters." :
                (matches.Length == entries.Count ? $"{entries.Count} {(entries.Count == 1 ? "attempt" : "attempts")}" : $"{matches.Length} of {entries.Count} attempts")
                + (oldest ? " · Oldest first" : "") + (extra > 0 ? " · " + string.Join(" · ", new[] {
                    result.SelectedIndex > 0 ? selected : null, method.SelectedIndex > 0 ? via : null, device.SelectedIndex > 0 ? type : null,
                    start is null ? null : $"From {start:d}", end is null ? null : $"Through {end:d}" }.OfType<string>()) : "");
            LoadPage();
        }

        void LoadPage()
        {
            foreach (var item in matches.Skip(list.Children.Count).Take(20))
            {
                var attempt = item.Attempt;
                var r = attempt.Request;
                var status = string.Join(" · ", new[] { item.Result, item.Access }.OfType<string>());
                var subtitle = string.Join(" · ", new[] { attempt.Method, r.Username, r.Ip, item.Requested.ToString("G") }.OfType<string>());
                var heading = new Grid { ColumnSpacing = 12, Padding = new(0, 6, 0, 6) };
                heading.ColumnDefinitions.Add(new() { Width = new(21) });
                heading.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
                heading.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
                IconElement icon = (item.Access, item.Result) switch
                {
                    ("Active", _) => FluentIcons.Create("checkmark", 21),
                    ("Revoked", _) or (_, "Blocked") => FluentIcons.Create("lock", 21),
                    (_, "Failed" or "Interrupted") => FluentIcons.Create("warning", 21),
                    (_, "Declined") => FluentIcons.FromGlyph("\uE711", 18),
                    (_, "Cancelled") => FluentIcons.FromGlyph("\uE7A7", 18),
                    (_, "Expired") => FluentIcons.Create("clock", 21),
                    _ => FluentIcons.Create("history", 21)
                };
                icon.HorizontalAlignment = HorizontalAlignment.Center;
                var label = new StackPanel { Spacing = 2 };
                var info = SourceImportDialog.Text(subtitle, true);
                label.Children.Add(SourceImportDialog.Heading(item.Name));
                label.Children.Add(info);
                var badge = SourceImportDialog.Text(status);
                badge.VerticalAlignment = VerticalAlignment.Center;
                badge.MaxWidth = 168;
                Grid.SetColumn(label, 1);
                Grid.SetColumn(badge, 2);
                heading.Children.Add(icon);
                heading.Children.Add(label);
                heading.Children.Add(badge);
                var row = new Expander { Header = heading, HorizontalAlignment = HorizontalAlignment.Stretch,
                    HorizontalContentAlignment = HorizontalAlignment.Stretch };
                AutomationProperties.SetName(row, $"{item.Name}, {subtitle}, {status}");
                row.Expanding += (_, _) =>
                {
                    if (row.Content is not null) return;
                    var details = new StackPanel { Spacing = 12 };
                    details.Children.Add(RequestDetails(r, attempt.Site, attempt));
                    var actions = new ActionWrapPanel();
                    if (item.CanRevoke && attempt.DeviceId is { } id)
                        actions.Children.Add(ConfirmHistoryAction("Revoke access",
                            () => $"Sign out {item.Name} ({r.Ip})? This browser will need to sign in again. Its history will stay here.",
                            "Revoke", () => Run(async () =>
                            {
                                await revoke(id, WorkToken);
                                if (LeftPage || !ReferenceEquals(page, _body)) return;
                                var index = entries.IndexOf(item);
                                if (index >= 0) entries[index] = item with { Access = "Revoked" };
                                Filter();
                            })));
                    actions.Children.Add(ConfirmHistoryAction("Delete entry",
                        () => $"Remove this attempt by {item.Name} from history on this PC? This leaves browser access unchanged.",
                        "Delete", () => Remove([item])));
                    details.Children.Add(actions);
                    row.Content = details;
                };
                list.Children.Add(row);
            }
            more.Visibility = list.Children.Count < matches.Length ? Visibility.Visible : Visibility.Collapsed;
        }
    }
}
