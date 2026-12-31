// Format references (MIT): GARbro-Mod ArcFormats/aNCHOR/ArcFPD.cs & AudioFCD.cs (morkt).
using System.Security.Cryptography;

namespace GalForge.Engines.Classic;

// Clean-room implementation of the AGES Mk2 Blowfish variant (modified overlapping S-box layout).
internal sealed class Mk2BlowfishCipher
{
    private const int Rounds = 16;
    private const int ContextByteLength = 4 * (Rounds + 2 + 4 * 256); // 4168 bytes
    private readonly uint[] _ctx = new uint[Rounds + 270];

    internal Mk2BlowfishCipher(ReadOnlySpan<byte> key, ReadOnlySpan<byte> contextBytes)
    {
        Require(key.Length > 0, "Mk2Blowfish key cannot be empty.");
        Require(contextBytes.Length >= ContextByteLength, "Mk2Blowfish context must be at least 4168 bytes.");

        for (int i = 0; i < Rounds + 2; i++)
            _ctx[i] = BinaryPrimitives.ReadUInt32BigEndian(contextBytes.Slice(i * 4, 4));

        for (int i = 0; i < 4; i++)
        {
            for (int j = 0; j < 256; j++)
            {
                int srcOff = 4 * (Rounds + 2 + i * 256 + j);
                _ctx[Rounds + 2 + i * 4 + j] = BinaryPrimitives.ReadUInt32BigEndian(contextBytes.Slice(srcOff, 4));
            }
        }

        int keyPos = 0;
        for (int i = 0; i < Rounds + 2; i++)
        {
            uint word = 0;
            for (int k = 0; k < 4; k++)
            {
                word = (word << 8) | key[keyPos++];
                if (keyPos >= key.Length) keyPos = 0;
            }
            _ctx[i] ^= word;
        }

        uint left = 0, right = 0;
        for (int i = 0; i < Rounds + 2; i += 2)
        {
            EncipherBlock(ref left, ref right);
            _ctx[i] = left;
            _ctx[i + 1] = right;
        }

        for (int i = 0; i < 4; i++)
        {
            for (int j = 0; j < 256; j += 2)
            {
                EncipherBlock(ref left, ref right);
                _ctx[Rounds + 2 + i * 4 + j] = left;
                _ctx[Rounds + 3 + i * 4 + j] = right;
            }
        }
    }

    private uint RoundFunction(uint x)
    {
        int d = (int)(x & 0xFF);
        int c = (int)((x >> 8) & 0xFF);
        int b = (int)((x >> 16) & 0xFF);
        int a = (int)((x >> 24) & 0xFF);
        return unchecked((_ctx[18 + a] + _ctx[22 + b]) ^ _ctx[26 + c] ^ _ctx[30 + d]);
    }

    internal void EncipherBlock(ref uint xl, ref uint xr)
    {
        uint l = xl, r = xr;
        for (int i = 0; i < Rounds; i++)
        {
            l ^= _ctx[i];
            r ^= RoundFunction(l);
            (l, r) = (r, l);
        }
        (l, r) = (r, l);
        r ^= _ctx[Rounds];
        l ^= _ctx[Rounds + 1];
        xl = l;
        xr = r;
    }

    internal void DecipherBlock(ref uint xl, ref uint xr)
    {
        uint l = xl, r = xr;
        for (int i = Rounds + 1; i > 1; i--)
        {
            l ^= _ctx[i];
            r ^= RoundFunction(l);
            (l, r) = (r, l);
        }
        (l, r) = (r, l);
        r ^= _ctx[1];
        l ^= _ctx[0];
        xl = l;
        xr = r;
    }

    internal void DecryptInPlace(Span<byte> data, CancellationToken ct = default)
    {
        int full = data.Length & ~7;
        for (int i = 0; i < full; i += 8)
        {
            if ((i & 0xFFFF) == 0) ct.ThrowIfCancellationRequested();
            uint l = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(i, 4));
            uint r = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(i + 4, 4));
            DecipherBlock(ref l, ref r);
            BinaryPrimitives.WriteUInt32BigEndian(data.Slice(i, 4), l);
            BinaryPrimitives.WriteUInt32BigEndian(data.Slice(i + 4, 4), r);
        }
        int rem = data.Length - full;
        if (rem > 0)
        {
            Span<byte> tail = stackalloc byte[8];
            data.Slice(full, rem).CopyTo(tail);
            uint l = BinaryPrimitives.ReadUInt32BigEndian(tail[..4]);
            uint r = BinaryPrimitives.ReadUInt32BigEndian(tail[4..]);
            DecipherBlock(ref l, ref r);
            BinaryPrimitives.WriteUInt32BigEndian(tail[..4], l);
            BinaryPrimitives.WriteUInt32BigEndian(tail[4..], r);
            tail[..rem].CopyTo(data.Slice(full, rem));
        }
    }

    internal void EncryptInPlace(Span<byte> data)
    {
        int full = data.Length & ~7;
        for (int i = 0; i < full; i += 8)
        {
            uint l = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(i, 4));
            uint r = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(i + 4, 4));
            EncipherBlock(ref l, ref r);
            BinaryPrimitives.WriteUInt32BigEndian(data.Slice(i, 4), l);
            BinaryPrimitives.WriteUInt32BigEndian(data.Slice(i + 4, 4), r);
        }
        int rem = data.Length - full;
        if (rem > 0)
        {
            Span<byte> tail = stackalloc byte[8];
            data.Slice(full, rem).CopyTo(tail);
            uint l = BinaryPrimitives.ReadUInt32BigEndian(tail[..4]);
            uint r = BinaryPrimitives.ReadUInt32BigEndian(tail[4..]);
            EncipherBlock(ref l, ref r);
            BinaryPrimitives.WriteUInt32BigEndian(tail[..4], l);
            BinaryPrimitives.WriteUInt32BigEndian(tail[4..], r);
            tail[..rem].CopyTo(data.Slice(full, rem));
        }
    }
}

internal sealed class AnchorFpdArchive()
    : LongTailArchive("aNCHOR", "FPD", ".fpd")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("FPD\0"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x38 || l.MaxProbeBytes < 0x18 || !Magic(s, "FPD\0"u8)) return false;
        if (Wave7Batch4Helper.ReadInt32BE(s, 4) != 2) return false;
        long count = ReadInt64BE(s, 8);
        long dataStart = ReadInt64BE(s, 0x10);
        if (count <= 0 || count > l.MaxEntryCount) return false;
        long tableFloor = 0x38L + count * 32L;
        if (dataStart < tableFloor || dataStart > s.Length) return false;
        return dataStart - 0x38L <= l.MaxIndexBytes;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int count = Size(ReadInt64BE(s, 8), c.Limits.MaxEntryCount);
        long dataStart = ReadInt64BE(s, 0x10);
        long indexSize = Size(checked(dataStart - 0x38L), c.Limits.MaxIndexBytes);
        Require(count > 0 && indexSize >= (long)count * 32L, "Invalid FPD header.");
        Bounds(0x38, indexSize, s.Length);

        byte[] archiveKey = ResolveKey(c, "fpd_archive_key", "ArchiveKey");
        byte[]? epkContext = TryResolveKey(c, "fpd_epk_context", "EpkContext");

        byte[] indexBuf = Bytes(s, 0x38, indexSize, c.Limits.MaxIndexBytes, c.CancellationToken);
        for (int i = 0; i < indexBuf.Length; i++)
        {
            if ((i & 0xFFFF) == 0) c.CancellationToken.ThrowIfCancellationRequested();
            indexBuf[i] ^= archiveKey[i % archiveKey.Length];
        }

        long[] nameOffsets = new long[count];
        long[] dataOffsets = new long[count];
        long[] sizes = new long[count];
        long[] unpackedSizes = new long[count];
        for (int i = 0; i < count; i++)
        {
            int p = i * 32;
            nameOffsets[i] = BinaryPrimitives.ReadInt64BigEndian(indexBuf.AsSpan(p, 8));
            dataOffsets[i] = checked(dataStart + BinaryPrimitives.ReadInt64BigEndian(indexBuf.AsSpan(p + 8, 8)));
            sizes[i] = BinaryPrimitives.ReadInt64BigEndian(indexBuf.AsSpan(p + 16, 8));
            unpackedSizes[i] = BinaryPrimitives.ReadInt64BigEndian(indexBuf.AsSpan(p + 24, 8));
            Bounds(dataOffsets[i], sizes[i], s.Length);
        }

        int namesStart = count * 32;
        byte[] namesBytes = Wave7Batch4Helper.UnpackZlibBounded(
            indexBuf.AsSpan(namesStart), c.Limits.MaxIndexBytes, c.CancellationToken);

        var items = new List<Item>(count);
        for (int i = 0; i < count; i++)
        {
            if ((i & 255) == 0) c.CancellationToken.ThrowIfCancellationRequested();
            long no = nameOffsets[i];
            Require(no >= 0 && no < namesBytes.Length, "Invalid FPD name offset.");
            int nul = Array.IndexOf(namesBytes, (byte)0, (int)no);
            int len = (nul < 0 ? namesBytes.Length : nul) - (int)no;
            Require(len > 0, "Empty FPD entry name.");
            string entryName = Utf8.GetString(namesBytes, (int)no, len);
            Require(!entryName.Any(char.IsControl), "Invalid FPD entry name.");

            long offset = dataOffsets[i];
            long size = sizes[i];
            long unpacked = unpackedSizes[i];
            bool isPacked = unpacked != 0;
            bool isEpk = entryName.EndsWith(".epk", StringComparison.OrdinalIgnoreCase);

            items.Add(new Item(entryName, offset, size, isPacked ? unpacked : size, ctx =>
            {
                long max = Math.Min(ctx.Limits.MaxMemoryCacheBytes, ctx.Limits.MaxExtractionBytes);
                byte[] data = Bytes(s, offset, size, max, ctx.CancellationToken);
                for (int j = 0; j < data.Length; j++)
                {
                    if ((j & 0xFFFF) == 0) ctx.CancellationToken.ThrowIfCancellationRequested();
                    data[j] ^= archiveKey[j % archiveKey.Length];
                }
                if (isPacked)
                    data = Wave7Batch4Helper.UnpackZlibBounded(data, max, ctx.CancellationToken);
                if (isEpk)
                {
                    if (epkContext is null || epkContext.Length < 4168)
                        throw Protected(true, "fpd_epk_context");
                    Require(data.Length >= 0x20, "Truncated FPD EPK payload.");
                    uint last = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(data.Length - 0x20, 4));
                    Require(last <= data.Length, "Invalid FPD EPK payload length.");
                    byte[] epkKey = Utf8.GetBytes(Path.GetFileNameWithoutExtension(entryName));
                    Require(epkKey.Length > 0, "Empty FPD EPK key name.");
                    var cipher = new Mk2BlowfishCipher(epkKey, epkContext);
                    cipher.DecryptInPlace(data, ctx.CancellationToken);
                    data = data[..(int)last];
                }
                return data;
            }));
        }
        return items;
    }

    private byte[] ResolveKey(OperationContext c, string keyName, string schemeProp)
    {
        byte[]? resolved = TryResolveKey(c, keyName, schemeProp);
        if (resolved is null || resolved.Length == 0)
            throw Protected(true, keyName);
        return resolved;
    }

    private byte[]? TryResolveKey(OperationContext c, string keyName, string schemeProp)
    {
        string? raw = Key(c, keyName);
        if (raw is not null)
        {
            if (Wave6Batch4Helper.TryParseHexBytes(raw, out byte[] hex)) return hex;
            try
            {
                byte[] b64 = Convert.FromBase64String(raw.Trim());
                if (b64.Length > 0) return b64;
            }
            catch (FormatException)
            {
                // Fall through to protected error.
            }
            throw Protected(false, keyName);
        }
        return Wave6Schemes.GetBytesProperty("FPD", schemeProp);
    }

    private static long ReadInt64BE(IBinarySource s, long offset)
    {
        Span<byte> buf = stackalloc byte[8];
        s.ReadExactlyAt(offset, buf);
        return BinaryPrimitives.ReadInt64BigEndian(buf);
    }
}

internal sealed class AnchorFcdAudio()
    : ClassicFormat("audio.anchor.fcd", "aNCHOR FCD", "aNCHOR", ".fcd"), IAudioDecoder
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("FCD\0"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 0x10 || l.MaxProbeBytes < 0x0C || !Magic(s, "FCD\0"u8)) return false;
        ushort version = Wave7Batch4Helper.ReadUInt16BE(s, 4);
        if (version != 2) return false;
        ushort count = Wave7Batch4Helper.ReadUInt16BE(s, 6);
        uint offset = Wave7Batch4Helper.ReadUInt32BE(s, 8);
        if (count == 0 && offset == 0x0C)
            return s.Length >= 0x10 && l.MaxProbeBytes >= 0x10 && Magic(s, "OggS"u8, 0x0C);
        if (count == 1 && offset == 0x1C)
            return s.Length > 0x1C && l.MaxProbeBytes >= 0x10 && Wave7Batch4Helper.ReadUInt32BE(s, 0x0C) == 2;
        return false;
    }

    protected override bool HasProtection(string name, IBinarySource s)
    {
        if (s.Length < 0x1C || !Magic(s, "FCD\0"u8)) return false;
        return Wave7Batch4Helper.ReadUInt16BE(s, 6) == 1 && Wave7Batch4Helper.ReadUInt32BE(s, 8) == 0x1C;
    }

    public ValueTask<Result<DecodedAudio>> DecodeAsync(string virtualName, IBinarySource source, OperationContext context)
    {
        try
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            Require(Matches(virtualName, source, context.Limits), "Invalid FCD audio header.");
            long max = Math.Min(context.Limits.MaxMemoryCacheBytes, context.Limits.MaxExtractionBytes);
            ushort count = Wave7Batch4Helper.ReadUInt16BE(source, 6);
            if (count == 0)
            {
                byte[] plain = Bytes(source, 0x0C, source.Length - 0x0C, max, context.CancellationToken);
                return ValueTask.FromResult(Result<DecodedAudio>.Ok(
                    new DecodedAudio(plain, "ogg", SuggestedExtension: ".ogg")));
            }

            byte[]? ctxBytes = TryLoadBytes(context, "fcd_context")
                               ?? Wave6Schemes.GetBytesProperty("FCD", "Context")
                               ?? Wave6Schemes.GetBytesProperty("FPD", "EpkContext");
            byte[]? md5Add = TryLoadBytes(context, "fcd_md5_addition")
                             ?? Wave6Schemes.GetBytesProperty("FCD", "Md5Addition");
            if (ctxBytes is null || ctxBytes.Length < 4168 || md5Add is null || md5Add.Length == 0)
                throw Protected(true, "fcd_context", "fcd_md5_addition");

            int addLen = Math.Min(0x4000, md5Add.Length);
            byte[] hashInput = new byte[0x0C + addLen];
            source.ReadExactlyAt(0x10, hashInput.AsSpan(0, 0x0C));
            md5Add.AsSpan(0, addLen).CopyTo(hashInput.AsSpan(0x0C, addLen));
            byte[] key = MD5.HashData(hashInput);

            byte[] data = Bytes(source, 0x1C, source.Length - 0x1C, max, context.CancellationToken);
            var cipher = new Mk2BlowfishCipher(key, ctxBytes);
            cipher.DecryptInPlace(data, context.CancellationToken);
            if (data.Length < 4 || !data.AsSpan(0, 4).SequenceEqual("OggS"u8))
                throw Protected(false, "fcd_context", "fcd_md5_addition");
            return ValueTask.FromResult(Result<DecodedAudio>.Ok(
                new DecodedAudio(data, "ogg", SuggestedExtension: ".ogg")));
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (BadInput(ex) || ex is FormatFailure or IOException)
        {
            return ValueTask.FromResult(Failure<DecodedAudio>(ex, virtualName));
        }
    }

    private byte[]? TryLoadBytes(OperationContext c, string name)
    {
        string? raw = Key(c, name);
        if (raw is null) return null;
        if (Wave6Batch4Helper.TryParseHexBytes(raw, out byte[] hex)) return hex;
        try
        {
            byte[] b64 = Convert.FromBase64String(raw.Trim());
            if (b64.Length > 0) return b64;
        }
        catch (FormatException)
        {
            // Fall through to protected error.
        }
        throw Protected(false, name);
    }
}
