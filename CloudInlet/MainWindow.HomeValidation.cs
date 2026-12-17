using CloudInlet.Core;
using CloudInlet.ViewModels;
using CloudInlet.Views;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace CloudInlet;

public sealed partial class MainWindow
{
    internal async Task ValidateHomeAsync(string output, string theme)
    {
        await InitialNavigationReady.WaitAsync(TimeSpan.FromSeconds(30));
        RequestNavigationRoute("overview");
        foreach (var width in new[] { 1066, 620, 1380 })
        {
            AppWindow.Resize(new(width, width == 1066 ? 713 : 790));
            foreach (var state in new[] { ClientState.UpToDate, ClientState.Syncing, ClientState.Attention, ClientState.NotConnected })
            {
                var sample = ClientPreview.ForState(state);
                _viewModel.SetPreview(sample with { Settings = sample.Settings with { Theme = theme } });
                Refresh();
                OverviewPage.ChangeView(null, 0, null, true);
                await Task.Delay(450);
                RootGrid.UpdateLayout();
                if (HomeHero.ActualWidth <= 0 || OverviewPage.ScrollableWidth > 1 ||
                    (WelcomePanel.Visibility == Visibility.Visible) != (state == ClientState.NotConnected) ||
                    (HomeMetrics.Visibility == Visibility.Visible) != _viewModel.HasStorageSummary ||
                    (ReviewDeletionsButton.Visibility == Visibility.Visible) != (state == ClientState.Attention))
                    throw new InvalidOperationException("Home does not match the displayed backup.");
                foreach (var row in HomeQuickActions.Children.OfType<Button>())
                    if (row.ActualWidth < 100 || row.ActualHeight < 40)
                        throw new InvalidOperationException("A Home shortcut was clipped.");
                await UiSmokeCapture.SaveAsync(RootGrid, Path.Combine(output, $"{state}-{width}.png"));
            }
        }
        _viewModel.SetPreview(null);
    }
}
