using System.Globalization;

namespace GalForge.Engines.Classic;

public sealed class EscudeArcArchiveWriter() : ArchiveWriterBase(
    "archive.escude.bin", "Escu:de ESC-ARC", "Escu:de", ".bin", false, "v2", "v1")
{
    private const uint DefaultSeed = 0x12345678u;

    public override bool SupportsEncryption => true;
    public override IReadOnlyList<string> EncryptionKeyNames { get; } = ["escude_seed"];

    protected override async ValueTask WriteArchiveAsync(
        IReadOnlyList<ArchiveWriteEntry> entries, Stream output, ArchiveWriteOptions options, WriteSession session)
    {
        bool v1 = string.Equals(options.Variant, "v1", StringComparison.OrdinalIgnoreCase);
        uint seed = DefaultSeed;
        string? rawSeed = session.TryGetKey("escude_seed", options);
        if (rawSeed is not null)
        {
            if (rawSeed.StartsWith("0x", StringComparison.OrdinalIgnoreCase) &&
                uint.TryParse(rawSeed.AsSpan(2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out uint hexSeed))
            {
                seed = hexSeed;
            }
            else if (uint.TryParse(rawSeed, NumberStyles.None, CultureInfo.InvariantCulture, out uint decSeed))
            {
                seed = decSeed;
            }
            else
            {
                throw new InvalidDataException($"Invalid Escu:de seed: '{rawSeed}'.");
            }
        }

        uint keyState = seed;
        using var writer = new BinaryWriter(output, Sjis, leaveOpen: true);
        if (v1)
        {
            long indexSize = 0x88L * entries.Count;
            session.CheckIndex(indexSize);
            byte[] index = new byte[(int)indexSize];
            long offset = checked(16L + indexSize);
            for (int i = 0; i < entries.Count; i++)
            {
                session.Token.ThrowIfCancellationRequested();
                var entry = entries[i];
                byte[] name = LegacyArchivePath.Encode(entry.RelativePath, 128);
                int record = i * 0x88;
                name.CopyTo(index, record);
                BinaryPrimitives.WriteUInt32LittleEndian(index.AsSpan(record + 0x80, 4), checked((uint)offset));
                BinaryPrimitives.WriteUInt32LittleEndian(index.AsSpan(record + 0x84, 4), checked((uint)entry.Length));
                offset += entry.Length;
            }

            writer.Write("ESC-ARC1"u8);
            writer.Write(seed);
            writer.Write(unchecked((uint)entries.Count ^ EscudeArcArchiveFormat.NextKey(ref keyState)));
            EncryptDwords(index, ref keyState);
            await output.WriteAsync(index, session.Token).ConfigureAwait(false);
        }
        else
        {
            long indexSize = 12L * entries.Count;
            session.CheckIndex(indexSize);
            using var nameStream = new MemoryStream();
            byte[] index = new byte[(int)indexSize];
            var offsets = new List<int>(entries.Count);
            for (int i = 0; i < entries.Count; i++)
            {
                session.Token.ThrowIfCancellationRequested();
                byte[] name = LegacyArchivePath.Encode(entries[i].RelativePath, 1024);
                offsets.Add(checked((int)nameStream.Length));
                nameStream.Write(name);
                nameStream.WriteByte(0);
                session.CheckIndex(checked(indexSize + nameStream.Length));
            }

            byte[] names = nameStream.ToArray();
            long dataOffset = checked(20L + indexSize + names.Length);
            for (int i = 0; i < entries.Count; i++)
            {
                int record = i * 12;
                BinaryPrimitives.WriteInt32LittleEndian(index.AsSpan(record, 4), offsets[i]);
                BinaryPrimitives.WriteUInt32LittleEndian(index.AsSpan(record + 4, 4), checked((uint)dataOffset));
                BinaryPrimitives.WriteUInt32LittleEndian(index.AsSpan(record + 8, 4), checked((uint)entries[i].Length));
                dataOffset += entries[i].Length;
            }

            writer.Write("ESC-ARC2"u8);
            writer.Write(seed);
            writer.Write(unchecked((uint)entries.Count ^ EscudeArcArchiveFormat.NextKey(ref keyState)));
            writer.Write(unchecked((uint)names.Length ^ EscudeArcArchiveFormat.NextKey(ref keyState)));
            EncryptDwords(index, ref keyState);
            await output.WriteAsync(index, session.Token).ConfigureAwait(false);
            await output.WriteAsync(names, session.Token).ConfigureAwait(false);
        }

        foreach (var entry in entries)
            await session.CopyAsync(entry, output).ConfigureAwait(false);
    }

    private static void EncryptDwords(Span<byte> data, ref uint seed)
    {
        for (int i = 0; i + 4 <= data.Length; i += 4)
        {
            uint value = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(i, 4)) ^ EscudeArcArchiveFormat.NextKey(ref seed);
            BinaryPrimitives.WriteUInt32LittleEndian(data.Slice(i, 4), value);
        }
    }
}
