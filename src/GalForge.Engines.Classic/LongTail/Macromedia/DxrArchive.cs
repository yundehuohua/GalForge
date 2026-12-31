// Format references (MIT): GARbro-Mod ArcFormats/Macromedia/ArcDXR.cs (morkt).
using System.Text.RegularExpressions;

namespace GalForge.Engines.Classic;

internal sealed partial class MacromediaDxrArchive()
    : ClassicArchive("archive.macromedia.dxr", "Macromedia Director DXR", "Macromedia",
        ".dxr", ".cxt", ".cct", ".dcr", ".dir", ".exe")
{
    private static readonly HashSet<string> RawChunks = new(StringComparer.Ordinal)
    {
        "RTE0", "RTE1", "FXmp", "VWFI", "VWSC", "Lscr", "STXT", "XMED", "File"
    };

    [GeneratedRegex(@"[:?*<>/\\]")]
    private static partial Regex ForbiddenCharsRegex();

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (s.Length < 12 || l.MaxProbeBytes < 12) return false;
        long baseOff = FindDirectorBase(s, l, default);
        if (baseOff < 0 || baseOff + 12 > s.Length) return false;

        Span<byte> sig = stackalloc byte[4];
        s.ReadExactlyAt(baseOff, sig);
        bool le;
        if (sig.SequenceEqual("XFIR"u8)) le = true;
        else if (sig.SequenceEqual("RIFX"u8)) le = false;
        else return false;

        string codec = DirectorFile.ReadFourCCAt(s, baseOff + 8, le);
        return DirectorFile.IsSupportedCodec(codec);
    }

    private static long FindDirectorBase(IBinarySource s, ResourceLimits l, CancellationToken ct)
    {
        if (Magic(s, "XFIR"u8) || Magic(s, "RIFX"u8)) return 0;
        if (s.Length < 0x40 || s.ReadUInt16LE(0) != 0x5A4D) return -1;
        if (!Wave7Batch4Helper.TryReadPeInfo(s, out long overlayOff, out _)) return -1;
        if (overlayOff < 0 || overlayOff + 12 > s.Length) return -1;

        long pos = overlayOff;
        Span<byte> tag = stackalloc byte[4];
        s.ReadExactlyAt(pos, tag);
        if (tag.SequenceEqual("10JP"u8) || tag.SequenceEqual("59JP"u8) ||
            tag.SequenceEqual("39JP"u8) || tag.SequenceEqual("00JP"u8) ||
            tag.SequenceEqual("PJ93"u8) || tag.SequenceEqual("PJ95"u8) || tag.SequenceEqual("PJ00"u8))
        {
            uint target = s.ReadUInt32LE(pos + 4);
            if (target < 0x40 || target + 12L > s.Length) return -1;
            pos = target;
            s.ReadExactlyAt(pos, tag);
        }

        bool le;
        if (tag.SequenceEqual("XFIR"u8)) le = true;
        else if (tag.SequenceEqual("RIFX"u8)) le = false;
        else return -1;

        string codec = DirectorFile.ReadFourCCAt(s, pos + 8, le);
        if (codec != "LPPA") return pos;

        if (!DirectorFile.TryReadMMapEntries(s, pos + 12, le, l, ct, out var entries, out _))
            return -1;
        foreach (var entry in entries)
        {
            if (entry.FourCC == "File" && entry.Offset >= 8 && entry.Offset + 4 <= s.Length)
            {
                long fileOff = entry.Offset - 8;
                if (Magic(s, "XFIR"u8, fileOff) && !Magic(s, "artX"u8, fileOff + 8))
                    return fileOff;
            }
        }
        return -1;
    }

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        long baseOff = FindDirectorBase(s, c.Limits, c.CancellationToken);
        Require(baseOff >= 0, "Invalid Macromedia Director container.");
        var dir = DirectorFile.Parse(s, baseOff, c.Limits, c.CancellationToken);
        Require(dir is not null, "Failed to parse Macromedia Director metadata.");

        var items = new List<Item>();
        if (dir!.Codec != "APPL")
            ImportMedia(dir, items, c);

        foreach (var chunk in dir.Directory)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            if (chunk.Size == 0 || chunk.Offset == -1 || !RawChunks.Contains(chunk.FourCC))
                continue;
            long off = chunk.FourCC == "File" ? chunk.Offset - 8 : chunk.Offset;
            long size = chunk.FourCC == "File" ? chunk.Size + 8L : chunk.Size;
            if (off < 0 || off + size > s.Length) continue;
            string entryName = $"{chunk.Id:D6}.{chunk.FourCC.Trim()}";
            var capChunk = chunk;
            if (chunk.FourCC == "STXT")
            {
                items.Add(new Item(entryName, off, size, chunk.UnpackedSize, ctx =>
                {
                    byte[] raw = dir.ReadChunkBytes(capChunk);
                    if (raw.Length < 8) return raw;
                    uint textOff = BinaryPrimitives.ReadUInt32BigEndian(raw.AsSpan(0, 4));
                    uint textLen = BinaryPrimitives.ReadUInt32BigEndian(raw.AsSpan(4, 4));
                    if (textOff + (long)textLen > raw.Length) return raw;
                    return raw.AsSpan((int)textOff, (int)textLen).ToArray();
                }));
            }
            else if (chunk.IsPacked)
            {
                items.Add(new Item(entryName, off, size, chunk.UnpackedSize, _ => dir.ReadChunkBytes(capChunk)));
            }
            else
            {
                items.Add(new Item(entryName, off, size));
            }
        }
        return items;
    }

    private static void ImportMedia(DirectorFile dir, List<Item> items, OperationContext c)
    {
        var seen = new HashSet<int>();
        foreach (var cast in dir.Casts)
        {
            foreach (var member in cast.Members.Values)
            {
                c.CancellationToken.ThrowIfCancellationRequested();
                if (!seen.Add(member.Id)) continue;
                Item? item = member.Type switch
                {
                    DirectorDataType.Bitmap => ImportBitmap(dir, cast, member),
                    DirectorDataType.Sound => ImportSound(dir, member),
                    _ => null,
                };
                if (item is not null && item.Size > 0)
                    items.Add(item);
            }
        }
    }

    private static Item? ImportBitmap(DirectorFile dir, DirectorCast cast, DirectorCastMember member)
    {
        DirectorKeyEntry? bitdKey = null, edimKey = null, alfaKey = null;
        foreach (var k in dir.KeyTable)
        {
            if (k.CastId != member.Id) continue;
            if (bitdKey is null && k.FourCC == "BITD") bitdKey = k;
            else if (edimKey is null && k.FourCC == "ediM") edimKey = k;
            else if (alfaKey is null && k.FourCC == "ALFA") alfaKey = k;
        }
        if (bitdKey is null && edimKey is null) return null;

        DirectorChunk? alfaChunk = alfaKey is not null && dir.Index.TryGetValue(alfaKey.Id, out var ac) ? ac : null;
        if (bitdKey is not null && dir.Index.TryGetValue(bitdKey.Id, out var bitdChunk))
        {
            var hdr = DirectorBitmapHeader.Parse(member.SpecificData);
            int width = hdr.Right - hdr.Left;
            int height = hdr.Bottom - hdr.Top;
            if (width <= 0 || height <= 0) return null;
            DirectorChunk? palChunk = null;
            if (hdr.Palette > 0 && hdr.Palette - 1 < cast.Index.Length)
            {
                int palCastId = cast.Index[hdr.Palette - 1];
                var clutKey = dir.FindKeyByCast(palCastId, "CLUT");
                if (clutKey is not null) dir.Index.TryGetValue(clutKey.Id, out palChunk);
            }
            string safeName = SanitizeName(member.Name, bitdKey.Id) + ".png";
            long off = bitdChunk.Offset >= 0 ? bitdChunk.Offset : 0;
            long size = bitdChunk.Size;
            return new Item(safeName, off, size, null, ctx =>
            {
                byte[]? palRgb = null;
                if (palChunk is not null)
                {
                    byte[] palRaw = dir.ReadChunkBytes(palChunk);
                    int colors = palRaw.Length / 6;
                    palRgb = new byte[colors * 3];
                    for (int i = 0; i < colors; i++)
                    {
                        palRgb[i * 3] = palRaw[i * 6];
                        palRgb[i * 3 + 1] = palRaw[i * 6 + 2];
                        palRgb[i * 3 + 2] = palRaw[i * 6 + 4];
                    }
                }
                else if (hdr.BitDepth <= 8)
                {
                    palRgb = hdr.Palette switch
                    {
                        0 => DirectorPalettes.SystemMac,
                        -1 => DirectorPalettes.Rainbow,
                        -2 => DirectorPalettes.Grayscale,
                        -100 => DirectorPalettes.WindowsDirector4,
                        _ => DirectorPalettes.SystemWindows,
                    };
                }
                byte[]? alpha = alfaChunk is not null
                    ? DirectorBitdDecoder.Unpack8bpp(dir.ReadChunkBytes(alfaChunk), width, height, ctx.CancellationToken)
                    : null;
                byte[] raw = dir.ReadChunkBytes(bitdChunk);
                int bpp = hdr.BitDepth > 0 ? hdr.BitDepth : 8;
                byte[] rgba = DirectorBitdDecoder.DecodeToRgba(raw, width, height, bpp, palRgb, alpha, ctx.Limits, ctx.CancellationToken);
                return Wave6Batch4Helper.EncodeRgbaPng(rgba, width, height, ctx.CancellationToken);
            });
        }

        if (edimKey is not null && dir.Index.TryGetValue(edimKey.Id, out var edimChunk))
        {
            long off = edimChunk.Offset >= 0 ? edimChunk.Offset : 0;
            if (alfaChunk is null)
                return new Item(SanitizeName(member.Name, edimKey.Id) + ".jpg", off, edimChunk.Size,
                    edimChunk.UnpackedSize, _ => dir.ReadChunkBytes(edimChunk));

            return new Item(SanitizeName(member.Name, edimKey.Id) + ".png", off, edimChunk.Size, null, ctx =>
            {
                byte[] jpg = dir.ReadChunkBytes(edimChunk);
                var (w, h, rgba) = SkiaImageRgba.Decode(jpg, ctx.Limits, ctx.CancellationToken);
                byte[] alpha = DirectorBitdDecoder.Unpack8bpp(dir.ReadChunkBytes(alfaChunk), w, h, ctx.CancellationToken);
                DirectorBitdDecoder.ApplyAlpha(rgba, w, h, alpha);
                return Wave6Batch4Helper.EncodeRgbaPng(rgba, w, h, ctx.CancellationToken);
            });
        }
        return null;
    }

    private static Item? ImportSound(DirectorFile dir, DirectorCastMember member)
    {
        DirectorKeyEntry? sndHKey = null, sndSKey = null;
        foreach (var k in dir.KeyTable)
        {
            if (k.CastId != member.Id) continue;
            if (k.FourCC == "ediM" && dir.Index.TryGetValue(k.Id, out var edim))
            {
                long off = edim.Offset >= 0 ? edim.Offset : 0;
                return new Item(SanitizeName(member.Name, edim.Id) + ".ediM", off, edim.Size,
                    edim.UnpackedSize, _ => dir.ReadChunkBytes(edim));
            }
            if (k.FourCC == "snd " && dir.Index.TryGetValue(k.Id, out var snd) && snd.Size != 0)
            {
                long off = snd.Offset >= 0 ? snd.Offset : 0;
                return new Item(SanitizeName(member.Name, snd.Id) + ".snd", off, snd.Size,
                    snd.UnpackedSize, _ => dir.ReadChunkBytes(snd));
            }
            if (sndHKey is null && k.FourCC == "sndH") sndHKey = k;
            else if (sndSKey is null && k.FourCC == "sndS") sndSKey = k;
        }

        if (sndHKey is null || sndSKey is null) return null;
        if (!dir.Index.TryGetValue(sndHKey.Id, out var sndH) || !dir.Index.TryGetValue(sndSKey.Id, out var sndS))
            return null;

        long sOff = sndS.Offset >= 0 ? sndS.Offset : 0;
        return new Item(SanitizeName(member.Name, sndS.Id) + ".wav", sOff, sndS.Size, null, ctx =>
        {
            byte[] header = dir.ReadChunkBytes(sndH);
            Require(header.Length >= 0x54, "Truncated Director sndH header.");
            uint rate = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(0x2C, 4));
            int bits = (int)BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(0x44, 4));
            int channels = (int)BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(0x4C, 4));
            Require(rate > 0 && channels is 1 or 2 && bits is 8 or 16, "Invalid Director sound parameters.");
            byte[] samples = dir.ReadChunkBytes(sndS);
            if (bits == 16)
            {
                for (int i = 1; i < samples.Length; i += 2)
                    (samples[i - 1], samples[i]) = (samples[i], samples[i - 1]);
            }
            long max = Math.Min(ctx.Limits.MaxMemoryCacheBytes, ctx.Limits.MaxExtractionBytes);
            return ClassicWavHelper.CreatePcmWav(samples, rate, channels, bits, max);
        });
    }

    private static string SanitizeName(string? name, int id)
    {
        string trimmed = name?.Trim() ?? string.Empty;
        return trimmed.Length == 0 ? id.ToString("D6") : ForbiddenCharsRegex().Replace(trimmed, "_");
    }
}
