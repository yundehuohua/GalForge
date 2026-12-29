namespace GalForge.Engines.Classic;

internal static class LegacyArchivePath
{
    public static byte[] Encode(string path, int maxBytes)
    {
        byte[] encoded;
        try { encoded = Sjis.GetBytes(path); }
        catch (EncoderFallbackException) { throw new InvalidDataException($"Path cannot be encoded in Shift-JIS: {path}"); }
        if (encoded.Length > maxBytes)
            throw new InvalidDataException($"Path exceeds {maxBytes} Shift-JIS bytes: {path}");
        if (Sjis.GetString(encoded) != path)
            throw new InvalidDataException($"Path cannot round-trip in Shift-JIS: {path}");
        return encoded;
    }
}

public sealed class BgiArcArchiveWriter() : ArchiveWriterBase(
    "archive.bgi.arc", "BGI ARC", "BGI / Ethornell", ".arc", false, "v1", "arc20")
{
    protected override async ValueTask WriteArchiveAsync(
        IReadOnlyList<ArchiveWriteEntry> entries, Stream output, ArchiveWriteOptions options, WriteSession session)
    {
        bool arc20 = string.Equals(options.Variant, "arc20", StringComparison.OrdinalIgnoreCase);
        int width = arc20 ? 96 : 16, stride = arc20 ? 128 : 32;
        session.CheckIndex((long)stride * entries.Count);
        using var writer = new BinaryWriter(output, Sjis, leaveOpen: true);
        writer.Write(arc20 ? "BURIKO ARC20"u8 : "PackFile    "u8);
        writer.Write(entries.Count);
        long offset = 0;
        byte[] padding = new byte[stride];
        foreach (var entry in entries)
        {
            session.Token.ThrowIfCancellationRequested();
            byte[] name = LegacyArchivePath.Encode(entry.RelativePath, width);
            writer.Write(name);
            writer.Write(padding, 0, width - name.Length);
            writer.Write(checked((uint)offset));
            writer.Write(checked((uint)entry.Length));
            writer.Write(padding, 0, stride - width - 8);
            offset += entry.Length;
        }
        foreach (var entry in entries)
            await session.CopyAsync(entry, output);
    }
}

public sealed class CatSystem2IntArchiveWriter() : ArchiveWriterBase(
    "archive.catsystem2.int", "CatSystem2 KIF INT", "CatSystem2", ".int")
{
    protected override async ValueTask WriteArchiveAsync(
        IReadOnlyList<ArchiveWriteEntry> entries, Stream output, ArchiveWriteOptions options, WriteSession session)
    {
        long tableSize = 72L * entries.Count;
        session.CheckIndex(tableSize);
        using var writer = new BinaryWriter(output, Sjis, leaveOpen: true);
        writer.Write("KIF\0"u8);
        writer.Write(entries.Count);
        long offset = 8 + tableSize;
        byte[] padding = new byte[64];
        foreach (var entry in entries)
        {
            session.Token.ThrowIfCancellationRequested();
            if (entry.RelativePath == "__key__.dat")
                throw new InvalidDataException("The name __key__.dat is reserved in KIF archives.");
            byte[] name = LegacyArchivePath.Encode(entry.RelativePath, 64);
            writer.Write(name);
            writer.Write(padding, 0, 64 - name.Length);
            writer.Write(checked((uint)offset));
            writer.Write(checked((uint)entry.Length));
            offset += entry.Length;
        }
        foreach (var entry in entries)
            await session.CopyAsync(entry, output);
    }
}

public sealed class NScripterNsaArchiveWriter() : ArchiveWriterBase(
    "archive.nscripter.nsa", "NScripter NSA", "NScripter / ONScripter", ".nsa")
{
    protected override async ValueTask WriteArchiveAsync(
        IReadOnlyList<ArchiveWriteEntry> entries, Stream output, ArchiveWriteOptions options, WriteSession session)
    {
        using var writer = new BinaryWriter(output, Sjis, leaveOpen: true);
        writer.Write(BinaryPrimitives.ReverseEndianness(checked((ushort)entries.Count)));
        writer.Write(0); // Absolute data start, patched after the variable-length table.
        long offset = 0;
        foreach (var entry in entries)
        {
            byte[] name = LegacyArchivePath.Encode(entry.RelativePath, 32768);
            session.CheckIndex(output.Position - 6 + name.Length + 14);
            writer.Write(name);
            writer.Write((ushort)0); // Name terminator and raw compression mode.
            writer.Write(BinaryPrimitives.ReverseEndianness(checked((uint)offset)));
            uint length = BinaryPrimitives.ReverseEndianness(checked((uint)entry.Length));
            writer.Write(length);
            writer.Write(length);
            offset += entry.Length;
        }
        long data = output.Position;
        output.Position = 2;
        writer.Write(BinaryPrimitives.ReverseEndianness(checked((uint)data)));
        output.Position = data;
        foreach (var entry in entries)
            await session.CopyAsync(entry, output);
    }
}
