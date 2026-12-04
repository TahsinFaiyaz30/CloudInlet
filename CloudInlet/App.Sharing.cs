using CloudInlet.Core;
using CloudInlet.Windows;
using Microsoft.Windows.AppLifecycle;
using Windows.ApplicationModel.Activation;
using Windows.ApplicationModel.DataTransfer;
using Windows.ApplicationModel.DataTransfer.ShareTarget;

namespace CloudInlet;

public partial class App
{
    private static async Task<(string? Command, ShareOperation? Operation)> ReadShareActivationAsync(string[] args)
    {
        if (args.Length >= 2 && args[1] == "--share")
            return (ExplorerShareSelection.Encode(args.Skip(2)), null);
        if (!UpdateInstallation.IsPackaged) return (null, null);
        var activation = AppInstance.GetCurrent().GetActivatedEventArgs();
        if (activation.Kind != ExtendedActivationKind.ShareTarget || activation.Data is not ShareTargetActivatedEventArgs received)
            return (null, null);
        var operation = received.ShareOperation;
        try
        {
            operation.ReportStarted();
            if (!operation.Data.Contains(StandardDataFormats.StorageItems)) throw new IOException("Choose files or folders from Explorer.");
            var items = await operation.Data.GetStorageItemsAsync();
            var command = ExplorerShareSelection.Encode(items.Select(i => i.Path));
            operation.ReportDataRetrieved();
            return (command, operation);
        }
        catch (Exception error) { operation.ReportError(error.Message); throw; }
    }
}
