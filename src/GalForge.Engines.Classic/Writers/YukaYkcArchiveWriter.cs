namespace GalForge.Engines.Classic;

public sealed class YukaYkcArchiveWriter() : ArchiveWriterBase(
    "archive.yuka.ykc", "Yuka YKC", "Yuka", ".ykc")
{
    private const int HeaderSize = 24;
    private const int RecordSize = 20;

    protected override async ValueTask WriteArchiveAsync(
        IReadOnlyList<ArchiveWriteEntry> entries, Stream output, ArchiveWriteOptions options, WriteSession session)
    {
        long tableSize = checked((long)RecordSize * entries.Count);
        session.CheckIndex(tableSize);

        var encodedNames = new byte[entries.Count][];
        long nameTotal = 0;
        for (int i = 0; i < entries.Count; i++)
        {
            session.Token.ThrowIfCancellationRequested();
            byte[] name = LegacyArchivePath.Encode(entries[i].RelativePath, 32767);
            encodedNames[i] = name;
            nameTotal = checked(nameTotal + name.Length + 1);
            session.CheckIndex(checked(tableSize + nameTotal));
        }

        using var writer = new BinaryWriter(output, Sjis, leaveOpen: true);
        writer.Write(new byte[HeaderSize]);

        var dataRecords = new (uint Offset, uint Length)[entries.Count];
        for (int i = 0; i < entries.Count; i++)
        {
            session.Token.ThrowIfCancellationRequested();
            var entry = entries[i];
            long offset = output.Position;
            if (offset > uint.MaxValue || entry.Length > uint.MaxValue)
                throw new OverflowException($"YKC entry exceeds 32-bit range: {entry.RelativePath}");
            await session.CopyAsync(entry, output).ConfigureAwait(false);
            dataRecords[i] = ((uint)offset, (uint)entry.Length);
        }

        var nameRecords = new (uint Offset, uint Length)[entries.Count];
        for (int i = 0; i < entries.Count; i++)
        {
            session.Token.ThrowIfCancellationRequested();
            long nameOffset = output.Position;
            if (nameOffset > uint.MaxValue)
                throw new OverflowException("YKC name table exceeds 32-bit range.");
            byte[] name = encodedNames[i];
            await output.WriteAsync(name, session.Token).ConfigureAwait(false);
            output.WriteByte(0);
            nameRecords[i] = ((uint)nameOffset, checked((uint)(name.Length + 1)));
        }

        long tableStart = output.Position;
        if (tableStart > uint.MaxValue || tableSize > uint.MaxValue)
            throw new OverflowException("YKC index table exceeds 32-bit range.");

        for (int i = 0; i < entries.Count; i++)
        {
            writer.Write(nameRecords[i].Offset);
            writer.Write(nameRecords[i].Length);
            writer.Write(dataRecords[i].Offset);
            writer.Write(dataRecords[i].Length);
            writer.Write(0u);
        }

        long end = output.Position;
        output.Position = 0;
        writer.Write("YKC001\0\0"u8);
        writer.Write((uint)HeaderSize);
        writer.Write(0u);
        writer.Write((uint)tableStart);
        writer.Write((uint)tableSize);
        output.Position = end;
    }
}
