using System.Numerics;
using CloudInlet.Core.Connectors;
using Microsoft.UI.Composition;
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
    private readonly Border? _cover;
    private readonly Border _panel;
    private readonly Canvas _shadowLayer = new() { IsHitTestVisible = false };
    private readonly StackPanel _body = new() { Spacing = 10 };
    private readonly StackPanel _identity = new() { Spacing = 3 };
    private readonly FrameworkElement _commands;
    private CompositionPropertySet? _motion;
    private int _transition;

    internal CloudServiceRow Source { get; }
    internal bool IsOpen { get; private set; }

    internal ConnectorPreview(CloudServiceRow row, ConnectorManifest package, ConnectorLayout layout,
        double width, Action dismiss, Action details)
    {
        Source = row;
        var grid = layout == ConnectorLayout.Grid;
        var list = layout == ConnectorLayout.List;
        var size = grid ? 94 : list ? 48 : 76;
        _logo = new Border
        {
            Width = size, Height = size, CornerRadius = new CornerRadius(grid ? 16 : 10),
            Background = ConnectorBranding.IconBackground(package.LogoPng),
            Child = row.PreviewLogo.Child is ImageIcon icon
                ? new ImageIcon { Source = icon.Source, Width = size * .74, Height = size * .74 }
                : ConnectorBranding.Icon(package.LogoPng, size * .74),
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
            _cover = new Border { Background = ConnectorBranding.Tint(package.LogoPng, true), Height = 136, Child = _logo };
            content.Children.Add(_cover);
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
        _commands = bar;
        var surface = new Grid();
        surface.RowDefinitions.Add(new() { Height = GridLength.Auto });
        surface.RowDefinitions.Add(new() { Height = GridLength.Auto });
        surface.Children.Add(open);
        surface.Children.Add(content);
        if (list) bar.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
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
            _commands = footer;
            surface.Children.Add(footer);
        }
        _panel = new Border { Style = Resource("ConnectorPreviewStyle"), Child = surface };
        Frame = new Border { Width = width, IsHitTestVisible = false, Opacity = 0,
            Child = new Grid { Children = { _shadowLayer, _panel } } };
    }

    private static Style Resource(string key) => (Style)Microsoft.UI.Xaml.Application.Current.Resources[key];

    private static TextBlock Limit(TextBlock text, int lines)
    {
        text.MaxLines = lines;
        text.TextTrimming = TextTrimming.CharacterEllipsis;
        return text;
    }

    internal void PrepareMotion() => _motion ??= CreateMotion();

    internal void Open(bool animate)
    {
        IsOpen = true;
        Frame.Opacity = 1;
        if (animate)
        {
            PrepareMotion();
            Animate(true);
        }
        else
        {
            Frame.Translation = new Vector3(0, 0, 24);
            Frame.Shadow = new ThemeShadow();
        }
        Frame.IsHitTestVisible = true;
    }

    internal void Close(Action finished)
    {
        IsOpen = false;
        Frame.IsHitTestVisible = false;
        if (_motion is null) finished();
        else Animate(false, finished);
    }

    // Capture the real source and destination once after layout. The surface, artwork,
    // label and reveal all follow one compositor value, even when it changes direction.
    private CompositionPropertySet CreateMotion()
    {
        var visual = ElementCompositionPreview.GetElementVisual(_panel);
        var compositor = visual.Compositor;
        var motion = compositor.CreatePropertySet();
        motion.InsertScalar("Progress", 0);
        void Bind(CompositionObject target, string property, string formula)
        {
            var expression = compositor.CreateExpressionAnimation(formula);
            expression.SetReferenceParameter("motion", motion);
            target.StartAnimation(property, expression);
        }

        var origin = Source.TransformToVisual(Frame).TransformBounds(new Rect(0, 0, Source.ActualWidth, Source.ActualHeight));
        var shape = compositor.CreateRoundedRectangleGeometry();
        motion.InsertVector2("Origin", new Vector2((float)origin.X, (float)origin.Y));
        motion.InsertVector2("TileSize", new Vector2((float)origin.Width, (float)origin.Height));
        motion.InsertVector2("ExpandedSize", new Vector2((float)Frame.ActualWidth, (float)Frame.ActualHeight));
        Bind(shape, "Offset", "motion.Origin * (1 - motion.Progress)");
        Bind(shape, "Size", "Lerp(motion.TileSize, motion.ExpandedSize, motion.Progress)");
        Bind(shape, "CornerRadius", "Vector2(8, 8) + Vector2(4, 4) * motion.Progress");
        visual.Clip = compositor.CreateGeometricClip(shape);
        // Keep the two copies of the logo aligned while the acrylic is transparent.
        // Only travel between their centres once the preview covers the original.
        Bind(visual, "Opacity", "Clamp(motion.Progress * 4, 0, 1)");
        const string travel = "Clamp((motion.Progress - 0.25) / 0.75, 0, 1)";

        // A ThemeShadow is cast by the final layout rectangle even while that rectangle
        // is clipped. Give the shadow the exact same moving edges as the acrylic instead.
        var shadow = compositor.CreateDropShadow();
        shadow.BlurRadius = 22;
        shadow.Offset = new Vector3(0, 6, 0);
        var caster = compositor.CreateSpriteVisual();
        caster.Shadow = shadow;
        Bind(caster, "Offset", "Vector3(motion.Origin.X, motion.Origin.Y, 0) * (1 - motion.Progress)");
        Bind(caster, "Size", "Lerp(motion.TileSize, motion.ExpandedSize, motion.Progress)");
        Bind(shadow, "Opacity", "motion.Progress * 0.24");
        ElementCompositionPreview.SetElementChildVisual(_shadowLayer, caster);

        void Slide(FrameworkElement element, string name, double x, double y)
        {
            ElementCompositionPreview.SetIsTranslationEnabled(element, true);
            motion.InsertVector3(name, new Vector3((float)x, (float)y, 0));
            Bind(ElementCompositionPreview.GetElementVisual(element), "Translation", $"motion.{name} * (1 - {travel})");
        }

        var oldLogo = Source.PreviewLogo;
        var center = oldLogo.TransformToVisual(_logo).TransformPoint(new Point(oldLogo.ActualWidth / 2, oldLogo.ActualHeight / 2));
        var artworkY = center.Y - _logo.ActualHeight / 2;
        if (_cover is not null) Slide(_cover, "CoverDelta", 0, artworkY);
        if (oldLogo.ActualWidth != _logo.ActualWidth)
        {
            var logo = ElementCompositionPreview.GetElementVisual(_logo);
            logo.CenterPoint = new Vector3((float)_logo.ActualWidth / 2, (float)_logo.ActualHeight / 2, 0);
            var ratio = (float)(oldLogo.ActualWidth / _logo.ActualWidth);
            motion.InsertVector3("TileLogoScale", new Vector3(ratio, ratio, 1));
            Bind(logo, "Scale", $"Lerp(motion.TileLogoScale, Vector3(1, 1, 1), {travel})");
        }
        Slide(_logo, "LogoDelta", center.X - _logo.ActualWidth / 2, _cover is null ? artworkY : 0);
        var label = Source.PreviewIdentity.TransformToVisual(_identity).TransformPoint(new Point());
        Slide(_identity, "LabelDelta", label.X, label.Y);
        Slide(_body, "BodyDelta", origin.X, 18);
        Bind(ElementCompositionPreview.GetElementVisual(_body), "Opacity", "Clamp((motion.Progress - 0.42) / 0.58, 0, 1)");
        Bind(ElementCompositionPreview.GetElementVisual(_commands), "Opacity", "Clamp((motion.Progress - 0.68) / 0.32, 0, 1)");
        return motion;
    }

    private void Animate(bool opening, Action? finished = null)
    {
        var revision = ++_transition;
        var motion = _motion!;
        var compositor = motion.Compositor;
        var easing = opening
            ? compositor.CreateCubicBezierEasingFunction(new Vector2(.16f, .76f), new Vector2(.24f, 1))
            : compositor.CreateCubicBezierEasingFunction(new Vector2(.24f, .06f), new Vector2(.28f, 1));
        var animation = compositor.CreateScalarKeyFrameAnimation();
        animation.Duration = TimeSpan.FromMilliseconds(opening ? 280 : 190);
        // StartingValue is the in-flight value when replacing an unfinished animation.
        animation.InsertExpressionKeyFrame(0, "this.StartingValue");
        animation.InsertKeyFrame(1, opening ? 1 : 0, easing);
        if (finished is null)
        {
            motion.StartAnimation("Progress", animation);
            return;
        }

        var batch = compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
        batch.Completed += (_, _) => { if (revision == _transition) finished(); };
        motion.StartAnimation("Progress", animation);
        batch.End();
    }
}
