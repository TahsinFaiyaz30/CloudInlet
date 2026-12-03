using Microsoft.UI.Xaml.Controls;
using Windows.Foundation;
using Windows.UI.ViewManagement;

namespace CloudInlet.Views;

/// <summary>Measures the commands first, then gives the filename the remaining space.</summary>
public sealed class ActivityCommandPanel : Panel
{
    private const double Gap = 12;
    private static readonly UISettings Settings = new();

    protected override Size MeasureOverride(Size availableSize)
    {
        if (Children.Count != 2) return default;
        var text = Children[0];
        var actions = Children[1];
        actions.Measure(availableSize);
        var commands = actions.DesiredSize;
        var stacked = StackCommands(availableSize.Width, commands.Width);
        var reserve = !stacked && commands.Width > 0 ? commands.Width + Gap : 0;
        text.Measure(new Size(Math.Max(0, availableSize.Width - reserve), double.PositiveInfinity));
        return new Size(Math.Min(availableSize.Width, Math.Max(commands.Width, text.DesiredSize.Width + reserve)),
            stacked ? text.DesiredSize.Height + 6 + commands.Height : Math.Max(text.DesiredSize.Height, commands.Height));
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        if (Children.Count != 2) return finalSize;
        var text = Children[0];
        var actions = Children[1];
        var commands = actions.DesiredSize;
        var width = Math.Min(commands.Width, finalSize.Width);
        var stacked = StackCommands(finalSize.Width, width);
        var reserve = !stacked && width > 0 ? width + Gap : 0;
        var height = stacked ? Math.Max(0, finalSize.Height - commands.Height - 6) : finalSize.Height;
        text.Arrange(new Rect(0, 0, Math.Max(0, finalSize.Width - reserve), height));
        actions.Arrange(new Rect(stacked ? 0 : finalSize.Width - width, stacked ? height + 6 : 0, width, commands.Height));
        return finalSize;
    }

    private static bool StackCommands(double width, double commands) =>
        commands > 0 && width - commands - Gap < 220 * Math.Max(1, Settings.TextScaleFactor);
}
