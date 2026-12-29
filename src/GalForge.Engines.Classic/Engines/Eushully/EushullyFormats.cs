// Format references (MIT): GARbro / GARbro-Mod ArcFormats (morkt).
// Eushully/AudioAOG.cs, ImageGP.cs
namespace GalForge.Engines.Classic;

// Eushully GPC / SND / SNR (companion .GPH / .SNH index archives)
public abstract class EushullyHArchiveBase(string id, string display, string ext, string entryExt, bool wrapWav)
    : ClassicFormat(id, display, "Eushully", ext), IArchiveFormat, IFormatProbe
{
    FormatProbeResult IFormatProbe.Probe(string virtualName, IBinarySource source, ResourceLimits limits)
    {
        try
        {
            if (source.Length > 0 && limits.MaxProbeBytes > 0 && Extension(virtualName) &&
                !Wave6Batch2.IsAllZeroOrStandardMagic(source, limits))
                return new FormatProbeResult(FormatId, 0.40, [$"{DisplayName} companion-indexed archive candidate"]);
        }
        catch (Exception ex) when (BadInput(ex) || ex is FormatFailure or IOException) { }
        return FormatProbeResult.NoMatch(FormatId);
    }

    protected override bool Matches(string name, IBinarySource source, ResourceLimits limits) =>
        ((IFormatProbe)this).Probe(name, source, limits).IsMatch;

    public async ValueTask<Result<IArchiveSession>> OpenAsync(string virtualName, IBinarySource source, OperationContext context)
    {
        try
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            if (!Extension(virtualName))
                return Result<IArchiveSession>.Fail(DiagnosticCode.MalformedData, $"Expected {KnownExtensions[0]} file.", virtualName);
            if (context.CompanionResolver is null)
                return Result<IArchiveSession>.Fail(DiagnosticCode.MissingCompanion,
                    "Eushully archive requires companion *H index via CompanionResolver.", virtualName);

            string fileName = Wave6Batch2.BaseFileName(virtualName);
            string extText = Path.GetExtension(fileName);
            if (extText.Length != 4 || char.ToUpperInvariant(extText[3]) == 'H')
                return Result<IArchiveSession>.Fail(DiagnosticCode.MalformedData, "Invalid Eushully archive extension.", virtualName);
            string hChar = char.IsUpper(extText[1]) ? "H" : "h";
            string idxName = Path.ChangeExtension(fileName, string.Concat(extText.AsSpan(0, 3), hChar));
            using IBinarySource? idxSrc = await Wave6Batch2.TryOpenCompanionCaseAsync(context.CompanionResolver, idxName, context).ConfigureAwait(false);
            if (idxSrc is null)
                return Result<IArchiveSession>.Fail(DiagnosticCode.MissingCompanion,
                    $"Required Eushully companion index '{idxName}' not found.", virtualName);

            byte[] idx = Bytes(idxSrc, 0, idxSrc.Length, context.Limits.MaxIndexBytes, context.CancellationToken);
            var raw = new List<(string Name, long Offset)>();
            int pos = 0;
            while (pos < idx.Length)
            {
                context.CancellationToken.ThrowIfCancellationRequested();
                int nameLen = idx[pos++];
                Require(nameLen > 0 && pos + nameLen + 4 <= idx.Length, "Truncated Eushully companion index.");
                byte[] nameBuf = new byte[nameLen];
                for (int i = 0; i < nameLen; i++)
                    nameBuf[i] = (byte)(idx[pos + i] ^ 0xFF);
                pos += nameLen;
                string entryName = Sjis.GetString(nameBuf) + entryExt;
                long offset = U32(idx, pos);
                pos += 4;
                Require(offset <= source.Length && Wave2.IsCleanName(entryName), "Invalid Eushully index entry.");
                Size(raw.Count + 1L, context.Limits.MaxEntryCount);
                raw.Add((entryName, offset));
            }
            Require(raw.Count > 0, "Empty Eushully companion index.");
            raw.Sort((a, b) => a.Offset.CompareTo(b.Offset));

            var entries = new List<Wave6Batch2.SimpleEntry>(raw.Count);
            for (int i = 0; i < raw.Count; i++)
            {
                long off = raw[i].Offset;
                long next = i + 1 < raw.Count ? raw[i + 1].Offset : source.Length;
                long size = next - off;
                Bounds(off, size, source.Length);
                if (wrapWav && size >= 0x16)
                {
                    uint dataSize = source.ReadUInt32LE(off + 0x11);
                    if (0x15L + dataSize <= size)
                    {
                        long wavSize = checked(0x2CL + dataSize);
                        entries.Add(new Wave6Batch2.SimpleEntry(raw[i].Name, off, size, wavSize, ctx =>
                        {
                            int len = Size(wavSize, ctx.Limits.MaxExtractionBytes);
                            byte[] wav = new byte[len];
                            "RIFF"u8.CopyTo(wav.AsSpan(0));
                            BinaryPrimitives.WriteUInt32LittleEndian(wav.AsSpan(4), dataSize + 0x24u);
                            "WAVEfmt "u8.CopyTo(wav.AsSpan(8));
                            wav[0x10] = 0x10;
                            source.ReadExactlyAt(off + 1, wav.AsSpan(0x14, 0x10));
                            "data"u8.CopyTo(wav.AsSpan(0x24));
                            BinaryPrimitives.WriteUInt32LittleEndian(wav.AsSpan(0x28), dataSize);
                            source.ReadExactlyAt(off + 0x15, wav.AsSpan(0x2C, (int)dataSize));
                            return wav;
                        }));
                        continue;
                    }
                }
                entries.Add(new Wave6Batch2.SimpleEntry(raw[i].Name, off, size));
            }
            return Result<IArchiveSession>.Ok(new Wave6Batch2.SimpleArchiveSession(FormatId, EngineFamily, virtualName, source, entries));
        }
        catch (Exception ex) when (BadInput(ex) || ex is FormatFailure or IOException)
        {
            return Failure<IArchiveSession>(ex, virtualName);
        }
    }
}

public sealed class EushullyGpcArchiveFormat()
    : EushullyHArchiveBase("archive.eushully.gpc", "Eushully GPC", ".gpc", ".gpcf", wrapWav: false);

public sealed class EushullySndArchiveFormat()
    : EushullyHArchiveBase("archive.eushully.snd", "Eushully SND", ".snd", ".wav", wrapWav: true);

public sealed class EushullySnrArchiveFormat()
    : EushullyHArchiveBase("archive.eushully.snr", "Eushully SNR", ".snr", "", wrapWav: false);

public sealed class EushullyGpImageDecoder() : ClassicImage("image.eushully.gp", "Eushully GP", "Eushully", ".gpcf", ".gp")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (limits.MaxProbeBytes < 0x0D || s.Length < 0x0D) return false;
        Span<byte> h = stackalloc byte[0x0D];
        s.ReadExactlyAt(0, h);
        int alpha = h[0], method = h[1], a1 = h[2], a2 = h[3], bpp = h[4];
        if (alpha > 1 || method > 2 || a1 > 4 || a2 > 4 || !(bpp <= 16 || bpp is 24 or 32)) return false;
        int palSize = BinaryPrimitives.ReadInt32LittleEndian(h.Slice(5, 4));
        int w = BinaryPrimitives.ReadUInt16LittleEndian(h.Slice(9, 2));
        int ht = BinaryPrimitives.ReadUInt16LittleEndian(h.Slice(11, 2));
        if (palSize <= 0 || w == 0 || ht == 0 || palSize >= s.Length) return false;
        if (bpp is > 0 and <= 8 && palSize > 0x100) return false;
        return method == 0 ? 0x0DL + (long)w * ht * 3 <= s.Length : 0x0DL + (long)palSize * 3 <= s.Length;
    }

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        byte[] data = Bytes(s, 0, Size(s.Length, c.Limits.MaxMemoryCacheBytes), c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        bool hasAlpha = data[0] != 0;
        int method = data[1], elSize = data[2], pxPerEl = data[3];
        int bpp = data[4] == 0 ? 24 : data[4];
        int palSize = I32(data, 5), w = U16(data, 9), ht = U16(data, 11);
        byte[] rgba = new byte[Pixels(w, ht, c.Limits)];
        int pos = 0x0D;
        if (method == 0)
        {
            int srcLen = checked(w * ht * 3);
            Bounds(pos, srcLen, data.Length);
            for (int i = 0; i < w * ht; i++)
            {
                rgba[i * 4] = data[pos + i * 3];
                rgba[i * 4 + 1] = data[pos + i * 3 + 1];
                rgba[i * 4 + 2] = data[pos + i * 3 + 2];
                rgba[i * 4 + 3] = 255;
            }
            pos += srcLen;
        }
        else if (method == 1)
        {
            Require(palSize > 0 && elSize is > 0 and <= 4 && pxPerEl > 0);
            Bounds(pos, palSize * 3, data.Length);
            int palOff = pos; pos += palSize * 3;
            int mask = (1 << bpp) - 1;
            if (bpp == 8 && !hasAlpha && elSize == 1 && pxPerEl == 1)
            {
                Bounds(pos, checked(w * ht), data.Length);
                for (int i = 0; i < w * ht; i++)
                {
                    int ci = data[pos + i] * 3;
                    Require(ci + 3 <= palSize * 3);
                    rgba[i * 4] = data[palOff + ci];
                    rgba[i * 4 + 1] = data[palOff + ci + 1];
                    rgba[i * 4 + 2] = data[palOff + ci + 2];
                    rgba[i * 4 + 3] = 255;
                }
                pos += w * ht;
            }
            else
            {
                int dst = 0;
                Span<byte> chunk = stackalloc byte[4];
                for (int y = 0; y < ht; y++)
                {
                    int x = 0;
                    while (x < w)
                    {
                        chunk.Clear();
                        Bounds(pos, elSize, data.Length);
                        data.AsSpan(pos, elSize).CopyTo(chunk); pos += elSize;
                        int val = BinaryPrimitives.ReadInt32LittleEndian(chunk);
                        for (int i = 0; i < pxPerEl && x < w; i++, x++)
                        {
                            int ci = (val & mask) * 3;
                            Require(ci >= 0 && ci + 3 <= palSize * 3);
                            val >>= bpp;
                            rgba[dst++] = data[palOff + ci];
                            rgba[dst++] = data[palOff + ci + 1];
                            rgba[dst++] = data[palOff + ci + 2];
                            rgba[dst++] = 255;
                        }
                    }
                }
            }
        }
        else if (method == 2)
        {
            Require(palSize > 0 && elSize is > 0 and <= 4 && pxPerEl > 0);
            Bounds(pos, palSize * 3 + 12, data.Length);
            int palOff = pos; pos += palSize * 3;
            int back1 = I32(data, pos) * 3;
            int back2Raw = I32(data, pos + 4);
            int back2 = (back2Raw < 0 ? back2Raw + palSize : back2Raw) * 3;
            pos += 12;
            int mask = (1 << bpp) - 1;
            int dst = 0;
            Span<byte> chunk = stackalloc byte[4];
            for (int y = 0; y < ht; y++)
            {
                int x = 0;
                while (x < w)
                {
                    Bounds(pos, 4, data.Length);
                    ushort bgLen = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(pos, 2));
                    ushort fgLen = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(pos + 2, 2));
                    pos += 4;
                    int bg = (bgLen & 0x8000) == 0 ? back1 : back2;
                    bgLen &= 0x7FFF;
                    Require(bgLen + fgLen > 0 && bgLen + fgLen <= w - x);
                    Require(bg >= 0 && bg + 3 <= palSize * 3);
                    for (int i = 0; i < bgLen && x < w; i++, x++)
                    {
                        rgba[dst++] = data[palOff + bg];
                        rgba[dst++] = data[palOff + bg + 1];
                        rgba[dst++] = data[palOff + bg + 2];
                        rgba[dst++] = 255;
                    }
                    int fg = 0;
                    while (fg < fgLen && x < w)
                    {
                        chunk.Clear();
                        Bounds(pos, elSize, data.Length);
                        data.AsSpan(pos, elSize).CopyTo(chunk); pos += elSize;
                        int val = BinaryPrimitives.ReadInt32LittleEndian(chunk);
                        for (int j = 0; j < pxPerEl && x < w && fg < fgLen; j++, x++, fg++)
                        {
                            int ci = (val & mask) * 3;
                            Require(ci >= 0 && ci + 3 <= palSize * 3);
                            val >>= bpp;
                            rgba[dst++] = data[palOff + ci];
                            rgba[dst++] = data[palOff + ci + 1];
                            rgba[dst++] = data[palOff + ci + 2];
                            rgba[dst++] = 255;
                        }
                    }
                }
            }
        }
        else throw new FormatFailure(DiagnosticCode.UnsupportedVariant, $"Unsupported GP method {method}.");

        if (hasAlpha && pos + 8 <= data.Length)
        {
            int aw = I32(data, pos), ah = I32(data, pos + 4); pos += 8;
            if (aw == w && ah == ht)
            {
                int idx = 3;
                while (idx < rgba.Length && pos + 2 <= data.Length)
                {
                    byte a = data[pos++];
                    int cnt = data[pos++];
                    for (int j = 0; j < cnt && idx < rgba.Length; j++, idx += 4) rgba[idx] = a;
                }
            }
        }
        return ValueTask.FromResult(new DecodedImageSet([new DecodedImage(w, ht, rgba)]));
    }
}

public sealed class EushullyAogAudioDecoder : IAudioDecoder
{
    public string FormatId => "audio.eushully.aog";
    public string DisplayName => "Eushully AOG Audio";
    public string EngineFamily => "Eushully";
    public IReadOnlyList<string> KnownExtensions => [".aog"];

    public FormatProbeResult Probe(string virtualName, IBinarySource source, ResourceLimits limits)
    {
        if (limits.MaxProbeBytes < 0x18 || source.Length < 0x18)
            return FormatProbeResult.NoMatch(FormatId);
        try
        {
            if (source.ReadUInt32LE(0) != 0x47474F41 || source.ReadUInt32LE(0x14) != 0x5367674F)
                return FormatProbeResult.NoMatch(FormatId);
            return new FormatProbeResult(FormatId, 0.96, ["Eushully AOGG (Ogg Vorbis)"]);
        }
        catch { return FormatProbeResult.NoMatch(FormatId); }
    }

    public async ValueTask<Result<DecodedAudio>> DecodeAsync(string virtualName, IBinarySource source, OperationContext context)
    {
        context.CancellationToken.ThrowIfCancellationRequested();
        try
        {
            if (source.Length < 0x18 || source.ReadUInt32LE(0) != 0x47474F41 || source.ReadUInt32LE(0x14) != 0x5367674F)
                return Result<DecodedAudio>.Fail(DiagnosticCode.MalformedData, "Invalid Eushully AOGG header.", virtualName);
            byte[] ogg = new byte[Size(source.Length - 0x14, context.Limits.MaxMemoryCacheBytes)];
            await source.ReadExactlyAtAsync(0x14, ogg, context.CancellationToken).ConfigureAwait(false);
            return Result<DecodedAudio>.Ok(new DecodedAudio(ogg, "ogg", SuggestedExtension: ".ogg"));
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (BadInput(ex) || ex is FormatFailure or IOException) { return Failure<DecodedAudio>(ex, virtualName); }
    }
}
