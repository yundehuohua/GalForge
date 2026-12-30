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
    public override bool SupportsEncryption => true;
    public override IReadOnlyList<string> EncryptionKeyNames { get; } = ["v_code2", "kif_seed"];

    protected override async ValueTask WriteArchiveAsync(
        IReadOnlyList<ArchiveWriteEntry> entries, Stream output, ArchiveWriteOptions options, WriteSession session)
    {
        string? vCode2 = session.TryGetKey("v_code2", options);
        bool encrypted = vCode2 is not null;
        uint seed = 0;
        uint keySeed = 0;
        KifBlowfish? cipher = null;
        if (encrypted)
        {
            if (vCode2!.Length > 256)
                throw new InvalidDataException("CatSystem2 v_code2 passphrase exceeds 256 characters.");
            try
            {
                seed = CatSystem2KeyRecovery.SeedFromPassphrase(vCode2);
            }
            catch (EncoderFallbackException)
            {
                throw new InvalidDataException("CatSystem2 v_code2 passphrase cannot be encoded in Shift-JIS.");
            }

            string? rawSeed = session.TryGetKey("kif_seed", options);
            if (rawSeed is not null)
            {
                keySeed = ParseUInt32(rawSeed, "kif_seed");
            }
            else
            {
                keySeed = seed == 0 ? 0x5A5A5A5Au : seed;
            }
            cipher = new KifBlowfish(CatSystem2KeyRecovery.FirstRandom(keySeed));
        }

        int count = checked(entries.Count + (encrypted ? 1 : 0));
        long tableSize = 72L * count;
        session.CheckIndex(tableSize);
        using var writer = new BinaryWriter(output, Sjis, leaveOpen: true);
        writer.Write("KIF\0"u8);
        writer.Write(count);

        long offset = 8 + tableSize;
        byte[] nameBuffer = new byte[64];
        byte[] entryBlock = new byte[8];
        int tocIndex = 0;
        if (encrypted)
        {
            "__key__.dat\0"u8.CopyTo(nameBuffer);
            writer.Write(nameBuffer);
            writer.Write(0u);
            writer.Write(keySeed);
            tocIndex = 1;
        }

        foreach (var entry in entries)
        {
            session.Token.ThrowIfCancellationRequested();
            if (string.Equals(entry.RelativePath, "__key__.dat", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("The name __key__.dat is reserved in KIF archives.");
            byte[] name = LegacyArchivePath.Encode(entry.RelativePath, encrypted ? 63 : 64);
            Array.Clear(nameBuffer);
            name.CopyTo(nameBuffer, 0);
            if (cipher is not null)
            {
                uint r = CatSystem2KeyRecovery.FirstRandom(unchecked(seed + (uint)tocIndex));
                CatSystem2KeyRecovery.DecipherName(nameBuffer, r);
                BinaryPrimitives.WriteUInt32LittleEndian(entryBlock.AsSpan(0, 4), checked((uint)offset));
                BinaryPrimitives.WriteUInt32LittleEndian(entryBlock.AsSpan(4, 4), checked((uint)entry.Length));
                cipher.Encrypt(entryBlock);
                uint shiftedOffset = unchecked(BinaryPrimitives.ReadUInt32LittleEndian(entryBlock.AsSpan(0, 4)) - (uint)tocIndex);
                BinaryPrimitives.WriteUInt32LittleEndian(entryBlock.AsSpan(0, 4), shiftedOffset);
                writer.Write(nameBuffer);
                writer.Write(entryBlock);
            }
            else
            {
                writer.Write(nameBuffer);
                writer.Write(checked((uint)offset));
                writer.Write(checked((uint)entry.Length));
            }
            offset += entry.Length;
            tocIndex++;
        }

        foreach (var entry in entries)
        {
            if (cipher is not null)
            {
                await session.CopyAsync(entry, output, (chunk, _) =>
                {
                    cipher.Encrypt(chunk.Span);
                    return chunk;
                });
            }
            else
            {
                await session.CopyAsync(entry, output);
            }
        }
    }

    private static uint ParseUInt32(string text, string keyName)
    {
        if (text.StartsWith("0x", StringComparison.OrdinalIgnoreCase) &&
            uint.TryParse(text.AsSpan(2), System.Globalization.NumberStyles.AllowHexSpecifier,
                System.Globalization.CultureInfo.InvariantCulture, out uint hexValue))
            return hexValue;
        if (uint.TryParse(text, System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out uint decValue))
            return decValue;
        throw new InvalidDataException($"Invalid integer value for {keyName}: '{text}'.");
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
