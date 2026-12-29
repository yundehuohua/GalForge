namespace GalForge.Engines.Classic;

public sealed class AdvHdArcArchiveWriter() : ArchiveWriterBase(
    "archive.advhd.arc", "WillPlus ARC", "AdvHD / WillPlus", ".arc")
{
    public override IReadOnlyList<string> SupportedExtensions { get; } = [".arc", ".ar2"];

    protected override async ValueTask WriteArchiveAsync(
        IReadOnlyList<ArchiveWriteEntry> entries, Stream output, ArchiveWriteOptions options, WriteSession session)
    {
        bool model = Path.GetFileName(Destination(output, options)).Contains("Model", StringComparison.Ordinal);
        var ordered = entries.OrderBy(e => Path.GetExtension(e.RelativePath), StringComparer.OrdinalIgnoreCase).ToArray();
        using var writer = new BinaryWriter(output, Wide, leaveOpen: true);
        writer.Write(entries.Count);
        writer.Write(0);
        long offset = 0;
        foreach (var entry in ordered)
        {
            long size = !model && IsPsp(entry) ? checked(4 + entry.Length + (entry.Length + 7) / 8) : entry.Length;
            if (!model && (IsPsp(entry) || IsScript(entry)) &&
                size > Math.Min(session.Limits.MaxMemoryCacheBytes, Array.MaxLength))
                throw new OverflowException($"AdvHD reader memory limit exceeded for {entry.RelativePath}.");
            writer.Write(checked((uint)size));
            writer.Write(checked((uint)offset));
            writer.Write(Wide.GetBytes(entry.RelativePath));
            writer.Write((ushort)0);
            session.CheckIndex(output.Position - 8);
            offset += size;
        }
        long data = output.Position;
        output.Position = 4;
        writer.Write((int)(data - 8));
        output.Position = data;

        byte[]? literals = null;
        foreach (var entry in ordered)
        {
            if (!model && IsPsp(entry))
            {
                writer.Write(checked((int)entry.Length));
                await session.CopyAsync(entry, output, EncodeLiterals);
            }
            else if (!model && IsScript(entry))
            {
                await session.CopyAsync(entry, output, Rotate);
            }
            else
            {
                await session.CopyAsync(entry, output);
            }
        }

        // Pulltop PSP requires a control byte for each group of up to eight literal bytes.
        ReadOnlyMemory<byte> EncodeLiterals(Memory<byte> chunk, long position)
        {
            int required = chunk.Length + (chunk.Length + 7) / 8;
            if (literals is null || literals.Length < required) literals = new byte[required];
            int dest = 0;
            for (int i = 0; i < chunk.Length; i += 8)
            {
                literals[dest++] = 0xff;
                int n = Math.Min(8, chunk.Length - i);
                chunk.Span.Slice(i, n).CopyTo(literals.AsSpan(dest));
                dest += n;
            }
            return literals.AsMemory(0, dest);
        }
    }

    private static bool IsPsp(ArchiveWriteEntry entry) =>
        entry.RelativePath.EndsWith(".psp", StringComparison.OrdinalIgnoreCase);

    private static bool IsScript(ArchiveWriteEntry entry) =>
        entry.RelativePath.EndsWith(".ws2", StringComparison.OrdinalIgnoreCase) ||
        entry.RelativePath.EndsWith(".json", StringComparison.OrdinalIgnoreCase);

    private static ReadOnlyMemory<byte> Rotate(Memory<byte> chunk, long position)
    {
        foreach (ref byte b in chunk.Span) b = (byte)((b << 2) | (b >> 6));
        return chunk;
    }
}
