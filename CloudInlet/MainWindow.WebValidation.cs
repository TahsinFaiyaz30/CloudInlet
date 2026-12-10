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
        RequestNavigationRoute("services");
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
        var entry = await FindAsync(() => FindDescendant<Button>(RootGrid, b => ButtonText(b) == "Set up CloudInlet Web" && b.ActualWidth > 0 && RootGrid.ActualTheme == theme));
        Invoke(entry);
        var dialog = await FindAsync(() => _workspaceWindow?.Surface);
        try
        {
            var login = await FindAsync(() => FindDescendant<CheckBox>(dialog, control => Equals(control.Content, "Sign in with username and password")));
            var pairing = await FindAsync(() => FindDescendant<CheckBox>(dialog, control => Equals(control.Content, "Pair trusted browsers")));
            if (login.IsChecked == true || pairing.IsChecked != true) throw new InvalidOperationException("Unexpected initial access settings.");
            var suffix = theme.ToString().ToLowerInvariant();
            await UiSmokeCapture.SaveAsync(dialog, Path.Combine(output, $"pairing-setup-{suffix}.png"));
            login.IsChecked = true;
            var username = await FindAsync(() => FindDescendant<TextBox>(dialog, c => c.Header as string == "Username" && c.ActualHeight > 0));
            var password = await FindAsync(() => FindDescendant<PasswordBox>(dialog, c => c.Header as string == "Confirm password" && c.ActualHeight > 0));
            if (username.MaxLength != 64 || password.MaxLength != 1024) throw new InvalidOperationException("Password setup field limits changed.");
            await UiSmokeCapture.SaveAsync(dialog, Path.Combine(output, $"password-setup-{suffix}.png"));
            Invoke(await FindAsync(() => FindDescendant<Button>(dialog, b => b.Name == "PrimaryButton" && b.ActualHeight > 0)));
            await FindAsync(() => FindDescendant<InfoBar>(dialog, b => b.IsOpen && b.Severity == InfoBarSeverity.Error));
            if (_controller.Web.Load() is not null) throw new InvalidOperationException("Invalid login input created a workspace.");
        }
        finally { _workspaceWindow?.Close(); }
    }
}
