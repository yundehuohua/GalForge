namespace GalForge.Engines.Classic;

internal sealed record CatSystem2KeyResult(string Passphrase, string Source);

/// <summary>
/// Recovers CatSystem2 v_code2 passphrases without external tools:
/// 1. Read sibling executable PE resources V_CODE2/V_CODE (DATA) and KEY_CODE (KEY),
///    decrypting the passphrase with the little-endian Blowfish variant used by CatSystem2.
/// 2. Fall back to the public passphrase table shipped in GARbro-Mod (MIT).
/// Every candidate is validated against the archive TOC names before acceptance.
/// </summary>
internal static class CatSystem2KeyRecovery
{
    private const int MaxExecutableBytes = 64 * 1024 * 1024;
    private const int MaxResourceBytes = 16 * 1024;
    private const int MaxResourceEntries = 512;
    private const int MaxValidationEntries = 32;
    private const string Letters = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz";

    // GARbro-Mod Formats.dat IntScheme.KnownKeys (MIT License).
    private static readonly (string Title, string Passphrase)[] KnownPassphrases =
    [
        ("Amakano", "NXT-M81ERGNE"),
        ("Amakano+", "NXT-N0VZCG13"),
        ("Amakano ~Second Season~", "NXT-6XKQJF5B"),
        ("Amakano ~Second Season~+", "NXT-126VPCMQ"),
        ("Girls Be Ambitious!", "SCR-QU4L4341"),
        ("Grisaia no Kajitsu", "FW-6JD55162"),
        ("Eden of Grisaia", "FW-A63HVHDM"),
        ("Haruru Minamo ni!", "CL-WRTS61Z2"),
        ("Ikinari Anata ni Koishiteiru", "MK-EC0ZZAR1"),
        ("Kamikaze ☆ Explorer!", "CL-8390LX5M"),
        ("Koko kara Natsu no Innocence!", "CL-INSCD983"),
        ("Labyrinth of Grisaia", "FW-NUWB2S8R"),
        ("Makai Tenshi Djibril -Episode 4-", "FW_MAKAI-TENSHI_DJIBRIL4"),
        ("Mirai Radio to Jinkou-bato", "LAP-IZ9NOVPW"),
        ("Neko Para Vol.3", "AMN-8ETQF49S"),
        ("Rebellions Secret Game 2nd Stage", "FLT-R64KLZ06"),
        ("Newton and the Apple Tree", "LAP-VP0I34HZ"),
        ("Sakigake ⇒ Generation!", "CL-C1P2QCT5"),
        ("Sengoku † Koihime", "NXT-PR6CRGT0"),
        ("Sengoku Tenshi Djibril", "FW-8O9B6WDS"),
        ("Shukufuku no Campanella", "CAMPANELLA"),
        ("TsunaBan ♥ Love Mix", "TSUNABAN-LM"),
        ("Utatemeguri", "UTATEMEGURI"),
    ];

    // Observed across CatSystem2 INT libraries plus common companion formats.
    private static readonly HashSet<string> KnownExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        "ogg", "hg3", "cst", "kcs", "tag", "fes", "png", "efk", "anm", "xml", "kx2",
        "dif", "cstl", "plist", "mpg", "pfl", "psz", "csv", "inc", "wt", "dat", "txt",
        "zt", "tbl", "set", "wmv", "cl",
        "bmp", "jpg", "jpeg", "gif", "tif", "tiff", "webp", "psd", "dds", "tga", "mgf",
        "wav", "mp3", "m4a", "flac", "avi", "mp4", "webm", "wma",
        "ini", "bin", "ks", "asd", "ttf", "otf", "ttc", "fnt", "scr", "lua", "json",
        "html", "htm", "css", "js", "zip", "arc", "int", "mes", "ss", "exe", "dll",
        "cg", "bg", "fg", "sinfo", "mtn", "mjo", "kif", "psb", "pimg", "pbd", "m4v",
    };

    public static async ValueTask<CatSystem2KeyResult?> RecoverAsync(
        IBinarySource archive,
        byte[] toc,
        int count,
        int marker,
        OperationContext context)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);

        if (context.CompanionResolver is { } resolver)
        {
            // Check the archive directory first, then one parent directory (games sometimes
            // keep the executable at the root and .int archives in a data subdirectory).
            foreach (var (directory, prefix) in new[] { ("", ""), ("..", "../") })
            {
                IReadOnlyList<string> siblings = [];
                try
                {
                    siblings = await resolver.ListSiblingsAsync(directory, context.CancellationToken)
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    continue;
                }

                foreach (string sibling in siblings)
                {
                    context.CancellationToken.ThrowIfCancellationRequested();
                    if (!LooksLikeExecutable(sibling)) continue;

                    IBinarySource? executable = null;
                    try
                    {
                        string reference = prefix + sibling;
                        var opened = await resolver.TryOpenCompanionAsync(reference, context).ConfigureAwait(false);
                        if (!opened.IsSuccess) continue;
                        executable = opened.Value;
                        if (executable.Length < 64 || executable.Length > MaxExecutableBytes) continue;

                        byte[] pe = Bytes(executable, 0, executable.Length, MaxExecutableBytes);
                        foreach (var candidate in PassphrasesFromExecutable(pe, reference))
                        {
                            if (!seen.Add(candidate.Passphrase)) continue;
                            if (ValidateCandidate(toc, count, marker, candidate.Passphrase, archive.Length))
                                return candidate;
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception ex) when (ex is IOException or InvalidDataException
                                                   or FormatFailure or ArgumentException
                                                   or OverflowException or NotSupportedException)
                    {
                        // Ignore malformed or unreadable sibling executables.
                    }
                    finally
                    {
                        if (executable is not null) await executable.DisposeAsync().ConfigureAwait(false);
                    }
                }
            }
        }

        foreach (var (title, passphrase) in KnownPassphrases)
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            if (!seen.Add(passphrase)) continue;
            if (ValidateCandidate(toc, count, marker, passphrase, archive.Length))
                return new CatSystem2KeyResult(passphrase, "built-in:" + title);
        }

        return null;
    }

    internal static uint SeedFromPassphrase(string passphrase)
    {
        byte[] bytes = Sjis.GetBytes(passphrase);
        uint seed = uint.MaxValue;
        foreach (byte b in bytes)
        {
            seed ^= (uint)b << 24;
            for (int j = 0; j < 8; j++) seed = (seed << 1) ^ ((seed >> 31) * 0x04c11db7u);
            seed = ~seed;
        }
        return seed;
    }

    internal static void DecipherName(Span<byte> name, uint random)
    {
        int shift = (byte)(random + (random >> 8) + (random >> 16) + (random >> 24));
        for (int j = 0; j < 64; j++)
        {
            int k = Letters.IndexOf((char)name[j]);
            if (k >= 0) name[j] = (byte)Letters[51 - (shift + j + k) % 52];
        }
    }

    internal static uint FirstRandom(uint seed)
    {
        uint Word()
        {
            uint hi = seed & 0xffff0000;
            seed = seed * 69069 + 1;
            uint value = hi | (seed >> 16);
            seed = seed * 69069 + 1;
            return value;
        }
        uint pair = (Word() & 0x80000000) | (Word() & 0x7fffffff);
        for (int i = 2; i < 397; i++) Word();
        uint x = Word() ^ (pair >> 1) ^ ((pair & 1) * 0x9908b0df);
        x ^= x >> 11;
        x ^= (x << 7) & 0x9d2c5680;
        x ^= (x << 15) & 0xefc60000;
        return x ^ (x >> 18);
    }

    internal static bool ValidateCandidate(
        byte[] toc,
        int count,
        int marker,
        string passphrase,
        long archiveLength)
    {
        if (string.IsNullOrWhiteSpace(passphrase) || passphrase.Length > 256) return false;
        if (marker < 0 || marker >= count || count <= 1) return false;
        long tocLength = (long)count * 72;
        if (toc.Length != tocLength || 8 + tocLength > archiveLength) return false;
        if (!TrySeedFromPassphrase(passphrase, out uint seed)) return false;

        KifBlowfish cipher;
        try { cipher = new KifBlowfish(FirstRandom(U32(toc, marker * 72 + 68))); }
        catch (ArgumentException) { return false; }

        int sample = Math.Min(count, MaxValidationEntries);
        int validNames = 0, recognized = 0, recognizedLower = 0, dotted = 0, lowerExt = 0;
        int letters = 0, lowerLetters = 0;
        var extCounts = new Dictionary<string, int>(StringComparer.Ordinal);
        Span<byte> nameBuffer = stackalloc byte[64];
        Span<byte> offsetBlock = stackalloc byte[8];

        for (int i = 0; i < sample; i++)
        {
            if (i == marker) continue;
            int p = i * 72;
            uint r = FirstRandom(unchecked(seed + (uint)i));
            toc.AsSpan(p, 64).CopyTo(nameBuffer);
            DecipherName(nameBuffer, r);

            int nameEnd = nameBuffer.IndexOf((byte)0);
            if (nameEnd <= 0) return false;
            for (int j = 0; j < nameEnd; j++)
            {
                byte b = nameBuffer[j];
                if (b < 0x20 || b == 0x7F) return false;
            }

            string decoded;
            try { decoded = Sjis.GetString(nameBuffer[..nameEnd]); }
            catch (DecoderFallbackException) { return false; }
            if (decoded.Length == 0) return false;

            toc.AsSpan(p + 64, 8).CopyTo(offsetBlock);
            BinaryPrimitives.WriteUInt32LittleEndian(
                offsetBlock, unchecked(U32(offsetBlock, 0) + (uint)i));
            cipher.Decrypt(offsetBlock);
            long pos = U32(offsetBlock, 0), length = U32(offsetBlock, 4);
            if (pos < 8L + tocLength || pos + length < pos || pos + length > archiveLength) return false;

            validNames++;
            string fileName = decoded.Replace('\\', '/');
            int slash = fileName.LastIndexOf('/');
            if (slash >= 0) fileName = fileName[(slash + 1)..];
            int dot = fileName.LastIndexOf('.');
            if (dot > 0 && dot < fileName.Length - 1)
            {
                string ext = fileName[(dot + 1)..];
                if (ext.Length is >= 1 and <= 8 && ext.All(static ch => ch < 128 && char.IsLetterOrDigit(ch)))
                {
                    dotted++;
                    bool recognizedExt = KnownExtensions.Contains(ext);
                    bool lower = ext == ext.ToLowerInvariant();
                    if (recognizedExt) recognized++;
                    if (recognizedExt && lower) recognizedLower++;
                    if (lower) lowerExt++;
                    extCounts[ext] = extCounts.GetValueOrDefault(ext) + 1;
                }
            }

            foreach (char ch in decoded)
            {
                if (ch is >= 'A' and <= 'Z') letters++;
                else if (ch is >= 'a' and <= 'z') { letters++; lowerLetters++; }
            }
        }

        if (validNames == 0) return false;
        // One- or two-entry archives give no statistical redundancy, so require known
        // lowercase extensions. A single entry additionally needs mostly lowercase letters
        // (real uppercase prefixes like "OP1.mpg" still pass, random letter case does not).
        if (validNames <= 2)
        {
            return dotted == validNames && recognizedLower == validNames &&
                   (validNames != 1 || letters == 0 || lowerLetters * 2 >= letters);
        }
        if (recognized * 5 >= validNames * 3) return true;
        if (dotted >= 3 && dotted * 5 >= validNames * 3 && lowerExt * 5 >= dotted * 4 && extCounts.Count > 0)
        {
            int top = 0;
            foreach (int value in extCounts.Values)
                if (value > top) top = value;
            if (top * 5 >= dotted * 4) return true;
        }

        // Extensionless archives: a wrong passphrase randomises letter case (~50%),
        // while real KIF filenames are overwhelmingly lowercase.
        return dotted == 0 && validNames >= 6 && letters >= 16 && lowerLetters * 10 >= letters * 9;
    }

    private static bool TrySeedFromPassphrase(string passphrase, out uint seed)
    {
        seed = 0;
        try { seed = SeedFromPassphrase(passphrase); return true; }
        catch (EncoderFallbackException) { return false; }
    }

    private static bool LooksLikeExecutable(string name)
    {
        if (!name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) return false;
        string stem = Path.GetFileNameWithoutExtension(name);
        return !(stem.StartsWith("unins", StringComparison.OrdinalIgnoreCase) ||
                 stem.StartsWith("setup", StringComparison.OrdinalIgnoreCase) ||
                 stem.StartsWith("vcredist", StringComparison.OrdinalIgnoreCase) ||
                 stem.StartsWith("crash", StringComparison.OrdinalIgnoreCase) ||
                 stem.StartsWith("install", StringComparison.OrdinalIgnoreCase));
    }

    private readonly record struct PeSection(uint VirtualAddress, uint VirtualSize, uint RawPointer, uint RawSize);

    internal static IReadOnlyList<CatSystem2KeyResult> PassphrasesFromExecutable(byte[] pe, string sourceName)
    {
        var results = new List<CatSystem2KeyResult>();
        if (!TryReadPeResourceTable(pe, out var sections, out int resourceBase, out uint resourceSize))
            return results;

        byte[]? vCode2 = FindPeResource(pe, sections, resourceBase, resourceSize, "V_CODE2", "DATA");
        byte[]? vCode = FindPeResource(pe, sections, resourceBase, resourceSize, "V_CODE", "DATA");
        if (vCode2 is null && vCode is null) return results;
        byte[]? keyCode = FindPeResource(pe, sections, resourceBase, resourceSize, "KEY_CODE", "KEY");

        var keys = new List<byte[]>();
        if (keyCode is { Length: > 0 })
        {
            byte[] key = new byte[keyCode.Length];
            for (int i = 0; i < key.Length; i++) key[i] = (byte)(keyCode[i] ^ 0xCD);
            keys.Add(key);
        }
        keys.Add("windmill"u8.ToArray());

        foreach (byte[] key in keys)
        {
            KifBlowfish cipher;
            try { cipher = new KifBlowfish(key); }
            catch (ArgumentException) { continue; }

            foreach (var (data, label) in new[] { (vCode2, "V_CODE2"), (vCode, "V_CODE") })
            {
                if (data is null || data.Length < 8) continue;
                byte[] decrypted = data.AsSpan().ToArray();
                cipher.Decrypt(decrypted);
                int end = Array.IndexOf(decrypted, (byte)0);
                if (end < 0) end = decrypted.Length;
                if (end == 0 || end > 256) continue;

                string passphrase;
                try { passphrase = Sjis.GetString(decrypted, 0, end); }
                catch (DecoderFallbackException) { continue; }
                if (!IsPlausiblePassphrase(passphrase)) continue;
                results.Add(new CatSystem2KeyResult(passphrase, $"{sourceName}:{label}"));
            }
        }

        return results;
    }

    private static bool IsPlausiblePassphrase(string value)
    {
        if (value.Length == 0 || value.Length > 256) return false;
        foreach (char ch in value)
        {
            if (char.IsControl(ch)) return false;
        }
        return true;
    }

    private static bool TryReadPeResourceTable(
        byte[] pe,
        out PeSection[] sections,
        out int resourceBase,
        out uint resourceSize)
    {
        sections = [];
        resourceBase = 0;
        resourceSize = 0;
        if (pe.Length < 0x40 || pe[0] != (byte)'M' || pe[1] != (byte)'Z') return false;

        long peOffsetLong = U32(pe, 0x3C);
        if (peOffsetLong > pe.Length - 24) return false;
        int peOffset = (int)peOffsetLong;
        if (pe[peOffset] != (byte)'P' || pe[peOffset + 1] != (byte)'E' ||
            pe[peOffset + 2] != 0 || pe[peOffset + 3] != 0) return false;

        int coff = peOffset + 4;
        int sectionCount = U16(pe, coff + 2);
        int optionalSize = U16(pe, coff + 16);
        int optional = coff + 20;
        if (sectionCount <= 0 || sectionCount > 96 || optionalSize < 96 ||
            optional < 0 || (long)optional + optionalSize > pe.Length) return false;

        int dirs = U16(pe, optional) switch
        {
            0x10B => optional + 96,
            0x20B => optional + 112,
            _ => -1
        };
        if (dirs < 0 || dirs + 24 > optional + optionalSize) return false;

        uint resourceRva = U32(pe, dirs + 16);
        uint resourceSizeValue = U32(pe, dirs + 20);
        if (resourceRva == 0 || resourceSizeValue == 0) return false;

        long sectionTable = (long)optional + optionalSize;
        if (sectionTable + (long)sectionCount * 40 > pe.Length) return false;
        var list = new PeSection[sectionCount];
        for (int i = 0; i < sectionCount; i++)
        {
            int p = (int)sectionTable + i * 40;
            list[i] = new PeSection(
                U32(pe, p + 12),
                U32(pe, p + 8),
                U32(pe, p + 20),
                U32(pe, p + 16));
        }

        if (!TryMapRva(list, resourceRva, out resourceBase)) return false;
        sections = list;
        resourceSize = resourceSizeValue;
        return true;
    }

    private static bool TryMapRva(PeSection[] sections, uint rva, out int offset)
    {
        foreach (ref readonly PeSection section in sections.AsSpan())
        {
            if (rva < section.VirtualAddress) continue;
            uint delta = rva - section.VirtualAddress;
            if (delta >= section.RawSize) continue;
            long position = (long)section.RawPointer + delta;
            if (position is < 0 or > int.MaxValue) continue;
            offset = (int)position;
            return true;
        }
        offset = 0;
        return false;
    }

    private static byte[]? FindPeResource(
        byte[] pe,
        PeSection[] sections,
        int resourceBase,
        uint resourceSize,
        string typeName,
        string entryName)
    {
        if (!TryReadDirectory(pe, resourceBase, resourceSize, 0, out int firstCount, out int firstTable))
            return null;

        for (int i = 0; i < firstCount; i++)
        {
            if (!TryReadEntry(pe, resourceBase, firstTable + i * 8, out string? l1, out uint off1) ||
                l1 is null || (off1 & 0x80000000u) == 0) continue;

            bool l1IsType = l1.Equals(typeName, StringComparison.OrdinalIgnoreCase);
            bool l1IsName = l1.Equals(entryName, StringComparison.OrdinalIgnoreCase);
            if (!l1IsType && !l1IsName) continue;

            if (!TryReadDirectory(pe, resourceBase, resourceSize, off1 & 0x7FFFFFFFu,
                                  out int secondCount, out int secondTable)) continue;
            for (int j = 0; j < secondCount; j++)
            {
                if (!TryReadEntry(pe, resourceBase, secondTable + j * 8, out string? l2, out uint off2) ||
                    l2 is null || (off2 & 0x80000000u) == 0) continue;

                bool matches = (l1IsType && l2.Equals(entryName, StringComparison.OrdinalIgnoreCase)) ||
                               (l1IsName && l2.Equals(typeName, StringComparison.OrdinalIgnoreCase));
                if (!matches) continue;

                if (!TryReadDirectory(pe, resourceBase, resourceSize, off2 & 0x7FFFFFFFu,
                                      out int langCount, out int langTable)) continue;
                for (int k = 0; k < Math.Min(langCount, 8); k++)
                {
                    if (!TryReadEntry(pe, resourceBase, langTable + k * 8, out _, out uint leafOff) ||
                        (leafOff & 0x80000000u) != 0) continue;
                    long dataEntryPos = (long)resourceBase + leafOff;
                    if (leafOff + 16 > resourceSize || dataEntryPos + 16 > pe.Length) continue;

                    uint dataRva = U32(pe, (int)dataEntryPos);
                    uint dataSize = U32(pe, (int)dataEntryPos + 4);
                    if (dataSize == 0 || dataSize > MaxResourceBytes) continue;
                    if (!TryMapRva(sections, dataRva, out int fileOffset)) continue;
                    if ((long)fileOffset + dataSize > pe.Length) continue;
                    return pe.AsSpan(fileOffset, (int)dataSize).ToArray();
                }
            }
        }

        return null;
    }

    private static bool TryReadDirectory(
        byte[] pe,
        int resourceBase,
        uint resourceSize,
        uint directoryOffset,
        out int entryCount,
        out int entryTablePosition)
    {
        entryCount = 0;
        entryTablePosition = 0;
        long position = (long)resourceBase + directoryOffset;
        if (directoryOffset >= resourceSize || position < 0 || position + 16 > pe.Length) return false;

        int named = U16(pe, (int)position + 12);
        int ids = U16(pe, (int)position + 14);
        int total = named + ids;
        if (total <= 0 || total > MaxResourceEntries) return false;
        long maxEntries = (pe.Length - position - 16) / 8;
        if (maxEntries <= 0) return false;
        if (total > maxEntries) total = (int)maxEntries;

        entryCount = total;
        entryTablePosition = (int)position + 16;
        return true;
    }

    private static bool TryReadEntry(
        byte[] pe,
        int resourceBase,
        int entryPosition,
        out string? label,
        out uint dataOrDirectoryOffset)
    {
        label = null;
        dataOrDirectoryOffset = 0;
        if (entryPosition < 0 || entryPosition + 8 > pe.Length) return false;

        uint nameField = U32(pe, entryPosition);
        dataOrDirectoryOffset = U32(pe, entryPosition + 4);
        if ((nameField & 0x80000000u) == 0) return true;

        long stringPosition = (long)resourceBase + (nameField & 0x7FFFFFFFu);
        if (stringPosition < 0 || stringPosition + 2 > pe.Length) return false;
        int length = U16(pe, (int)stringPosition);
        long start = stringPosition + 2;
        long end = start + length * 2L;
        if (end > pe.Length) return false;
        label = Encoding.Unicode.GetString(pe, (int)start, length * 2);
        return true;
    }
}
