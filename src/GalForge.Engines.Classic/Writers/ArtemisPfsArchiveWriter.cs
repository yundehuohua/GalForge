using System.Security.Cryptography;

namespace GalForge.Engines.Classic;

public sealed class ArtemisPfsArchiveWriter() : ArchiveWriterBase(
    "archive.artemis.pfs", "Artemis PFS", "Artemis", ".pfs", false, "v8", "v6")
{
    protected override async ValueTask WriteArchiveAsync(
        IReadOnlyList<ArchiveWriteEntry> entries, Stream output, ArchiveWriteOptions options, WriteSession session)
    {
        bool v6 = string.Equals(options.Variant, "v6", StringComparison.OrdinalIgnoreCase);
        long size = 4;
        foreach (var entry in entries)
        {
            if (!v6 && entry.Length > Math.Min(session.Limits.MaxMemoryCacheBytes, Array.MaxLength))
                throw new OverflowException($"PFS v8 reader memory limit exceeded for {entry.RelativePath}. Use v6 for large files.");
            int length = Utf8.GetByteCount(entry.RelativePath);
            if (length > 32768) throw new InvalidDataException($"PFS path too long: {entry.RelativePath}");
            size += 16 + length;
            session.CheckIndex(size);
        }

        using var index = new MemoryStream((int)size);
        using var writer = new BinaryWriter(index, Utf8, leaveOpen: true);
        writer.Write(entries.Count);
        long offset = 7 + size;
        foreach (var entry in entries)
        {
            session.Token.ThrowIfCancellationRequested();
            byte[] name = Utf8.GetBytes(entry.RelativePath);
            writer.Write(name.Length);
            writer.Write(name);
            writer.Write(0);
            writer.Write(checked((uint)offset));
            writer.Write(checked((uint)entry.Length));
            offset += entry.Length;
        }

        using var header = new BinaryWriter(output, Utf8, leaveOpen: true);
        header.Write(v6 ? "pf6"u8 : "pf8"u8);
        header.Write((int)size);
        var table = index.GetBuffer().AsMemory(0, (int)index.Length);
        await output.WriteAsync(table, session.Token);
        byte[] mask = v6 ? [] : SHA1.HashData(table.Span);
        foreach (var entry in entries)
            await session.CopyAsync(entry, output, v6 ? null : ApplyMask);

        ReadOnlyMemory<byte> ApplyMask(Memory<byte> chunk, long position)
        {
            var bytes = chunk.Span;
            int j = (int)(position % mask.Length);
            for (int i = 0; i < bytes.Length; i++)
            {
                bytes[i] ^= mask[j];
                if (++j == mask.Length) j = 0;
            }
            return chunk;
        }
    }
}
