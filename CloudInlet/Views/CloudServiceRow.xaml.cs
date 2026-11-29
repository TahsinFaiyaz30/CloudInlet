using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace CloudInlet.Views;

public sealed partial class CloudServiceRow : UserControl
{
    internal CloudServiceRow(string name, byte[]? logo, string status, bool showDivider)
    {
        InitializeComponent();
        ServiceName.Text = name;
        ServiceStatus.Text = status;
        LogoTile.Child = ConnectorBranding.Icon(logo, 32);
        Divider.BorderThickness = new Thickness(0, showDivider ? 1 : 0, 0, 0);
        var label = "More options for " + name;
        AutomationProperties.SetName(More, label);
        ToolTipService.SetToolTip(More, label);
        Layout.SizeChanged += (_, _) => Reflow();
        Commands.SizeChanged += (_, _) => Reflow();
    }

    internal void SetPrimary(Button button)
    {
        button.Style = (Style)Microsoft.UI.Xaml.Application.Current.Resources["AccentButtonStyle"];
        Primary.Content = button;
    }

    internal void SetStatus(string status) => ServiceStatus.Text = status;

    internal void AddOption(string label, Func<Task> action)
    {
        var item = new MenuFlyoutItem { Text = label };
        item.Click += async (_, _) => await action();
        Options.Items.Add(item);
    }

    internal void SetNotice(string text)
    {
        Notice.Text = text;
        Notice.Visibility = string.IsNullOrEmpty(text) ? Visibility.Collapsed : Visibility.Visible;
    }

    private void Reflow()
    {
        if (Layout.ActualWidth <= 0) return;
        var stacked = Layout.ActualWidth < Layout.Padding.Left + Layout.Padding.Right + 40 +
            2 * Layout.ColumnSpacing + 12 * ServiceName.FontSize + Commands.ActualWidth;
        Layout.RowSpacing = stacked ? 8 : 0;
        Grid.SetColumnSpan(Identity, stacked ? 2 : 1);
        Grid.SetRow(Commands, stacked ? 1 : 0);
        Grid.SetColumn(Commands, stacked ? 1 : 2);
        Grid.SetColumnSpan(Commands, stacked ? 2 : 1);
        Commands.HorizontalAlignment = stacked ? HorizontalAlignment.Left : HorizontalAlignment.Right;
    }
}
