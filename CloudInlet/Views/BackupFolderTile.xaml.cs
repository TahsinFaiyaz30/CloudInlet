using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace CloudInlet.Views;

public sealed partial class BackupFolderTile : UserControl
{
    internal TextBlock Title => FolderTitle;
    internal ToggleSwitch Toggle => Switch;
    internal MenuFlyoutItem StopAction => Stop;
    internal ProgressRing Spinner => Busy;
    internal TextBlock Status => State;
    internal bool HasWarning => Caution.Visibility == Visibility.Visible;
    internal bool ShowsCommands => More.Visibility == Visibility.Visible;
    internal string Location { get; private set; } = "";
    internal Action? ShowDetails { get; set; }

    public BackupFolderTile()
    {
        InitializeComponent();
        FluentIconMotion.Attach((MenuFlyout)More.Flyout);
        Details.Click += (_, _) => ShowDetails?.Invoke();
    }

    internal void Configure(string name, bool windows, Action open)
    {
        FolderTitle.Text = name;
        FolderLocation.Text = windows ? "Windows folder" : "Synced in place";
        Open.Click += (_, _) => open();
        Stop.Tag = Switch.Tag = name;
        AutomationProperties.SetName(More, $"More options for {name}");
        AutomationProperties.SetName(Switch, $"Back up {name}");
        AutomationProperties.SetName(Busy, $"Updating {name} backup");
    }

    internal void SetArtwork(ImageSource? image) =>
        Artwork.Content = image is null ? FluentIcons.Create("folder", 48) :
            new ImageIcon { Source = image, Width = 48, Height = 48, Tag = "folder" };

    internal void Present(string location, string help, bool choose, bool busy, bool warning, bool canStop, bool canOpen)
    {
        Location = location;
        var commands = !choose && !busy;
        More.Visibility = commands ? Visibility.Visible : Visibility.Collapsed;
        Stop.IsEnabled = canStop && !busy;
        Open.IsEnabled = canOpen;
        Switch.Visibility = choose && !busy ? Visibility.Visible : Visibility.Collapsed;
        Busy.IsActive = busy;
        Busy.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        Caution.Visibility = warning ? Visibility.Visible : Visibility.Collapsed;
        State.Visibility = busy || warning ? Visibility.Visible : Visibility.Collapsed;
        FolderLocation.Visibility = !choose && !busy && !warning ? Visibility.Visible : Visibility.Collapsed;
        Artwork.Margin = new Thickness(0, 0, 0, choose ? 0 : 6);
        AutomationProperties.SetName(Surface, "Folder details for " + FolderTitle.Text);
        AutomationProperties.SetHelpText(Surface, help);
        ToolTipService.SetToolTip(Surface, help);
    }

    private void Surface_Click(object sender, RoutedEventArgs args) => ShowDetails?.Invoke();
}
