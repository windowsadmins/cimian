using System.Text;

namespace Cimian.CLI.Cimiimport.Services;

/// <summary>Reads the file list at the front of a cabinet, without unpacking anything.</summary>
internal static class CabinetReader
{
    /// <summary>
    /// The number of bytes the cabinet declares for the named file, the largest when the
    /// name is listed more than once. Null when it is not listed or this is not a cabinet.
    /// </summary>
    public static long? EntrySize(string cabinet, string name)
    {
        try
        {
            using var reader = new BinaryReader(File.OpenRead(cabinet));
            if (!reader.ReadBytes(4).AsSpan().SequenceEqual("MSCF"u8))
                return null;

            reader.BaseStream.Position = 16;
            var firstFile = reader.ReadUInt32();
            reader.BaseStream.Position = 28;
            var count = reader.ReadUInt16();
            reader.BaseStream.Position = firstFile;

            long? size = null;
            var bytes = new List<byte>();
            for (var i = 0; i < count; i++)
            {
                long length = reader.ReadUInt32();
                // Offset in the folder, folder index, date, time and attributes.
                reader.ReadBytes(12);

                bytes.Clear();
                byte next;
                while ((next = reader.ReadByte()) != 0)
                {
                    if (bytes.Count >= 256)
                        return null;
                    bytes.Add(next);
                }

                // A path in front of the name still counts, as expand.exe may match it.
                var entry = Encoding.UTF8.GetString(bytes.ToArray()).Split('\\', '/')[^1];
                if (entry.Equals(name, StringComparison.OrdinalIgnoreCase))
                    size = Math.Max(size ?? 0, length);
            }
            return size;
        }
        catch (EndOfStreamException)
        {
            return null;
        }
    }
}
