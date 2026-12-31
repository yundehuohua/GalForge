namespace GalForge.Engines.Classic;

public sealed class AliceAldArchiveFormat() : ClassicArchive("archive.alicesoft.ald", "AliceSoft ALD", "AliceSoft / System 3.x", ".ald")
{
    protected override bool AllowEmptyArchive => true;

    public override FormatProbeHints ProbeHints => FormatProbeHints.ByExtension;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits) =>
        Extension(name) && s.Length >= 528 && limits.MaxProbeBytes >= 8 && (s.Length - 16) % 256 == 0 &&
        Magic(s, "NL\x01\0\x10\0\0\0"u8, s.Length - 16);

    private static long Page(byte[] table, int p) =>
        (table[p] | table[p + 1] << 8 | table[p + 2] << 16) * 256L;

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        long footer = s.Length - 16;
        long length = (s.ReadUInt32LE(0) & 0xffffff) * 256L;
        Require(length >= 256 && length <= footer);
        var table = Bytes(s, 0, length, c.Limits.MaxIndexBytes);
        long used = length;
        int yielded = 0;
        bool sawEofSentinel = false;
        for (int p = 3; p + 2 < table.Length; p += 3)
        {
            long pos = Page(table, p);
            if (pos == 0 || pos == footer)
            {
                if (pos == footer) sawEofSentinel = true;
                break;
            }
            long next = p + 5 < table.Length ? Page(table, p + 3) : 0;
            if (next == 0) next = footer;
            Require(pos >= length && pos < next && next <= footer);
            int header = Size(s.ReadUInt32LE(pos), 32768);
            Require(header > 16);
            Size(used += header, c.Limits.MaxIndexBytes);
            long len = s.ReadUInt32LE(pos + 4);
            Bounds(pos + header, len, next);
            yielded++;
            yield return new(NameLenient(Bytes(s, pos + 16, header - 16, 32768)), pos + header, len);
        }
        Require(yielded > 0 || sawEofSentinel, "Empty archive.");
    }
}

public sealed class FpkArchiveFormat() : ClassicArchive("archive.fpk.chunked", "fPK", "fPK", ".pk")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("fPK "u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits) =>
        s.Length >= 64 && limits.MaxProbeBytes >= 12 && Magic(s, "fPK "u8) && Magic(s, "cLST"u8, 8) && s.ReadUInt32LE(4) == s.Length;

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        long names = 8L + s.ReadUInt32LE(12);
        if (s.ReadUInt32LE(28) != 0)
            throw new FormatFailure(DiagnosticCode.UnsupportedVariant, "Unsupported fPK directory encoding.");
        int count = Size(s.ReadUInt32LE(24), c.Limits.MaxEntryCount);
        Require(s.ReadUInt32LE(16) == 24 && names == 32 + 12L * count && Magic(s, "cNAM"u8, names));
        long data = names + s.ReadUInt32LE(names + 4);
        Require(s.ReadUInt32LE(names + 8) == 20 && data >= names + 20 && Magic(s, "cDAT"u8, data));
        Require(s.ReadUInt32LE(data + 8) == 12 && data + s.ReadUInt32LE(data + 4) == s.Length);
        var t = Bytes(s, 0, data, c.Limits.MaxIndexBytes);
        long used = data;
        for (int p = 32; p < names; p += 12)
        {
            int at = Size(names + 20 + U32(t, p), t.Length);
            int length = t.AsSpan(at, Math.Min(32768, t.Length - at)).IndexOf((byte)0);
            Require(length > 0);
            Size(used += length, c.Limits.MaxIndexBytes);
            yield return new(Sjis.GetString(t, at, length), data + 12 + U32(t, p + 4), U32(t, p + 8));
        }
    }
}

public sealed class EntisNoaArchiveFormat() : ClassicArchive("archive.entis.noa", "Entis NOA", "Entis GLS", ".noa")
{
    private const int MaxPathChars = 4096;
    private const int MaxDirDepth = 32;
    private const string PasswordKeyName = "entis_noa_password";
    private readonly record struct DirFrame(long BaseOffset, long DataOffset, long DataLength, string Prefix, int Depth);

    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("Entis\x1a"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits) =>
        s.Length >= 84 && limits.MaxProbeBytes >= 72 &&
        Magic(s, "Entis\x1a"u8) && Magic(s, "ERISA-Archive"u8, 16) && Magic(s, "DirEntry"u8, 64);

    public override async ValueTask<Result<IArchiveSession>> OpenAsync(
        string virtualName, IBinarySource source, OperationContext context)
    {
        context.CancellationToken.ThrowIfCancellationRequested();
        if (Matches(virtualName, source, context.Limits) && HasEncryptedEntries(source, context))
        {
            var passwords = new List<string>();
            string? explicitPassword = Key(context, PasswordKeyName);
            if (!string.IsNullOrEmpty(explicitPassword)) passwords.Add(explicitPassword);
            if (context.CompanionResolver is not null)
            {
                foreach (string candidate in await EntisNoaCompanionKeys.CollectAsync(virtualName, context)
                    .ConfigureAwait(false))
                {
                    if (!passwords.Contains(candidate, StringComparer.Ordinal)) passwords.Add(candidate);
                }
            }
            if (passwords.Count > 0)
            {
                var provider = new CombinedKeyProvider(context.Keys, PasswordKeyName,
                    string.Join('\n', passwords));
                context = CopyContext(context, provider);
            }
        }
        return await base.OpenAsync(virtualName, source, context).ConfigureAwait(false);
    }

    private static OperationContext CopyContext(OperationContext source, IKeyMaterialProvider keys) => new()
    {
        CancellationToken = source.CancellationToken,
        Progress = source.Progress,
        Limits = source.Limits,
        CompanionResolver = source.CompanionResolver,
        Diagnostics = source.Diagnostics,
        Keys = keys,
        TempDirectory = source.TempDirectory,
    };

    private readonly record struct EncryptedTarget(string Name, long DataOffset, long Stored,
        long Size, uint Mode, byte[] Extra);

    private static bool HasEncryptedEntries(IBinarySource s, OperationContext c) =>
        TryFindEncryptedTarget(s, c, out _);

    /// <summary>
    /// Validates a candidate password against the first encrypted entry without loading the
    /// entire archive into a session. SimpleCrypt32 modes are authenticated by their CRC-32;
    /// BSHF modes are checked against the Entis signature of the decrypted payload.
    /// </summary>
    internal static bool ValidatePassword(IBinarySource s, string password, OperationContext c)
    {
        if (string.IsNullOrEmpty(password) || !TryFindEncryptedTarget(s, c, out var target)) return false;
        byte[] passwordBytes = Utf8.GetBytes(password);
        if (passwordBytes.Length == 0) return false;
        try
        {
            bool simple = (target.Mode & 0x20000000u) != 0;
            bool bshf = (target.Mode & 0x40000000u) != 0;
            bool erisa = (target.Mode & 0x80000010u) == 0x80000010u;
            if (simple && !bshf)
            {
                if (target.Stored >= 16 && LooksLikeEntisEntry(target.Name))
                {
                    byte[] head = s.ReadBytesAt(target.DataOffset, 8);
                    uint seed = target.Extra.Length >= 8
                        ? BinaryPrimitives.ReadUInt32LittleEndian(target.Extra.AsSpan(4)) : 0u;
                    if (!EntisNoaCrypto.HasEntisPrefix(head, passwordBytes, seed)) return false;
                }
                _ = DecodeEncrypted(s, target.DataOffset, target.Stored, target.Size, target.Mode,
                    target.Extra, [password], c);
                return true;
            }
            if (!LooksLikeEntisEntry(target.Name)) return false;
            byte[] payload = Bytes(s, target.DataOffset, target.Stored, c.Limits.MaxExtractionBytes,
                c.CancellationToken);
            byte[] plain = EntisNoaCrypto.BshfDecrypt(payload, passwordBytes);
            if (erisa) plain = EntisNoaCrypto.ErisaNExpand(plain, target.Size, c, trailingChecksum: false);
            return plain.Length >= 8 && plain.AsSpan(0, 6).SequenceEqual("Entis\x1a"u8);
        }
        catch (Exception e) when (e is InvalidDataException or EndOfStreamException or FormatFailure
            or ArgumentException or OverflowException or FormatException)
        {
            return false;
        }
    }

    private static bool LooksLikeEntisEntry(string name) =>
        name.EndsWith(".noa", StringComparison.OrdinalIgnoreCase) ||
        name.EndsWith(".eri", StringComparison.OrdinalIgnoreCase) ||
        name.EndsWith(".emi", StringComparison.OrdinalIgnoreCase) ||
        name.EndsWith(".csx", StringComparison.OrdinalIgnoreCase) ||
        name.EndsWith(".ems", StringComparison.OrdinalIgnoreCase);

    private static bool TryFindEncryptedTarget(IBinarySource s, OperationContext c, out EncryptedTarget target)
    {
        target = default;
        try
        {
            long rootLength = BinaryPrimitives.ReadInt64LittleEndian(s.ReadBytesAt(72, 8));
            Bounds(80, rootLength, s.Length);
            int maxDepth = c.Limits.MaxNestingDepth > 0
                ? Math.Min(MaxDirDepth, c.Limits.MaxNestingDepth) : MaxDirDepth;
            var stack = new Stack<(long BaseOffset, long DataOffset, long DataLength, int Depth)>();
            var visited = new HashSet<long> { 64 };
            stack.Push((64, 80, rootLength, 0));
            while (stack.Count > 0)
            {
                var frame = stack.Pop();
                Size(frame.DataLength, c.Limits.MaxIndexBytes);
                byte[] t = Bytes(s, frame.DataOffset, frame.DataLength, c.Limits.MaxIndexBytes, c.CancellationToken);
                int count = Size(U32(t, 0), c.Limits.MaxEntryCount);
                int p = 4;
                for (int i = 0; i < count; i++)
                {
                    Require(t.Length - p >= 40);
                    long size = BinaryPrimitives.ReadInt64LittleEndian(t.AsSpan(p));
                    uint attr = U32(t, p + 8), mode = U32(t, p + 12);
                    long relOffset = BinaryPrimitives.ReadInt64LittleEndian(t.AsSpan(p + 16));
                    long pos = checked(frame.BaseOffset + relOffset);
                    int extraLen = Size(U32(t, p + 32), t.Length - p - 36);
                    byte[] extra = extraLen > 0
                        ? t.AsSpan(p + 36, Math.Min(extraLen, 8)).ToArray()
                        : [];
                    p = checked(p + 36 + extraLen);
                    int n = Size(U32(t, p), Math.Min(32768, t.Length - p - 4));
                    ReadOnlySpan<byte> rawName = t.AsSpan(p + 4, n);
                    p = checked(p + 4 + n);
                    uint dirFlags = attr & 0x70u;
                    if (dirFlags == 0x10u)
                    {
                        if (frame.Depth < maxDepth && visited.Add(pos) && Magic(s, "DirEntry"u8, pos))
                        {
                            long subLength = BinaryPrimitives.ReadInt64LittleEndian(s.ReadBytesAt(pos + 8, 8));
                            if (subLength >= 4)
                            {
                                Bounds(pos + 16, subLength, s.Length);
                                stack.Push((pos, pos + 16, subLength, frame.Depth + 1));
                            }
                        }
                        continue;
                    }
                    if (dirFlags == 0 && (mode & 0x60000000u) != 0)
                    {
                        string entryName = DecodeEntryName(rawName);
                        long stored = BinaryPrimitives.ReadInt64LittleEndian(s.ReadBytesAt(pos + 8, 8));
                        target = new EncryptedTarget(entryName, pos + 16, stored, size, mode, extra);
                        return true;
                    }
                }
            }
        }
        catch (Exception e) when (BadInput(e) || e is FormatFailure or IOException)
        {
        }
        return false;
    }

    private sealed class CombinedKeyProvider(IKeyMaterialProvider inner, string keyName, string value)
        : IKeyMaterialProvider
    {
        public bool TryGetValue(string engineId, string requestedKey, out string? result)
        {
            if (string.Equals(requestedKey, keyName, StringComparison.OrdinalIgnoreCase) &&
                !string.IsNullOrEmpty(value))
            {
                result = value;
                return true;
            }
            return inner.TryGetValue(engineId, requestedKey, out result);
        }
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        long rootLength = BinaryPrimitives.ReadInt64LittleEndian(s.ReadBytesAt(72, 8));
        Require(rootLength >= 4);
        Bounds(80, rootLength, s.Length);

        int maxDepth = c.Limits.MaxNestingDepth > 0
            ? Math.Min(MaxDirDepth, c.Limits.MaxNestingDepth)
            : MaxDirDepth;

        var items = new List<Item>();
        var stack = new Stack<DirFrame>();
        var visitedDirs = new HashSet<long> { 64 };
        long indexBytesUsed = 0;
        long metadataBytesUsed = 0;

        stack.Push(new DirFrame(64, 80, rootLength, string.Empty, 0));

        while (stack.Count > 0)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            var frame = stack.Pop();
            Size(indexBytesUsed = checked(indexBytesUsed + frame.DataLength), c.Limits.MaxIndexBytes);

            byte[] t = Bytes(s, frame.DataOffset, frame.DataLength, c.Limits.MaxIndexBytes, c.CancellationToken);
            int count = Size(U32(t, 0), c.Limits.MaxEntryCount);
            int p = 4;
            var childDirs = new List<DirFrame>();

            for (int i = 0; i < count; i++)
            {
                if ((i & 63) == 0) c.CancellationToken.ThrowIfCancellationRequested();
                Require(t.Length - p >= 40, "Truncated NOA directory entry.");
                long size = BinaryPrimitives.ReadInt64LittleEndian(t.AsSpan(p));
                uint attr = U32(t, p + 8), mode = U32(t, p + 12);
                long relOffset = BinaryPrimitives.ReadInt64LittleEndian(t.AsSpan(p + 16));
                long pos = checked(frame.BaseOffset + relOffset);
                int extraLen = Size(U32(t, p + 32), t.Length - p - 36);
                byte[] extra = extraLen > 0
                    ? t.AsSpan(p + 36, Math.Min(extraLen, 8)).ToArray()
                    : [];
                p = checked(p + 36 + extraLen);

                Require(t.Length - p >= 4, "Truncated NOA entry name length.");
                int n = Size(U32(t, p), Math.Min(32768, t.Length - p - 4));
                string segment = DecodeEntryName(t.AsSpan(p + 4, n));
                p = checked(p + 4 + n);

                string fullPath = string.IsNullOrEmpty(frame.Prefix) ? segment : $"{frame.Prefix}/{segment}";
                Require(fullPath.Length <= MaxPathChars, "NOA entry path exceeds maximum length.");
                Size(metadataBytesUsed = checked(metadataBytesUsed + fullPath.Length * 2L), c.Limits.MaxMetadataBytes);

                uint dirFlags = attr & 0x70u;
                if (dirFlags != 0)
                {
                    if (dirFlags != 0x10u)
                        throw new FormatFailure(DiagnosticCode.UnsupportedVariant,
                            $"Unsupported NOA directory attribute 0x{attr:X}.");

                    if (frame.Depth >= maxDepth)
                        throw new FormatFailure(DiagnosticCode.ResourceLimitExceeded,
                            $"NOA directory nesting exceeds maximum depth ({maxDepth}).");

                    Require(pos >= 64 && checked(pos + 16) <= s.Length, "NOA subdirectory offset out of range.");
                    Require(visitedDirs.Add(pos), "Cyclic NOA subdirectory reference detected.");
                    Require(Magic(s, "DirEntry"u8, pos), "Missing NOA subdirectory DirEntry signature.");
                    long subLength = BinaryPrimitives.ReadInt64LittleEndian(s.ReadBytesAt(pos + 8, 8));
                    Require(subLength >= 4, "Invalid NOA subdirectory size.");
                    Bounds(pos + 16, subLength, s.Length);
                    childDirs.Add(new DirFrame(pos, pos + 16, subLength, fullPath, frame.Depth + 1));
                    continue;
                }

                Size(items.Count + 1L, c.Limits.MaxEntryCount);
                Require(pos >= 80 && size >= 0 && checked(pos + 16) <= s.Length && Magic(s, "filedata"u8, pos));
                long stored = BinaryPrimitives.ReadInt64LittleEndian(s.ReadBytesAt(pos + 8, 8));
                Require(stored >= 0);
                Bounds(pos + 16, stored, s.Length);
                Require(mode != 0 || stored == size);

                bool supportedMode = mode is 0x00000000u or 0x80000010u or 0x20000000u or
                    0x40000000u or 0xA0000010u or 0xC0000010u;
                if (!supportedMode)
                {
                    string reason = (mode & 0x60000000u) != 0
                        ? $"Encrypted or obfuscated NOA entry encoding (0x{mode:X8})."
                        : $"Unsupported NOA entry encoding (0x{mode:X8}).";
                    items.Add(new Item(fullPath, pos + 16, stored, size, UnavailableReason: reason));
                    continue;
                }

                if (mode == 0x00000000u)
                {
                    items.Add(new Item(fullPath, pos + 16, stored, size));
                    continue;
                }

                if (mode == 0x80000010u)
                {
                    items.Add(stored >= 8
                        ? new Item(fullPath, pos + 16, stored, size,
                            ctx => ErisaNemesisDecoder.Expand(s, pos + 16, stored, size, ctx))
                        : new Item(fullPath, pos + 16, stored, size,
                            UnavailableReason: "Truncated ERISA-N record."));
                    continue;
                }

                bool simple = (mode & 0x20000000u) != 0;
                bool bshf = (mode & 0x40000000u) != 0;
                bool erisaPayload = (mode & 0x80000010u) == 0x80000010u;
                bool malformed = simple
                    ? extra.Length < 8 || stored % 4 != 0 || (!erisaPayload && stored < size)
                    : stored < 36 || (stored - 4) % 32 != 0 || (!erisaPayload && stored - 4 < size);
                if (malformed)
                {
                    items.Add(new Item(fullPath, pos + 16, stored, size,
                        UnavailableReason: "Malformed encrypted NOA entry."));
                    continue;
                }

                string? passwordsText = Key(c, PasswordKeyName);
                string[] passwords = string.IsNullOrEmpty(passwordsText)
                    ? []
                    : passwordsText.Split('\n', StringSplitOptions.RemoveEmptyEntries |
                        StringSplitOptions.TrimEntries);
                if (passwords.Length == 0)
                {
                    items.Add(new Item(fullPath, pos + 16, stored, size, UnavailableReason:
                        $"Encrypted NOA entry (0x{mode:X8}) requires entis_noa_password."));
                    continue;
                }

                byte[] capturedExtra = extra;
                items.Add(new Item(fullPath, pos + 16, stored, size,
                    ctx => DecodeEncrypted(s, pos + 16, stored, size, mode, capturedExtra, passwords, ctx)));
            }

            for (int d = childDirs.Count - 1; d >= 0; d--)
                stack.Push(childDirs[d]);
        }

        return items;
    }

    private static byte[] DecodeEncrypted(IBinarySource s, long dataOffset, long stored, long size,
        uint mode, byte[] extra, string[] passwords, OperationContext c)
    {
        bool simple = (mode & 0x20000000u) != 0;
        bool bshf = (mode & 0x40000000u) != 0;
        bool erisa = (mode & 0x80000010u) == 0x80000010u;
        int expected = Size(size, c.Limits.MaxExtractionBytes);
        byte[] payload = Bytes(s, dataOffset, stored, c.Limits.MaxExtractionBytes, c.CancellationToken);
        bool multiplePasswords = passwords.Length > 1;
        uint seedWord = simple && extra.Length >= 8
            ? BinaryPrimitives.ReadUInt32LittleEndian(extra.AsSpan(4))
            : 0u;
        uint expectedCrc = simple && extra.Length >= 4
            ? BinaryPrimitives.ReadUInt32LittleEndian(extra.AsSpan(0))
            : 0u;

        byte[]? bshfFallback = null;
        foreach (string password in passwords)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            byte[] passwordBytes = Utf8.GetBytes(password);
            if (passwordBytes.Length == 0) continue;
            try
            {
                byte[] plain;
                if (simple && bshf) continue;
                else if (simple)
                    plain = EntisNoaCrypto.SimpleCrypt32Decrypt(payload, passwordBytes, seedWord);
                else
                    plain = EntisNoaCrypto.BshfDecrypt(payload, passwordBytes);

                if (erisa)
                {
                    // The encrypted payload (post-decryption) is the complete ERISA-N stream;
                    // unlike raw 0x80000010 entries there is no trailing 4-byte field to skip.
                    plain = EntisNoaCrypto.ErisaNExpand(plain, expected, c, trailingChecksum: false);
                }
                else
                {
                    if (plain.Length < expected) continue;
                    if (plain.Length > expected) plain = plain.AsSpan(0, expected).ToArray();
                }

                if (simple && EntisNoaCrypto.Crc32(plain) != expectedCrc) continue;
                if (!simple && !erisa)
                {
                    // BSHF has no checksum, so when several candidates are available prefer
                    // the one that produces a recognisable Entis signature (NOA/ERI/EMI).
                    if (multiplePasswords && LooksLikeEntisData(plain)) return plain;
                    bshfFallback ??= plain;
                    continue;
                }
                return plain;
            }
            catch (Exception e) when (e is InvalidDataException or EndOfStreamException
                or FormatFailure or ArgumentException or OverflowException)
            {
                // Wrong password candidates are skipped.
            }
        }
        if (bshfFallback is not null) return bshfFallback;

        throw new FormatFailure(DiagnosticCode.KeyRequired,
            "Encrypted NOA entry could not be decrypted with the available entis_noa_password candidates.");
    }

    private static bool LooksLikeEntisData(byte[] plain) =>
        plain.Length >= 0x14 &&
        plain.AsSpan(0, 6).SequenceEqual("Entis\x1a"u8);

    private static string DecodeEntryName(ReadOnlySpan<byte> raw)
    {
        int nul = raw.IndexOf((byte)0);
        if (nul >= 0)
            raw = raw[..nul];
        Require(raw.Length > 0, "Empty NOA entry name.");

        string decoded;
        try { decoded = Utf8.GetString(raw); }
        catch (DecoderFallbackException) { decoded = Sjis.GetString(raw); }

        Require(!string.IsNullOrWhiteSpace(decoded), "Empty NOA entry name.");
        foreach (char ch in decoded)
            Require(!char.IsControl(ch) && ch != ':', "Invalid character in NOA entry path.");

        string normalized = decoded.Replace('\\', '/');
        Require(!normalized.StartsWith('/') && !normalized.EndsWith('/') && !Path.IsPathRooted(normalized),
            "NOA entry path must be relative.");
        foreach (string part in normalized.Split('/'))
            Require(part.Length > 0 && part is not ("." or ".."), "Unsafe NOA entry path segment.");

        return normalized;
    }
}
