using CloudInlet.ViewModels;
using CloudInlet.Views;
using Microsoft.UI.Xaml.Controls;
using Windows.Graphics;

namespace CloudInlet;

public sealed partial class MainWindow
{
    internal async Task RunDriveUiValidationAsync(string output)
    {
        if (!Environment.GetCommandLineArgs().Contains("--ui-smoke"))
            throw new InvalidOperationException("Drive layout verification requires an isolated smoke process.");
        var theme = Environment.GetCommandLineArgs().Contains("--ui-smoke-theme=Light") ? "Light" : "Dark";
        await InitialNavigationReady.WaitAsync(TimeSpan.FromSeconds(30));
        var preview = ClientPreview.Connected();
        _viewModel.SetPreview(preview with { Settings = preview.Settings with { Theme = theme } });
        LoadSettings(reloadAccount: true, reloadPreferences: true);
        ApplyTheme(theme);
        Refresh();
        RequestNavigationRoute("files");
        foreach (var width in new[] { 1066, 760 })
        {
            AppWindow.Resize(new SizeInt32(width, 680));
            await Task.Delay(300);
            RenderMountedDrives([
                new('M', new("example", "work", "bucket", "", "Projects/Archive/", "Cloud storage · Team documents"), "Work"),
                new('X', new("example", "home", "library", "", "", "Cloud storage · Photographs"), "Personal")
            ]);
            FilesPage.ChangeView(null, 0, null, true);
            await Task.Delay(650);
            RootGrid.UpdateLayout();
            var buttons = MountedDrivesPanel.Children.OfType<CommunityToolkit.WinUI.Controls.SettingsCard>()
                .SelectMany(card => ((StackPanel)card.Content).Children.OfType<Button>()).ToArray();
            if (buttons.Length != 4) throw new InvalidOperationException("Each drive needs Open and Eject.");
            foreach (var button in buttons.Append(MountDriveButton))
            {
                var point = button.TransformToVisual(FilesPage).TransformPoint(new());
                if (!button.IsLoaded || button.ActualWidth < 32 || point.X < 0 || point.Y < 0 ||
                    point.X + button.ActualWidth > FilesPage.ActualWidth + 1 || point.Y + button.ActualHeight > FilesPage.ActualHeight + 1)
                    throw new InvalidOperationException($"A drive action is out of view at {width}px.");
            }
            await UiSmokeCapture.SaveAsync(RootGrid, Path.Combine(output, $"drives-{width}-{theme}.png"));
        }
    }
}
