// Format references (MIT): GARbro / GARbro-Mod ArcFormats (morkt).
// Crowd/AudioEOG.cs, ImageCRZ.cs, ImageCWL.cs, ImageCWP.cs, ImageGAX.cs, ImageZBM.cs
namespace GalForge.Engines.Classic;

// Crowd PCK
public sealed class CrowdPckArchiveFormat() : ClassicArchive("archive.crowd.pck", "Crowd PCK", "Crowd", ".pck")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.ByExtension;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (!Extension(name) || s.Length < 20 || l.MaxProbeBytes < 16) return false;
        int count = s.ReadInt32LE(0);
        if (count <= 0 || count > l.MaxEntryCount) return false;
        long tableSize = (long)count * 12;
        if (4 + tableSize >= s.Length || tableSize > l.MaxIndexBytes) return false;
        long firstOff = s.ReadUInt32LE(8), firstSize = s.ReadUInt32LE(12);
        return firstOff >= 4 + tableSize && firstOff + firstSize <= s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int count = Size(s.ReadInt32LE(0), c.Limits.MaxEntryCount);
        long tableSize = checked((long)count * 12);
        byte[] table = Bytes(s, 4, tableSize, c.Limits.MaxIndexBytes);
        var entries = new (long Offset, long Size)[count];
        for (int i = 0; i < count; i++)
        {
            long off = U32(table, i * 12 + 4);
            long size = U32(table, i * 12 + 8);
            Require(off >= 4 + tableSize, "Crowd PCK entry overlaps index.");
            Bounds(off, size, s.Length);
            entries[i] = (off, size);
        }

        long namePos = 4 + tableSize;
        var buf = new List<byte>(64);
        for (int i = 0; i < count; i++)
        {
            buf.Clear();
            while (namePos < s.Length && buf.Count < 260)
            {
                byte b = s.ReadUInt8(namePos++);
                if (b == 0) break;
                buf.Add(b);
            }
            Require(buf.Count is > 0 and < 260, "Invalid Crowd PCK entry name.");
            string entryName = Sjis.GetString(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(buf));
            Require(Wave5Shared.IsCleanRelativeName(entryName), "Invalid Crowd PCK entry name.");
            yield return new(entryName, entries[i].Offset, entries[i].Size);
        }
    }
}

// Crowd PKWV
public sealed class CrowdPkwvArchiveFormat() : ClassicArchive("archive.crowd.pkwv", "Crowd PKWV", "Crowd", ".pck")
{
    private readonly record struct WaveFmt(ushort Tag, ushort Channels, uint Rate, uint AvgBps, ushort Bits, ushort Align);

    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("PKWV"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 8 + 0x14 + 0x18 || l.MaxProbeBytes < 8 || !Magic(s, "PKWV"u8)) return false;
        int fmtCount = s.ReadUInt16LE(4);
        int count = s.ReadUInt16LE(6);
        long baseOff = 8L + fmtCount * 0x14L + count * 0x18L;
        return fmtCount > 0 && count > 0 && count <= l.MaxEntryCount && baseOff < s.Length;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        int fmtCount = s.ReadUInt16LE(4);
        int count = Size(s.ReadUInt16LE(6), c.Limits.MaxEntryCount);
        long fmtsLen = checked((long)fmtCount * 0x14);
        long entsLen = checked((long)count * 0x18);
        long baseOff = 8L + fmtsLen + entsLen;
        byte[] fmtsRaw = Bytes(s, 8, fmtsLen, c.Limits.MaxIndexBytes);
        byte[] entsRaw = Bytes(s, 8 + fmtsLen, entsLen, c.Limits.MaxIndexBytes);
        var formats = new WaveFmt[fmtCount];
        for (int i = 0; i < fmtCount; i++)
        {
            int p = i * 0x14;
            formats[i] = new WaveFmt(
                (ushort)U16(fmtsRaw, p),
                (ushort)U16(fmtsRaw, p + 2),
                U32(fmtsRaw, p + 4),
                U32(fmtsRaw, p + 8),
                (ushort)U16(fmtsRaw, p + 12),
                (ushort)U16(fmtsRaw, p + 14));
        }

        for (int i = 0; i < count; i++)
        {
            int p = i * 0x18;
            int fmtIdx = U16(entsRaw, p);
            Require(fmtIdx < formats.Length, "Invalid PKWV format index.");
            string entryName = Name(entsRaw.AsSpan(p + 2, 10)) + ".wav";
            long size = U32(entsRaw, p + 0x0C);
            long rel = Wave2.I64(entsRaw, p + 0x10);
            Require(rel >= 0, "Invalid PKWV entry offset.");
            long abs = checked(baseOff + rel);
            Bounds(abs, size, s.Length);
            WaveFmt fmt = formats[fmtIdx];
            yield return new(entryName, abs, size, checked(size + 44), ctx =>
            {
                int pcmLen = Size(size, ctx.Limits.MaxMemoryCacheBytes - 44);
                byte[] wav = new byte[44 + pcmLen];
                "RIFF"u8.CopyTo(wav);
                BinaryPrimitives.WriteUInt32LittleEndian(wav.AsSpan(4), checked((uint)(36 + pcmLen)));
                "WAVEfmt "u8.CopyTo(wav.AsSpan(8));
                BinaryPrimitives.WriteUInt32LittleEndian(wav.AsSpan(16), 16);
                BinaryPrimitives.WriteUInt16LittleEndian(wav.AsSpan(20), fmt.Tag);
                BinaryPrimitives.WriteUInt16LittleEndian(wav.AsSpan(22), fmt.Channels);
                BinaryPrimitives.WriteUInt32LittleEndian(wav.AsSpan(24), fmt.Rate);
                BinaryPrimitives.WriteUInt32LittleEndian(wav.AsSpan(28), fmt.AvgBps);
                BinaryPrimitives.WriteUInt16LittleEndian(wav.AsSpan(32), fmt.Align);
                BinaryPrimitives.WriteUInt16LittleEndian(wav.AsSpan(34), fmt.Bits);
                "data"u8.CopyTo(wav.AsSpan(36));
                BinaryPrimitives.WriteUInt32LittleEndian(wav.AsSpan(40), (uint)pcmLen);
                s.ReadExactlyAt(abs, wav.AsSpan(44, pcmLen));
                return wav;
            });
        }
    }
}

internal static class Bgr555Helper
{
    internal static byte[] Decode(ReadOnlySpan<byte> src, int w, int h, int stride)
    {
        byte[] rgba = new byte[checked(w * h * 4)];
        for (int y = 0; y < h; y++)
        for (int x = 0; x < w; x++)
        {
            ushort v = BinaryPrimitives.ReadUInt16LittleEndian(src.Slice(y * stride + x * 2, 2));
            int d = (y * w + x) * 4;
            rgba[d] = (byte)(((v >> 10) & 0x1F) * 255 / 31);
            rgba[d + 1] = (byte)(((v >> 5) & 0x1F) * 255 / 31);
            rgba[d + 2] = (byte)((v & 0x1F) * 255 / 31);
            rgba[d + 3] = 255;
        }
        return rgba;
    }
}

public sealed class CrowdCwlImageDecoder() : ClassicImage("image.crowd.cwl", "Crowd CWL", "Crowd", ".cwl")
{
    private static ReadOnlySpan<byte> CwdMagic => "cwd format  - version 1.00 -"u8;

    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("SZDD"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (limits.MaxProbeBytes < 0x14 || s.Length < 0x14 || !Magic(s, "SZDD"u8)) return false;
        int take = (int)Math.Min(s.Length - 0x0E, Math.Min(limits.MaxProbeBytes - 0x0E, 100));
        byte[] comp = new byte[take];
        s.ReadExactlyAt(0x0E, comp);
        byte[] head = ClassicWave4Helper.UnpackLzss(comp, 0x38, 128, CancellationToken.None, frameFill: 0x20, initPos: 0xFF0);
        return head.Length >= 0x38 && head.AsSpan(0, CwdMagic.Length).SequenceEqual(CwdMagic);
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        int unpLen = Size(s.ReadUInt32LE(10), c.Limits.MaxDecodedImageBytes);
        byte[] comp = Bytes(s, 0x0E, Size(s.Length - 0x0E, c.Limits.MaxMemoryCacheBytes), c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        byte[] cwd = ClassicWave4Helper.UnpackLzss(comp, unpLen, c.Limits.MaxDecodedImageBytes, c.CancellationToken, frameFill: 0x20, initPos: 0xFF0);
        Require(cwd.Length >= 0x38 && cwd.AsSpan(0, CwdMagic.Length).SequenceEqual(CwdMagic), "Invalid CWL/CWD header.");
        uint key = cwd[0x34] + 0x259Au;
        int w = checked((int)(U32(cwd, 0x2C) + key));
        int h = checked((int)(U32(cwd, 0x30) + key));
        Pixels(w, h, c.Limits);
        Bounds(0x38, checked(w * h * 2), cwd.Length);
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, h, Bgr555Helper.Decode(cwd.AsSpan(0x38), w, h, w * 2))]));
    }
}

public sealed class CrowdZbmImageDecoder() : ClassicImage("image.crowd.zbm", "Crowd ZBM", "Crowd", ".zbm")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("SZDD"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (limits.MaxProbeBytes < 0x14 || s.Length < 0x14 || !Magic(s, "SZDD"u8)) return false;
        int take = (int)Math.Min(s.Length - 0x0E, Math.Min(limits.MaxProbeBytes - 0x0E, 100));
        byte[] comp = new byte[take];
        s.ReadExactlyAt(0x0E, comp);
        byte[] head = ClassicWave4Helper.UnpackLzss(comp, 54, 128, CancellationToken.None, frameFill: 0x20, initPos: 0xFF0);
        return head.Length >= 54 && (byte)(head[0] ^ 0xFF) == (byte)'B' && (byte)(head[1] ^ 0xFF) == (byte)'M';
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        int unpLen = Size(s.ReadUInt32LE(10), c.Limits.MaxDecodedImageBytes);
        byte[] comp = Bytes(s, 0x0E, Size(s.Length - 0x0E, c.Limits.MaxMemoryCacheBytes), c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        byte[] bmp = ClassicWave4Helper.UnpackLzss(comp, unpLen, c.Limits.MaxDecodedImageBytes, c.CancellationToken, frameFill: 0x20, initPos: 0xFF0);
        int xorLen = Math.Min(100, bmp.Length);
        for (int i = 0; i < xorLen; i++) bmp[i] ^= 0xFF;
        var (w, h, rgba) = SkiaImageRgba.Decode(bmp, c.Limits, c.CancellationToken);
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, h, rgba)]));
    }
}

public sealed class CrowdCrzImageDecoder() : ClassicImage("image.crowd.crz", "Crowd CRZ", "Crowd", ".crz")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.ByExtension;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits) =>
        Extension(name) && limits.MaxProbeBytes >= 0x14 && s.Length >= 0x14 && Magic(s, "SZDD"u8);

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        string? rawKey = null;
        c.Keys?.TryGetValue("crowd", "crz_key", out rawKey);
        if (string.IsNullOrWhiteSpace(rawKey))
            throw new FormatFailure(DiagnosticCode.KeyRequired, "Crowd CRZ image requires 'crz_key' key material.");
        byte[] key = ParseKey(rawKey);
        int unpLen = Size(s.ReadUInt32LE(10), c.Limits.MaxDecodedImageBytes);
        byte[] comp = Bytes(s, 0x0E, Size(s.Length - 0x0E, c.Limits.MaxMemoryCacheBytes), c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        byte[] data = ClassicWave4Helper.UnpackLzss(comp, unpLen, c.Limits.MaxDecodedImageBytes, c.CancellationToken, frameFill: 0x20, initPos: 0xFF0);
        int idEnd = Array.IndexOf(data, (byte)0);
        Require(idEnd > 0 && idEnd + 1 + 0x10 + 0x24 <= data.Length, "Invalid CRZ header.");
        int seedPos = idEnd + 1;
        int hdrPos = seedPos + 0x10;
        for (int i = 0; i < 0x24; i++)
            data[hdrPos + i] ^= (byte)(key[i % key.Length] ^ data[seedPos + (i & 0xF)]);
        int w = (int)U32(data, hdrPos + 4);
        int h = (int)U32(data, hdrPos + 0x10);
        int dataOff = I32(data, hdrPos + 0x18) + 0x34 + seedPos;
        Pixels(w, h, c.Limits);
        Bounds(dataOff, checked(w * h * 2), data.Length);
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, h, Bgr555Helper.Decode(data.AsSpan(dataOff), w, h, w * 2))]));
    }

    private static byte[] ParseKey(string raw)
    {
        string hex = raw.Replace(" ", "").Replace("-", "");
        if (hex.Length == 0x48 && hex.All(Uri.IsHexDigit))
            return Convert.FromHexString(hex);
        byte[] key = new byte[0x24];
        for (int i = 0; i < key.Length; i++) key[i] = (byte)(i * i);
        int k = 0;
        foreach (char ch in raw)
        {
            int t = ch;
            switch (t & 7)
            {
                case 0: key[k] = (byte)~t; break;
                case 1: key[k] <<= 1; break;
                case 2: key[k] *= key[k]; break;
                case 3: key[k] = (byte)~(key[k] << 1); break;
                case 4: key[k] = (byte)((key[k] + 0x32) << 1); break;
                case 5: { int n = ~key[k]; key[k] = (byte)n; k += n & 3; break; }
                case 6: { int n = key[k] >> 1; key[k] = (byte)n; k -= n & 3; break; }
                case 7: { int n = key[k] << 1; key[k] = (byte)n; k += n & 7; break; }
            }
            k = (k + 1) % key.Length;
            if (k < 0) k += key.Length;
        }
        return key;
    }
}

public sealed class CrowdCwpImageDecoder() : ClassicImage("image.crowd.cwp", "Crowd CWP", "Crowd", ".cwp", ".amp")
{
    private static readonly byte[] PngSig = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    public override FormatProbeHints ProbeHints => new(MagicDwordsLE: [U32("CWDP"u8, 0), U32("AMNP"u8, 0)]);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (limits.MaxProbeBytes < 0x11 || s.Length < 0x19) return false;
        if (!Magic(s, "CWDP"u8) && !Magic(s, "AMNP"u8)) return false;
        uint w = s.ReadUInt32BE(4), h = s.ReadUInt32BE(8);
        int bit = s.ReadUInt8(0xC), ct = s.ReadUInt8(0xD);
        return w > 0 && h > 0 && bit is 1 or 2 or 4 or 8 or 16 && ct is 0 or 2 or 3 or 4 or 6;
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        byte[] hdr = Bytes(s, 4, 0x15, c.Limits.MaxMetadataBytes, c.CancellationToken);
        byte[] body = Bytes(s, 0x19, Size(s.Length - 0x19, c.Limits.MaxMemoryCacheBytes), c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        byte[] footer = [0, 0, 0, 0, (byte)'I', (byte)'E', (byte)'N', (byte)'D', 0xAE, 0x42, 0x60, 0x82];
        byte[] png = new byte[0x29 + body.Length + footer.Length];
        PngSig.CopyTo(png.AsSpan(0, 8));
        png[0x0B] = 0x0D;
        "IHDR"u8.CopyTo(png.AsSpan(0x0C, 4));
        Buffer.BlockCopy(hdr, 0, png, 0x10, 0x15);
        "IDAT"u8.CopyTo(png.AsSpan(0x25, 4));
        Buffer.BlockCopy(body, 0, png, 0x29, body.Length);
        Buffer.BlockCopy(footer, 0, png, 0x29 + body.Length, footer.Length);
        var (w, h, rgba) = SkiaImageRgba.Decode(png, c.Limits, c.CancellationToken);
        ClassicWave4Helper.BgraToRgbaInPlace(rgba);
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, h, rgba)]));
    }
}

public sealed class CrowdGaxImageDecoder() : ClassicImage("image.crowd.gax", "Crowd GAX", "Crowd", ".gax")
{
    public override FormatProbeHints ProbeHints => new(MagicDwordsLE: [0x01000000u]);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (limits.MaxProbeBytes < 0x1C || s.Length < 0x1C || s.ReadUInt32LE(0) != 0x01000000u) return false;
        Span<byte> buf = stackalloc byte[0x18];
        s.ReadExactlyAt(4, buf);
        byte[] key = buf[..0x10].ToArray();
        byte[] first = buf.Slice(0x10, 8).ToArray();
        DecryptGax(first, key);
        return first[0] == 0x89 && first.AsSpan(1).SequenceEqual("PNG\r\n\x1A\n"u8);
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        byte[] key = Bytes(s, 4, 0x10, 16, c.CancellationToken);
        byte[] png = Bytes(s, 0x14, Size(s.Length - 0x14, c.Limits.MaxMemoryCacheBytes), c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        DecryptGax(png, key);
        var (w, h, rgba) = SkiaImageRgba.Decode(png, c.Limits, c.CancellationToken);
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, h, rgba)]));
    }

    private static void DecryptGax(byte[] data, byte[] key)
    {
        int i = 0;
        while (i < data.Length)
        {
            int k;
            for (k = 0; k < 16 && i < data.Length; k++, i++)
                data[i] ^= key[k];
            if (k < 16) break;
            byte m = data[i - 2];
            switch (m & 7)
            {
                case 0:
                    key[0] += m; key[3] += (byte)(m + 2);
                    key[4] = (byte)(key[2] + m + 11); key[8] = (byte)(key[6] + 7); break;
                case 1:
                    key[2] = (byte)(key[9] + key[10]); key[6] = (byte)(key[7] + key[15]);
                    key[8] += key[1]; key[15] = (byte)(key[3] + key[5]); break;
                case 2:
                    key[1] += key[2]; key[5] += key[6]; key[7] += key[8]; key[10] += key[11]; break;
                case 3:
                    key[9] = (byte)(key[1] + key[2]); key[11] = (byte)(key[5] + key[6]);
                    key[12] = (byte)(key[7] + key[8]); key[13] = (byte)(key[10] + key[11]); break;
                case 4:
                    key[0] = (byte)(key[1] + 0x6F); key[3] = (byte)(key[4] + 0x47);
                    key[4] = (byte)(key[5] + 0x11); key[14] = (byte)(key[15] + 0x40); break;
                case 5:
                    key[2] += key[10]; key[4] = (byte)(key[5] + key[12]);
                    key[6] = (byte)(key[8] + key[14]); key[8] = (byte)(key[0] + key[11]); break;
                case 6:
                    key[9] = (byte)(key[1] + key[11]); key[11] = (byte)(key[3] + key[13]);
                    key[13] = (byte)(key[5] + key[15]); key[15] = (byte)(key[7] + key[9]); goto case 7;
                case 7:
                    key[1] = (byte)(key[5] + key[9]); key[2] = (byte)(key[6] + key[10]);
                    key[3] = (byte)(key[7] + key[11]); key[4] = (byte)(key[8] + key[12]); break;
            }
        }
    }
}

public sealed class CrowdEogAudioDecoder : IAudioDecoder
{
    public string FormatId => "audio.crowd.eog";
    public string DisplayName => "Crowd EOG Audio";
    public string EngineFamily => "Crowd";
    public IReadOnlyList<string> KnownExtensions => [".eog", ".amb"];

    public FormatProbeResult Probe(string virtualName, IBinarySource source, ResourceLimits limits)
    {
        if (limits.MaxProbeBytes < 12 || source.Length < 12)
            return FormatProbeResult.NoMatch(FormatId);
        try
        {
            if (source.ReadUInt32LE(0) != 0x004D5243) // "CRM\0"
                return FormatProbeResult.NoMatch(FormatId);
            if (source.ReadUInt32LE(8) != 0x5367674F) // "OggS"
                return FormatProbeResult.NoMatch(FormatId);
            return new FormatProbeResult(FormatId, 0.96, ["Crowd EOG (Ogg Vorbis)"]);
        }
        catch { return FormatProbeResult.NoMatch(FormatId); }
    }

    public async ValueTask<Result<DecodedAudio>> DecodeAsync(string virtualName, IBinarySource source, OperationContext context)
    {
        context.CancellationToken.ThrowIfCancellationRequested();
        try
        {
            if (source.Length < 12 || source.ReadUInt32LE(0) != 0x004D5243 || source.ReadUInt32LE(8) != 0x5367674F)
                return Result<DecodedAudio>.Fail(DiagnosticCode.MalformedData, "Invalid Crowd EOG header.", virtualName);
            byte[] ogg = new byte[Size(source.Length - 8, context.Limits.MaxMemoryCacheBytes)];
            await source.ReadExactlyAtAsync(8, ogg, context.CancellationToken).ConfigureAwait(false);
            return Result<DecodedAudio>.Ok(new DecodedAudio(ogg, "ogg", SuggestedExtension: ".ogg"));
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (BadInput(ex) || ex is FormatFailure or IOException) { return Failure<DecodedAudio>(ex, virtualName); }
    }
}
