using System.Security.Cryptography;
using CloudInlet.Core.Connectors;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace CloudInlet.Windows;

internal static class ExplorerRootIcon
{
    private static readonly int[] Sizes = [16, 24, 32, 48, 64, 128, 256];

    internal static async Task<string> CreateAsync(string cache, string productImage, byte[]? connectorLogo, CancellationToken ct)
    {
        var product = await File.ReadAllBytesAsync(productImage, ct);
        var badge = connectorLogo is not null && ConnectorArtwork.IsSupported(connectorLogo) ? connectorLogo : [];
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        // Explorer caches icons by path, so a layout revision needs a new key even with the same source images.
        hash.AppendData("CloudInlet Explorer artwork v2"u8);
        hash.AppendData(product);
        hash.AppendData(badge);
        Directory.CreateDirectory(cache);
        var path = Path.Combine(cache, "CloudInlet-1-" + Convert.ToHexString(hash.GetHashAndReset()) + ".ico");
        if (File.Exists(path)) return path;

        var frames = new List<byte[]>(Sizes.Length);
        foreach (var size in Sizes)
        {
            ct.ThrowIfCancellationRequested();
            var pixels = await DecodeAsync(product, size, size);
            if (badge.Length > 0)
            {
                // List and Details views need proportionally more pixels for the connector mark to stay recognizable.
                int box = (int)Math.Ceiling(size * (size <= 32 ? 0.625 : 0.54));
                int width = (int)System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(badge.AsSpan(16));
                int height = (int)System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(badge.AsSpan(20));
                var fit = (box - 2.0) / Math.Max(width, height);
                width = Math.Max(1, (int)Math.Round(width * fit));
                height = Math.Max(1, (int)Math.Round(height * fit));
                var logo = await DecodeAsync(badge, width, height);
                // The white disc keeps connector artwork legible over the CloudInlet tile in either Explorer theme.
                for (var y = 0; y < box; y++)
                for (var x = 0; x < box; x++)
                {
                    var dx = x + 0.5 - box / 2.0;
                    var dy = y + 0.5 - box / 2.0;
                    var cover = Math.Clamp(box / 2.0 + 0.5 - Math.Sqrt(dx * dx + dy * dy), 0, 1);
                    if (cover <= 0) continue;
                    var index = ((size - box + y) * size + size - box + x) * 4;
                    var lx = x - (box - width) / 2;
                    var ly = y - (box - height) / 2;
                    var inside = lx >= 0 && lx < width && ly >= 0 && ly < height;
                    var source = inside ? (ly * width + lx) * 4 : 0;
                    var alpha = inside ? logo[source + 3] / 255.0 : 0;
                    var background = pixels[index + 3] / 255.0 * (1 - cover);
                    var opacity = cover + background;
                    for (int c = 0; c < 3; c++)
                    {
                        var color = inside ? logo[source + c] * alpha + 255 * (1 - alpha) : 255;
                        pixels[index + c] = (byte)Math.Round((color * cover + pixels[index + c] * background) / opacity);
                    }
                    pixels[index + 3] = (byte)Math.Round(255 * opacity);
                }
            }
            using var stream = new InMemoryRandomAccessStream();
            var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream);
            encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Straight, (uint)size, (uint)size, 96, 96, pixels);
            await encoder.FlushAsync();
            stream.Seek(0);
            using var frame = new MemoryStream();
            await stream.AsStreamForRead().CopyToAsync(frame, ct);
            frames.Add(frame.ToArray());
        }
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var writer = new BinaryWriter(File.Open(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None)))
            {
                writer.Write((ushort)0); writer.Write((ushort)1); writer.Write((ushort)Sizes.Length);
                var offset = 6 + 16 * Sizes.Length;
                for (var i = 0; i < Sizes.Length; i++)
                {
                    writer.Write((byte)(Sizes[i] % 256)); writer.Write((byte)(Sizes[i] % 256));
                    writer.Write((ushort)0); writer.Write((ushort)1); writer.Write((ushort)32);
                    writer.Write(frames[i].Length); writer.Write(offset);
                    offset += frames[i].Length;
                }
                foreach (var frame in frames) writer.Write(frame);
            }
            try { File.Move(temporary, path); }
            catch (IOException) when (File.Exists(path)) { /* Another profile finished the same immutable icon. */ }
            return path;
        }
        finally { File.Delete(temporary); }
    }

    private static async Task<byte[]> DecodeAsync(byte[] png, int width, int height)
    {
        using var memory = new MemoryStream(png, writable: false);
        using var input = memory.AsRandomAccessStream();
        var decoder = await BitmapDecoder.CreateAsync(BitmapDecoder.PngDecoderId, input);
        var transform = new BitmapTransform { ScaledWidth = (uint)width, ScaledHeight = (uint)height, InterpolationMode = BitmapInterpolationMode.Fant };
        return (await decoder.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Straight, transform,
            ExifOrientationMode.IgnoreExifOrientation, ColorManagementMode.DoNotColorManage)).DetachPixelData();
    }
}
