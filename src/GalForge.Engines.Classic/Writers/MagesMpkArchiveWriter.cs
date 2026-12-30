using System.IO.Compression;

namespace GalForge.Engines.Classic;

public sealed class MagesMpkArchiveWriter() : ArchiveWriterBase(
    "archive.mages.mpk", "MAGES MPK", "MAGES / 5pb.", ".mpk", true)
{
    private const int HeaderSize = 64;
    private const int RecordSize = 256;
    private const int NameWidth = 224;

    protected override async ValueTask WriteArchiveAsync(
        IReadOnlyList<ArchiveWriteEntry> entries, Stream output, ArchiveWriteOptions options, WriteSession session)
    {
        long tableSize = checked((long)RecordSize * entries.Count);
        session.CheckIndex(tableSize);

        var encodedNames = new byte[entries.Count][];
        for (int i = 0; i < entries.Count; i++)
        {
            session.Token.ThrowIfCancellationRequested();
            encodedNames[i] = LegacyArchivePath.Encode(entries[i].RelativePath, NameWidth);
        }

        long dataStart = checked(HeaderSize + tableSize);
        output.SetLength(dataStart);
        output.Position = dataStart;

        var records = new (long Offset, long Packed, long Unpacked, bool Compressed)[entries.Count];
        for (int i = 0; i < entries.Count; i++)
        {
            session.Token.ThrowIfCancellationRequested();
            var entry = entries[i];
            long offset = output.Position;
            bool compress = options.Compress && entry.Length > 0 &&
                2 * entry.Length + entry.Length / 1000 + 64 <= session.Limits.MaxMemoryCacheBytes;
            if (compress)
            {
                await using var zlib = new ZLibStream(output, CompressionLevel.Optimal, leaveOpen: true);
                await session.CopyAsync(entry, zlib).ConfigureAwait(false);
            }
            else
            {
                await session.CopyAsync(entry, output).ConfigureAwait(false);
            }
            records[i] = (offset, output.Position - offset, entry.Length, compress);
        }

        long end = output.Position;
        output.Position = 0;
        using var writer = new BinaryWriter(output, Sjis, leaveOpen: true);
        writer.Write("MPK\0\0\0\x02\0"u8);
        writer.Write(checked((uint)entries.Count));
        writer.Write(new byte[HeaderSize - 12]);

        byte[] record = new byte[RecordSize];
        for (int i = 0; i < entries.Count; i++)
        {
            var r = records[i];
            Array.Clear(record);
            BinaryPrimitives.WriteUInt32LittleEndian(record.AsSpan(0, 4), r.Compressed ? 1u : 0u);
            BinaryPrimitives.WriteUInt32LittleEndian(record.AsSpan(4, 4), (uint)i);
            BinaryPrimitives.WriteInt64LittleEndian(record.AsSpan(8, 8), r.Offset);
            BinaryPrimitives.WriteInt64LittleEndian(record.AsSpan(16, 8), r.Packed);
            BinaryPrimitives.WriteInt64LittleEndian(record.AsSpan(24, 8), r.Unpacked);
            encodedNames[i].CopyTo(record, 32);
            writer.Write(record);
        }
        output.Position = end;
    }
}
