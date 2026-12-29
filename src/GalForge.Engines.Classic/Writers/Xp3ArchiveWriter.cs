using System.IO.Compression;

namespace GalForge.Engines.Classic;

public sealed class Xp3ArchiveWriter() : ArchiveWriterBase("archive.xp3", "Kirikiri XP3", "Kirikiri", ".xp3", true)
{
    protected override async ValueTask WriteArchiveAsync(
        IReadOnlyList<ArchiveWriteEntry> entries, Stream output, ArchiveWriteOptions options, WriteSession session)
    {
        using var writer = new BinaryWriter(output, Utf8, leaveOpen: true);
        writer.Write("XP3\r\n \n\x1a"u8);
        writer.Write(new byte[] { 0x8b, 0x67, 1 });
        writer.Write(23L);
        writer.Write(1);
        writer.Write((byte)0x80); // v2 empty continuation block
        writer.Write(0L);
        long pointer = output.Position;
        writer.Write(0L);

        var records = new List<(long Offset, long Packed, bool Compressed, uint Adler)>(entries.Count);
        long indexSize = 0;
        foreach (var entry in entries)
        {
            if (!Xp3ArchiveFormat.TryValidateRelativePath(entry.RelativePath, out _))
                throw new InvalidDataException($"Invalid XP3 path (maximum 512 characters): {entry.RelativePath}");
            if (entry.Length >= uint.MaxValue)
                throw new OverflowException($"XP3 file too large: {entry.RelativePath}");
            indexSize += 102 + Wide.GetByteCount(entry.RelativePath);
            session.CheckIndex(indexSize);
            if (indexSize > session.Limits.MaxMemoryCacheBytes)
                throw new OverflowException("XP3 index exceeds the reader's memory budget.");

            long offset = output.Position;
            var adler = new Adler32();
            // The reader holds both the packed segment and the decoded file in memory.
            bool compress = options.Compress && entry.Length > 0 &&
                2 * entry.Length + entry.Length / 1000 + 64 <= session.Limits.MaxMemoryCacheBytes;
            if (compress)
            {
                await using var zlib = new ZLibStream(output, CompressionLevel.Optimal, leaveOpen: true);
                await session.CopyAsync(entry, zlib, adler.Update);
            }
            else
            {
                await session.CopyAsync(entry, output, adler.Update);
            }
            records.Add((offset, output.Position - offset, compress, adler.Value));
        }

        long indexOffset = output.Position;
        output.Position = pointer;
        writer.Write(indexOffset);
        output.Position = indexOffset;
        writer.Write((byte)0);
        writer.Write(indexSize);
        for (int i = 0; i < entries.Count; i++)
        {
            session.Token.ThrowIfCancellationRequested();
            var entry = entries[i];
            var record = records[i];
            byte[] name = Wide.GetBytes(entry.RelativePath);
            writer.Write("File"u8);
            writer.Write(90L + name.Length);
            writer.Write("info"u8);
            writer.Write(22L + name.Length);
            writer.Write(0);
            writer.Write(entry.Length);
            writer.Write(record.Packed);
            writer.Write((ushort)entry.RelativePath.Length);
            writer.Write(name);
            writer.Write("segm"u8);
            writer.Write(28L);
            writer.Write(record.Compressed ? 1 : 0);
            writer.Write(record.Offset);
            writer.Write(entry.Length);
            writer.Write(record.Packed);
            writer.Write("adlr"u8);
            writer.Write(4L);
            writer.Write(record.Adler);
        }
    }

    private sealed class Adler32
    {
        private uint _a = 1, _b;
        public uint Value => (_b << 16) | _a;

        public ReadOnlyMemory<byte> Update(Memory<byte> buffer, long offset)
        {
            ReadOnlySpan<byte> remaining = buffer.Span;
            while (!remaining.IsEmpty)
            {
                int count = Math.Min(5552, remaining.Length); // largest safe block for uint sums
                foreach (byte b in remaining[..count])
                {
                    _a += b;
                    _b += _a;
                }
                _a %= 65521;
                _b %= 65521;
                remaining = remaining[count..];
            }
            return buffer;
        }
    }
}
