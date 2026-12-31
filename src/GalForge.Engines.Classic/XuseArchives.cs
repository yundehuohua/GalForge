using System.Globalization;
using System.Numerics;

namespace GalForge.Engines.Classic;

internal static class XuseSupport
{
    private static readonly ushort[] Crc16Table = BuildCrc16Table();

    private static ushort[] BuildCrc16Table()
    {
        var table = new ushort[256];
        for (int i = 0; i < 256; i++)
        {
            ushort crc = (ushort)(i << 8);
            for (int bit = 0; bit < 8; bit++)
                crc = (crc & 0x8000) != 0 ? (ushort)((crc << 1) ^ 0x1021) : (ushort)(crc << 1);
            table[i] = crc;
        }
        return table;
    }

    internal static ushort Crc16Xmodem(ReadOnlySpan<byte> data, ushort initial = 0)
    {
        ushort crc = initial;
        foreach (byte b in data)
            crc = unchecked((ushort)((crc << 8) ^ Crc16Table[((crc >> 8) ^ b) & 0xFF]));
        return crc;
    }

    internal static void VerifyCrc16Stream(
        IBinarySource source,
        long offset,
        long length,
        ushort expectedCrc,
        CancellationToken cancellationToken)
    {
        Bounds(offset, length, source.Length);
        ushort crc = 0;
        byte[] buffer = new byte[(int)Math.Min(65536, Math.Max(1, length))];
        long remaining = length;
        long pos = offset;
        while (remaining > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int want = (int)Math.Min(buffer.Length, remaining);
            int read = source.ReadAt(pos, buffer.AsSpan(0, want));
            if (read == 0) throw new EndOfStreamException("Unexpected end of stream while verifying CRC16.");
            crc = Crc16Xmodem(buffer.AsSpan(0, read), crc);
            pos += read;
            remaining -= read;
        }
        Require(crc == expectedCrc, $"CRC16 mismatch (expected 0x{expectedCrc:X4}, computed 0x{crc:X4}).");
    }

    internal static string NormalizeSafePath(string rawPath)
    {
        Require(!string.IsNullOrWhiteSpace(rawPath), "Empty entry path.");
        Require(rawPath.IndexOf(':') < 0, $"Unsafe drive or stream separator in path '{rawPath}'.");
        foreach (char ch in rawPath)
            Require(!char.IsControl(ch), "Control character in entry path.");
        Require(!rawPath.StartsWith('/') && !rawPath.StartsWith('\\'), "Rooted entry path is not allowed.");

        string unified = rawPath.Replace('\\', '/');
        string[] parts = unified.Split('/');
        foreach (string part in parts)
        {
            Require(part.Length > 0, $"Empty path segment in '{rawPath}'.");
            Require(part != "." && part != "..", $"Unsafe path segment in '{rawPath}'.");
        }
        return string.Join('/', parts);
    }

    internal static string DeduplicatePath(string path, HashSet<string> usedPaths)
        => DeduplicatePath(path, usedPaths, new Dictionary<string, int>(usedPaths.Comparer));

    internal static string DeduplicatePath(
        string path,
        HashSet<string> usedPaths,
        Dictionary<string, int> nextSuffix)
    {
        if (usedPaths.Add(path))
            return path;

        int slash = path.LastIndexOf('/');
        string dir = slash >= 0 ? path[..(slash + 1)] : string.Empty;
        string file = slash >= 0 ? path[(slash + 1)..] : path;
        int dot = file.LastIndexOf('.');
        string stem = dot > 0 ? file[..dot] : file;
        string ext = dot > 0 ? file[dot..] : string.Empty;

        int n = nextSuffix.TryGetValue(path, out int stored) ? stored : 2;
        while (true)
        {
            string candidate = $"{dir}{stem}_{n}{ext}";
            n = checked(n + 1);
            if (usedPaths.Add(candidate))
            {
                nextSuffix[path] = n;
                return candidate;
            }
        }
    }

    internal static string? DetectImageExtension(ReadOnlySpan<byte> data)
    {
        if (data.Length >= 8 &&
            data[0] == 0x89 && data[1] == 0x50 && data[2] == 0x4E && data[3] == 0x47 &&
            data[4] == 0x0D && data[5] == 0x0A && data[6] == 0x1A && data[7] == 0x0A)
            return ".png";
        if (data.Length >= 3 && data[0] == 0xFF && data[1] == 0xD8 && data[2] == 0xFF)
            return ".jpg";
        if (data.Length >= 2 && data[0] == 0x42 && data[1] == 0x4D)
            return ".bmp";
        return null;
    }

    internal static byte[] DeriveGaf4Key(ReadOnlySpan<byte> input)
    {
        int n = input.Length;
        Require(n > 0, "Empty GAF4 key input.");
        ushort h = 0;
        for (int i = 0; i < n; i++)
        {
            int sb = (sbyte)input[i];
            h = unchecked((ushort)((unchecked((ushort)(sb + i)) ^ h) + n));
        }

        int keyTotal = (h & 0xFF) + 0x40;
        for (int i = 0; i < n; i++)
        {
            int sb = (sbyte)input[i];
            h = unchecked((ushort)(h + sb));
        }

        var key = new byte[keyTotal]; // trailing byte remains 0x00
        byte bl = (byte)(h & 0x0F);
        key[0] = bl;
        key[1] = (byte)(h >> 8);
        key[2] = 0x46;
        key[3] = 0x88;
        for (int i = 4; i < keyTotal - 1; i++)
        {
            byte dl = unchecked((byte)((input[i % n] ^ bl) + i));
            bl = unchecked((byte)(bl + dl));
            key[i] = bl;
        }
        return key;
    }

    internal static (int Pad0, int Pad1) ComputeGaf4Pads(ReadOnlySpan<byte> keyWithNul)
    {
        uint s0 = 0, s1 = 0, s2 = 0, s3 = 0;
        int i = 0;
        while (i + 1 < keyWithNul.Length)
        {
            uint a = keyWithNul[i];
            uint b = keyWithNul[i + 1];
            s3 = unchecked(s3 + a);
            s0 = unchecked(s0 - a);
            s2 = unchecked(s2 + b);
            s1 = unchecked(s1 - b);
            i += 2;
        }

        uint edi = 0x200u;
        uint esi = 0x200u;
        if (i < keyWithNul.Length)
        {
            uint last = keyWithNul[i];
            edi = unchecked(last + 0x200u);
            esi = unchecked(0x200u - last);
        }

        esi = unchecked(esi + s0 + s1);
        edi = unchecked(edi + s2 + s3);
        foreach (byte b in keyWithNul)
        {
            edi = BitOperations.RotateRight(b ^ edi, 1);
            esi = BitOperations.RotateRight(esi, b & 0x1F);
        }
        foreach (byte b in keyWithNul)
        {
            edi = BitOperations.RotateRight(b ^ edi, 1);
            esi = BitOperations.RotateRight((~((uint)b)) ^ esi, 1);
        }
        return ((int)(edi % 0x401u), (int)(esi % 0x401u));
    }
}

/// <summary>
/// Bounded, position-independent streaming XOR binary source backed by an archive entry slice.
/// </summary>
internal sealed class OffsetXorBinarySource : IBinarySource
{
    private readonly IBinarySource _slice;
    private readonly byte[] _key;
    private readonly long _keyBaseOffset;
    private int _disposed;

    public OffsetXorBinarySource(IBinarySource slice, byte[] key, long keyBaseOffset)
    {
        Require(key.Length > 0, "XOR key must not be empty.");
        Require(keyBaseOffset >= 0, "XOR key base offset must be non-negative.");
        _slice = slice;
        _key = key;
        _keyBaseOffset = keyBaseOffset;
    }

    public long Length => _slice.Length;

    public int ReadAt(long offset, Span<byte> destination)
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);
        if (offset < 0 || offset >= _slice.Length || destination.IsEmpty)
            return 0;

        int max = (int)Math.Min(destination.Length, _slice.Length - offset);
        int read = _slice.ReadAt(offset, destination[..max]);
        if (read <= 0) return 0;

        int keyLen = _key.Length;
        int keyPos = (int)((_keyBaseOffset + offset) % keyLen);
        for (int i = 0; i < read; i++)
        {
            destination[i] ^= _key[keyPos];
            keyPos++;
            if (keyPos == keyLen) keyPos = 0;
        }
        return read;
    }

    public ValueTask<int> ReadAtAsync(long offset, Memory<byte> destination, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(ReadAt(offset, destination.Span));
    }

    public IBinarySource Slice(long offset, long length)
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);
        Bounds(offset, length, _slice.Length);
        return new OffsetXorBinarySource(_slice.Slice(offset, length), _key, checked(_keyBaseOffset + offset));
    }

    public Stream OpenRead()
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);
        return new BinarySourceReadStream(this);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
            _slice.Dispose();
    }

    public ValueTask DisposeAsync() => Interlocked.Exchange(ref _disposed, 1) == 0
        ? _slice.DisposeAsync()
        : ValueTask.CompletedTask;
}

public sealed class XuseXarcArchiveFormat()
    : ClassicArchive("archive.xuse.xarc", "Xuse XARC", "Xuse / ETERNAL", ".arc")
{
    private const int MinProbeBytes = 8;
    private const int EntryHeaderSize = 0x20;

    public override FormatProbeHints ProbeHints => FormatProbeHints.ByExtension;

    protected override bool Matches(string name, IBinarySource source, ResourceLimits limits)
    {
        if (!Extension(name) || limits.MaxProbeBytes < MinProbeBytes || source.Length < 10)
            return false;

        Span<byte> hdr = stackalloc byte[MinProbeBytes];
        source.ReadExactlyAt(0, hdr);
        if (!hdr[..4].SequenceEqual("XARC"u8))
            return false;

        uint count = U32(hdr, 4);
        if (count == 0)
            return false;
        long headerLen = 8L + (long)count * 4L + 2L;
        return headerLen <= source.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource source, OperationContext context)
    {
        var ct = context.CancellationToken;
        var limits = context.Limits;
        long indexBudget = Math.Min(limits.MaxIndexBytes, limits.MaxMemoryCacheBytes);

        byte[] prefix = Bytes(source, 0, 8, indexBudget, ct);
        Require(prefix.AsSpan(0, 4).SequenceEqual("XARC"u8), "Invalid XARC signature.");
        uint count = U32(prefix, 4);
        Require(count > 0, "Empty XARC archive.");
        Size(count, limits.MaxEntryCount);

        long headerLen = checked(8L + (long)count * 4L + 2L);
        Bounds(0, headerLen, source.Length);
        byte[] header = Bytes(source, 0, headerLen, indexBudget, ct);
        Require(XuseSupport.Crc16Xmodem(header) == 0, "Invalid XARC header CRC16.");

        var usedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var nextSuffix = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var items = new List<Item>((int)count);
        long totalIndexBytes = headerLen;
        long totalMetadataBytes = 0;
        byte[] entryHdr = new byte[EntryHeaderSize];

        for (int i = 0; i < count; i++)
        {
            ct.ThrowIfCancellationRequested();
            long entryOff = U32(header, 8 + i * 4);
            Require(entryOff >= headerLen, "XARC entry offset overlaps header.");
            Bounds(entryOff, EntryHeaderSize, source.Length);
            source.ReadExactlyAt(entryOff, entryHdr);

            bool validTag = entryHdr.AsSpan(0, 5).SequenceEqual("DATA "u8)
                && (entryHdr[5] == 0 || entryHdr[5] == (byte)' ')
                && entryHdr[6] == 0
                && entryHdr[7] == 0;
            Require(validTag, "Invalid XARC entry chunk tag.");

            uint nameLen = U32(entryHdr, 0x18);
            uint dataLen = U32(entryHdr, 0x1C);
            Require(nameLen > 0, "Empty XARC entry name.");
            Size(nameLen, limits.MaxMetadataBytes);

            long nameAndCrcLen = checked((long)nameLen + 2L);
            totalIndexBytes = checked(totalIndexBytes + EntryHeaderSize + nameAndCrcLen);
            Size(totalIndexBytes, indexBudget);

            long payloadOff = checked(entryOff + EntryHeaderSize + nameAndCrcLen);
            Bounds(entryOff + EntryHeaderSize, nameAndCrcLen, source.Length);
            Bounds(payloadOff, checked((long)dataLen + 2L), source.Length);

            byte[] nameAndCrc = Bytes(source, entryOff + EntryHeaderSize, nameAndCrcLen, indexBudget, ct);
            ushort entryCrc = XuseSupport.Crc16Xmodem(entryHdr);
            entryCrc = XuseSupport.Crc16Xmodem(nameAndCrc, entryCrc);
            Require(entryCrc == 0, $"Invalid XARC entry header CRC16 at index {i}.");

            Span<byte> nameBytes = nameAndCrc.AsSpan(0, (int)nameLen);
            for (int j = 0; j < nameBytes.Length; j++)
            {
                byte b = nameBytes[j];
                nameBytes[j] = (byte)((b >> 4) | (b << 4));
            }

            string rawName = Sjis.GetString(nameBytes);
            string safePath = XuseSupport.DeduplicatePath(XuseSupport.NormalizeSafePath(rawName), usedPaths, nextSuffix);
            totalMetadataBytes = checked(totalMetadataBytes + checked((long)safePath.Length * 2L));
            Size(totalMetadataBytes, limits.MaxMetadataBytes);

            var meta = new Dictionary<string, string>(StringComparer.Ordinal);
            string? timestamp = FormatSystemTime(entryHdr.AsSpan(8, 16));
            if (timestamp is not null)
                meta["xarc.timestamp"] = timestamp;

            long capturedPayloadOff = payloadOff;
            long capturedDataLen = dataLen;
            items.Add(new Item(
                safePath,
                capturedPayloadOff,
                capturedDataLen,
                capturedDataLen,
                Metadata: meta.Count > 0 ? meta : null,
                OpenSource: ctx =>
                {
                    Span<byte> trailer = stackalloc byte[2];
                    source.ReadExactlyAt(checked(capturedPayloadOff + capturedDataLen), trailer);
                    ushort expected = BinaryPrimitives.ReadUInt16BigEndian(trailer);
                    XuseSupport.VerifyCrc16Stream(source, capturedPayloadOff, capturedDataLen, expected, ctx.CancellationToken);
                    return source.Slice(capturedPayloadOff, capturedDataLen);
                }));
        }

        return items;
    }

    private static string? FormatSystemTime(ReadOnlySpan<byte> bytes)
    {
        int year = U16(bytes, 0);
        int month = U16(bytes, 2);
        int day = U16(bytes, 4);
        int hour = U16(bytes, 6);
        int minute = U16(bytes, 8);
        int second = U16(bytes, 10);
        int ms = U16(bytes, 12);
        if (year is < 1601 or > 9999 || month is < 1 or > 12 || day is < 1 or > 31 ||
            hour > 23 || minute > 59 || second > 59 || ms > 999)
            return null;
        if (day > DateTime.DaysInMonth(year, month))
            return null;
        return new DateTime(year, month, day, hour, minute, second, ms, DateTimeKind.Unspecified)
            .ToString("yyyy-MM-ddTHH:mm:ss.fff", CultureInfo.InvariantCulture);
    }
}

public sealed class XuseGafArchiveFormat()
    : ClassicArchive("archive.xuse.gaf", "Xuse GAF4", "Xuse / ETERNAL", ".004", ".gaf")
{
    private const int PrefixSize = 0x4A;
    private const int MinArchiveSize = PrefixSize + 2;
    private const ushort SupportedVersion = 0x0300;
    private const uint MaxChunksPerEntry = 1024;
    private const string KeyParameterName = "xuse_gaf_key";

    public override FormatProbeHints ProbeHints => FormatProbeHints.ByExtension;

    protected override bool Matches(string name, IBinarySource source, ResourceLimits limits)
    {
        if (!Extension(name) || limits.MaxProbeBytes < 6 || source.Length < MinArchiveSize)
            return false;

        if (limits.MaxProbeBytes < PrefixSize)
        {
            Span<byte> sig = stackalloc byte[6];
            source.ReadExactlyAt(0, sig);
            return sig[..4].SequenceEqual("GAF4"u8) && U16(sig, 4) == SupportedVersion;
        }

        Span<byte> prefix = stackalloc byte[PrefixSize];
        source.ReadExactlyAt(0, prefix);
        if (!prefix[..4].SequenceEqual("GAF4"u8) || U16(prefix, 4) != SupportedVersion)
            return false;

        ReadOnlySpan<byte> titleArea = prefix.Slice(6, 0x40);
        int nul = titleArea.IndexOf((byte)0);
        int titleLen = nul < 0 ? titleArea.Length : nul;
        if (titleLen == 0)
            return false;

        uint count = U32(prefix, 0x46);
        if (count == 0)
            return false;
        long minHeaderEnd = (long)PrefixSize + (long)count * 4L + 2L;
        return minHeaderEnd <= source.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource source, OperationContext context)
    {
        var ct = context.CancellationToken;
        var limits = context.Limits;
        long indexBudget = Math.Min(limits.MaxIndexBytes, limits.MaxMemoryCacheBytes);

        byte[] prefix = Bytes(source, 0, PrefixSize, indexBudget, ct);
        Require(prefix.AsSpan(0, 4).SequenceEqual("GAF4"u8), "Invalid GAF4 signature.");
        Require(U16(prefix, 4) == SupportedVersion, "Unsupported GAF4 version.");

        ReadOnlySpan<byte> titleArea = prefix.AsSpan(6, 0x40);
        int nul = titleArea.IndexOf((byte)0);
        ReadOnlySpan<byte> titleBytes = nul < 0 ? titleArea : titleArea[..nul];
        Require(!titleBytes.IsEmpty, "Empty GAF4 title.");

        uint count = U32(prefix, 0x46);
        Require(count > 0, "Empty GAF4 archive.");
        Size(count, limits.MaxEntryCount);

        string? overrideKey = Key(context, KeyParameterName);
        string keyName = string.IsNullOrEmpty(overrideKey) ? Path.GetFileName(name) : overrideKey;
        byte[] keyNameBytes = Sjis.GetBytes(keyName.ToLowerInvariant());
        Require(keyNameBytes.Length > 0, "Empty GAF4 filename key.");

        byte[] fkey = XuseSupport.DeriveGaf4Key(keyNameBytes);
        byte[] ckey = XuseSupport.DeriveGaf4Key(titleBytes);
        (int pad0, int pad1) = XuseSupport.ComputeGaf4Pads(fkey);

        long tableLen = checked((long)count * 4L);
        long headerEnd = checked((long)PrefixSize + pad0 + tableLen + pad1 + 2L);
        Bounds(0, headerEnd, source.Length);

        byte[] header = Bytes(source, 0, headerEnd, indexBudget, ct);
        Require(
            XuseSupport.Crc16Xmodem(header) == 0,
            $"Invalid GAF4 header CRC16. If the archive was renamed, supply the original filename via '{KeyParameterName}'.");

        long totalIndexBytes = checked(headerEnd + tableLen);
        Size(totalIndexBytes, indexBudget);
        byte[] mask = new byte[(int)tableLen];
        int klen = fkey.Length;
        for (int i = 0; i < mask.Length; i++)
        {
            ct.ThrowIfCancellationRequested();
            byte bl = unchecked((byte)(fkey[i % klen] + i));
            mask[i] = unchecked((byte)((fkey[(i + 1) % klen] ^ bl) + count));
        }

        int mlen = mask.Length - 1;
        Require(mlen > 0, "Invalid GAF4 offset mask.");
        var offsets = new uint[count];
        int tableBase = PrefixSize + pad0;
        for (int i = 0; i < count; i++)
        {
            ct.ThrowIfCancellationRequested();
            int edi = tableBase + i * 4;
            uint off =
                (uint)(header[edi] ^ mask[edi % mlen]) |
                ((uint)(header[edi + 1] ^ mask[(edi + 1) % mlen]) << 8) |
                ((uint)(header[edi + 2] ^ mask[(edi + 2) % mlen]) << 16) |
                ((uint)(header[edi + 3] ^ mask[(edi + 3) % mlen]) << 24);
            Require(off >= headerEnd && off < source.Length, $"GAF4 entry offset 0x{off:X} out of range.");
            offsets[i] = off;
        }

        byte[] ck = ckey.AsSpan(0, ckey.Length - 1).ToArray();
        Require(ck.Length > 0, "Empty GAF4 content key.");

        var usedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var nextSuffix = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var items = new List<Item>((int)count);
        long totalMetadataBytes = 0;
        Span<byte> hdrBuf = stackalloc byte[10];
        Span<byte> decHdr = stackalloc byte[8];
        Span<byte> peek = stackalloc byte[12];
        var chunks = new List<(string Tag, long Offset, uint Size)>();

        for (int i = 0; i < count; i++)
        {
            ct.ThrowIfCancellationRequested();
            long entryOff = offsets[i];
            Bounds(entryOff, 10L, source.Length);
            source.ReadExactlyAt(entryOff, hdrBuf);
            Require(XuseSupport.Crc16Xmodem(hdrBuf) == 0, $"Invalid GAF4 DSET CRC16 at 0x{entryOff:X}.");
            DecryptAt(hdrBuf[..8], decHdr, ck, entryOff);
            Require(decHdr[..4].SequenceEqual("DSET"u8), $"Invalid GAF4 entry tag at 0x{entryOff:X}.");

            uint chunkCount = U32(decHdr, 4);
            Require(chunkCount > 0 && chunkCount <= MaxChunksPerEntry, "Invalid GAF4 chunk count.");

            chunks.Clear();
            string? ftag = null;
            long pos = checked(entryOff + 10L);
            for (uint c = 0; c < chunkCount; c++)
            {
                ct.ThrowIfCancellationRequested();
                totalIndexBytes = checked(totalIndexBytes + 10L);
                Size(totalIndexBytes, indexBudget);
                Bounds(pos, 10L, source.Length);
                source.ReadExactlyAt(pos, hdrBuf);
                Require(XuseSupport.Crc16Xmodem(hdrBuf) == 0, $"Invalid GAF4 chunk CRC16 at 0x{pos:X}.");
                DecryptAt(hdrBuf[..8], decHdr, ck, pos);

                for (int t = 0; t < 4; t++)
                    Require(decHdr[t] is >= 0x20 and <= 0x7E, "Invalid GAF4 chunk tag byte.");
                string tag = Encoding.ASCII.GetString(decHdr[..4]);
                uint chunkSize = U32(decHdr, 4);
                long payloadOff = checked(pos + 10L);
                Bounds(payloadOff, chunkSize, source.Length);

                if (tag == "FTAG")
                {
                    Size(chunkSize, limits.MaxMetadataBytes);
                    totalIndexBytes = checked(totalIndexBytes + chunkSize);
                    Size(totalIndexBytes, indexBudget);
                    byte[] rawTag = Bytes(source, payloadOff, chunkSize, limits.MaxMetadataBytes, ct);
                    DecryptInPlace(rawTag, ck, payloadOff);
                    int end = rawTag.Length > 0 && rawTag[^1] == 0 ? rawTag.Length - 1 : rawTag.Length;
                    Require(rawTag.AsSpan(0, end).IndexOf((byte)0) < 0, "Embedded NUL byte in GAF4 FTAG.");
                    ftag = Sjis.GetString(rawTag, 0, end);
                }
                else
                {
                    chunks.Add((tag, payloadOff, chunkSize));
                }

                pos = checked(payloadOff + chunkSize);
            }

            if (chunks.Count == 0)
                continue;

            string baseSafe = string.IsNullOrEmpty(ftag)
                ? i.ToString("D4", CultureInfo.InvariantCulture)
                : XuseSupport.NormalizeSafePath(ftag);

            int slash = baseSafe.LastIndexOf('/');
            string dir = slash >= 0 ? baseSafe[..(slash + 1)] : string.Empty;
            string file = slash >= 0 ? baseSafe[(slash + 1)..] : baseSafe;
            int dot = file.LastIndexOf('.');
            string stem = dot > 0 ? file[..dot] : file;
            string existingExt = dot > 0 ? file[dot..] : string.Empty;

            foreach (var (tag, payloadOff, chunkSize) in chunks)
            {
                ct.ThrowIfCancellationRequested();
                Size(items.Count + 1L, limits.MaxEntryCount);
                long dataOff = payloadOff;
                long dataSize = chunkSize;
                string? detectedExt = null;
                var meta = new Dictionary<string, string>(StringComparer.Ordinal) { ["gaf4.tag"] = tag };

                if (tag is "PICT" or "EXAL" && chunkSize >= 8)
                {
                    int peekLen = (int)Math.Min(chunkSize, peek.Length);
                    source.ReadExactlyAt(payloadOff, peek[..peekLen]);
                    DecryptInPlace(peek[..peekLen], ck, payloadOff);
                    uint headerPrefix = U32(peek, 0);
                    detectedExt = XuseSupport.DetectImageExtension(peek[4..peekLen]);
                    if (headerPrefix == 0 && detectedExt is not null)
                    {
                        dataOff = checked(payloadOff + 4L);
                        dataSize = chunkSize - 4L;
                        meta["gaf4.prefix"] = "0x00000000";
                    }
                }

                string entryPath;
                if (tag == "PICT")
                {
                    entryPath = string.IsNullOrEmpty(existingExt)
                        ? $"{dir}{stem}{detectedExt ?? ".bin"}"
                        : baseSafe;
                }
                else if (tag == "EXAL")
                {
                    entryPath = $"{dir}{stem}.exal{detectedExt ?? ".bin"}";
                }
                else
                {
                    entryPath = $"{dir}{stem}.{tag.Trim().ToLowerInvariant()}";
                }

                string safePath = XuseSupport.DeduplicatePath(XuseSupport.NormalizeSafePath(entryPath), usedPaths, nextSuffix);
                totalMetadataBytes = checked(totalMetadataBytes + checked((long)safePath.Length * 2L));
                Size(totalMetadataBytes, limits.MaxMetadataBytes);

                long capturedOff = dataOff;
                long capturedSize = dataSize;
                items.Add(new Item(
                    safePath,
                    capturedOff,
                    capturedSize,
                    capturedSize,
                    Metadata: meta,
                    OpenSource: _ => new OffsetXorBinarySource(source.Slice(capturedOff, capturedSize), ck, capturedOff)));
            }
        }

        return items;
    }

    private static void DecryptAt(ReadOnlySpan<byte> input, Span<byte> output, byte[] key, long fileOffset)
    {
        int keyLen = key.Length;
        int keyPos = (int)(fileOffset % keyLen);
        for (int i = 0; i < input.Length; i++)
        {
            output[i] = (byte)(input[i] ^ key[keyPos]);
            keyPos++;
            if (keyPos == keyLen) keyPos = 0;
        }
    }

    private static void DecryptInPlace(Span<byte> data, byte[] key, long fileOffset)
    {
        int keyLen = key.Length;
        int keyPos = (int)(fileOffset % keyLen);
        for (int i = 0; i < data.Length; i++)
        {
            data[i] ^= key[keyPos];
            keyPos++;
            if (keyPos == keyLen) keyPos = 0;
        }
    }
}
