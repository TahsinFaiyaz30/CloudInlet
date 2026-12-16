using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace CloudInlet.Views;

public sealed partial class CloudServiceRow : UserControl
{
    private readonly ConnectorLayout _mode;
    internal CloudServiceRow(string name, byte[]? logo, string status, bool showDivider, ConnectorLayout mode)
    {
        InitializeComponent();
        _mode = mode;
        ServiceName.Text = name;
        ServiceStatus.Text = status;
        var detail = mode == ConnectorLayout.Detail;
        var grid = mode == ConnectorLayout.Grid;
        var card = mode == ConnectorLayout.Cards;
        var iconSize = detail ? 96 : grid ? 68 : card ? 58 : 32;
        LogoTile.Child = ConnectorBranding.Icon(logo, iconSize);
        if (mode == ConnectorLayout.List)
        {
            Divider.Style = null;
            Divider.CornerRadius = new CornerRadius(0);
            Divider.Padding = new Thickness(0);
            Divider.BorderThickness = new Thickness(0, showDivider ? 1 : 0, 0, 0);
            Divider.BorderBrush = (Microsoft.UI.Xaml.Media.Brush)Microsoft.UI.Xaml.Application.Current.Resources["DividerStrokeColorDefaultBrush"];
        }
        else
        {
            Layout.Padding = new Thickness(0);
            Layout.RowSpacing = 0;
            Layout.ColumnSpacing = 0;
            Identity.Spacing = detail ? 6 : 4;
            ServiceName.FontSize = detail ? 28 : card ? 17 : 15;
            LogoTile.Width = LogoTile.Height = detail ? 130 : grid ? 94 : 76;
            LogoTile.CornerRadius = new CornerRadius(detail ? 26 : 14);
            if (ConnectorBranding.IconBackground(logo) is { } plate) LogoTile.Background = plate;
            Artwork.Visibility = Visibility.Visible;
            Artwork.Background = ConnectorBranding.Tint(logo, grid);
            Layout.RowDefinitions[grid ? 1 : 0].Height = new GridLength(1, GridUnitType.Star);
            Grid.SetColumnSpan(OpenDetails, 3);
            Grid.SetRowSpan(OpenDetails, 3);
            Grid.SetColumn(Commands, 0);
            Grid.SetColumnSpan(Commands, 3);
            Grid.SetRow(Commands, grid ? 2 : 1);
            Commands.HorizontalAlignment = HorizontalAlignment.Left;
            Commands.Margin = new Thickness(14, 0, 12, 14);
            if (grid)
            {
                Artwork.Height = 136;
                Commands.Children.Remove(More);
                Grid.SetColumnSpan(More, 3);
                More.VerticalAlignment = VerticalAlignment.Top;
                More.HorizontalAlignment = HorizontalAlignment.Right;
                More.Margin = new Thickness(2);
                Layout.Children.Add(More);
                Grid.SetColumnSpan(LogoTile, 3);
                LogoTile.HorizontalAlignment = HorizontalAlignment.Center;
                Grid.SetRow(Identity, 1);
                Grid.SetColumn(Identity, 0);
                Grid.SetColumnSpan(Identity, 3);
                Identity.VerticalAlignment = VerticalAlignment.Top;
                Identity.Margin = new Thickness(14, 12, 14, 14);
            }
            else
            {
                Grid.SetRowSpan(Artwork, 3);
                if (card)
                {
                    Artwork.Opacity = .45;
                    Grid.SetRowSpan(LogoTile, 2);
                    Grid.SetColumn(Commands, 1);
                    Grid.SetColumnSpan(Commands, 2);
                    Commands.Margin = new Thickness(0, 0, 12, 12);
                    Commands.HorizontalAlignment = HorizontalAlignment.Right;
                }
                Grid.SetColumnSpan(Identity, 2);
                LogoTile.Margin = detail ? new Thickness(26, 0, 24, 0) : new Thickness(16, 0, 14, 0);
                Identity.Margin = detail ? new Thickness(0, 24, 24, 14) : new Thickness(0, 16, 14, 10);
                if (detail)
                {
                    Grid.SetRowSpan(LogoTile, 2);
                    Grid.SetColumn(Commands, 1);
                    Grid.SetColumnSpan(Commands, 2);
                    Commands.Margin = new Thickness(0, 0, 20, 26);
                }
            }
        }
        var label = "More options for " + name;
        AutomationProperties.SetName(More, label);
        ToolTipService.SetToolTip(More, label);
        Layout.SizeChanged += (_, _) => Reflow();
        Commands.SizeChanged += (_, _) => Reflow();
    }

    internal Button PreviewTarget => OpenDetails;
    internal Border PreviewLogo => LogoTile;
    internal FrameworkElement PreviewIdentity => Identity;
    internal string PreviewVersion => VersionLine.Text;
    internal string PreviewNotice => Notice.Text;
    internal string PreviewStatus { get; private set; } = "";
    internal Func<Task>? RequestPreview { get; set; }
    internal void OpenMenu() => Options.ShowAt(More);
    internal void FocusDetails() => OpenDetails.Focus(FocusState.Programmatic);

    internal void ShowDetails(string version, Action? open)
    {
        VersionLine.Text = version;
        VersionLine.Visibility = version.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        OpenDetails.Visibility = open is null ? Visibility.Collapsed : Visibility.Visible;
        AutomationProperties.SetName(OpenDetails, "View " + ServiceName.Text + " details");
        AutomationProperties.SetHelpText(OpenDetails, "View connector details");
        if (open is not null) OpenDetails.Click += (_, _) => open();
    }

    private (string Label, RoutedEventHandler Invoke)? _primaryAction;

    internal Button? CreatePreviewAction(Action dismiss)
    {
        if (_primaryAction is not { } action) return null;
        var button = SourceImportDialog.ActionButton(action.Label);
        button.Click += (sender, args) =>
        {
            dismiss();
            if (IsEnabled && IsLoaded) action.Invoke(sender, args);
        };
        return button;
    }

    internal void SetPrimary(string label, RoutedEventHandler invoke)
    {
        _primaryAction = (label, invoke);
        var button = SourceImportDialog.ActionButton(label);
        button.Click += invoke;
        if (_mode is ConnectorLayout.Detail or ConnectorLayout.List)
            button.Style = (Style)Microsoft.UI.Xaml.Application.Current.Resources["AccentButtonStyle"];
        if (_mode == ConnectorLayout.Grid)
        {
            button.Padding = new Thickness(10, 5, 10, 5);
            button.MinHeight = 32;
        }
        if (Primary.Content is Button previous)
        {
            Primary.Content = null;
            previous.ClearValue(StyleProperty);
            Secondary.Content = previous;
        }
        Primary.Content = button;
    }

    internal void SetStatus(string status) => ServiceStatus.Text = PreviewStatus = status;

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
        if (Layout.ActualWidth <= 0 || _mode is ConnectorLayout.Grid or ConnectorLayout.Cards) return;
        if (_mode == ConnectorLayout.Detail)
        {
            var compact = Layout.ActualWidth < 500;
            LogoTile.Width = LogoTile.Height = compact ? 78 : 130;
            LogoTile.Margin = compact ? new Thickness(16) : new Thickness(26, 0, 24, 0);
            if (LogoTile.Child is FrameworkElement icon) icon.Width = icon.Height = compact ? 62 : 96;
            ServiceName.FontSize = compact ? 21 : 28;
            Grid.SetRowSpan(LogoTile, compact ? 1 : 2);
            Grid.SetColumn(Commands, compact ? 0 : 1);
            Grid.SetColumnSpan(Commands, compact ? 3 : 2);
            Commands.Margin = compact ? new Thickness(16, 0, 16, 18) : new Thickness(0, 0, 20, 26);
            return;
        }
        var natural = 0d;
        foreach (var action in Commands.Children)
        {
            action.Measure(new(double.PositiveInfinity, double.PositiveInfinity));
            natural += action.DesiredSize.Width + Commands.Spacing;
        }
        var stacked = Layout.ActualWidth < Layout.Padding.Left + Layout.Padding.Right + LogoTile.Width +
            2 * Layout.ColumnSpacing + 12 * ServiceName.FontSize + natural;
        Layout.RowSpacing = stacked ? 8 : 0;
        Grid.SetColumnSpan(Identity, stacked ? 2 : 1);
        Grid.SetColumnSpan(OpenDetails, stacked ? 3 : 2);
        Grid.SetRow(Commands, stacked ? 1 : 0);
        Grid.SetColumn(Commands, stacked ? 0 : 2);
        Grid.SetColumnSpan(Commands, stacked ? 3 : 1);
        Commands.HorizontalAlignment = stacked ? HorizontalAlignment.Left : HorizontalAlignment.Right;
    }
}
