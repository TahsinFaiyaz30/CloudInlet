using CloudInlet.Views;
using CloudInlet.Application;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Runtime.CompilerServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;

namespace CloudInlet;

public sealed partial class MainWindow
{
    internal async Task RunWebWorkspaceUiValidationAsync(string output)
    {
        if (!Environment.GetCommandLineArgs().Contains("--ui-smoke") || _controller.Web.Load() is not null)
            throw new InvalidOperationException("Start the web setup check in a fresh isolated validation profile.");
        ShowWindow();
        await InitialNavigationReady.WaitAsync(TimeSpan.FromSeconds(30));
        var theme = Environment.GetCommandLineArgs().Contains("--ui-smoke-theme=Light") ? ElementTheme.Light : ElementTheme.Dark;
        await _controller.UpdatePreferencesAsync(new() { Theme = theme.ToString() });
        RequestNavigationRoute("web");
        async Task<T> FindAsync<T>(Func<T?> lookup, [CallerArgumentExpression(nameof(lookup))] string? control = null) where T : class
        {
            var timer = System.Diagnostics.Stopwatch.StartNew();
            while (timer.Elapsed < TimeSpan.FromSeconds(12))
            {
                if (lookup() is { } result) return result;
                await Task.Delay(50);
            }
            await File.WriteAllTextAsync(Path.Combine(output, "missing-control.txt"), control);
            await UiSmokeCapture.SaveAsync(RootGrid, Path.Combine(output, "missing-control.png"));
            throw new TimeoutException("The web setup control did not appear.");
        }
        static void Invoke(Button button) =>
            ((IInvokeProvider)FrameworkElementAutomationPeer.CreatePeerForElement(button).GetPattern(PatternInterface.Invoke)).Invoke();
        var dialog = await FindAsync(() => CurrentRoute == "web" && RootGrid.ActualTheme == theme ? _workspaceView?.Surface : null);
        try
        {
            var login = await FindAsync(() => FindDescendant<CheckBox>(dialog, control => Equals(control.Content, "Sign in with username and password")));
            var pairing = await FindAsync(() => FindDescendant<CheckBox>(dialog, control => Equals(control.Content, "Pair trusted browsers")));
            if (login.IsChecked == true || pairing.IsChecked != true) throw new InvalidOperationException("Unexpected initial access settings.");
            var suffix = theme.ToString().ToLowerInvariant();
            await UiSmokeCapture.SaveAsync(RootGrid, Path.Combine(output, $"pairing-setup-{suffix}.png"));
            login.IsChecked = true;
            var username = await FindAsync(() => FindDescendant<TextBox>(dialog, c => c.Header as string == "Username" && c.ActualHeight > 0));
            var password = await FindAsync(() => FindDescendant<PasswordBox>(dialog, c => c.Header as string == "Confirm password" && c.ActualHeight > 0));
            if (username.MaxLength != 64 || password.MaxLength != 1024) throw new InvalidOperationException("Password setup field limits changed.");
            await UiSmokeCapture.SaveAsync(RootGrid, Path.Combine(output, $"password-setup-{suffix}.png"));
            Invoke(await FindAsync(() => FindDescendant<Button>(dialog, b => b.Name == "PrimaryButton" && b.ActualHeight > 0)));
            await FindAsync(() => FindDescendant<InfoBar>(dialog, b => b.IsOpen && b.Severity == InfoBarSeverity.Error));
            if (_controller.Web.Load() is not null) throw new InvalidOperationException("Invalid login input created a workspace.");
            Task<Expander> DeviceRow(string label) => FindAsync(() => FindDescendant<Expander>(dialog,
                row => row.ActualHeight > 0 && Microsoft.UI.Xaml.Automation.AutomationProperties.GetName(row).StartsWith(label, StringComparison.Ordinal)));
            Task<Button> PairingButton(DependencyObject parent, string label) => FindAsync(() =>
                FindDescendant<Button>(parent, b => b.IsEnabled && b.ActualHeight > 0 &&
                    b.Visibility == Visibility.Visible && ((b.Content as TextBlock)?.Text == label || Microsoft.UI.Xaml.Automation.AutomationProperties.GetName(b) == label)), "Pairing button " + label);
            var answer = _workspaceView!.PreviewPairingRequest(TimeSpan.FromMinutes(4));
            var phone = await DeviceRow("Chrome on Pixel 8");
            var laptop = await DeviceRow("Microsoft Edge on Windows");
            await Task.Delay(350);
            if (phone.IsExpanded || laptop.IsExpanded ||
                FindDescendant<TextBlock>(dialog, t => t.Text == "A3BC5 DF7GH" && t.ActualHeight > 0) is null ||
                FindDescendant<TextBlock>(dialog, t => t.Text.Contains("remaining") && t.ActualHeight > 0) is null ||
                FindDescendant<TextBlock>(dialog, t => t.Text == "2 devices are waiting for your approval.") is null)
                throw new InvalidOperationException("Pending devices should appear as collapsed rows above the same code and expiry.");
            foreach (var label in new[] { "Copy code", "Open in browser", "Copy link", "Cancel pairing", "Generate a new code" })
                await PairingButton(dialog, label);
            await UiSmokeCapture.SaveAsync(RootGrid, Path.Combine(output, $"pair-requests-{suffix}.png"));
            phone.IsExpanded = true;
            await PairingButton(phone, "Confirm pairing");
            await FindAsync(() => FindDescendant<TextBlock>(phone, t => t.Text == "Pixel 8" && t.ActualHeight > 0));
            await Task.Delay(350);
            await UiSmokeCapture.SaveAsync(RootGrid, Path.Combine(output, $"pair-request-{suffix}.png"));
            Invoke(await PairingButton(dialog, "Cancel pairing"));
            if (await answer.WaitAsync(TimeSpan.FromSeconds(5)) is not null) throw new InvalidOperationException("Cancel accepted the request.");
            await PairingButton(dialog, "Generate a new code");
            if (_workspaceView.Depth != 1 || FindDescendant<Expander>(dialog, _ => true) is not null ||
                FindDescendant<TextBlock>(dialog, t => t.Text == "A3BC5 DF7GH") is not null)
                throw new InvalidOperationException("Cancel must leave the pairing page open and invalidate the code.");
            await Task.Delay(350);
            await UiSmokeCapture.SaveAsync(RootGrid, Path.Combine(output, $"pair-cancelled-{suffix}.png"));
            _workspaceView.LeavePairingPage();
            if (_workspaceView.Depth != 0) throw new InvalidOperationException("Closing the window left the pairing page open.");
            answer = _workspaceView.PreviewPairingRequest(TimeSpan.FromMinutes(4));
            phone = await DeviceRow("Chrome on Pixel 8");
            laptop = await DeviceRow("Microsoft Edge on Windows");
            phone.IsExpanded = true;
            await PairingButton(phone, "Confirm pairing");
            laptop.IsExpanded = true;
            Invoke(await PairingButton(laptop, "Confirm pairing"));
            if (await answer.WaitAsync(TimeSpan.FromSeconds(5)) != "laptop" || phone.IsExpanded)
                throw new InvalidOperationException("The wrong browser was selected.");
            _workspaceView.LeavePairingPage();
            answer = _workspaceView.PreviewPairingRequest(TimeSpan.FromSeconds(2));
            phone = await DeviceRow("Chrome on Pixel 8");
            phone.IsExpanded = true;
            await PairingButton(phone, "Confirm pairing");
            await FindAsync(() => FindDescendant<TextBlock>(dialog, t => t.Text.Contains("code expired")));
            if (await answer.WaitAsync(TimeSpan.FromSeconds(5)) is not null ||
                FindDescendant<TextBlock>(dialog, t => t.Text is "Confirm pairing" or "A3BC5 DF7GH") is not null)
                throw new InvalidOperationException("An open request survived its original deadline.");
            _workspaceView.LeavePairingPage();
            var option = Environment.GetCommandLineArgs().FirstOrDefault(arg => arg.StartsWith("--ui-smoke-web-origin=", StringComparison.Ordinal));
            if (option is null) return;
            var origin = new Uri(option.Split('=', 2)[1]);
            if (!origin.IsLoopback) throw new ArgumentException("Web UI fixtures run on loopback.");
            RequestNavigationRoute("overview");
            var store = _controller.Web;
            await store.EnrollAsync(origin.AbsoluteUri, "", default);
            var user = "reader_" + suffix;
            var pass = WebWorkspace.Base64Url(RandomNumberGenerator.GetBytes(32));
            await store.SetAccessModeAsync(user, pass, default, enablePairing: true);
            await store.PublishAsync(new("fixture", "account", "storage", "folder", "", "Design files"),
                [new("sample", "Example.txt", 12, "v1", false, DateTimeOffset.UtcNow, "https://storage.example.invalid/sample", DateTimeOffset.UtcNow.AddHours(1))], default);
            RequestNavigationRoute("web");
            dialog = await FindAsync(() => _workspaceView?.Surface);
            async Task<Button> ButtonNamed(string name) => await FindAsync(() => FindDescendant<Button>(dialog,
                b => b.IsEnabled && b.ActualHeight > 0 && (b.Content as TextBlock)?.Text == name));
            await ButtonNamed("Pair a browser");
            await UiSmokeCapture.SaveAsync(RootGrid, Path.Combine(output, $"workspace-{suffix}.png"));
            Invoke(await ButtonNamed("Pair a browser"));
            await ButtonNamed("Copy code");
            await FindAsync(() => AppTitleBar.IsBackButtonEnabled && PageBreadcrumb.Visibility == Visibility.Visible ? PageBreadcrumb : null);
            await UiSmokeCapture.SaveAsync(RootGrid, Path.Combine(output, $"pair-browser-{suffix}.png"));
            using var fixtures = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { BaseAddress = origin };
            async Task<JsonElement> Post(string path, object body, string? bearer = null, int expected = 200)
            {
                using var req = new HttpRequestMessage(HttpMethod.Post, "/api/" + path) { Content = JsonContent.Create(body) };
                req.Headers.UserAgent.ParseAdd("Mozilla/5.0 (Android) Chrome/136.0 Mobile");
                if (bearer is not null) req.Headers.Authorization = new("Bearer", bearer);
                using var response = await fixtures.SendAsync(req);
                if ((int)response.StatusCode != expected) throw new InvalidOperationException($"Fixture {path.Split('/')[0]} returned {response.StatusCode}.");
                return await response.Content.ReadFromJsonAsync<JsonElement>();
            }

            async Task<(string Path, string First, string Second)> RequestBoth(bool firstForCode = true)
            {
                var current = await FindAsync(() => FindDescendant<TextBlock>(dialog, b => b.IsTextSelectionEnabled &&
                    b.Text.Length == 11 && b.Text[5] == ' ' && b.ActualHeight > 0));
                var code = current.Text.Replace(" ", "");
                var salt = Encoding.UTF8.GetBytes("CloudInlet pairing code v1\n" + origin.GetLeftPart(UriPartial.Authority));
                var derived = Rfc2898DeriveBytes.Pbkdf2(code, salt, 600_000, HashAlgorithmName.SHA256, 32);
                var proof = WebWorkspace.Base64Url(WebWorkspace.Derive("CloudInlet pair v1\n"u8, derived));
                var id = (await Post("pairings/lookup", new { }, proof)).GetProperty("id").GetString();
                var path = $"pairings/{id}";
                var first = await Post(path + "/request", new { model = "Pixel 8", method = "qr", language = "en-BD", timeZone = "Asia/Dhaka" }, proof);
                var firstRow = await DeviceRow("Chrome on Pixel 8");
                if (firstRow.IsExpanded != firstForCode)
                    throw new InvalidOperationException("Only the first browser request for a code should open automatically.");
                if (firstForCode) await PairingButton(firstRow, "Confirm pairing");
                var second = await Post(path + "/request", new { model = "Galaxy S24", method = "code" }, proof);
                var secondRow = await DeviceRow("Chrome on Galaxy S24");
                if (firstRow.IsExpanded || secondRow.IsExpanded)
                    throw new InvalidOperationException("A second browser should collapse the request list.");
                return (path, first.GetProperty("receipt").GetString()!, second.GetProperty("receipt").GetString()!);
            }
            var pending = await RequestBoth();
            async Task Withdraw(string receipt)
            {
                using var request = new HttpRequestMessage(HttpMethod.Delete, $"/api/{pending.Path}/request");
                request.Headers.Authorization = new("Bearer", receipt);
                using var response = await fixtures.SendAsync(request);
                response.EnsureSuccessStatusCode();
            }
            var withdrawing = await DeviceRow("Chrome on Pixel 8");
            withdrawing.IsExpanded = true;
            await PairingButton(withdrawing, "Confirm pairing");
            await Withdraw(pending.First);
            await FindAsync(() => FindDescendant<TextBlock>(dialog, t => t.Text == "1 device is waiting for your approval."));
            if (FindDescendant<Expander>(dialog, row => ReferenceEquals(row, withdrawing)) is not null)
                throw new InvalidOperationException("The cancelled QR request is still visible.");
            var remaining = await DeviceRow("Chrome on Galaxy S24");
            if (remaining.IsExpanded) throw new InvalidOperationException("Withdrawal must not expand another request.");
            remaining.IsExpanded = true;
            await PairingButton(remaining, "Confirm pairing");
            await Withdraw(pending.Second);
            await FindAsync(() => FindDescendant<TextBlock>(dialog, t => t.Text == "Waiting for a browser to request access…"));
            if (FindDescendant<Expander>(dialog, _ => true) is not null)
                throw new InvalidOperationException("A withdrawn browser still has an approval row.");
            await ButtonNamed("Copy code");
            await FindAsync(() => store.PairingHistory().Count() == 2 && store.PairingHistory().All(h => h.Result == "Cancelled") ? dialog : null);
            var next = await RequestBoth(firstForCode: false);
            if (pending.Path != next.Path) throw new InvalidOperationException("Browser withdrawal replaced the pairing code.");
            var secondDevice = await DeviceRow("Chrome on Galaxy S24");
            secondDevice.IsExpanded = true;
            Invoke(await PairingButton(secondDevice, "Confirm pairing"));
            await FindAsync(() => FindDescendant<TextBlock>(dialog, b => b.Text == "Browser approved"));
            await Post(pending.Path + "/redeem", new { }, pending.First, 401);
            await Post(pending.Path + "/redeem", new { }, pending.Second, 401);
            await Post(next.Path + "/redeem", new { }, next.First, 401);
            await Post(next.Path + "/redeem", new { }, next.Second);
            await FindAsync(() => FindDescendant<TextBlock>(dialog, b => b.Text.StartsWith("Browser paired.")));
            NavigateToParent();
            if (store.PairingHistory().Count(h => h.Result == "Paired") != 1 || store.PairingHistory().Count(h => h.Result == "Declined") != 1 ||
                store.PairingHistory().Count(h => h.Result == "Cancelled" && h.DeviceId is null) != 2)
                throw new InvalidOperationException("Pairing outcomes were not recorded separately.");

            var challenge = await Post("sign-in/challenge", new { username = user });
            var loginSalt = Convert.FromBase64String(challenge.GetProperty("salt").GetString()!.Replace('-', '+').Replace('_','/') + "==");
            var proof = WebWorkspace.Base64Url(Rfc2898DeriveBytes.Pbkdf2(pass, loginSalt, 600_000, HashAlgorithmName.SHA256, 32));
            await Post("sign-in", new { username = user, model = "Test phone", loginProof = WebWorkspace.Base64Url(RandomNumberGenerator.GetBytes(32)) }, expected: 401);
            await Post("sign-in", new { username = user, model = "Personal phone", loginProof = proof });
            var historyCard = await FindAsync(() => FindDescendant<CommunityToolkit.WinUI.Controls.SettingsCard>(dialog, c => Equals(c.Header, "Pairing history")));
            historyCard.Command.Execute(null);
            var historySearch = await FindAsync(() => FindDescendant<TextBox>(dialog, c => c.Name == "HistorySearch" && c.IsEnabled));
            await DeviceRow("Chrome on Test phone");
            var loggedIn = await DeviceRow("Chrome on Personal phone");
            if (store.PairingHistory().Count() != 6) throw new InvalidOperationException("Sign-in events are missing.");
            await Task.Delay(350);
            await UiSmokeCapture.SaveAsync(RootGrid, Path.Combine(output, $"history-{suffix}.png"));
            var filter = await PairingButton(dialog, "Filter history");
            Invoke(filter);
            var filterPanel = (FrameworkElement)((Flyout)filter.Flyout).Content;
            var method = await FindAsync(() => FindDescendant<ComboBox>(filterPanel, c => Equals(c.Header, "Sign-in method") && c.ActualHeight > 0));
            method.SelectedItem = "QR code";
            await FindAsync(() => FindDescendant<TextBlock>(dialog, t => t.Text.StartsWith("2 of 6 attempts") && t.Text.Contains("QR code")));
            var dates = await FindAsync(() => FindDescendant<CalendarDatePicker>(filterPanel, c => c.PlaceholderText == "From date"));
            dates.Date = DateTimeOffset.Now.AddDays(1);
            await FindAsync(() => FindDescendant<TextBlock>(dialog, t => t.Text.StartsWith("No matches.")));
            dates.Date = null;
            await Task.Delay(300);
            await UiSmokeCapture.SaveAsync(filterPanel, Path.Combine(output, $"history-filters-{suffix}.png"));
            Invoke(await PairingButton(filterPanel, "Reset"));
            await FindAsync(() => FindDescendant<TextBlock>(dialog, t => t.Text == "6 attempts"));
            Invoke(await PairingButton(filterPanel, "Done"));
            await Task.Delay(200);
            historySearch.Text = "personal phone";
            await FindAsync(() => FindDescendant<TextBlock>(dialog, b => b.Text.StartsWith("1 of 6 attempts")));
            loggedIn = await DeviceRow("Chrome on Personal phone");
            loggedIn.IsExpanded = true;
            var revoke = await PairingButton(loggedIn, "Revoke access");
            await Task.Delay(350);
            await UiSmokeCapture.SaveAsync(RootGrid, Path.Combine(output, $"history-detail-{suffix}.png"));
            var originalSize = AppWindow.Size;
            try
            {
                AppWindow.Resize(new global::Windows.Graphics.SizeInt32(760, 842));
                await Task.Delay(350);
                await UiSmokeCapture.SaveAsync(RootGrid, Path.Combine(output, $"history-narrow-{suffix}.png"));
                if (filter.ActualHeight != historySearch.ActualHeight && new global::Windows.UI.ViewManagement.UISettings().TextScaleFactor == 1)
                    throw new InvalidOperationException("History controls have different heights.");
            }
            finally { AppWindow.Resize(originalSize); }
            async Task ConfirmAction(Button trigger, string command)
            {
                Invoke(trigger);
                var flyout = (Flyout)trigger.Flyout;
                var confirm = await PairingButton((FrameworkElement)flyout.Content, command);
                Invoke(confirm);
            }
            await ConfirmAction(revoke, "Revoke");
            await FindAsync(() => FindDescendant<TextBlock>(dialog, c => c.Text == "Approved · Revoked"));
            historySearch.Text = "Test phone";
            var failed = await DeviceRow("Chrome on Test phone");
            failed.IsExpanded = true;
            var remove = await PairingButton(failed, "Delete entry");
            if (FindDescendant<TextBlock>(failed, t => t.Text == "Password did not match") is null ||
                FindDescendant<TextBlock>(failed, t => t.Text == "Revoke access") is not null)
                throw new InvalidOperationException("Failed sign-in details or actions are incorrect.");
            await ConfirmAction(remove, "Delete");
            await FindAsync(() => store.PairingHistory().Count() == 5 ? dialog : null);
            await ConfirmAction(await PairingButton(dialog, "Clear history on this PC"), "Clear all");
            await FindAsync(() => FindDescendant<TextBlock>(dialog, c => c.Text.StartsWith("No pairing requests")));
            if (store.PairingHistory().Any() || (await store.DevicesAsync(default)).Count(d => !d.IsRevoked) != 1)
                throw new InvalidOperationException("Deleting history must leave the other trusted browser active.");
            NavigateToParent();
            Invoke(await ButtonNamed("Pair a browser"));
            await ButtonNamed("Copy code");
            var closed = await RequestBoth();
            NavigateToParent();
            await ButtonNamed("Pair a browser");
            await FindAsync(() => store.PairingHistory().Count() == 2 && store.PairingHistory().All(h => h.Result == "Cancelled") ? dialog : null);
            await Post(closed.Path + "/redeem", new { }, closed.First, 401);
            var location = await FindAsync(() => FindDescendant<CommunityToolkit.WinUI.Controls.SettingsCard>(dialog, c => Equals(c.Header, "Design files")));
            location.Command.Execute(null);
            await ButtonNamed("Open in browser");
            await UiSmokeCapture.SaveAsync(RootGrid, Path.Combine(output, $"location-{suffix}.png"));
            var disconnect = await FindAsync(() => FindDescendant<CommunityToolkit.WinUI.Controls.SettingsCard>(dialog, c => Equals(c.Header, "Disconnect location")));
            disconnect.Command.Execute(null);
            await ButtonNamed("Cancel");
            NavigateToParent();
            await ButtonNamed("Open in browser");
            NavigateToParent();
            await ButtonNamed("Open website");
            NavigateToParent();
            if (CurrentRoute != "overview") throw new InvalidOperationException("Back did not return to the previous section.");
        }
        finally { RequestNavigationRoute("overview"); }
    }
}
