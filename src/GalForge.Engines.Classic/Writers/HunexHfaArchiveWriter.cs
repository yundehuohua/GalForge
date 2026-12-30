namespace GalForge.Engines.Classic;

public sealed class HunexHfaArchiveWriter() : ArchiveWriterBase(
    "archive.hunex.hfa", "HuneX HFA", "HuneX", ".hfa")
{
    private const int RecordSize = 128;
    private const int NameWidth = 96;

    protected override async ValueTask WriteArchiveAsync(
        IReadOnlyList<ArchiveWriteEntry> entries, Stream output, ArchiveWriteOptions options, WriteSession session)
    {
        long tableSize = checked((long)RecordSize * entries.Count);
        session.CheckIndex(tableSize);

        using var writer = new BinaryWriter(output, Sjis, leaveOpen: true);
        writer.Write("HUNEXGGEFA10"u8);
        writer.Write(checked((uint)entries.Count));

        byte[] record = new byte[RecordSize];
        long relOffset = 0;
        foreach (var entry in entries)
        {
            session.Token.ThrowIfCancellationRequested();
            byte[] name = LegacyArchivePath.Encode(entry.RelativePath, NameWidth);
            if (relOffset > uint.MaxValue || entry.Length > uint.MaxValue)
                throw new OverflowException($"HuneX HFA entry exceeds 32-bit range: {entry.RelativePath}");
            Array.Clear(record);
            name.CopyTo(record, 0);
            BinaryPrimitives.WriteUInt32LittleEndian(record.AsSpan(96, 4), (uint)relOffset);
            BinaryPrimitives.WriteUInt32LittleEndian(record.AsSpan(100, 4), (uint)entry.Length);
            writer.Write(record);
            relOffset += entry.Length;
        }

        foreach (var entry in entries)
            await session.CopyAsync(entry, output).ConfigureAwait(false);
    }
}
