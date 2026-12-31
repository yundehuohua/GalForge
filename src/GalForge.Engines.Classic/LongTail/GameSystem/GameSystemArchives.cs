// Format references (MIT): GARbro-Mod ArcFormats/GameSystem/ArcCHR.cs, ArcCMP.cs, ArcDAT.cs, ArcPureMail.cs (morkt).
namespace GalForge.Engines.Classic;

internal sealed class GameSystemChrArchive()
    : ClassicArchive("archive.gamesystem.chr", "GameSystem CHR Frames", "GameSystem", ".chr")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.ByExtension;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (!Extension(name) || !LongTailProbe.Possible(s, l, 0x34) || Wave7Batch1Helper.IsAllZeroOrStandardMagic(s, l))
            return false;
        if (!GameSystemChrImage.TryReadHeader(s, l, out int w, out int h, out _, out _, out int rgbSize))
            return false;
        if (rgbSize + 0x14L > s.Length) return false;
        uint overlaySize = s.ReadUInt32LE(rgbSize);
        if (overlaySize < 0x10 || rgbSize + 4L + overlaySize > s.Length) return false;
        int frameCount = s.ReadInt32LE(rgbSize + 8);
        if (frameCount <= 0 || frameCount > l.MaxEntryCount) return false;
        int fw = s.ReadInt16LE(rgbSize + 0x10);
        int fh = s.ReadInt16LE(rgbSize + 0x12);
        if (fw <= 0 || fh <= 0) return false;
        long totalH = (long)fh * frameCount;
        if (fw > l.MaxImageDimension || totalH > l.MaxImageDimension || (long)fw * totalH * 4 > l.MaxDecodedImageBytes)
            return false;
        return 0x10L + (long)fw * totalH * 4 <= overlaySize && w > 0 && h > 0;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        Require(GameSystemChrImage.TryReadHeader(s, c.Limits, out int w, out int h, out _, out _, out int rgbSize),
            "Invalid GameSystem CHR header.");
        uint overlaySize = s.ReadUInt32LE(rgbSize);
        Bounds(rgbSize + 4L, overlaySize, s.Length);
        int frameCount = Size(s.ReadInt32LE(rgbSize + 8), c.Limits.MaxEntryCount);
        int fw = s.ReadInt16LE(rgbSize + 0x10);
        int fh = checked(s.ReadInt16LE(rgbSize + 0x12) * frameCount);
        Require(fw > 0 && fh > 0 && overlaySize >= 0x10L + (long)fw * fh * 4, "Invalid CHR overlay dimensions.");

        string stem = Path.GetFileNameWithoutExtension(Wave7Batch1Helper.BaseFileName(name));
        yield return new Item($"{stem}#00.png", 0, rgbSize, Decode: ctx =>
        {
            byte[] rgba = GameSystemChrImage.DecodeBaselineRgba(s, w, h, 0x20, rgbSize, ctx);
            return Wave6Batch4Helper.EncodeRgbaPng(rgba, w, h, ctx.CancellationToken);
        });
        yield return new Item($"{stem}#01.png", rgbSize + 4L, overlaySize, Decode: ctx =>
        {
            int len = Pixels(fw, fh, ctx.Limits);
            byte[] raw = Bytes(s, rgbSize + 0x14L, len, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
            int stride = checked(fw * 4);
            byte[] rgba = new byte[len];
            for (int y = 0; y < fh; y++)
            {
                if ((y & 63) == 0) ctx.CancellationToken.ThrowIfCancellationRequested();
                int sr = (fh - 1 - y) * stride;
                int dr = y * stride;
                for (int x = 0; x < fw; x++)
                {
                    int sp = sr + x * 4;
                    int dp = dr + x * 4;
                    rgba[dp] = raw[sp + 2];
                    rgba[dp + 1] = raw[sp + 1];
                    rgba[dp + 2] = raw[sp];
                    rgba[dp + 3] = (byte)Math.Min(255, raw[sp + 3] * 0xFF / 0x80);
                }
            }
            return Wave6Batch4Helper.EncodeRgbaPng(rgba, fw, fh, ctx.CancellationToken);
        });
    }
}

internal sealed class GameSystemCmpArchive()
    : ClassicFormat("archive.gamesystem.cmp", "GameSystem CMP", "GameSystem", ".cmp"), IArchiveFormat
{
    private const uint PackSignature = 0x4B434150u; // "PACK"
    private static readonly Wave6Schemes.SchemeCache<List<byte[]>> KnownKeys = Wave6Schemes.CreateCache(LoadKnownKeys);

    private static List<byte[]> LoadKnownKeys()
    {
        var list = new List<byte[]>();
        foreach (JsonElement el in Wave6Schemes.GetObjectValues("CMP", "KnownKeys"))
        {
            byte[]? key = Wave6Schemes.DecodeBase64(el);
            if (key is { Length: >= 4 })
                list.Add(key);
        }
        return list;
    }

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length <= 12 || l.MaxProbeBytes < 8) return false;
        long idxOff = s.ReadUInt32LE(s.Length - 4);
        if (idxOff < 0 || idxOff + 4 > s.Length - 8) return false;
        uint sig = s.ReadUInt32LE(s.Length - 8);
        if (sig == PackSignature)
            return s.ReadInt32LE(idxOff) > 0 && s.ReadInt32LE(idxOff) <= l.MaxIndexBytes;
        foreach (byte[] key in KnownKeys.Value)
        {
            if ((sig ^ U32(key, 0)) == PackSignature)
                return s.ReadInt32LE(idxOff) > 0 && s.ReadInt32LE(idxOff) <= l.MaxIndexBytes;
        }
        return false;
    }

    protected override bool HasProtection(string name, IBinarySource s) =>
        s.Length >= 8 && s.ReadUInt32LE(s.Length - 8) != PackSignature;

    public ValueTask<Result<IArchiveSession>> OpenAsync(string virtualName, IBinarySource source, OperationContext context)
    {
        try
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            Require(source.Length > 12, "Truncated GameSystem CMP archive.");
            uint sig = source.ReadUInt32LE(source.Length - 8);
            long idxOff = source.ReadUInt32LE(source.Length - 4);
            Require(idxOff >= 0 && idxOff + 4 <= source.Length - 8, "Invalid GameSystem CMP index offset.");

            byte[]? key = null;
            if (sig != PackSignature)
            {
                foreach (byte[] candidate in KnownKeys.Value)
                {
                    if ((sig ^ U32(candidate, 0)) == PackSignature)
                    {
                        key = candidate;
                        break;
                    }
                }
                if (key is null)
                {
                    string? explicitKey = Key(context, "cmp_key");
                    if (!string.IsNullOrWhiteSpace(explicitKey))
                    {
                        byte[]? parsed = ParseExplicitKey(explicitKey);
                        if (parsed is { Length: >= 4 } && (sig ^ U32(parsed, 0)) == PackSignature)
                            key = parsed;
                        else
                            throw Protected(missing: false, "cmp_key");
                    }
                    else
                    {
                        throw Protected(missing: true, "cmp_key");
                    }
                }
            }

            int idxSize = Size(source.ReadInt32LE(idxOff), context.Limits.MaxIndexBytes);
            Require(idxSize >= 8, "Invalid GameSystem CMP index size.");
            long packedLen = (source.Length - 8) - (idxOff + 4);
            Bounds(idxOff + 4, packedLen, source.Length);
            byte[] packedIdx = Bytes(source, idxOff + 4, packedLen, context.Limits.MaxIndexBytes, context.CancellationToken);
            if (key is not null)
            {
                for (int i = 0; i < packedIdx.Length; i++)
                    packedIdx[i] ^= key[i % key.Length];
            }

            byte[] index = LzUnpack(packedIdx, idxSize, context.CancellationToken);
            var entries = new List<Wave6Batch4Helper.SessionEntry>();
            int pos = 0;
            uint offset = U32(index, pos);
            while (pos + 4 <= index.Length)
            {
                context.CancellationToken.ThrowIfCancellationRequested();
                pos += 4;
                if (pos >= index.Length) break;
                int nameChars = index[pos];
                if (nameChars == 0) break;
                Require(pos + 6 <= index.Length, "Truncated GameSystem CMP directory entry.");
                bool isPacked = index[pos + 1] != 0;
                pos += 6;
                int nameBytes = nameChars * 2;
                Bounds(pos, nameBytes + 4L, index.Length);
                string rawName = Wide.GetString(index, pos, nameBytes);
                Require(Wave6Batch4Helper.TryNormalizeRelativePath(rawName, out string safeName),
                    "Invalid GameSystem CMP entry name.");
                pos += nameBytes;
                uint nextOffset = U32(index, pos);
                Require(nextOffset >= offset && nextOffset <= idxOff, "Invalid GameSystem CMP entry range.");

                long entryOff = offset;
                long entrySize = nextOffset - offset;
                offset = nextOffset;
                Size(entries.Count + 1L, context.Limits.MaxEntryCount);

                if (isPacked)
                {
                    Require(entrySize >= 4, "Truncated packed GameSystem CMP entry.");
                    long unpacked = source.ReadUInt32LE(entryOff);
                    entries.Add(new Wave6Batch4Helper.SessionEntry(safeName, entryOff, entrySize, unpacked, ctx =>
                    {
                        long max = Math.Min(ctx.Limits.MaxMemoryCacheBytes, ctx.Limits.MaxExtractionBytes);
                        int outLen = Size(unpacked, max);
                        byte[] raw = Bytes(source, entryOff + 4, entrySize - 4, max, ctx.CancellationToken);
                        return LzUnpack(raw, outLen, ctx.CancellationToken);
                    }));
                }
                else
                {
                    entries.Add(new Wave6Batch4Helper.SessionEntry(safeName, entryOff, entrySize, entrySize));
                }
            }
            Require(entries.Count > 0, "Empty GameSystem CMP archive.");
            return ValueTask.FromResult(Result<IArchiveSession>.Ok(
                new Wave6Batch4Helper.Batch4Session(this, virtualName, source, entries)));
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (BadInput(ex) || ex is FormatFailure or IOException)
        {
            return ValueTask.FromResult(Failure<IArchiveSession>(ex, virtualName));
        }
    }

    private static byte[]? ParseExplicitKey(string text)
    {
        if (Wave6Batch4Helper.TryParseHexBytes(text, out byte[] hex)) return hex;
        try { return Convert.FromBase64String(text.Trim()); }
        catch (FormatException) { return Encoding.ASCII.GetBytes(text.Trim()); }
    }

    private static byte[] LzUnpack(ReadOnlySpan<byte> input, int unpackedSize, CancellationToken ct)
    {
        byte[] output = new byte[unpackedSize];
        int src = 0;
        int dst = 0;
        while (dst < output.Length)
        {
            if ((dst & 0xFFFF) == 0) ct.ThrowIfCancellationRequested();
            Require(src < input.Length, "Truncated CMP LZ stream.");
            byte ctl = input[src++];
            if ((ctl & 0x80) != 0)
            {
                Require(src < input.Length, "Truncated CMP LZ back-reference.");
                int num = input[src++] + (ctl << 8);
                int offset = num & 0x7FF;
                int count = Math.Min(((num >> 10) & 0x1E) + 2, output.Length - dst);
                Wave7Batch1Helper.CopyOverlapped(output, dst - offset - 1, dst, count);
                dst += count;
            }
            else
            {
                int count = Math.Min(ctl + 1, output.Length - dst);
                Require(src + count <= input.Length, "Truncated CMP LZ literal run.");
                input.Slice(src, count).CopyTo(output.AsSpan(dst, count));
                src += count;
                dst += count;
            }
        }
        return output;
    }
}

internal sealed class GameSystemDatArchive()
    : ClassicArchive("archive.gamesystem.dat", "0verflow GameSystem DAT", "GameSystem", ".dat")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.ByExtension;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (!Extension(name) || !LongTailProbe.Possible(s, l, 0x420) || Wave7Batch1Helper.IsAllZeroOrStandardMagic(s, l))
            return false;
        return TryReadIndex(s, l, CancellationToken.None, out _);
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        Require(TryReadIndex(s, c.Limits, c.CancellationToken, out var items),
            "Invalid 0verflow GameSystem DAT archive.");
        return items;
    }

    private static bool TryReadIndex(IBinarySource s, ResourceLimits limits, CancellationToken ct, out List<Item> items)
    {
        items = [];
        uint indexSectors = s.ReadUInt32LE(0);
        if (indexSectors <= 2 || indexSectors >= (uint.MaxValue >> 9)) return false;
        long indexSize = (long)indexSectors << 9;
        if (indexSize >= s.Length || indexSize > limits.MaxIndexBytes) return false;
        long indexOffset = 0x400;
        long offset = (long)s.ReadUInt32LE(indexOffset + 12) << 9;
        if (offset != indexSize) return false;

        byte[] entryBuf = new byte[12];
        byte[] nextBuf = new byte[12];
        s.ReadExactlyAt(indexOffset, entryBuf);
        var list = new List<Item>();

        while (!AllFF(entryBuf))
        {
            ct.ThrowIfCancellationRequested();
            indexOffset += 0x10;
            if (indexOffset + 0x10 > indexSize) return false;
            if (!TryRestoreName(entryBuf, out string entryName)) return false;
            s.ReadExactlyAt(indexOffset, nextBuf);
            long nextOffset = (long)s.ReadUInt32LE(indexOffset + 12) << 9;
            if (nextOffset < offset || nextOffset > s.Length) return false;
            if (list.Count >= limits.MaxEntryCount) return false;
            list.Add(new Item(entryName, offset, nextOffset - offset, nextOffset - offset));
            Buffer.BlockCopy(nextBuf, 0, entryBuf, 0, 12);
            offset = nextOffset;
        }
        if (list.Count == 0) return false;
        items = list;
        return true;
    }

    private static bool AllFF(ReadOnlySpan<byte> bytes)
    {
        foreach (byte b in bytes)
            if (b != 0xFF) return false;
        return true;
    }

    private static bool TryRestoreName(ReadOnlySpan<byte> index, out string result)
    {
        result = string.Empty;
        Span<byte> buf = stackalloc byte[16];
        int dst = 0;
        for (int i = 0; i < 12; i += 3)
        {
            int word = (index[i] << 16) | (index[i + 1] << 8) | index[i + 2];
            buf[dst++] = (byte)(0x20 + ((word >> 18) & 0x3F));
            buf[dst++] = (byte)(0x20 + ((word >> 12) & 0x3F));
            buf[dst++] = (byte)(0x20 + ((word >> 6) & 0x3F));
            buf[dst++] = (byte)(0x20 + (word & 0x3F));
        }
        int nameEnd = buf[..12].IndexOf((byte)0x20);
        if (nameEnd == 0) return false;
        if (nameEnd < 0) nameEnd = 12;
        string stem = Encoding.ASCII.GetString(buf[..nameEnd]);
        int extEnd = buf.Slice(12, 4).IndexOf((byte)0x20);
        string raw = extEnd == 0
            ? stem
            : stem + "." + Encoding.ASCII.GetString(buf.Slice(12, extEnd < 0 ? 4 : extEnd));
        return Wave6Batch4Helper.TryNormalizeRelativePath(raw, out result);
    }
}

internal sealed class GameSystemPureMailArchive()
    : ClassicArchive("archive.gamesystem.puremail", "PureMail DAT", "GameSystem", ".dat")
{
    private const int RecordSize = 0x50;

    public override FormatProbeHints ProbeHints => FormatProbeHints.ByExtension;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (!Extension(name) || !LongTailProbe.Possible(s, l, 16) || s.Length > uint.MaxValue ||
            Wave7Batch1Helper.IsAllZeroOrStandardMagic(s, l))
            return false;
        uint packedSize = s.ReadUInt32LE(s.Length - 12) ^ 0xF0F0F0F0u;
        uint unpackedSize = s.ReadUInt32LE(s.Length - 8) ^ 0xF0F0F0F0u;
        if (packedSize == 0 || unpackedSize == 0 || unpackedSize % RecordSize != 0) return false;
        if (packedSize > s.Length - 12 || packedSize > l.MaxIndexBytes || unpackedSize > l.MaxIndexBytes) return false;
        int count = (int)(unpackedSize / RecordSize);
        if (count <= 0 || count > l.MaxEntryCount) return false;
        return TryReadIndex(s, l, CancellationToken.None, out _);
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        Require(TryReadIndex(s, c.Limits, c.CancellationToken, out var items),
            "Invalid PureMail DAT archive.");
        return items;
    }

    private static bool TryReadIndex(IBinarySource s, ResourceLimits limits, CancellationToken ct, out List<Item> items)
    {
        items = [];
        uint packedSize = s.ReadUInt32LE(s.Length - 12) ^ 0xF0F0F0F0u;
        uint unpackedSize = s.ReadUInt32LE(s.Length - 8) ^ 0xF0F0F0F0u;
        if (packedSize == 0 || unpackedSize == 0 || unpackedSize % RecordSize != 0) return false;
        if (packedSize > s.Length - 12 || packedSize > limits.MaxIndexBytes || unpackedSize > limits.MaxIndexBytes) return false;
        int count = (int)(unpackedSize / RecordSize);
        if (count <= 0 || count > limits.MaxEntryCount) return false;

        long idxStart = s.Length - 12 - packedSize;
        byte[] packed = Bytes(s, idxStart, packedSize, limits.MaxIndexBytes, ct);
        byte[] index;
        try { index = LzUnpack(packed, (int)unpackedSize, ct); }
        catch (Exception ex) when (BadInput(ex)) { return false; }

        var list = new List<Item>(count);
        for (int i = 0; i < count; i++)
        {
            if ((i & 255) == 0) ct.ThrowIfCancellationRequested();
            int p = i * RecordSize;
            int flags = I32(index, p);
            string rawName = Wave7Batch4Helper.ReadCString(index.AsSpan(p + 4, 0x40));
            if (!Wave6Batch4Helper.TryNormalizeRelativePath(rawName, out string safeName))
                return false;
            long off = U32(index, p + 0x44);
            long size = U32(index, p + 0x48);
            long unpacked = U32(index, p + 0x4C);
            if (off + size > idxStart) return false;

            bool isPacked = (flags & 0xFF0000) != 0;
            bool storedSize = (flags & 0x2000000) != 0;
            if (!isPacked)
            {
                list.Add(new Item(safeName, off, size, size));
            }
            else
            {
                long capOff = off, capSize = size, capUnpacked = unpacked;
                bool capStored = storedSize;
                long? declared = capStored ? null : capUnpacked;
                list.Add(new Item(safeName, capOff, capSize, declared, ctx =>
                {
                    long max = Math.Min(ctx.Limits.MaxMemoryCacheBytes, ctx.Limits.MaxExtractionBytes);
                    byte[] raw = Bytes(s, capOff, capSize, max, ctx.CancellationToken);
                    int srcStart = 0;
                    long targetLen = capUnpacked;
                    if (capStored)
                    {
                        Require(raw.Length >= 4, "Truncated PureMail packed entry size.");
                        targetLen = U32(raw, 0);
                        srcStart = 4;
                    }
                    int outLen = Size(targetLen, max);
                    return LzUnpack(raw.AsSpan(srcStart), outLen, ctx.CancellationToken);
                }));
            }
        }
        items = list;
        return list.Count > 0;
    }

    private static byte[] LzUnpack(ReadOnlySpan<byte> input, int unpackedSize, CancellationToken ct)
    {
        byte[] frame = new byte[0x1000];
        byte[] output = new byte[unpackedSize];
        int src = 0;
        int dst = 0;
        int bits = 0;
        int mask = 0;
        int framePos = 0xFEE;
        while (dst < output.Length)
        {
            if ((dst & 0xFFFF) == 0) ct.ThrowIfCancellationRequested();
            mask >>= 1;
            if (mask == 0)
            {
                Require(src < input.Length, "Truncated PureMail LZ flags.");
                bits = input[src++];
                mask = 0x80;
            }
            if ((bits & mask) == 0)
            {
                Require(src < input.Length, "Truncated PureMail LZ literal.");
                byte b = input[src++];
                output[dst++] = b;
                frame[framePos++ & 0xFFF] = b;
            }
            else
            {
                Require(src + 2 <= input.Length, "Truncated PureMail LZ back-reference.");
                int word = U16(input, src);
                src += 2;
                int count = (word & 0xF) + 3;
                int offset = word >> 4;
                for (int i = 0; i < count && dst < output.Length; i++)
                {
                    byte v = frame[offset++ & 0xFFF];
                    frame[framePos++ & 0xFFF] = v;
                    output[dst++] = v;
                }
            }
        }
        return output;
    }
}
