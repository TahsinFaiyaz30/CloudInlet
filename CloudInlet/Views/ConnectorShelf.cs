using Microsoft.UI.Xaml.Controls;
using Windows.Foundation;

namespace CloudInlet.Views;

internal enum ConnectorLayout { Grid, Cards, List, Detail }

/// <summary>Wraps without horizontal scrolling. Only items sharing a row inherit its tallest height.</summary>
public sealed class ConnectorShelf : Panel
{
    private ConnectorLayout _layout = ConnectorLayout.List;
    internal ConnectorLayout Layout
    {
        get => _layout;
        set { if (value != _layout) { _layout = value; InvalidateMeasure(); } }
    }

    private readonly global::Windows.UI.ViewManagement.UISettings _settings = new();
    private const double Gap = 12;
    private (int Columns, double Width) Geometry(double width)
    {
        if (Layout == ConnectorLayout.List) return (1, width);
        var scale = Math.Max(1, _settings.TextScaleFactor);
        var minimum = (Layout == ConnectorLayout.Grid ? 164 : 304) * scale;
        var columns = Math.Clamp((int)((width + Gap) / (minimum + Gap)), 1, Math.Max(1, Children.Count));
        var tile = (width - Gap * (columns - 1)) / columns;
        return (columns, Math.Min(tile, (Layout == ConnectorLayout.Grid ? 224 : 520) * scale));
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var width = double.IsFinite(availableSize.Width) ? Math.Max(0, availableSize.Width) : 1040;
        var (_, itemWidth) = Geometry(width);
        foreach (var child in Children) child.Measure(new Size(itemWidth, double.PositiveInfinity));
        return new Size(width, Place(width, false));
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        Place(finalSize.Width, true);
        return finalSize;
    }

    private double Place(double width, bool arrange)
    {
        var (columns, tile) = Geometry(width);
        double top = 0;
        for (var start = 0; start < Children.Count; start += columns)
        {
            if (start > 0 && Layout != ConnectorLayout.List) top += Gap;
            var end = Math.Min(start + columns, Children.Count);
            double height = 0;
            for (var i = start; i < end; i++) height = Math.Max(height, Children[i].DesiredSize.Height);
            if (arrange)
                for (var i = start; i < end; i++) Children[i].Arrange(new Rect((tile + Gap) * (i - start), top, tile, height));
            top += height;
        }
        return top;
    }
}
