namespace GalForge.Engines.Classic;

public sealed class GameDatArchiveWriter() : ArchiveWriterBase(
    "archive.gamedat.pac2", "GAMEDAT PACK / PAC2", "GAMEDAT", ".pak", false, "pac2", "pack")
{
    public override IReadOnlyList<string> SupportedExtensions { get; } = [".pak", ".dat"];

    protected override async ValueTask WriteArchiveAsync(
        IReadOnlyList<ArchiveWriteEntry> entries, Stream output, ArchiveWriteOptions options, WriteSession session)
    {
        bool isPack = string.Equals(options.Variant, "pack", StringComparison.OrdinalIgnoreCase);
        int nameLen = isPack ? 16 : 32;
        long tableSize = checked((long)entries.Count * (nameLen + 8));
        session.CheckIndex(tableSize);

        using var writer = new BinaryWriter(output, Sjis, leaveOpen: true);
        writer.Write(isPack ? "GAMEDAT PACK"u8 : "GAMEDAT PAC2"u8);
        writer.Write(checked((uint)entries.Count));

        byte[] nameBuffer = new byte[nameLen];
        foreach (var entry in entries)
        {
            session.Token.ThrowIfCancellationRequested();
            byte[] name = LegacyArchivePath.Encode(entry.RelativePath, nameLen);
            Array.Clear(nameBuffer);
            name.CopyTo(nameBuffer, 0);
            writer.Write(nameBuffer);
        }

        long relOffset = 0;
        foreach (var entry in entries)
        {
            session.Token.ThrowIfCancellationRequested();
            if (relOffset > uint.MaxValue || entry.Length > uint.MaxValue)
                throw new OverflowException($"GAMEDAT entry exceeds 32-bit range: {entry.RelativePath}");
            writer.Write((uint)relOffset);
            writer.Write((uint)entry.Length);
            relOffset += entry.Length;
        }

        foreach (var entry in entries)
            await session.CopyAsync(entry, output).ConfigureAwait(false);
    }
}
