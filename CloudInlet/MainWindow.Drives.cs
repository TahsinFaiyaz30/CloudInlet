using System.Diagnostics;
using CloudInlet.Application;
using CloudInlet.Views;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using SettingsCard = CommunityToolkit.WinUI.Controls.SettingsCard;

namespace CloudInlet;

public sealed partial class MainWindow
{
    private CancellationTokenSource? _mountOperation;

    private static TextBlock DriveCredit()
    {
        var credit = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 12 };
        var link = new Microsoft.UI.Xaml.Documents.Hyperlink { NavigateUri = new Uri("https://github.com/winfsp/winfsp") };
        link.Inlines.Add(new Microsoft.UI.Xaml.Documents.Run { Text = "WinFsp - Windows File System Proxy" });
        credit.Inlines.Add(link);
        credit.Inlines.Add(new Microsoft.UI.Xaml.Documents.Run { Text = ", Copyright (C) Bill Zissimopoulos" });
        return credit;
    }

    private async void MountDrive_Click(object sender, RoutedEventArgs args)
    {
        if (_busy || _viewModel.Preview is not null || _mountOperation is not null) return;
        try
        {
            if (!ClientController.HasDriveRuntime)
            {
                var details = new StackPanel { Spacing = 12 };
                details.Children.Add(SourceImportDialog.Text("CloudInlet uses the WinFsp filesystem driver to show cloud storage as a Windows drive. Install the WinFsp runtime, then choose Mount drive again. Your existing backups work without it."));
                details.Children.Add(DriveCredit());
                var setup = new ContentDialog
                {
                    XamlRoot = RootGrid.XamlRoot, RequestedTheme = RootGrid.RequestedTheme,
                    Title = "Set up virtual drives", PrimaryButtonText = "Get WinFsp", CloseButtonText = "Close",
                    Content = details
                };
                if (await ShowModalAsync(setup) == ContentDialogResult.Primary)
                    Process.Start(new ProcessStartInfo("https://winfsp.dev/rel/") { UseShellExecute = true });
                return;
            }
            var letters = _controller.FreeDriveLetters().Select(letter => letter + ":").ToArray();
            if (letters.Length == 0) throw new IOException("All drive letters are in use. Eject a drive to free a letter.");
            var letterBox = new ComboBox
            {
                Header = "Drive letter", ItemsSource = letters, SelectedItem = letters.Contains("X:") ? "X:" : letters[^1],
                MinWidth = 120
            };
            var dialog = new ContentDialog
            {
                XamlRoot = RootGrid.XamlRoot, RequestedTheme = RootGrid.RequestedTheme,
                Title = "Mount a read-only drive", PrimaryButtonText = "Mount drive", CloseButtonText = "Cancel",
                IsPrimaryButtonEnabled = false
            };
            CloudLocationPicker? selection = null;
            using var picker = new CloudLocationPicker(_controller, PickerOwner, "Cloud location", ConnectorToken,
                () => dialog.IsPrimaryButtonEnabled = selection is { IsWorking: false, Location: not null },
                ShowError, null, () => ClientController.DriveCapabilities, cloudOnly: true);
            selection = picker;
            var panel = new StackPanel { Spacing = 12 };
            panel.Children.Add(SourceImportDialog.Text("Choose an account and a folder. File Explorer reads files on demand. Connect more accounts in Cloud services."));
            panel.Children.Add(letterBox);
            panel.Children.Add(picker.Surface);
            panel.Children.Add(DriveCredit());
            dialog.Content = panel;
            if (await ShowModalAsync(dialog) != ContentDialogResult.Primary || picker.IsWorking ||
                picker.Location is not { } selected || letterBox.SelectedItem is not string letter) return;
            using var operation = CancellationTokenSource.CreateLinkedTokenSource(ConnectorToken);
            _mountOperation = operation;
            SetDriveProgress($"Connecting {letter}…", true);
            await _controller.MountDriveAsync(letter[0], selected, operation.Token);
            if (!_closed) ShowInfo($"{letter} is ready in File Explorer.");
        }
        catch (OperationCanceledException) { }
        catch (Exception error) { if (!_closed) ShowError(error); }
        finally
        {
            _mountOperation = null;
            if (!_closed) SetDriveProgress(null);
        }
    }

    private void CancelMount_Click(object sender, RoutedEventArgs args) => _mountOperation?.Cancel();

    private void SetDriveProgress(string? message, bool canCancel = false)
    {
        DriveProgress.Visibility = message is null ? Visibility.Collapsed : Visibility.Visible;
        DriveSpinner.IsActive = message is not null;
        DriveProgressText.Text = message ?? "";
        CancelDriveButton.Visibility = canCancel ? Visibility.Visible : Visibility.Collapsed;
        MountDriveButton.IsEnabled = message is null;
        MountedDrivesPanel.IsHitTestVisible = message is null;
        if (message is null) RenderMountedDrives();
    }

    private void MountedDrives_Loaded(object sender, RoutedEventArgs args) => RenderMountedDrives();

    private void RenderMountedDrives(ClientController.DriveSelection[]? sample = null)
    {
        MountedDrivesPanel.Children.Clear();
        foreach (var drive in sample ?? _controller.VirtualDrives)
        {
            var location = drive.Location;
            var path = drive.Letter + @":\";
            var controls = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            var open = new Button { Content = "Open" };
            AutomationProperties.SetName(open, "Open drive " + drive.Letter);
            open.Click += (_, _) =>
            {
                if (sample is not null) return;
                try { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true }); }
                catch (Exception error) { ShowError(error); }
            };
            var eject = new Button { Content = "Eject" };
            AutomationProperties.SetName(eject, "Eject drive " + drive.Letter);
            eject.Click += async (_, _) =>
            {
                if (sample is not null || !MountDriveButton.IsEnabled) return;
                SetDriveProgress($"Ejecting {drive.Letter}:…");
                try { await _controller.EjectDriveAsync(drive.Letter); }
                catch (Exception error) { if (!_closed) ShowError(error); }
                finally { if (!_closed) SetDriveProgress(null); }
            };
            controls.Children.Add(open);
            controls.Children.Add(eject);
            MountedDrivesPanel.Children.Add(new SettingsCard
            {
                HeaderIcon = FluentIcons.Create("lock"), Header = $"{drive.Letter}:  ·  {location.DisplayName}",
                Description = drive.Account + (location.Path.Length == 0 ? "  ·  Root folder" : "  ·  " + location.Path),
                Content = controls
            });
        }
    }
}
