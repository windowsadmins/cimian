using System.Buffers.Binary;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO.Compression;
using System.Text;

namespace Cimian.Tests.Iconimporter;

/// <summary>Small installers built in memory, so no binary fixtures are checked in.</summary>
internal static class IconFixtures
{
    public static byte[] Png(int side, Color color)
    {
        using var bitmap = new Bitmap(side, side);
        using (var graphics = Graphics.FromImage(bitmap))
            graphics.Clear(color);
        using var stream = new MemoryStream();
        bitmap.Save(stream, ImageFormat.Png);
        return stream.ToArray();
    }

    /// <summary>A one-image .ico holding a PNG.</summary>
    public static byte[] Ico(int side, Color color)
    {
        var png = Png(side, color);
        var ico = new byte[22 + png.Length];
        ico[2] = 1;
        ico[4] = 1;
        ico[6] = ico[7] = (byte)(side >= 256 ? 0 : side);
        U16(ico, 12, 32);
        U32(ico, 14, (uint)png.Length);
        U32(ico, 18, 22);
        png.CopyTo(ico, 22);
        return ico;
    }

    /// <summary>A minimal PE file whose resource section holds one icon.</summary>
    public static byte[] Exe(int side, Color color)
    {
        const int rva = 0x1000;
        const int raw = 0x200;
        var png = Png(side, color);

        // Three directory levels for each of RT_ICON (3) and RT_GROUP_ICON (14).
        var rsrc = new byte[Align(0x100 + png.Length, 0x200)];
        Directory(rsrc, 0x00, (3, 0x20, true), (14, 0x38, true));
        Directory(rsrc, 0x20, (1, 0x50, true));
        Directory(rsrc, 0x38, (1, 0x68, true));
        Directory(rsrc, 0x50, (1033, 0x80, false));
        Directory(rsrc, 0x68, (1033, 0x90, false));
        U32(rsrc, 0x80, rva + 0x100);
        U32(rsrc, 0x84, (uint)png.Length);
        U32(rsrc, 0x90, rva + 0xA0);
        U32(rsrc, 0x94, 20);
        U16(rsrc, 0xA2, 1);
        U16(rsrc, 0xA4, 1);
        rsrc[0xA6] = rsrc[0xA7] = (byte)(side >= 256 ? 0 : side);
        U16(rsrc, 0xAC, 32);
        U32(rsrc, 0xAE, (uint)png.Length);
        U16(rsrc, 0xB2, 1);
        png.CopyTo(rsrc, 0x100);

        var file = new byte[raw + rsrc.Length];
        file[0] = (byte)'M';
        file[1] = (byte)'Z';
        U32(file, 0x3C, 0x40);
        "PE\0\0"u8.CopyTo(file.AsSpan(0x40));
        U16(file, 0x44, 0x8664);
        U16(file, 0x46, 1);
        U16(file, 0x54, 240);
        U16(file, 0x56, 0x22);
        const int optional = 0x58;
        U16(file, optional, 0x20B);
        U32(file, optional + 32, 0x1000);
        U32(file, optional + 36, 0x200);
        U32(file, optional + 56, (uint)(rva + Align(rsrc.Length, 0x1000)));
        U32(file, optional + 60, raw);
        U32(file, optional + 108, 16);
        U32(file, optional + 128, rva);
        U32(file, optional + 132, (uint)rsrc.Length);
        const int section = optional + 240;
        ".rsrc"u8.CopyTo(file.AsSpan(section));
        U32(file, section + 8, (uint)rsrc.Length);
        U32(file, section + 12, rva);
        U32(file, section + 16, (uint)rsrc.Length);
        U32(file, section + 20, raw);
        U32(file, section + 36, 0x40000040);
        rsrc.CopyTo(file, raw);
        return file;
    }

    public static void Zip(string path, params (string Name, byte[] Data)[] entries)
    {
        using var archive = ZipFile.Open(path, ZipArchiveMode.Create);
        foreach (var (name, data) in entries)
        {
            using var stream = archive.CreateEntry(name).Open();
            stream.Write(data);
        }
    }

    public static byte[] Text(string text) => Encoding.UTF8.GetBytes(text);

    private static void Directory(byte[] buffer, int at, params (int Id, int Offset, bool IsDirectory)[] entries)
    {
        U16(buffer, at + 14, (ushort)entries.Length);
        for (var i = 0; i < entries.Length; i++)
        {
            U32(buffer, at + 16 + i * 8, (uint)entries[i].Id);
            U32(buffer, at + 20 + i * 8, (uint)entries[i].Offset | (entries[i].IsDirectory ? 0x80000000u : 0));
        }
    }

    private static int Align(int value, int to) => (value + to - 1) / to * to;
    private static void U16(byte[] b, int at, ushort v) => BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(at), v);
    private static void U32(byte[] b, int at, uint v) => BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(at), v);
}
