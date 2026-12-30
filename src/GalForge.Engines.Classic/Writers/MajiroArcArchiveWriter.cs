namespace GalForge.Engines.Classic;

public sealed class MajiroArcArchiveWriter() : ArchiveWriterBase(
    "archive.majiro.arc", "Majiro ARC", "Majiro", ".arc", false, "v2", "v3", "v1")
{
    private static readonly ulong[] Crc64Table = MakeCrc64Table();

    protected override async ValueTask WriteArchiveAsync(
        IReadOnlyList<ArchiveWriteEntry> entries, Stream output, ArchiveWriteOptions options, WriteSession session)
    {
        int version = options.Variant?.ToLowerInvariant() switch
        {
            "v1" => 1,
            "v3" => 3,
            _ => 2
        };
        int stride = 4 * (version + 1);
        int tableEntries = checked(entries.Count + (version == 1 ? 1 : 0));
        long tableSize = (long)tableEntries * stride;
        session.CheckIndex(tableSize);

        var encodedNames = new byte[entries.Count][];
        using var nameStream = new MemoryStream();
        for (int i = 0; i < entries.Count; i++)
        {
            session.Token.ThrowIfCancellationRequested();
            byte[] name = LegacyArchivePath.Encode(entries[i].RelativePath, 32768);
            encodedNames[i] = name;
            nameStream.Write(name);
            nameStream.WriteByte(0);
            session.CheckIndex(checked(tableSize + nameStream.Length));
        }

        byte[] nameBytes = nameStream.ToArray();
        long namesOffset = checked(28L + tableSize);
        long dataOffset = checked(namesOffset + nameBytes.Length);
        if (namesOffset > uint.MaxValue || dataOffset > uint.MaxValue)
            throw new OverflowException("Majiro ARC header offset exceeds 32-bit range.");

        using var writer = new BinaryWriter(output, Sjis, leaveOpen: true);
        writer.Write(Encoding.ASCII.GetBytes($"MajiroArcV{version}.000\0"));
        writer.Write(checked((uint)entries.Count));
        writer.Write((uint)namesOffset);
        writer.Write((uint)dataOffset);

        long currentOffset = dataOffset;
        for (int i = 0; i < entries.Count; i++)
        {
            session.Token.ThrowIfCancellationRequested();
            var entry = entries[i];
            byte[] name = encodedNames[i];
            if (currentOffset > uint.MaxValue || entry.Length > uint.MaxValue)
                throw new OverflowException($"Majiro ARC entry exceeds 32-bit range: {entry.RelativePath}");

            if (version == 3)
            {
                writer.Write(ComputeCrc64(name));
                writer.Write((uint)currentOffset);
                writer.Write((uint)entry.Length);
            }
            else if (version == 2)
            {
                writer.Write(Wave2.Crc32(name));
                writer.Write((uint)currentOffset);
                writer.Write((uint)entry.Length);
            }
            else
            {
                writer.Write(Wave2.Crc32(name));
                writer.Write((uint)currentOffset);
            }
            currentOffset += entry.Length;
        }

        if (version == 1)
        {
            if (currentOffset > uint.MaxValue)
                throw new OverflowException("Majiro ARC v1 archive exceeds 32-bit range.");
            writer.Write(0u);
            writer.Write((uint)currentOffset);
        }

        await output.WriteAsync(nameBytes, session.Token).ConfigureAwait(false);
        foreach (var entry in entries)
            await session.CopyAsync(entry, output).ConfigureAwait(false);
    }

    private static ulong[] MakeCrc64Table()
    {
        var table = new ulong[256];
        const ulong polynomial = 0xC96C5795D7870F42UL;
        for (ulong i = 0; i < 256; i++)
        {
            ulong c = i;
            for (int j = 0; j < 8; j++)
                c = (c & 1) != 0 ? polynomial ^ (c >> 1) : c >> 1;
            table[i] = c;
        }
        return table;
    }

    private static ulong ComputeCrc64(ReadOnlySpan<byte> data)
    {
        ulong crc = ulong.MaxValue;
        foreach (byte b in data)
            crc = Crc64Table[(crc ^ b) & 0xFF] ^ (crc >> 8);
        return ~crc;
    }
}
