using System.Numerics;
using CloudInlet.Core.Connectors;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using static CloudInlet.Views.SourceImportDialog;

namespace CloudInlet.Views;

/// <summary>Temporary expansion of a shelf item. The original remains in layout and owns its actions.</summary>
internal sealed class ConnectorPreview
{
    internal Border Frame { get; }
    private readonly Border _logo;
    private readonly StackPanel _body = new() { Spacing = 10 };
    private readonly StackPanel _identity = new() { Spacing = 3 };
    private readonly CloudServiceRow _row;
    private readonly ConnectorLayout _layout;

    internal ConnectorPreview(CloudServiceRow row, ConnectorManifest package, ConnectorLayout layout,
        double width, Action dismiss, Action details)
    {
        _row = row;
        _layout = layout;
        var grid = layout == ConnectorLayout.Grid;
        var list = layout == ConnectorLayout.List;
        var size = grid ? 82 : list ? 48 : 66;
        _logo = new Border
        {
            Width = size, Height = size, CornerRadius = new CornerRadius(grid ? 16 : 10),
            Background = ConnectorBranding.IconBackground(package.LogoPng),
            Child = ConnectorBranding.Icon(package.LogoPng, size * .74),
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
        };
        var content = new StackPanel { IsHitTestVisible = false };
        var header = new Grid { ColumnSpacing = 14 };
        header.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        header.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        _identity.VerticalAlignment = VerticalAlignment.Center;
        var title = Limit(Heading(package.Name), 2);
        title.FontSize = list ? 17 : 19;
        _identity.Children.Add(title);
        var version = Limit(Text(row.PreviewVersion, true), 2);
        version.FontSize = 13;
        _identity.Children.Add(version);
        if (grid)
        {
            content.Children.Add(new Border { Background = ConnectorBranding.Tint(package.LogoPng, true),
                Height = 116, Child = _logo });
            Grid.SetColumnSpan(_identity, 2);
        }
        else
        {
            header.Children.Add(_logo);
            Grid.SetColumn(_identity, 1);
        }
        header.Children.Add(_identity);
        content.Children.Add(new Border { Child = header, Padding = new Thickness(18, 14, 18, 12),
            Background = grid ? null : ConnectorBranding.Tint(package.LogoPng) });

        var features = ConnectorBranding.Features(package, grid ? 4 : list ? 6 : 3);
        if (features.Length == 0) features = ConnectorBranding.Summary(package);
        var status = row.PreviewNotice.Length > 0 ? row.PreviewNotice : row.PreviewStatus;
        if (status.Length > 0)
            _body.Children.Add(ConnectorBranding.WithIcon(Limit(Text(status), 2), FluentIcons.Create("info", 17)));
        _body.Children.Add(Limit(Text(features), 2));
        if (!string.IsNullOrWhiteSpace(package.ReleaseNotes))
        {
            var note = Limit(Text(package.ReleaseNotes.Trim(), true), grid ? 3 : 2);
            note.FontSize = 13;
            var summary = new StackPanel { Spacing = 4 };
            if (grid)
            {
                var label = Heading("What’s new");
                label.FontSize = 14;
                summary.Children.Add(label);
            }
            summary.Children.Add(note);
            _body.Children.Add(summary);
        }
        if (_body.Children.Count > 0)
        {
            _body.Margin = new Thickness(18, grid ? 0 : 12, 18, 14);
            content.Children.Add(_body);
        }

        var open = new Button { Style = Resource("SubtleButtonStyle"), IsTabStop = false,
            HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Stretch };
        AutomationProperties.SetName(open, "View " + package.Name + " details");
        open.Click += (_, _) => details();
        var more = new Button { Content = new FontIcon { Glyph = "\uE712", FontSize = 16 },
            Style = Resource("SubtleButtonStyle"), IsTabStop = false, MinWidth = 34, Padding = new Thickness(7) };
        AutomationProperties.SetName(more, "More options for " + package.Name);
        ToolTipService.SetToolTip(more, "More options");
        more.Click += (_, _) => { dismiss(); row.OpenMenu(); };
        var bar = new Grid { ColumnSpacing = 6, Padding = new Thickness(12, 10, 12, 10) };
        bar.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        bar.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        bar.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        var link = new HyperlinkButton { Content = "Details", Padding = new Thickness(6, 0, 6, 0),
            IsTabStop = false, VerticalAlignment = VerticalAlignment.Center };
        link.Click += (_, _) => details();
        bar.Children.Add(link);
        if (row.CreatePreviewAction(dismiss) is { } primary)
        {
            primary.Style = Resource("AccentButtonStyle");
            primary.IsTabStop = false;
            Grid.SetColumn(primary, 1);
            bar.Children.Add(primary);
        }
        Grid.SetColumn(more, 2);
        bar.Children.Add(more);
        var surface = new Grid();
        surface.RowDefinitions.Add(new() { Height = GridLength.Auto });
        surface.RowDefinitions.Add(new() { Height = GridLength.Auto });
        surface.Children.Add(open);
        surface.Children.Add(content);
        bar.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        if (list && width > bar.DesiredSize.Width + 320)
        {
            // Keep commands at the right end of a wide row. The summary expands below them.
            header.Margin = new Thickness(0, 0, bar.DesiredSize.Width, 0);
            bar.HorizontalAlignment = HorizontalAlignment.Right;
            bar.VerticalAlignment = VerticalAlignment.Top;
            bar.Margin = new Thickness(0, 10, 0, 0);
            surface.Children.Add(bar);
        }
        else
        {
            var footer = Surface(bar);
            footer.Padding = new Thickness(0);
            footer.CornerRadius = new CornerRadius(0);
            footer.BorderThickness = new Thickness(0, 1, 0, 0);
            Grid.SetRow(footer, 1);
            surface.Children.Add(footer);
        }
        Frame = new Border { Width = width, Style = Resource("ConnectorPreviewStyle"), Child = surface,
            Translation = new Vector3(0, 0, 24), Shadow = new ThemeShadow() };
    }

    private static Style Resource(string key) => (Style)Microsoft.UI.Xaml.Application.Current.Resources[key];

    private static TextBlock Limit(TextBlock text, int lines)
    {
        text.MaxLines = lines;
        text.TextTrimming = TextTrimming.CharacterEllipsis;
        return text;
    }

    // Reveal the actual new bounds from the source edges. Text stays at its natural size.
    internal void Animate(bool opening)
    {
        var visual = ElementCompositionPreview.GetElementVisual(Frame);
        var compositor = visual.Compositor;
        var ease = compositor.CreateCubicBezierEasingFunction(new Vector2(.16f, .84f), new Vector2(.28f, 1));
        var duration = TimeSpan.FromMilliseconds(opening ? 245 : 145);
        var origin = _row.TransformToVisual(Frame).TransformBounds(new Rect(0, 0, _row.ActualWidth, _row.ActualHeight));
        var clip = compositor.CreateInsetClip();
        visual.Clip = clip;
        void Edge(string property, double inset)
        {
            var animation = compositor.CreateScalarKeyFrameAnimation();
            var start = (float)Math.Max(0, inset);
            animation.InsertKeyFrame(0, opening ? start : 0);
            animation.InsertKeyFrame(1, opening ? 0 : start, ease);
            animation.Duration = duration;
            clip.StartAnimation(property, animation);
        }
        Edge("LeftInset", origin.Left);
        Edge("TopInset", origin.Top);
        Edge("RightInset", Frame.ActualWidth - origin.Right);
        Edge("BottomInset", Frame.ActualHeight - origin.Bottom);
        var oldLogo = _row.PreviewLogo;
        var center = oldLogo.TransformToVisual(_logo).TransformPoint(new Point(oldLogo.ActualWidth / 2, oldLogo.ActualHeight / 2));
        var delta = new Vector3((float)(center.X - _logo.ActualWidth / 2), (float)(center.Y - _logo.ActualHeight / 2), 0);
        void Slide(FrameworkElement element, Vector3 offset)
        {
            ElementCompositionPreview.SetIsTranslationEnabled(element, true);
            var motion = compositor.CreateVector3KeyFrameAnimation();
            motion.InsertKeyFrame(0, opening ? offset : Vector3.Zero);
            motion.InsertKeyFrame(1, opening ? Vector3.Zero : offset, ease);
            motion.Duration = duration;
            ElementCompositionPreview.GetElementVisual(element).StartAnimation("Translation", motion);
        }
        Slide(_logo, delta);
        Slide(_identity, _layout == ConnectorLayout.Grid ? new Vector3(0, delta.Y, 0) : delta);
        Slide(_body, new Vector3(0, 12, 0));
        var fade = compositor.CreateScalarKeyFrameAnimation();
        fade.InsertKeyFrame(0, opening ? 0 : 1);
        fade.InsertKeyFrame(opening ? .58f : 1, opening ? 1 : 0, ease);
        fade.Duration = duration;
        visual.StartAnimation("Opacity", fade);
    }
}
