using System.Diagnostics;
using CloudInlet.Application;
using CloudInlet.Views;
using CloudInlet.Windows.Drives;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using SettingsCard = CommunityToolkit.WinUI.Controls.SettingsCard;

namespace CloudInlet;

public sealed partial class MainWindow
{
    private CancellationTokenSource? _mountOperation;
    private ClientController.DriveSelection[]? _lastDriveSnapshot;

    private async void MountDrive_Click(object sender, RoutedEventArgs args)
    {
        if (_busy || _viewModel.Preview is not null || _mountOperation is not null) return;
        try
        {
            if (!_controller.Connectors.AvailableProviders(ClientController.DriveCapabilities)
                .Any(provider => _controller.ServiceAccounts(provider).Count > 0))
            {
                var connect = new ContentDialog
                {
                    XamlRoot = RootGrid.XamlRoot, RequestedTheme = RootGrid.RequestedTheme,
                    Title = "Connect a cloud account",
                    Content = "To mount a drive, connect an account that supports browsing and opening files. Then return to Storage to choose a drive letter.",
                    PrimaryButtonText = "Open cloud services", CloseButtonText = "Cancel"
                };
                if (await ShowModalAsync(connect) == ContentDialogResult.Primary) RequestNavigationRoute("services");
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
                Title = "Mount a drive", PrimaryButtonText = "Mount drive", CloseButtonText = "Cancel",
                IsPrimaryButtonEnabled = false
            };
            var changes = new CheckBox { Content = "Allow changes in File Explorer", IsChecked = true };
            var access = SourceImportDialog.Text("", true);
            var permissions = new StackPanel { Spacing = 2 };
            permissions.Children.Add(changes);
            permissions.Children.Add(access);
            var label = new TextBox { Header = "Name in File Explorer (optional)", MaxLength = 120 };
            var options = new StackPanel { Spacing = 12 };
            options.Children.Add(SourceImportDialog.PairedContent(letterBox, label, 140));
            options.Children.Add(permissions);
            options.Visibility = Visibility.Collapsed;
            CloudLocationPicker? selection = null;
            void UpdateAccess()
            {
                dialog.IsPrimaryButtonEnabled = selection is { IsWorking: false, Location: not null };
                options.Visibility = dialog.IsPrimaryButtonEnabled ? Visibility.Visible : Visibility.Collapsed;
                if (selection?.Location is not { } location) return;
                label.PlaceholderText = _controller.DriveDisplayLabel(location);
                var supported = _controller.Connectors.AvailableProviders(ConnectorDrive.WriteCapabilities)
                    .Any(service => service.Id == location.Provider);
                changes.Visibility = supported ? Visibility.Visible : Visibility.Collapsed;
                access.Text = supported && changes.IsChecked == true
                    ? "Edits and deletions affect cloud storage."
                    : "Read-only. Open files and copy them to your PC.";
            }
            changes.Click += (_, _) => UpdateAccess();
            using var picker = new CloudLocationPicker(_controller, PickerOwner, "Cloud location", ConnectorToken,
                UpdateAccess,
                ShowError, null, () => ClientController.DriveCapabilities, cloudOnly: true, preferDriveRoot: true);
            selection = picker;
            var panel = new StackPanel { Spacing = 16 };
            panel.Children.Add(picker.Surface);
            panel.Children.Add(options);
            panel.Children.Add(SourceImportDialog.Text("Windows limits drive transfers to 50 MB by default. For larger files, go to Activity and choose New cloud transfer.", true));
            SourceImportDialog.ConfigureLayout(dialog, 640);
            dialog.Content = SourceImportDialog.ScrollContent(panel, preferredWidth: 568);
            if (await ShowModalAsync(dialog) != ContentDialogResult.Primary || picker.IsWorking ||
                picker.Location is not { } selected || letterBox.SelectedItem is not string letter) return;
            using var operation = CancellationTokenSource.CreateLinkedTokenSource(ConnectorToken);
            _mountOperation = operation;
            SetDriveProgress($"Connecting {letter}…", true);
            await _controller.MountDriveAsync(letter[0], selected, operation.Token,
                allowChanges: changes.Visibility == Visibility.Visible && changes.IsChecked == true, label: label.Text);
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
        MountDriveButton.IsEnabled = !_busy && message is null && _controller.DriveSettingsError is null;
        MountedDrivesPanel.IsHitTestVisible = message is null;
        if (message is null) RenderMountedDrives();
    }

    private void MountedDrives_Loaded(object sender, RoutedEventArgs args) => RenderMountedDrives();

    private void RenderMountedDrives(ClientController.DriveSelection[]? sample = null)
    {
        var drives = sample ?? _controller.VirtualDrives;
        if (sample is null && _lastDriveSnapshot?.SequenceEqual(drives) == true) return;
        _lastDriveSnapshot = sample is null ? drives : null;
        MountedDrivesPanel.Children.Clear();
        DrivesEmpty.Visibility = drives.Length == 0 && _controller.DriveSettingsError is null ? Visibility.Visible : Visibility.Collapsed;
        DriveLifetimeHint.Visibility = drives.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        MountedDrivesPanel.Visibility = DrivesEmpty.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
        if (sample is null && _controller.DriveSettingsError is { } message)
        {
            MountDriveButton.IsEnabled = false;
            MountedDrivesPanel.Children.Add(new InfoBar
            {
                Severity = InfoBarSeverity.Warning, Message = message, IsOpen = true, IsClosable = false
            });
        }
        foreach (var drive in drives)
        {
            var location = drive.Location;
            var path = drive.Letter + @":\";
            var controls = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            var retry = drive.Issue is not null;
            var open = new Button { Content = retry ? "Retry" : "Open" };
            AutomationProperties.SetName(open, $"{open.Content} drive {drive.Letter}");
            open.Click += async (_, _) =>
            {
                if (sample is not null || !MountDriveButton.IsEnabled) return;
                try
                {
                    if (retry)
                    {
                        SetDriveProgress($"Connecting {drive.Letter}:…");
                        await _controller.RetryDriveAsync(drive.Letter, ConnectorToken);
                    }
                    else
                    {
                        if (!await _controller.IsDriveConnectedAsync(drive.Letter, ConnectorToken))
                            throw new IOException("This drive has been disconnected. Eject it and mount it again.");
                        if (_closed) return;
                        Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
                    }
                }
                catch (Exception error) { if (!_closed) ShowError(error); }
                finally { if (retry && !_closed) SetDriveProgress(null); }
            };
            var eject = new Button { Content = retry ? "Remove" : "Eject" };
            AutomationProperties.SetName(eject, $"{eject.Content} drive {drive.Letter}");
            ToolTipService.SetToolTip(eject, "Remove this drive from startup. Cloud files stay in place.");
            eject.Click += async (_, _) =>
            {
                if (sample is not null || !MountDriveButton.IsEnabled) return;
                SetDriveProgress($"Ejecting {drive.Letter}:…");
                try { await _controller.EjectDriveAsync(drive.Letter); }
                catch (Exception error) { if (!_closed) ShowError(error); }
                finally { if (!_closed) SetDriveProgress(null); }
            };
            if (drive.Connecting) controls.Children.Add(new ProgressRing { IsActive = true, Width = 18, Height = 18 });
            else
            {
                controls.Children.Add(open);
                controls.Children.Add(eject);
            }
            var detail = drive.Issue ?? (drive.Connecting ? "Connecting…" :
                $"{drive.Account}  ·  {(drive.Writable ? "Read and write" : "Read-only")}  ·  {(location.Path.Length == 0 ? "Root folder" : location.Path)}");
            MountedDrivesPanel.Children.Add(new SettingsCard
            {
                HeaderIcon = FluentIcons.Create(retry ? "warning" : drive.Connecting || drive.Writable ? "storage" : "lock"),
                Header = $"{_controller.DriveDisplayLabel(location, drive.Label)} ({drive.Letter}:)",
                Description = drive.Label is not null && !retry && !drive.Connecting ? $"{location.DisplayName}  ·  {detail}" : detail,
                Content = controls
            });
        }
    }
}
