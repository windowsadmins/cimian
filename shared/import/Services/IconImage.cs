using System.Buffers.Binary;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.Versioning;

namespace Cimian.CLI.Cimiimport.Services;

/// <summary>
/// Turns image bytes taken from an installer into a PNG no larger than
/// <see cref="MaxOutputSide"/>. The size is checked from the header before anything is
/// decoded, and only PNG, JPEG, GIF, BMP and ICO reach the decoder.
/// </summary>
[SupportedOSPlatform("windows")]
internal static class IconImage
{
    public const int MaxOutputSide = 256;
    public const int MaxInputSide = 4096;
    public const int MaxInputBytes = 16 * 1024 * 1024;

    private static ReadOnlySpan<byte> PngSignature => [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    /// <summary>The image as PNG bytes, or null when it is not a usable image.</summary>
    public static byte[]? ToPng(byte[] data)
    {
        if (data.Length < 8 || data.Length > MaxInputBytes)
            return null;

        try
        {
            if (data.AsSpan(0, 4).SequenceEqual<byte>([0, 0, 1, 0]))
                return FromIco(data);

            var known = data.AsSpan().StartsWith(PngSignature)
                || data.AsSpan(0, 3).SequenceEqual<byte>([0xFF, 0xD8, 0xFF])
                || data.AsSpan(0, 3).SequenceEqual("GIF"u8)
                || data.AsSpan(0, 2).SequenceEqual("BM"u8);
            if (!known || !HasSafePngSize(data))
                return null;

            using var stream = new MemoryStream(data);
            // validateImageData: false reads the header without decoding the pixels.
            using var image = Image.FromStream(stream, useEmbeddedColorManagement: false, validateImageData: false);
            return IsSafeSize(image.Width, image.Height) ? Render(image) : null;
        }
        catch (Exception ex) when (ex is ArgumentException or System.Runtime.InteropServices.ExternalException or OutOfMemoryException)
        {
            // GDI+ reports a damaged image with any of these.
            return null;
        }
    }

    private static bool IsSafeSize(long width, long height) =>
        width is > 0 and <= MaxInputSide && height is > 0 and <= MaxInputSide;

    private static bool HasSafePngSize(ReadOnlySpan<byte> data) =>
        !data.StartsWith(PngSignature)
        || (data.Length >= 24 && IsSafeSize(
            BinaryPrimitives.ReadUInt32BigEndian(data[16..]),
            BinaryPrimitives.ReadUInt32BigEndian(data[20..])));

    private static byte[]? FromIco(byte[] data)
    {
        int count = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(4));
        var bestRank = -1;
        int bestEntry = 0, bestOffset = 0, bestLength = 0;
        for (var i = 0; i < count && 6 + (i + 1) * 16 <= data.Length; i++)
        {
            var at = 6 + i * 16;
            var width = data[at] == 0 ? 256 : data[at];
            var rank = width * 100 + BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(at + 6));
            long length = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(at + 8));
            long offset = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(at + 12));
            if (rank > bestRank && length >= 40 && offset + length <= data.Length)
            {
                bestRank = rank;
                bestEntry = at;
                bestOffset = (int)offset;
                bestLength = (int)length;
            }
        }
        if (bestRank < 0)
            return null;

        var image = data.AsSpan(bestOffset, bestLength);
        if (image.StartsWith(PngSignature))
            return ToPng(image.ToArray());

        // A bitmap entry: its height counts the pixel rows twice (image and mask).
        if (!IsSafeSize(BinaryPrimitives.ReadInt32LittleEndian(image[4..]), BinaryPrimitives.ReadInt32LittleEndian(image[8..]) / 2))
            return null;

        var single = new byte[22 + bestLength];
        single[2] = 1;
        single[4] = 1;
        data.AsSpan(bestEntry, 8).CopyTo(single.AsSpan(6));
        BinaryPrimitives.WriteInt32LittleEndian(single.AsSpan(14), bestLength);
        BinaryPrimitives.WriteInt32LittleEndian(single.AsSpan(18), 22);
        image.CopyTo(single.AsSpan(22));

        using var stream = new MemoryStream(single);
        var side = single[6] == 0 ? 256 : single[6];
        using var icon = new Icon(stream, side, side);
        using var bitmap = icon.ToBitmap();
        return Render(bitmap);
    }

    private static byte[] Render(Image image)
    {
        var scale = Math.Min(1d, (double)MaxOutputSide / Math.Max(image.Width, image.Height));
        using var canvas = new Bitmap(
            Math.Max(1, (int)Math.Round(image.Width * scale)),
            Math.Max(1, (int)Math.Round(image.Height * scale)),
            PixelFormat.Format32bppArgb);
        using (var graphics = Graphics.FromImage(canvas))
        {
            graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
            graphics.PixelOffsetMode = PixelOffsetMode.HighQuality;
            graphics.DrawImage(image, 0, 0, canvas.Width, canvas.Height);
        }

        using var output = new MemoryStream();
        canvas.Save(output, ImageFormat.Png);
        return output.ToArray();
    }
}
