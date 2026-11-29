using CloudInlet.Core.Connectors;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;

namespace CloudInlet.Views;

internal static class ConnectorBranding
{
    internal static IconElement Icon(byte[]? png, double size)
    {
        if (png is not null && ConnectorArtwork.IsSupported(png))
        {
            try
            {
                using var bytes = new MemoryStream(png, writable: false);
                using var stream = bytes.AsRandomAccessStream();
                var bitmap = new BitmapImage();
                bitmap.SetSource(stream);
                if (bitmap.PixelWidth > 0)
                    return new ImageIcon { Source = bitmap, Width = size, Height = size };
            }
            catch (Exception e) when (e is ArgumentException or IOException or System.Runtime.InteropServices.COMException)
            {
                // A decoder failure leaves the connector's name and actions available.
            }
        }
        return FluentIcons.Create("apps", size);
    }

    internal static Grid WithIcon(FrameworkElement content, IconElement icon)
    {
        var row = new Grid { ColumnSpacing = 12 };
        row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        icon.VerticalAlignment = content.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(content, 1);
        row.Children.Add(icon);
        row.Children.Add(content);
        return row;
    }
}
