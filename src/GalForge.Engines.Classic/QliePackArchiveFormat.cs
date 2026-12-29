using System.Globalization;

namespace GalForge.Engines.Classic;

// QLIE FilePack v1.0/2.0/3.0/3.1 archive reader with full name & payload decryption
// and 1PC\xFF byte-pair decompression (no unsafe code).
// Reference: MIT GARbro-Mod (ArcFormats/Qlie/ArcQLIE.cs, Encryption.cs, QlieMersenneTwister.cs).
public sealed class QliePackArchiveFormat()
    : ClassicFormat("archive.qlie.pack", "QLIE FilePack", "QLIE", ".pack"), IArchiveFormat
{
    private const int FooterSize = 28;
    private const int KeyDataOffsetFromEnd = 0x41C;
    private static readonly string[] KeyFileLocations = ["key.fkey", "DLL/key.fkey", "../key.fkey", "../DLL/key.fkey"];

    private sealed record QlieEntry(
        string Path,
        byte[] RawName,
        long Offset,
        uint Size,
        uint Unpacked,
        bool Packed,
        int EncryptionMethod,
        byte[]? KeyFile);

    protected override bool Matches(string name, IBinarySource source, ResourceLimits limits)
    {
        if (source.Length <= FooterSize || limits.MaxProbeBytes < FooterSize) return false;
        var footer = source.ReadBytesAt(source.Length - FooterSize, FooterSize);
        if (!footer.AsSpan().StartsWith("FilePackVer"u8) || footer[12] != '.') return false;
        return Encoding.ASCII.GetString(footer, 11, 3) is "1.0" or "2.0" or "3.0" or "3.1";
    }

    protected override bool HasProtection(string name, IBinarySource source) => true;

    public async ValueTask<Result<IArchiveSession>> OpenAsync(string virtualName, IBinarySource source, OperationContext context)
    {
        try
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            Require(Matches(virtualName, source, context.Limits), "Invalid QLIE FilePack header.");
            long footer = source.Length - FooterSize;
            string version = Key(context, "hash_ver") ?? Encoding.ASCII.GetString(source.ReadBytesAt(footer + 11, 3));
            Require(version is "1.0" or "2.0" or "3.0" or "3.1", "Unsupported QLIE FilePack version.");

            int count = Size(source.ReadUInt32LE(footer + 16), context.Limits.MaxEntryCount);
            long start = source.ReadInt64LE(footer + 20);
            Require(count > 0 && start >= 0 && start <= footer - 27L * count);
            Size(count * 32L, context.Limits.MaxMetadataBytes);
            byte[] index = Bytes(source, start, footer - start, context.Limits.MaxIndexBytes);

            byte[]? keyFile = null;
            byte[]? gameKey = null;
            bool forceNoGameKey = false;
            if (version.StartsWith("3.", StringComparison.Ordinal))
            {
                keyFile = await LoadKeyFileAsync(context).ConfigureAwait(false);
                if (TryParseOptionalKey(Key(context, "qlie_key"), out var parsedGameKey, out bool explicitEmpty))
                {
                    if (explicitEmpty) forceNoGameKey = true;
                    else gameKey = parsedGameKey;
                }
            }

            IQlieCipher cipher;
            QlieEntry[] entries;
            if (version == "1.0")
            {
                // PackVer1.0 exists with V1/V2 index layouts and V1/V2 encryption.
                (cipher, entries) = ReadV1Index(index, count, start, context);
            }
            else if (version == "2.0")
            {
                cipher = new QlieCipherV2(withHash: true, arcKey: 0);
                entries = ReadEntries(source, index, count, start, cipher, keyFile: null, usePackKeyfile: false, context)
                    ?? throw new InvalidDataException("Malformed QLIE v2.0 index.");
            }
            else if (version == "3.1")
            {
                uint arcKey = source.Length >= KeyDataOffsetFromEnd
                    ? QlieCipherV31.ComputeArcKey(source.ReadBytesAt(source.Length - KeyDataOffsetFromEnd, 0x100))
                    : 0;
                cipher = new QlieCipherV31(arcKey);
                // v3.1 archives normally carry their key file as an embedded "pack_keyfile" entry,
                // encrypted only with the archive key; do not require an external key.fkey to read it.
                entries = ReadEntries(source, index, count, start, cipher, keyFile, usePackKeyfile: true, context)
                    ?? throw new InvalidDataException("Malformed QLIE v3.1 index.");
            }
            else
            {
                uint arcKey = source.Length >= KeyDataOffsetFromEnd
                    ? QlieCipherV30.ComputeArcKey(source.ReadBytesAt(source.Length - KeyDataOffsetFromEnd, 0x100))
                    : 0;
                if (keyFile is not null && !forceNoGameKey && gameKey is null)
                    gameKey = await ResolveV30GameKeyAsync(source, index, start, arcKey, keyFile, context).ConfigureAwait(false);
                var v30 = new QlieCipherV30(arcKey, forceNoGameKey ? [] : gameKey);
                cipher = v30;
                entries = ReadEntries(source, index, count, start, cipher, keyFile, usePackKeyfile: keyFile is not null, context)
                    ?? throw new InvalidDataException("Malformed QLIE v3.0 index.");
            }

            bool hasKeyFile = keyFile is not null || entries.Any(static entry => entry.KeyFile is not null);
            var session = new Session(this, virtualName, source, version, cipher, entries, hasKeyFile);
            return Result<IArchiveSession>.Ok(session);
        }
        catch (UnauthorizedAccessException e)
        { return Result<IArchiveSession>.Fail(DiagnosticCode.IoError, e.Message, virtualName); }
        catch (Exception e) when (BadInput(e) || e is FormatFailure or IOException)
        { return Failure<IArchiveSession>(e, virtualName); }
    }

    private async ValueTask<byte[]?> LoadKeyFileAsync(OperationContext context)
    {
        if (TryParseOptionalKey(Key(context, "qlie_key_file"), out var explicitKeyFile, out _) && explicitKeyFile is { Length: > 0 })
            return explicitKeyFile;
        if (context.CompanionResolver is not { } resolver) return null;

        foreach (string rel in KeyFileLocations)
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            var opened = await resolver.TryOpenCompanionAsync(rel, context).ConfigureAwait(false);
            if (!opened.IsSuccess) continue;
            using var handle = opened.Value;
            int len = Size(handle.Length, context.Limits.MaxIndexBytes);
            if (len > 0) return handle.ReadBytesAt(0, len);
        }
        return null;
    }

    private static async ValueTask<byte[]?> ResolveV30GameKeyAsync(
        IBinarySource source,
        byte[] index,
        long dataEnd,
        uint arcKey,
        byte[] keyFile,
        OperationContext context)
    {
        // Peek early entries (usually index 0 is pack_keyfile_...key) so candidate game keys can be verified cleanly.
        var probeCipher = new QlieCipherV30(arcKey, gameKeyData: null);
        int peekCursor = 0;
        string? probeName = null;
        byte[]? nameBytes = null;
        long offset = 0;
        uint size = 0;
        for (int i = 0; i < 8 && peekCursor + 2 <= index.Length; i++)
        {
            int units = U16(index, peekCursor);
            if (units is <= 0 or > 256 || peekCursor + 2 + units + 28 > index.Length) break;
            byte[] candidateBytes = index.AsSpan(peekCursor + 2, units).ToArray();
            string candidateName;
            try { candidateName = probeCipher.DecryptName(candidateBytes); }
            catch (DecoderFallbackException) { break; }
            long entryOff = BinaryPrimitives.ReadInt64LittleEndian(index.AsSpan(peekCursor + 2 + units));
            uint entrySize = U32(index, peekCursor + 2 + units + 8);
            peekCursor += 2 + units + 28;
            if (candidateName.Contains("pack_keyfile", StringComparison.OrdinalIgnoreCase)
                && entrySize >= 16 && entryOff >= 0 && checked(entryOff + entrySize) <= dataEnd)
            {
                probeName = candidateName;
                nameBytes = candidateBytes;
                offset = entryOff;
                size = entrySize;
                break;
            }
        }
        if (probeName is null || nameBytes is null) return null;
        int sampleLen = (int)Math.Min(size, 64);
        byte[] cipherHead = source.ReadBytesAt(offset, sampleLen);

        bool MatchesKey(byte[]? candidate)
        {
            var test = new QlieCipherV30(arcKey, candidate);
            byte[] buf = (byte[])cipherHead.Clone();
            test.DecryptEntry(buf, new(probeName, nameBytes, offset, size, size, false, 1, keyFile), declaredLength: (int)size);
            return buf.AsSpan().StartsWith("KeyFile"u8);
        }

        if (MatchesKey(null)) return null;

        // Check nearby game executables' TFORM1 IconKeyImage resource (GARbro-Mod GetKeyDataFromExe).
        if (context.CompanionResolver is { } resolver)
        {
            foreach (string dir in new[] { "..", "" })
            {
                var siblings = await resolver.ListSiblingsAsync(dir, context.CancellationToken).ConfigureAwait(false);
                foreach (string sibling in siblings)
                {
                    if (!sibling.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) continue;
                    string path = dir.Length == 0 ? sibling : $"{dir}/{sibling}";
                    context.CancellationToken.ThrowIfCancellationRequested();
                    var opened = await resolver.TryOpenCompanionAsync(path, context).ConfigureAwait(false);
                    if (!opened.IsSuccess) continue;
                    using var exe = opened.Value;
                    byte[]? exeKey = TryReadIconKeyFromExe(exe, (int)Math.Min(context.Limits.MaxIndexBytes, int.MaxValue));
                    if (exeKey is not null && MatchesKey(exeKey)) return exeKey;
                }
            }
        }

        // Fall back to GARbro-Mod Wave1Schemes.json KnownKeys.
        foreach (var candidate in Wave1Schemes.QlieKnownKeys.Value.Values)
            if (MatchesKey(candidate)) return candidate;

        return null;
    }

    private static byte[]? TryReadIconKeyFromExe(IBinarySource exe, int maxBytes)
    {
        try
        {
            if (exe.Length < 0x100 || exe.ReadUInt16LE(0) != 0x5A4D) return null;
            long pe = exe.ReadUInt32LE(0x3C);
            if (pe < 0 || pe + 0x18 > exe.Length || !Magic(exe, "PE\0\0"u8, pe)) return null;
            int sectionCount = exe.ReadUInt16LE(pe + 6);
            int optSize = exe.ReadUInt16LE(pe + 20);
            long optOffset = pe + 24;
            if (sectionCount is <= 0 or > 96 || optSize < 0x70 || optOffset + optSize + sectionCount * 40L > exe.Length)
                return null;
            ushort optMagic = exe.ReadUInt16LE(optOffset);
            long dataDirOffset = optOffset + (optMagic == 0x20B ? 112 : 96);
            if (dataDirOffset + 24 > optOffset + optSize) return null;
            uint resRva = exe.ReadUInt32LE(dataDirOffset + 16);
            if (resRva == 0) return null;

            var sections = new (uint Va, uint Span, uint Raw)[sectionCount];
            long secPos = optOffset + optSize;
            for (int i = 0; i < sectionCount; i++, secPos += 40)
            {
                uint vsz = exe.ReadUInt32LE(secPos + 8);
                uint va = exe.ReadUInt32LE(secPos + 12);
                uint rsz = exe.ReadUInt32LE(secPos + 16);
                uint raw = exe.ReadUInt32LE(secPos + 20);
                sections[i] = (va, Math.Max(vsz, rsz), raw);
            }

            long RvaToOffset(uint rva)
            {
                foreach (var (va, span, raw) in sections)
                    if (rva >= va && rva < va + span)
                        return raw + (rva - va);
                return -1;
            }

            long resBase = RvaToOffset(resRva);
            if (resBase < 0 || resBase + 16 > exe.Length) return null;

            byte[]? FindRcData(string targetName)
            {
                int typeNamed = exe.ReadUInt16LE(resBase + 12);
                int typeIds = exe.ReadUInt16LE(resBase + 14);
                int typeTotal = Math.Min(typeNamed + typeIds, 256);
                for (int i = 0; i < typeTotal; i++)
                {
                    long te = resBase + 16 + i * 8L;
                    if (te + 8 > exe.Length) return null;
                    uint typeId = exe.ReadUInt32LE(te);
                    uint typeSub = exe.ReadUInt32LE(te + 4);
                    if (typeId != 10 || (typeSub & 0x80000000u) == 0) continue; // RT_RCDATA
                    long nameDir = resBase + (typeSub & 0x7FFFFFFFu);
                    if (nameDir + 16 > exe.Length) return null;
                    int nameCount = Math.Min(exe.ReadUInt16LE(nameDir + 12) + exe.ReadUInt16LE(nameDir + 14), 512);
                    for (int j = 0; j < nameCount; j++)
                    {
                        long ne = nameDir + 16 + j * 8L;
                        if (ne + 8 > exe.Length) return null;
                        uint nameField = exe.ReadUInt32LE(ne);
                        uint nameSub = exe.ReadUInt32LE(ne + 4);
                        if ((nameField & 0x80000000u) == 0 || (nameSub & 0x80000000u) == 0) continue;
                        long strOff = resBase + (nameField & 0x7FFFFFFFu);
                        if (strOff + 2 > exe.Length) continue;
                        int chLen = exe.ReadUInt16LE(strOff);
                        if (chLen <= 0 || chLen > 64 || strOff + 2 + chLen * 2L > exe.Length) continue;
                        string resName = Wide.GetString(exe.ReadBytesAt(strOff + 2, chLen * 2));
                        if (!string.Equals(resName, targetName, StringComparison.OrdinalIgnoreCase)) continue;
                        long langDir = resBase + (nameSub & 0x7FFFFFFFu);
                        if (langDir + 24 > exe.Length) return null;
                        uint dataEntryRel = exe.ReadUInt32LE(langDir + 20);
                        long dataEntry = resBase + (dataEntryRel & 0x7FFFFFFFu);
                        if (dataEntry + 8 > exe.Length) return null;
                        long dataOff = RvaToOffset(exe.ReadUInt32LE(dataEntry));
                        uint dataLen = exe.ReadUInt32LE(dataEntry + 4);
                        if (dataOff < 0 || dataLen == 0 || dataLen > maxBytes || dataOff + dataLen > exe.Length) return null;
                        return exe.ReadBytesAt(dataOff, (int)dataLen);
                    }
                }
                return null;
            }

            byte[]? tform = FindRcData("TFORM1");
            if (tform is not null && tform.AsSpan().StartsWith("TPF0"u8))
            {
                int iconProp = tform.AsSpan().IndexOf("IconKeyImage"u8);
                if (iconProp >= 0)
                {
                    int ticon = tform.AsSpan(iconProp).IndexOf("\x05TIcon"u8);
                    if (ticon >= 0)
                    {
                        int keyStart = iconProp + ticon + 6;
                        if (keyStart + 0x100 <= tform.Length)
                            return tform.AsSpan(keyStart, 0x100).ToArray();
                    }
                }
            }
            return null;
        }
        catch (Exception e) when (BadInput(e) || e is IOException or FormatFailure)
        {
            return null;
        }
    }

    private static (IQlieCipher Cipher, QlieEntry[] Entries) ReadV1Index(
        byte[] index, int count, long dataEnd, OperationContext context)
    {
        IQlieCipher[] candidates =
        [
            new QlieCipherV1(),
            new QlieCipherV2(withHash: false, arcKey: 0),
            new QlieCipherV2(withHash: true, arcKey: 0)
        ];
        foreach (var candidate in candidates)
        {
            var entries = ReadEntries(null, index, count, dataEnd, candidate, keyFile: null, usePackKeyfile: false, context,
                requireExactEnd: true);
            if (entries is not null) return (candidate, entries);
        }
        throw new InvalidDataException("Malformed QLIE v1.0 index.");
    }

    private static bool IsSafeRelativePath(string path)
    {
        if (path.Length == 0) return true;
        if (path[0] is '/' or '\\') return false;
        if (path.Contains(':', StringComparison.Ordinal) || path.Contains('\0', StringComparison.Ordinal)) return false;
        foreach (string seg in path.Split(['/', '\\']))
        {
            if (seg == "..") return false;
        }
        return true;
    }

    private static QlieEntry[]? ReadEntries(
        IBinarySource? source,
        byte[] index,
        int count,
        long dataEnd,
        IQlieCipher cipher,
        byte[]? keyFile,
        bool usePackKeyfile,
        OperationContext context,
        bool requireExactEnd = false)
    {
        int stride = cipher.HasHash ? 28 : 24;
        int charWidth = cipher.IsUnicode ? 2 : 1;
        bool readPackKeyfile = usePackKeyfile && source is not null && cipher is QlieCipherV30 or QlieCipherV31;
        byte[]? activeKeyFile = keyFile;

        var entries = new QlieEntry[count];
        int cursor = 0;
        for (int i = 0; i < count; i++)
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            if (cursor + 2 > index.Length) return null;
            int units = U16(index, cursor);
            if (units is <= 0 or > 256) return null;
            int nameLen = units * charWidth;
            if (cursor + 2 + nameLen + stride > index.Length) return null;

            byte[] rawName = index.AsSpan(cursor + 2, nameLen).ToArray();
            string path;
            try
            {
                // DecryptName mutates rawName in-place — matching GARbro-Mod, where V3.0
                // hashes the decrypted Shift-JIS bytes stored in entry.RawName!
                path = cipher.DecryptName(rawName);
            }
            catch (DecoderFallbackException)
            {
                return null;
            }
            if (!IsSafeRelativePath(path)) return null;
            if (string.IsNullOrWhiteSpace(path) || path.Any(char.IsControl))
                path = FormattableString.Invariant($"entry-{i:D6}.bin");

            cursor += 2 + nameLen;
            long offset = BinaryPrimitives.ReadInt64LittleEndian(index.AsSpan(cursor));
            uint size = U32(index, cursor + 8);
            uint unpacked = U32(index, cursor + 12);
            int compressed = I32(index, cursor + 16);
            int protection = I32(index, cursor + 20);
            cursor += stride;

            if (offset < 0 || checked(offset + size) > dataEnd) return null;
            if (compressed is not (0 or 1) || (compressed == 0 && unpacked != size)) return null;

            var entry = new QlieEntry(path, rawName, offset, size, unpacked, compressed != 0, protection, activeKeyFile);
            if (readPackKeyfile && source is not null && path.Contains("pack_keyfile", StringComparison.OrdinalIgnoreCase))
            {
                if (size <= context.Limits.MaxIndexBytes && unpacked <= context.Limits.MaxIndexBytes)
                {
                    byte[] pkBytes = DecodeEntryBytes(source, entry, cipher, context);
                    if (pkBytes.Length >= 7 && pkBytes.AsSpan().StartsWith("KeyFile"u8))
                    {
                        activeKeyFile = pkBytes;
                        readPackKeyfile = false;
                    }
                }
            }
            entries[i] = entry;
        }
        if (requireExactEnd && cursor != index.Length) return null;
        return entries;
    }

    private static byte[] DecodeEntryBytes(IBinarySource source, QlieEntry item, IQlieCipher cipher, OperationContext context)
    {
        long budget = context.Limits.MaxMemoryCacheBytes;
        Size((long)item.Size + (item.Packed ? item.Unpacked : 0L), budget);
        byte[] data = source.ReadBytesAt(item.Offset, (int)item.Size);
        if (item.EncryptionMethod != 0)
            cipher.DecryptEntry(data, item, data.Length);
        if (item.Packed)
            data = Unpack(data, item.Unpacked, context);
        return data;
    }

    private static byte[] Unpack(byte[] input, uint unpacked, OperationContext context)
    {
        Require(input.Length >= 12 && U32(input, 0) == 0xff435031 && U32(input, 8) == unpacked,
            "Invalid QLIE 1PC stream header.");
        bool shortCount = (input[4] & 1) != 0;
        var output = new byte[unpacked];
        int p = 12, written = 0;
        Span<byte> left = stackalloc byte[256];
        Span<byte> right = stackalloc byte[256];
        Span<byte> stack = stackalloc byte[256];
        while (p < input.Length)
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            for (int i = 0; i < 256; i++) left[i] = (byte)i;
            for (int i = 0; i < 256;)
            {
                Require(p < input.Length, "Truncated QLIE dictionary.");
                int run = input[p++];
                if (run > 127)
                {
                    i += run - 127;
                    if (i >= 256) break;
                    run = 0;
                }
                Require(run < 256 - i);
                for (int j = 0; j <= run; j++, i++)
                {
                    Require(p < input.Length, "Truncated QLIE dictionary entry.");
                    left[i] = input[p++];
                    if (left[i] != i)
                    {
                        Require(p < input.Length, "Truncated QLIE dictionary pair.");
                        right[i] = input[p++];
                    }
                }
            }
            int countSize = shortCount ? 2 : 4;
            Bounds(p, countSize, input.Length);
            int count = shortCount ? U16(input, p) : I32(input, p);
            p += countSize;
            Bounds(p, count, input.Length);
            int end = p + count, depth = 0;
            while (p < end || depth != 0)
            {
                if ((written & 0x3fff) == 0) context.CancellationToken.ThrowIfCancellationRequested();
                byte code = depth == 0 ? input[p++] : stack[--depth];
                int steps = 0;
                while (left[code] != code)
                {
                    Require(++steps < 256 && depth < stack.Length, "Cyclic QLIE byte pair.");
                    stack[depth++] = right[code];
                    code = left[code];
                }
                Require(written < output.Length, "QLIE output overflow.");
                output[written++] = code;
            }
        }
        Require(written == output.Length, "QLIE output size mismatch.");
        return output;
    }

    private static bool TryParseOptionalKey(string? text, out byte[]? key, out bool explicitEmpty)
    {
        key = null;
        explicitEmpty = false;
        if (text is null) return false;
        string trimmed = text.Trim();
        if (trimmed.Length == 0 || string.Equals(trimmed, "none", StringComparison.OrdinalIgnoreCase))
        {
            explicitEmpty = true;
            return true;
        }
        string hex = trimmed.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? trimmed[2..] : trimmed;
        if (hex.Length % 2 == 0 && hex.All(Uri.IsHexDigit))
        {
            key = Convert.FromHexString(hex);
            return true;
        }
        try
        {
            key = Convert.FromBase64String(trimmed);
            return true;
        }
        catch (FormatException)
        {
            throw new InvalidDataException("Invalid QLIE key encoding (expected hex or base64).");
        }
    }

    // Safe MMX packed arithmetic helpers (zero unsafe code).
    private static ulong PAddB(ulong a, ulong b)
    {
        ulong r = 0;
        for (int s = 0; s < 64; s += 8)
            r |= ((((a >> s) & 0xFF) + ((b >> s) & 0xFF)) & 0xFF) << s;
        return r;
    }

    private static ulong PAddW(ulong a, ulong b)
    {
        ulong r = 0;
        for (int s = 0; s < 64; s += 16)
            r |= ((((a >> s) & 0xFFFF) + ((b >> s) & 0xFFFF)) & 0xFFFF) << s;
        return r;
    }

    private static ulong PAddD(ulong a, ulong b)
    {
        uint lo = unchecked((uint)a + (uint)b);
        uint hi = unchecked((uint)(a >> 32) + (uint)(b >> 32));
        return lo | ((ulong)hi << 32);
    }

    private static ulong PSllD(ulong a, int shift)
    {
        uint lo = (uint)a << shift;
        uint hi = (uint)(a >> 32) << shift;
        return lo | ((ulong)hi << 32);
    }

    private static ulong PSrlD(ulong a, int shift)
    {
        uint lo = (uint)a >> shift;
        uint hi = (uint)(a >> 32) >> shift;
        return lo | ((ulong)hi << 32);
    }

    private interface IQlieCipher
    {
        bool IsUnicode { get; }
        bool HasHash { get; }
        string DecryptName(byte[] name);
        void DecryptEntry(byte[] data, QlieEntry entry, int declaredLength);
    }

    private sealed class QlieCipherV1 : IQlieCipher
    {
        private const int NameKey = 0xC4;
        public bool IsUnicode => false;
        public bool HasHash => false;

        public string DecryptName(byte[] name)
        {
            int key = NameKey ^ 0x3E;
            for (int k = 0; k < name.Length; k++)
                name[k] ^= (byte)(((k + 1) ^ key) + k + 1);
            return Sjis.GetString(name);
        }

        public void DecryptEntry(byte[] data, QlieEntry entry, int declaredLength)
        {
            ulong hash = 0xA73C5F9DA73C5F9Dul;
            ulong xor = 0xFEC9753Eul;
            xor |= xor << 32;
            int blocks = data.Length / 8;
            for (int i = 0; i < blocks; i++)
            {
                int o = i * 8;
                hash = PAddD(hash, 0xCE24F523CE24F523ul) ^ xor;
                xor = BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(o)) ^ hash;
                BinaryPrimitives.WriteUInt64LittleEndian(data.AsSpan(o), xor);
            }
        }
    }

    private class QlieCipherV2(bool withHash, uint arcKey, int nameKey = 0xC4) : IQlieCipher
    {
        public uint ArcKey { get; } = arcKey;
        public virtual bool IsUnicode => false;
        public bool HasHash => withHash;

        public virtual string DecryptName(byte[] name)
        {
            int key = name.Length + (nameKey ^ 0x3E);
            for (int k = 0; k < name.Length; k++)
                name[k] ^= (byte)(((k + 1) ^ key) + k + 1);
            return Sjis.GetString(name);
        }

        public virtual void DecryptEntry(byte[] data, QlieEntry entry, int declaredLength)
        {
            ulong hash = 0xA73C5F9DA73C5F9Dul;
            ulong xor = unchecked(((uint)declaredLength + ArcKey) ^ 0xFEC9753Eu);
            xor |= xor << 32;
            int blocks = data.Length / 8;
            for (int i = 0; i < blocks; i++)
            {
                int o = i * 8;
                hash = PAddD(hash, 0xCE24F523CE24F523ul) ^ xor;
                xor = BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(o)) ^ hash;
                BinaryPrimitives.WriteUInt64LittleEndian(data.AsSpan(o), xor);
            }
        }
    }

    private sealed class QlieCipherV30(uint arcKey, byte[]? gameKeyData) : QlieCipherV2(withHash: true, arcKey, nameKey: (int)arcKey)
    {
        private readonly byte[]? _gameKey = gameKeyData;

        internal static uint ComputeArcKey(ReadOnlySpan<byte> data)
        {
            ulong hash = 0, key = 0;
            int blocks = data.Length / 8;
            for (int i = 0; i < blocks; i++)
            {
                hash = PAddW(hash, 0x0307030703070307ul);
                key = PAddW(key, BinaryPrimitives.ReadUInt64LittleEndian(data[(i * 8)..]) ^ hash);
            }
            return (uint)(key ^ (key >> 32)) & 0x0FFFFFFFu;
        }

        public override void DecryptEntry(byte[] data, QlieEntry entry, int declaredLength)
        {
            if (entry.KeyFile is null || (_gameKey is not null && _gameKey.Length == 0))
            {
                base.DecryptEntry(data, entry, declaredLength);
                return;
            }
            if (data.Length < 8) return;

            uint length = (uint)declaredLength;
            uint hash = 0x85F532u;
            uint seed = 0x33F641u;
            byte[] fileName = entry.RawName;
            for (uint i = 0; i < fileName.Length; i++)
            {
                hash = unchecked(hash + (i & 0xFFu) * fileName[i]);
                seed ^= hash;
            }
            seed = unchecked(seed + (ArcKey ^ (7u * (length & 0xFFFFFFu) + length + hash + (hash ^ length ^ 0x8F32DCu))));
            seed = unchecked(9u * (seed & 0xFFFFFFu));
            if (_gameKey is not null) seed ^= 0x453Au;

            var mt = new QlieMersenneTwister(seed);
            mt.XorState(entry.KeyFile);
            if (_gameKey is not null) mt.XorState(_gameKey);

            ulong[] table = new ulong[16];
            for (int i = 0; i < 16; i++) table[i] = mt.Rand64();
            for (int i = 0; i < 9; i++) mt.Rand();

            ulong hash64 = mt.Rand64();
            uint t = mt.Rand() & 0xFu;
            int qwords = data.Length / 8;
            for (int i = 0; i < qwords; i++)
            {
                int o = i * 8;
                hash64 = PAddD(hash64 ^ table[t], table[t]);
                ulong d = BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(o)) ^ hash64;
                BinaryPrimitives.WriteUInt64LittleEndian(data.AsSpan(o), d);
                hash64 = PAddB(hash64, d) ^ d;
                hash64 = PAddW(PSllD(hash64, 1), d);
                t = (t + 1) & 0xFu;
            }
        }
    }

    private sealed class QlieCipherV31(uint arcKey) : IQlieCipher
    {
        public bool IsUnicode => true;
        public bool HasHash => true;

        internal static uint ComputeArcKey(ReadOnlySpan<byte> data)
        {
            ulong hash = 0, key = 0;
            int blocks = data.Length / 8;
            for (int i = 0; i < blocks; i++)
            {
                hash = PAddW(hash, 0xA35793A7A35793A7ul);
                key = PAddW(key, BinaryPrimitives.ReadUInt64LittleEndian(data[(i * 8)..]) ^ hash);
                key = PSllD(key, 3) | PSrlD(key, 29);
            }
            int v = (short)key * (short)(key >> 32) + (short)(key >> 16) * (short)(key >> 48);
            return (uint)v & 0x0FFFFFFFu;
        }

        public string DecryptName(byte[] name)
        {
            int charCount = name.Length / 2;
            int hash = (charCount * charCount) ^ charCount;
            hash ^= 0x3E13 ^ (int)(arcKey >> 16) ^ (int)arcKey;
            hash &= 0xFFFF;
            int key = hash;
            for (int i = 0; i < charCount; i++)
            {
                key = unchecked(hash + i + 8 * key);
                name[i * 2] ^= (byte)key;
                name[i * 2 + 1] ^= (byte)(key >> 8);
            }
            return Wide.GetString(name);
        }

        public void DecryptEntry(byte[] data, QlieEntry entry, int declaredLength)
        {
            if (entry.EncryptionMethod == 0 || data.Length < 8) return;
            if (entry.EncryptionMethod == 1)
                DecryptV1(data, entry.Path, (uint)declaredLength);
            else
                DecryptV2(data, entry.Path, (uint)declaredLength, entry.KeyFile);
        }

        private void DecryptV1(byte[] data, string fileName, uint length)
        {
            uint hash = 0x85F532u;
            uint seed = 0x33F641u;
            for (int i = 0; i < fileName.Length; i++)
            {
                hash = unchecked(hash + ((uint)fileName[i] << (i & 7)));
                seed ^= hash;
            }
            seed = unchecked(seed + (arcKey ^ (7u * (length & 0xFFFFFFu) + length + hash + (hash ^ length ^ 0x8F32DCu))));
            seed = unchecked(9u * (seed & 0xFFFFFFu));
            uint[] table = GenerateTable(0x20, seed, 0x8DF21431u);
            uint k = 2u * (table[0xD] & 0xFu);
            ulong hash64 = table[6] | ((ulong)table[7] << 32);
            int qwords = data.Length / 8;
            for (int i = 0; i < qwords; i++)
            {
                int o = i * 8;
                ulong t = table[k] | ((ulong)table[k + 1] << 32);
                hash64 = PAddD(hash64 ^ t, t);
                ulong d = BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(o)) ^ hash64;
                BinaryPrimitives.WriteUInt64LittleEndian(data.AsSpan(o), d);
                hash64 = PAddB(hash64, d) ^ d;
                hash64 = PAddW(PSllD(hash64, 1), d);
                k = (k + 2) & 0x1Fu;
            }
        }

        private void DecryptV2(byte[] data, string fileName, uint length, byte[]? keyFile)
        {
            uint hash = 0x86F7E2u;
            uint seed = 0x4437F1u;
            for (int i = 0; i < fileName.Length; i++)
            {
                hash = unchecked(hash + ((uint)fileName[i] << (i & 7)));
                seed ^= hash;
            }
            seed = unchecked(seed + (arcKey ^ (13u * (length & 0xFFFFFFu) + length + hash + (hash ^ length ^ 0x56E213u))));
            seed = unchecked(13u * (seed & 0xFFFFFFu));
            uint[] table = GenerateTable(0x20, seed, 0x8A77F473u);
            byte[] keyData = GenerateKeyData(keyFile);

            int k = (8 * ((int)table[8] & 0xD)) & 0x7F;
            ulong hash64 = table[6] | ((ulong)table[7] << 32);
            int qwords = data.Length / 8;
            for (int i = 0; i < qwords; i++)
            {
                int o = i * 8;
                int ti = 2 * (k & 0xF);
                ulong t = (table[ti] | ((ulong)table[ti + 1] << 32))
                    ^ BinaryPrimitives.ReadUInt64LittleEndian(keyData.AsSpan(8 * k));
                hash64 = PAddD(hash64 ^ t, t);
                ulong d = BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(o)) ^ hash64;
                BinaryPrimitives.WriteUInt64LittleEndian(data.AsSpan(o), d);
                hash64 = PAddB(hash64, d) ^ d;
                hash64 = PAddW(PSllD(hash64, 1), d);
                k = (k + 1) & 0x7F;
            }
        }

        private static uint[] GenerateTable(int length, uint seed, uint key)
        {
            var table = new uint[length];
            for (int i = 0; i < length; i++)
            {
                ulong x = (ulong)key * (seed ^ key);
                seed = unchecked((uint)(x >> 32) + (uint)x);
                table[i] = seed;
            }
            return table;
        }

        private static byte[] GenerateKeyData(byte[]? keyFile)
        {
            var keyData = new byte[0x400];
            for (int i = 0; i < 0x100; i++)
            {
                int v = (i % 3 != 0) ? (i + 7) * -(i + 3) : (i + 7) * (i + 3);
                BinaryPrimitives.WriteInt32LittleEndian(keyData.AsSpan(i * 4), v);
            }
            if (keyFile is { Length: >= 128 })
            {
                int k = keyFile[49] % 73 + 128;
                int l = keyFile[79] % 7 + 7;
                for (int i = 0; i < keyData.Length; i++)
                {
                    k = (k + l) % keyFile.Length;
                    keyData[i] ^= keyFile[k];
                }
            }
            return keyData;
        }
    }

    private sealed class QlieMersenneTwister
    {
        private const int StateLength = 64;
        private const int StateM = 39;
        private const uint MatrixA = 0x9908B0DFu;
        private const uint SignMask = 0x80000000u;
        private const uint LowerMask = 0x7FFFFFFFu;

        private readonly uint[] _mt = new uint[StateLength];
        private int _mti = StateLength;

        internal QlieMersenneTwister(uint seed)
        {
            _mt[0] = seed;
            for (_mti = 1; _mti < StateLength; _mti++)
                _mt[_mti] = unchecked(0x6611BC19u * (_mt[_mti - 1] ^ (_mt[_mti - 1] >> 30)) + (uint)_mti);
        }

        internal void XorState(byte[] hash)
        {
            int count = Math.Min(hash.Length / 4, StateLength);
            for (int i = 0; i < count; i++)
                _mt[i] ^= BinaryPrimitives.ReadUInt32LittleEndian(hash.AsSpan(i * 4));
        }

        internal uint Rand()
        {
            if (_mti >= StateLength)
            {
                int kk = 0;
                for (; kk < StateLength - StateM; kk++)
                {
                    uint y1 = (_mt[kk] & SignMask) | ((_mt[kk + 1] & LowerMask) >> 1);
                    _mt[kk] = _mt[kk + StateM] ^ y1 ^ ((_mt[kk + 1] & 1) != 0 ? MatrixA : 0u);
                }
                for (; kk < StateLength - 1; kk++)
                {
                    uint y1 = (_mt[kk] & SignMask) | ((_mt[kk + 1] & LowerMask) >> 1);
                    _mt[kk] = _mt[kk + StateM - StateLength] ^ y1 ^ ((_mt[kk + 1] & 1) != 0 ? MatrixA : 0u);
                }
                uint yLast = (_mt[StateLength - 1] & SignMask) | ((_mt[0] & LowerMask) >> 1);
                _mt[StateLength - 1] = _mt[StateM - 1] ^ yLast ^ ((_mt[kk - 1] & 1) != 0 ? MatrixA : 0u);
                _mti = 0;
            }
            uint y = _mt[_mti++];
            y ^= y >> 11;
            y ^= (y << 7) & 0x9C4F88E3u;
            y ^= (y << 15) & 0xE7F70000u;
            y ^= y >> 18;
            return y;
        }

        internal ulong Rand64()
        {
            ulong lo = Rand();
            return lo | ((ulong)Rand() << 32);
        }
    }

    private sealed class Session(
        QliePackArchiveFormat format,
        string name,
        IBinarySource source,
        string version,
        IQlieCipher cipher,
        QlieEntry[] entries,
        bool hasKeyFile) : IArchiveSession
    {
        private int _disposed;
        public string FormatId => format.FormatId;
        public string EngineFamily => format.EngineFamily;
        public string SourceName => name;
        public IReadOnlyDictionary<string, string> Metadata { get; } = new Dictionary<string, string>
        {
            ["qlieVersion"] = version,
            ["hasKeyFile"] = hasKeyFile.ToString(CultureInfo.InvariantCulture)
        };

        public async IAsyncEnumerable<ArchiveEntry> EnumerateEntriesAsync(OperationContext context)
        {
            await Task.CompletedTask;
            for (int i = 0; i < entries.Length; i++)
            {
                ObjectDisposedException.ThrowIf(_disposed != 0, this);
                context.CancellationToken.ThrowIfCancellationRequested();
                var item = entries[i];
                yield return new(new(i), item.Path, item.Path.Replace('\\', '/'), item.Size, item.Unpacked,
                    ArchiveEntryCapabilities.Extract | ArchiveEntryCapabilities.RandomAccess);
            }
        }

        public ValueTask<Result<IBinarySource>> OpenEntrySourceAsync(ArchiveEntryId entryId, OperationContext context)
        {
            ObjectDisposedException.ThrowIf(_disposed != 0, this);
            context.CancellationToken.ThrowIfCancellationRequested();
            try
            {
                Require(entryId.Value >= 0 && entryId.Value < entries.Length);
                var item = entries[(int)entryId.Value];
                if (item.Unpacked > context.Limits.MaxExtractionBytes)
                    throw new FormatFailure(DiagnosticCode.ResourceLimitExceeded, "QLIE entry exceeds extraction budget.");
                if (item.EncryptionMethod == 0 && !item.Packed)
                    return ValueTask.FromResult(Result<IBinarySource>.Ok(source.Slice(item.Offset, item.Size)));
                byte[] decoded = DecodeEntryBytes(source, item, cipher, context);
                return ValueTask.FromResult(Result<IBinarySource>.Ok(new MemoryBinarySource(decoded)));
            }
            catch (UnauthorizedAccessException e)
            { return ValueTask.FromResult(Result<IBinarySource>.Fail(DiagnosticCode.IoError, e.Message, name)); }
            catch (Exception e) when (BadInput(e) || e is FormatFailure or IOException)
            { return ValueTask.FromResult(Failure<IBinarySource>(e, name)); }
        }

        public async ValueTask<Result<Stream>> OpenEntryStreamAsync(ArchiveEntryId entryId, OperationContext context)
        {
            var result = await OpenEntrySourceAsync(entryId, context).ConfigureAwait(false);
            if (!result.IsSuccess) return result.MapFailure<Stream>();
            using var entry = result.Value;
            return Result<Stream>.Ok(new BinarySourceReadStream(entry));
        }

        public ValueTask DisposeAsync() => Interlocked.Exchange(ref _disposed, 1) == 0
            ? source.DisposeAsync() : ValueTask.CompletedTask;
    }
}
