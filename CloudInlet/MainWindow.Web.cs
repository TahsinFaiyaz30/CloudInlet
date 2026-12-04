using CloudInlet.Views;
using Microsoft.UI.Xaml;

namespace CloudInlet;

public sealed partial class MainWindow
{
    private async void WebWorkspace_Click(object sender, RoutedEventArgs args)
    {
        try
        {
            using var dialog = new WebWorkspaceDialog(_controller, PickerOwner, ConnectorToken)
                { XamlRoot = RootGrid.XamlRoot, RequestedTheme = RootGrid.RequestedTheme };
            await ShowModalAsync(dialog);
        }
        catch (OperationCanceledException) when (ConnectorToken.IsCancellationRequested) { }
        catch (Exception error) { if (!_closed) ShowWarning("CloudInlet Web", error.GetBaseException().Message); }
    }
}
