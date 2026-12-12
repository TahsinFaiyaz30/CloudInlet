using CloudInlet.Views;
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
            var option = Environment.GetCommandLineArgs().FirstOrDefault(arg => arg.StartsWith("--ui-smoke-web-origin=", StringComparison.Ordinal));
            if (option is null) return;
            var origin = new Uri(option.Split('=', 2)[1]);
            if (!origin.IsLoopback) throw new ArgumentException("Web UI fixtures run on loopback.");
            RequestNavigationRoute("overview");
            var store = _controller.Web;
            await store.EnrollAsync(origin.AbsoluteUri, "", default);
            await store.SetAccessModeAsync(null, null, default, enablePairing: true);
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
            NavigateToParent();
            await ButtonNamed("Pair a browser");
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
