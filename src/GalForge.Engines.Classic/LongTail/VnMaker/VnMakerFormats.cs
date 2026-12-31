// Format references (MIT): GARbro-Mod ArcFormats/VnMaker/ArcZIP.cs, AudioMP3.cs, AudioOGG.cs & ImagePNG.cs (morkt).
using System.IO.Compression;

namespace GalForge.Engines.Classic;

internal static class VnMakerShared
{
    internal static readonly byte[] XorKey = [0x0A, 0x2B, 0x36, 0x6F, 0x0B];

    internal static void DecryptInPlace(byte[] data, long startOffset, CancellationToken ct)
    {
        for (int i = 0; i < data.Length; i++)
        {
            if ((i & 0xFFFF) == 0) ct.ThrowIfCancellationRequested();
            data[i] ^= XorKey[(int)((startOffset + i) % XorKey.Length)];
        }
    }

    internal static byte[] ReadDecryptedPrefix(IBinarySource s, int length)
    {
        byte[] buf = s.ReadBytesAt(0, length);
        for (int i = 0; i < buf.Length; i++)
            buf[i] ^= XorKey[i % XorKey.Length];
        return buf;
    }
}

internal sealed class VnMakerZipArchive()
    : LongTailArchive("VnMaker", "ZIP", ".zip")
{
    // "PK\x03\x04" XOR [0x0A, 0x2B, 0x36, 0x6F]
    private static ReadOnlySpan<byte> EncryptedLocalMagic => [0x5A, 0x60, 0x35, 0x6B];

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 22 || l.MaxProbeBytes < 4) return false;
        if (!Magic(s, EncryptedLocalMagic)) return false;

        int tailLen = (int)Math.Min(s.Length, Math.Min(65557, l.MaxMemoryCacheBytes));
        long tailStart = s.Length - tailLen;
        byte[] tail = s.ReadBytesAt(tailStart, tailLen);
        VnMakerShared.DecryptInPlace(tail, tailStart, CancellationToken.None);
        for (int i = tailLen - 22; i >= 0; i--)
        {
            if (U32(tail, i) != 0x06054B50u) continue;
            int commentLen = U16(tail, i + 20);
            if (i + 22 + commentLen != tailLen) continue;
            int count = U16(tail, i + 10);
            uint cdSize = U32(tail, i + 12);
            uint cdOff = U32(tail, i + 16);
            return count > 0 && count <= l.MaxEntryCount &&
                   cdSize <= l.MaxIndexBytes &&
                   (long)cdOff + cdSize <= tailStart + i;
        }
        return false;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        using var xor = new Wave6Batch4Helper.XorBinarySource(
            s.Slice(0, s.Length), VnMakerShared.XorKey, Wave6Batch4Helper.XorMode.Repeating);
        using var stream = xor.OpenRead();
        using var zip = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: false);

        var items = new List<Item>();
        foreach (var entry in zip.Entries)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            if (string.IsNullOrEmpty(entry.Name) || entry.FullName.EndsWith('/') || entry.FullName.EndsWith('\\'))
                continue;
            Size(items.Count + 1L, c.Limits.MaxEntryCount);
            Require(Wave6Batch4Helper.TryNormalizeRelativePath(entry.FullName, out string path),
                "Invalid VnMaker ZIP entry path.");

            string fullName = entry.FullName;
            long packed = entry.CompressedLength;
            long unpacked = entry.Length;
            items.Add(new Item(path, 0, Math.Min(packed, s.Length), unpacked, ctx =>
            {
                long max = Math.Min(ctx.Limits.MaxMemoryCacheBytes, ctx.Limits.MaxExtractionBytes);
                Size(unpacked, max);
                using var entryXor = new Wave6Batch4Helper.XorBinarySource(
                    s.Slice(0, s.Length), VnMakerShared.XorKey, Wave6Batch4Helper.XorMode.Repeating);
                using var entryStream = entryXor.OpenRead();
                using var innerZip = new ZipArchive(entryStream, ZipArchiveMode.Read, leaveOpen: false);
                var target = innerZip.GetEntry(fullName) ?? throw new InvalidDataException("ZIP entry missing.");
                using var src = target.Open();
                using var ms = new MemoryStream();
                byte[] buf = new byte[16384];
                long total = 0;
                int read;
                while ((read = src.Read(buf, 0, buf.Length)) > 0)
                {
                    ctx.CancellationToken.ThrowIfCancellationRequested();
                    total += read;
                    if (total > max || total > Array.MaxLength)
                        throw new FormatFailure(DiagnosticCode.ResourceLimitExceeded, "ZIP entry exceeds limit.");
                    ms.Write(buf, 0, read);
                }
                return ms.ToArray();
            }));
        }
        Require(items.Count > 0, "Empty VnMaker ZIP archive.");
        return items;
    }
}

internal sealed class VnMakerMp3Audio()
    : LongTailAudio("VnMaker", "MP3", ".mp3")
{
    private static bool IsValidMpegLayer3Sync(ReadOnlySpan<byte> h) =>
        h.Length >= 4 &&
        h[0] == 0xFF &&
        (h[1] & 0xE6) == 0xE2 &&
        (h[2] & 0xF0) is not (0x00 or 0xF0) &&
        (h[2] & 0x0C) != 0x0C;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 10 || l.MaxProbeBytes < 10) return false;
        byte[] raw = s.ReadBytesAt(0, 10);
        // Never match plaintext MP3 / ID3.
        if (raw.AsSpan(0, 3).SequenceEqual("ID3"u8) || IsValidMpegLayer3Sync(raw))
            return false;

        byte[] dec = VnMakerShared.ReadDecryptedPrefix(s, 10);
        if (dec.AsSpan(0, 3).SequenceEqual("ID3"u8) &&
            dec[3] < 0x80 && dec[4] < 0x80 &&
            dec[6] < 0x80 && dec[7] < 0x80 && dec[8] < 0x80 && dec[9] < 0x80)
        {
            int tagSize = (dec[6] << 21) | (dec[7] << 14) | (dec[8] << 7) | dec[9];
            if (dec[3] > 3 && (dec[5] & 0x10) != 0) tagSize += 10;
            long syncPos = 10L + tagSize;
            if (syncPos + 4 <= s.Length && syncPos + 4 <= l.MaxProbeBytes)
            {
                byte[] sync = s.ReadBytesAt(syncPos, 4);
                VnMakerShared.DecryptInPlace(sync, syncPos, CancellationToken.None);
                return IsValidMpegLayer3Sync(sync);
            }
            return syncPos < s.Length;
        }
        return Extension(name) && IsValidMpegLayer3Sync(dec);
    }

    protected override DecodedAudio Decode(IBinarySource s, OperationContext c)
    {
        long max = Math.Min(c.Limits.MaxMemoryCacheBytes, c.Limits.MaxExtractionBytes);
        byte[] data = Bytes(s, 0, s.Length, max, c.CancellationToken);
        VnMakerShared.DecryptInPlace(data, 0, c.CancellationToken);
        return new DecodedAudio(data, "mp3", SuggestedExtension: ".mp3");
    }
}

internal sealed class VnMakerOggAudio()
    : LongTailAudio("VnMaker", "OGG", ".ogg")
{
    // "OggS" XOR [0x0A, 0x2B, 0x36, 0x6F]
    private static ReadOnlySpan<byte> EncryptedOggMagic => [0x45, 0x4C, 0x51, 0x3C];

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 27 || l.MaxProbeBytes < 27) return false;
        if (!Magic(s, EncryptedOggMagic)) return false;
        byte[] header = VnMakerShared.ReadDecryptedPrefix(s, 27);
        if (header[4] != 0) return false;
        int segCount = header[26];
        if (segCount <= 0 || 27L + segCount > s.Length || 27L + segCount > l.MaxProbeBytes) return false;
        byte[] segs = s.ReadBytesAt(27, segCount);
        VnMakerShared.DecryptInPlace(segs, 27, CancellationToken.None);
        long pageLen = 27L + segCount;
        foreach (byte b in segs) pageLen += b;
        return pageLen <= s.Length;
    }

    protected override DecodedAudio Decode(IBinarySource s, OperationContext c)
    {
        long max = Math.Min(c.Limits.MaxMemoryCacheBytes, c.Limits.MaxExtractionBytes);
        byte[] data = Bytes(s, 0, s.Length, max, c.CancellationToken);
        VnMakerShared.DecryptInPlace(data, 0, c.CancellationToken);
        return new DecodedAudio(data, "ogg", SuggestedExtension: ".ogg");
    }
}

internal sealed class VnMakerPngImage()
    : ClassicImage("image.vnmaker.png", "VnMaker PNG", "VnMaker", ".png")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 24 || l.MaxProbeBytes < 24) return false;
        byte[] head = VnMakerShared.ReadDecryptedPrefix(s, 24);
        return Wave7Batch1Helper.IsValidPngHeader(head, l);
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        byte[] data = Bytes(s, 0, s.Length, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        VnMakerShared.DecryptInPlace(data, 0, c.CancellationToken);
        var (w, h, rgba) = SkiaImageRgba.Decode(data, c.Limits, c.CancellationToken);
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, h, rgba)]));
    }
}
