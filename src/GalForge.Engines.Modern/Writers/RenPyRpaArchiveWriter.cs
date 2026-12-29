using System.IO.Compression;
using System.Text;
using GalForge.Core.Archives;
using GalForge.Infrastructure.IO;

namespace GalForge.Engines.Modern;

public sealed class RenPyRpaArchiveWriter() : ArchiveWriterBase(
    "archive.renpy.rpa", "Ren'Py RPA 3.0", "Ren'Py", ".rpa")
{
    protected override async ValueTask WriteArchiveAsync(
        IReadOnlyList<ArchiveWriteEntry> entries, Stream output, ArchiveWriteOptions options, WriteSession session)
    {
        const int headerSize = 34;
        long indexOffset = checked(headerSize + entries.Sum(e => e.Length));
        output.Write(Encoding.ASCII.GetBytes($"RPA-3.0 {indexOffset:x16} 00000000\n"));
        foreach (var entry in entries)
            await session.CopyAsync(entry, output);

        // Protocol 2 dictionary {unicode_path: [(offset, length, empty_prefix)]}.
        // The zero header key leaves both integer fields unchanged.
        using (var compressed = new ZLibStream(output, CompressionLevel.Optimal, leaveOpen: true))
        using (var pickle = new BinaryWriter(compressed, Encoding.UTF8, leaveOpen: true))
        {
            pickle.Write(new byte[] { 0x80, 2, (byte)'}' });
            long offset = headerSize, indexBytes = 4; // PROTO, EMPTY_DICT, STOP
            foreach (var entry in entries)
            {
                byte[] name = Encoding.UTF8.GetBytes(entry.RelativePath);
                indexBytes += 31 + name.Length;
                session.CheckIndex(indexBytes);
                pickle.Write((byte)'X'); // BINUNICODE
                pickle.Write(name.Length);
                pickle.Write(name);
                pickle.Write((byte)']'); // EMPTY_LIST
                WriteInteger(pickle, offset);
                WriteInteger(pickle, entry.Length);
                pickle.Write((byte)'U'); // SHORT_BINSTRING
                pickle.Write((byte)0);
                pickle.Write((byte)0x87); // TUPLE3
                pickle.Write("as"u8); // APPEND, SETITEM
                offset += entry.Length;
            }
            pickle.Write((byte)'.');
        }
        session.CheckIndex(output.Position - indexOffset);
    }

    private static void WriteInteger(BinaryWriter writer, long value)
    {
        writer.Write((byte)0x8a); // LONG1, little-endian signed integer
        writer.Write((byte)8);
        writer.Write(value);
    }
}
