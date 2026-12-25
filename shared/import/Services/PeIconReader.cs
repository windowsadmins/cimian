using System.Buffers.Binary;
using System.Reflection.PortableExecutable;

namespace Cimian.CLI.Cimiimport.Services;

/// <summary>
/// Reads the icon of a Windows executable or DLL from its resource section. The file is
/// only parsed: it is never loaded into the process or run.
/// </summary>
internal static class PeIconReader
{
    private const int RtIcon = 3;
    private const int RtGroupIcon = 14;
    private const int MaxResourceBytes = 8 * 1024 * 1024;
    private const int MaxEntries = 4096;

    /// <summary>
    /// The largest image of the first icon group (the one Explorer shows), as a one-image
    /// .ico file, or null when the file has no icon.
    /// </summary>
    public static byte[]? ReadIcon(Stream stream)
    {
        using var pe = new PEReader(stream, PEStreamOptions.LeaveOpen);
        var header = pe.PEHeaders.PEHeader;
        if (header == null || header.ResourceTableDirectory.RelativeVirtualAddress == 0)
            return null;

        var rsrc = header.ResourceTableDirectory.RelativeVirtualAddress;

        var groupLeaf = FirstLeaf(stream, pe.PEHeaders, rsrc, RtGroupIcon, id: null);
        if (groupLeaf == null || groupLeaf.Length < 6)
            return null;

        int count = BinaryPrimitives.ReadUInt16LittleEndian(groupLeaf.AsSpan(4));
        byte[]? best = null;
        var bestRank = -1;
        for (var i = 0; i < count && 6 + (i + 1) * 14 <= groupLeaf.Length; i++)
        {
            var entry = groupLeaf.AsSpan(6 + i * 14, 14).ToArray();
            var width = entry[0] == 0 ? 256 : entry[0];
            var rank = width * 100 + BinaryPrimitives.ReadUInt16LittleEndian(entry.AsSpan(6));
            if (rank > bestRank)
            {
                bestRank = rank;
                best = entry;
            }
        }
        if (best == null)
            return null;

        var image = FirstLeaf(stream, pe.PEHeaders, rsrc, RtIcon, BinaryPrimitives.ReadUInt16LittleEndian(best.AsSpan(12)));
        if (image == null)
            return null;

        var ico = new byte[22 + image.Length];
        ico[2] = 1; // type: icon
        ico[4] = 1; // one image
        best.AsSpan(0, 8).CopyTo(ico.AsSpan(6));
        BinaryPrimitives.WriteInt32LittleEndian(ico.AsSpan(14), image.Length);
        BinaryPrimitives.WriteInt32LittleEndian(ico.AsSpan(18), 22);
        image.CopyTo(ico, 22);
        return ico;
    }

    // The resource tree has three levels: type, name or id, language.
    private static byte[]? FirstLeaf(Stream stream, PEHeaders headers, int rsrc, int type, int? id)
    {
        if (FindEntry(stream, headers, rsrc, 0, type) is not { IsDirectory: true } byType)
            return null;
        if (FindEntry(stream, headers, rsrc, byType.Offset, id) is not { IsDirectory: true } byName)
            return null;
        if (FindEntry(stream, headers, rsrc, byName.Offset, null) is not { IsDirectory: false } leaf)
            return null;

        var data = ReadAt(stream, headers, rsrc + (long)leaf.Offset, 16);
        if (data == null)
            return null;

        var size = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(4));
        return size is 0 or > MaxResourceBytes
            ? null
            : ReadAt(stream, headers, BinaryPrimitives.ReadUInt32LittleEndian(data), (int)size);
    }

    private static (bool IsDirectory, int Offset)? FindEntry(Stream stream, PEHeaders headers, int rsrc, int directory, int? id)
    {
        var head = ReadAt(stream, headers, rsrc + (long)directory, 16);
        if (head == null)
            return null;

        var count = BinaryPrimitives.ReadUInt16LittleEndian(head.AsSpan(12))
            + BinaryPrimitives.ReadUInt16LittleEndian(head.AsSpan(14));
        for (var i = 0; i < Math.Min(count, MaxEntries); i++)
        {
            var entry = ReadAt(stream, headers, rsrc + (long)directory + 16 + i * 8, 8);
            if (entry == null)
                return null;

            var name = BinaryPrimitives.ReadUInt32LittleEndian(entry);
            if (id != null && name != (uint)id)
                continue;

            var offset = BinaryPrimitives.ReadUInt32LittleEndian(entry.AsSpan(4));
            return ((offset & 0x80000000) != 0, (int)(offset & 0x7FFFFFFF));
        }
        return null;
    }

    private static byte[]? ReadAt(Stream stream, PEHeaders headers, long rva, int length)
    {
        foreach (var section in headers.SectionHeaders)
        {
            var delta = rva - section.VirtualAddress;
            if (delta < 0 || delta + length > section.SizeOfRawData)
                continue;

            var position = section.PointerToRawData + delta;
            if (position < 0 || position + length > stream.Length)
                return null;

            var buffer = new byte[length];
            stream.Position = position;
            stream.ReadExactly(buffer);
            return buffer;
        }
        return null;
    }
}
