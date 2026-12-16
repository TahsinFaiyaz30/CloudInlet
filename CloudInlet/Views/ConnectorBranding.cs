using System.Runtime.CompilerServices;
using System.Runtime.InteropServices.WindowsRuntime;
using CloudInlet.Connectors;
using CloudInlet.Core.Connectors;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace CloudInlet.Views;

internal static class ConnectorBranding
{
    // Lead with the features that distinguish one connector from another.
    private static readonly (ConnectorCapabilities Capability, string Label)[] Capabilities =
    [
        (ConnectorCapabilities.FolderBackup, "Folder backup"), (ConnectorCapabilities.WindowsSync, "Files On-Demand"),
        (ConnectorCapabilities.ServerCopy, "Server-side copy"), (ConnectorCapabilities.WebOrganize, "Organize files on the web"),
        (ConnectorCapabilities.WebConditionalEdit, "Edit files on the web"), (ConnectorCapabilities.WebReadGrant, "Web access"),
        (ConnectorCapabilities.HierarchicalFolders, "Folder hierarchy"), (ConnectorCapabilities.ResumableUpload, "Resume uploads"),
        (ConnectorCapabilities.Browse, "Browse folders"), (ConnectorCapabilities.Read, "Download"), (ConnectorCapabilities.Write, "Upload"),
        (ConnectorCapabilities.DeleteExactVersion, "Delete specific versions"), (ConnectorCapabilities.Verify, "Verify transfers"),
        (ConnectorCapabilities.ObjectKeys, "Object keys"), (ConnectorCapabilities.Checksums, "Checksums"),
        (ConnectorCapabilities.AccountSetup, "Connect accounts"), (ConnectorCapabilities.Purge, "Permanently delete reviewed files")
    ];

    internal static string Features(ConnectorManifest manifest, int count = int.MaxValue) =>
        string.Join(" · ", Capabilities.Where(c => manifest.Capabilities.HasFlag(c.Capability)).Take(count).Select(c => c.Label));

    internal static string Summary(ConnectorManifest manifest) => manifest.Kind == "component" ? "Shared component" :
        Features(manifest, 3) is { Length: > 0 } features ? features : "Cloud storage connector";

    private sealed record Palette(byte R, byte G, byte B);
    private static readonly ConditionalWeakTable<byte[], Palette> ColorsByLogo = new();
    private static readonly Palette DefaultPalette = new(19, 142, 188);

    private static Palette Sample(byte[] png)
    {
        if (!ConnectorArtwork.IsSupported(png)) return DefaultPalette;
        try
        {
            using var source = new MemoryStream(png, writable: false);
            using var stream = source.AsRandomAccessStream();
            var bitmap = new WriteableBitmap(1, 1);
            bitmap.SetSource(stream);
            using var data = bitmap.PixelBuffer.AsStream();
            var pixels = new byte[checked(bitmap.PixelWidth * bitmap.PixelHeight * 4)];
            data.ReadExactly(pixels);
            long red = 0, green = 0, blue = 0, weight = 0;
            for (var i = 0; i < pixels.Length; i += 4)
            {
                if (pixels[i + 3] < 210) continue;
                int b = pixels[i], g = pixels[i + 1], r = pixels[i + 2];
                var saturation = Math.Max(r, Math.Max(g, b)) - Math.Min(r, Math.Min(g, b));
                if (saturation < 32) continue;
                red += r * saturation;
                green += g * saturation;
                blue += b * saturation;
                weight += saturation;
            }
            return weight == 0 ? DefaultPalette : new((byte)(red / weight), (byte)(green / weight), (byte)(blue / weight));
        }
        catch (Exception e) when (e is ArgumentException or IOException or System.Runtime.InteropServices.COMException)
        { return DefaultPalette; }
    }

    internal static Brush? IconBackground(byte[]? logo)
    {
        if (logo is null || new global::Windows.UI.ViewManagement.AccessibilitySettings().HighContrast) return null;
        var c = ColorsByLogo.GetValue(logo, Sample);
        var light = .2126 * c.R + .7152 * c.G + .0722 * c.B;
        return new SolidColorBrush(light > 180 ? Color.FromArgb(210, 28, 37, 49) : Color.FromArgb(238, 255, 255, 255));
    }

    internal static Brush? Tint(byte[]? logo, bool full = false)
    {
        if (new global::Windows.UI.ViewManagement.AccessibilitySettings().HighContrast) return null;
        var c = logo is null ? DefaultPalette : ColorsByLogo.GetValue(logo, Sample);
        Color Tone(byte alpha) => Color.FromArgb(alpha, c.R, c.G, c.B);
        var brush = new LinearGradientBrush { StartPoint = new(0, 0), EndPoint = full ? new(1, 1) : new(1, .2) };
        brush.GradientStops.Add(new() { Color = Tone(full ? (byte)38 : (byte)68), Offset = 0 });
        brush.GradientStops.Add(new() { Color = Tone(full ? (byte)94 : (byte)14), Offset = full ? .86 : .49 });
        brush.GradientStops.Add(new() { Color = Tone(full ? (byte)98 : (byte)2), Offset = 1 });
        return brush;
    }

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
