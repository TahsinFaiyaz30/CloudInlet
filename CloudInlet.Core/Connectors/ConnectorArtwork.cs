using System.Buffers.Binary;

namespace CloudInlet.Core.Connectors;

public static class ConnectorArtwork
{
    public const int MaxBytes = 32 * 1024;

    public static bool IsSupported(ReadOnlySpan<byte> png)
    {
        ReadOnlySpan<byte> signature = [137, 80, 78, 71, 13, 10, 26, 10];
        if (png.Length is < 57 or > MaxBytes || !png.StartsWith(signature) ||
            BinaryPrimitives.ReadUInt32BigEndian(png[8..]) != 13 || !png[12..16].SequenceEqual("IHDR"u8) ||
            BinaryPrimitives.ReadUInt32BigEndian(png[16..]) is 0 or > 256 ||
            BinaryPrimitives.ReadUInt32BigEndian(png[20..]) is 0 or > 256) return false;

        var hasPixels = false;
        for (var offset = 33; offset <= png.Length - 12;)
        {
            var length = BinaryPrimitives.ReadUInt32BigEndian(png[offset..]);
            if (length > png.Length - offset - 12) return false;
            var type = png.Slice(offset + 4, 4);
            offset += 12 + (int)length;
            if (type.SequenceEqual("IEND"u8)) return hasPixels && length == 0 && offset == png.Length;
            if (type.SequenceEqual("acTL"u8) || type.SequenceEqual("IHDR"u8)) return false;
            if (type.SequenceEqual("IDAT"u8) && length > 0) hasPixels = true;
        }
        return false;
    }
}
