using System.Globalization;

namespace GalForge.Engines.Classic;

/// <summary>
/// Reads Adobe Photoshop PSD v1 layer records (bounds, visibility, opacity, blend mode,
/// Unicode <c>luni</c> names, and <c>lsct</c>/<c>lsdk</c> folder groups) and streams
/// straight-alpha RGBA8888 embedded layer images (raw or PackBits RLE).
/// </summary>
public sealed class PsdSpriteMetadataReader()
    : SpriteReader("metadata.adobe.psd", "PSD layers", "Adobe", ".psd"), IEmbeddedSpriteLayerReader
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("8BPS"u8);

    private sealed record ChannelRecord(short Id, uint Length);

    private sealed record LayerRecord(
        int RecordIndex,
        int Left,
        int Top,
        int Width,
        int Height,
        ChannelRecord[] Channels,
        SpriteBlendMode BlendMode,
        byte Opacity,
        bool Visible,
        string Name,
        int SectionDividerType,
        long ChannelDataOffset);

    private sealed record ParsedPsd(int Width, int Height, int Mode, List<LayerRecord> Layers);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (s.Length < 38 || !Magic(s, "8BPS"u8)) return false;
        int version = s.ReadUInt16BE(4);
        int channels = s.ReadUInt16BE(12);
        uint height = s.ReadUInt32BE(14), width = s.ReadUInt32BE(18);
        int depth = s.ReadUInt16BE(22), mode = s.ReadUInt16BE(24);
        if (version != 1 || channels is < 1 or > 56 || depth != 8 || mode is not (1 or 3) ||
            width == 0 || height == 0 || width > limits.MaxImageDimension || height > limits.MaxImageDimension)
            return false;

        try
        {
            long pos = 26;
            if (!TrySkipBlock(s, ref pos)) return false; // color mode
            if (!TrySkipBlock(s, ref pos)) return false; // image resources
            if (pos + 10 > s.Length) return false;
            uint layerMaskLen = s.ReadUInt32BE(pos);
            pos += 4;
            if (layerMaskLen < 6 || pos + layerMaskLen > s.Length) return false;
            uint layerInfoLen = s.ReadUInt32BE(pos);
            pos += 4;
            if (layerInfoLen < 2 || pos + layerInfoLen > s.Length) return false;
            short rawCount = unchecked((short)s.ReadUInt16BE(pos));
            int count = Math.Abs((int)rawCount);
            return count >= 2 && count <= limits.MaxEntryCount;
        }
        catch (Exception ex) when (BadInput(ex) || ex is IOException)
        {
            return false;
        }
    }

    protected override ValueTask<SpriteCompositionDefinition> Parse(string name, IBinarySource s, OperationContext c)
    {
        var psd = ParseStructure(s, c.Limits, c.CancellationToken);
        var groups = new List<SpriteGroupDefinition>();
        var layers = new List<SpriteLayerDefinition>();
        var groupEffects = new Dictionary<string, (bool Visible, int Opacity, string? Parent)>();

        // PSD layer records are ordered bottom-to-top. Section divider type 3 marks the bottom
        // boundary of a folder; type 1 or 2 marks the folder header itself (above its children).
        var folderIdsByIndex = new Dictionary<int, string>();
        var openBounds = new Stack<int>();
        var childToParent = new Dictionary<int, int>();

        for (int i = 0; i < psd.Layers.Count; i++)
        {
            var rec = psd.Layers[i];
            if (rec.SectionDividerType == 3)
            {
                openBounds.Push(i);
            }
            else if (rec.SectionDividerType is 1 or 2)
            {
                string groupId = $"grp_{rec.RecordIndex}";
                folderIdsByIndex[i] = groupId;
                int? parentHeaderIdx = null;
                if (openBounds.Count > 0)
                {
                    int boundIdx = openBounds.Pop();
                    // Any previously opened child/folder between boundIdx and i belongs to i.
                    for (int j = boundIdx + 1; j < i; j++)
                    {
                        if (!childToParent.ContainsKey(j))
                            childToParent[j] = i;
                    }
                }
                _ = parentHeaderIdx;
            }
        }

        // Second pass creates groups top-down in parent chain safety.
        for (int i = psd.Layers.Count - 1; i >= 0; i--)
        {
            var rec = psd.Layers[i];
            if (!folderIdsByIndex.TryGetValue(i, out string? groupId)) continue;
            string? parentGroupId = childToParent.TryGetValue(i, out int pIdx) && folderIdsByIndex.TryGetValue(pIdx, out string? pg)
                ? pg
                : null;
            groups.Add(new(groupId, rec.Name, MutuallyExclusive: false, Required: false, SortOrder: i, ParentGroupId: parentGroupId));
            groupEffects[groupId] = (rec.Visible, rec.Opacity, parentGroupId);
        }

        for (int i = 0; i < psd.Layers.Count; i++)
        {
            var rec = psd.Layers[i];
            if (rec.SectionDividerType is 1 or 2 or 3) continue;
            if (rec.Width <= 0 || rec.Height <= 0) continue;
            Pixels(rec.Width, rec.Height, c.Limits);

            string? parentGroupId = childToParent.TryGetValue(i, out int pIdx) && folderIdsByIndex.TryGetValue(pIdx, out string? pg)
                ? pg
                : null;

            bool visible = rec.Visible;
            int opacity = rec.Opacity;
            string? walk = parentGroupId;
            for (int depth = 0; depth < 64 && walk is not null && groupEffects.TryGetValue(walk, out var eff); depth++)
            {
                visible &= eff.Visible;
                opacity = (opacity * eff.Opacity + 127) / 255;
                walk = eff.Parent;
            }

            var meta = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["width"] = rec.Width.ToString(CultureInfo.InvariantCulture),
                ["height"] = rec.Height.ToString(CultureInfo.InvariantCulture)
            };
            layers.Add(new(
                rec.RecordIndex.ToString(CultureInfo.InvariantCulture),
                rec.Name,
                name,
                rec.Left,
                rec.Top,
                layers.Count,
                visible,
                Math.Clamp(opacity / 255f, 0f, 1f),
                rec.BlendMode,
                parentGroupId,
                Metadata: meta));
        }

        Require(layers.Count > 0, "PSD contains no non-empty pixel layers.");
        var def = new SpriteCompositionDefinition(
            name,
            Path.GetFileNameWithoutExtension(name),
            psd.Width,
            psd.Height,
            groups,
            layers,
            SourceFormatId: FormatId,
            Metadata: new Dictionary<string, string>(StringComparer.Ordinal) { ["explicit_z"] = "1" });
        return ValueTask.FromResult(def);
    }

    public IEnumerable<(string LayerId, DecodedImage Image)> ReadEmbeddedLayers(
        IBinarySource source, SpriteCompositionDefinition definition, OperationContext context)
    {
        var psd = ParseStructure(source, context.Limits, context.CancellationToken);
        var wanted = definition.Layers.Select(l => l.LayerId).ToHashSet(StringComparer.Ordinal);
        long used = 0;

        foreach (var rec in psd.Layers)
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            string id = rec.RecordIndex.ToString(CultureInfo.InvariantCulture);
            if (!wanted.Contains(id) || rec.Width <= 0 || rec.Height <= 0 || rec.SectionDividerType is 1 or 2 or 3)
                continue;

            int rgbaSize = Pixels(rec.Width, rec.Height, context.Limits, used);
            byte[]? planeR = null, planeG = null, planeB = null, planeA = null;
            int planeSize = checked(rec.Width * rec.Height);

            long chPos = rec.ChannelDataOffset;
            foreach (var ch in rec.Channels)
            {
                context.CancellationToken.ThrowIfCancellationRequested();
                long chEnd = checked(chPos + ch.Length);
                Bounds(chPos, ch.Length, source.Length);

                bool isNeeded = psd.Mode == 3
                    ? ch.Id is -1 or 0 or 1 or 2
                    : ch.Id is -1 or 0;
                if (isNeeded && ch.Length >= 2)
                {
                    byte[] raw = Bytes(source, chPos, ch.Length, context.Limits.MaxMemoryCacheBytes, context.CancellationToken);
                    byte[] plane = DecodeChannelPlane(raw, rec.Width, rec.Height, planeSize, context.CancellationToken);
                    switch (ch.Id)
                    {
                        case -1: planeA = plane; break;
                        case 0: planeR = plane; break;
                        case 1: planeG = plane; break;
                        case 2: planeB = plane; break;
                    }
                }
                chPos = chEnd;
            }

            byte[] rgba = new byte[rgbaSize];
            bool rgb = psd.Mode == 3;
            for (int i = 0; i < planeSize; i++)
            {
                int o = i * 4;
                if (rgb)
                {
                    rgba[o] = planeR is not null ? planeR[i] : (byte)0;
                    rgba[o + 1] = planeG is not null ? planeG[i] : (byte)0;
                    rgba[o + 2] = planeB is not null ? planeB[i] : (byte)0;
                }
                else
                {
                    byte g = planeR is not null ? planeR[i] : (byte)0;
                    rgba[o] = g;
                    rgba[o + 1] = g;
                    rgba[o + 2] = g;
                }
                rgba[o + 3] = planeA is not null ? planeA[i] : (byte)255;
            }

            used = checked(used + rgbaSize);
            yield return (id, new DecodedImage(rec.Width, rec.Height, rgba)
            {
                Name = rec.Name,
                OffsetX = rec.Left,
                OffsetY = rec.Top,
                CanvasWidth = psd.Width,
                CanvasHeight = psd.Height
            });
        }
    }

    private static ParsedPsd ParseStructure(IBinarySource s, ResourceLimits limits, CancellationToken ct)
    {
        Require(s.Length >= 26 && Magic(s, "8BPS"u8), "Invalid PSD signature.");
        Require(s.ReadUInt16BE(4) == 1, "Only PSD version 1 is supported.");
        int mode = s.ReadUInt16BE(24);
        int depth = s.ReadUInt16BE(22);
        Require(depth == 8 && mode is 1 or 3, "Only 8-bit RGB/Grayscale PSD layers are supported.");
        int height = Size(s.ReadUInt32BE(14), limits.MaxImageDimension);
        int width = Size(s.ReadUInt32BE(18), limits.MaxImageDimension);
        Pixels(width, height, limits);

        long pos = 26;
        Require(TrySkipBlock(s, ref pos), "Invalid PSD color mode block.");
        Require(TrySkipBlock(s, ref pos), "Invalid PSD image resources block.");
        Bounds(pos, 4, s.Length);
        uint layerMaskLen = s.ReadUInt32BE(pos);
        pos += 4;
        long layerMaskEnd = checked(pos + layerMaskLen);
        Require(layerMaskLen >= 6 && layerMaskEnd <= s.Length, "Invalid PSD layer mask block.");
        uint layerInfoLen = s.ReadUInt32BE(pos);
        pos += 4;
        long layerInfoEnd = checked(pos + layerInfoLen);
        Require(layerInfoLen >= 2 && layerInfoEnd <= layerMaskEnd, "Invalid PSD layer info block.");

        short rawCount = unchecked((short)s.ReadUInt16BE(pos));
        pos += 2;
        int count = Math.Abs((int)rawCount);
        Size(count, limits.MaxEntryCount);

        var temp = new List<(int Top, int Left, int Width, int Height, ChannelRecord[] Channels,
            SpriteBlendMode Blend, byte Opacity, bool Visible, string Name, int Divider)>(count);

        for (int i = 0; i < count; i++)
        {
            ct.ThrowIfCancellationRequested();
            Bounds(pos, 18, layerInfoEnd);
            int top = s.ReadInt32BE(pos);
            int left = s.ReadInt32BE(pos + 4);
            int bottom = s.ReadInt32BE(pos + 8);
            int right = s.ReadInt32BE(pos + 12);
            int chCount = s.ReadUInt16BE(pos + 16);
            pos += 18;
            Size(chCount, 64);
            Bounds(pos, chCount * 6L + 16L, layerInfoEnd);

            var channels = new ChannelRecord[chCount];
            for (int c = 0; c < chCount; c++)
            {
                short id = unchecked((short)s.ReadUInt16BE(pos));
                uint len = s.ReadUInt32BE(pos + 2);
                channels[c] = new ChannelRecord(id, len);
                pos += 6;
            }

            Require(Magic(s, "8BIM"u8, pos), "Invalid PSD layer blend signature.");
            byte[] blendKey = s.ReadBytesAt(pos + 4, 4);
            SpriteBlendMode blend = MapBlendMode(blendKey);
            byte opacity = s.ReadUInt8(pos + 8);
            byte flags = s.ReadUInt8(pos + 10);
            uint extraLen = s.ReadUInt32BE(pos + 12);
            pos += 16;
            long extraEnd = checked(pos + extraLen);
            Require(extraEnd <= layerInfoEnd, "PSD layer extra data exceeds layer info block.");

            // Layer mask data + blending ranges.
            long ep = pos;
            Require(ep + 4 <= extraEnd, "Truncated PSD layer mask data.");
            ep = checked(ep + 4 + s.ReadUInt32BE(ep));
            Require(ep + 4 <= extraEnd, "Truncated PSD blending ranges.");
            ep = checked(ep + 4 + s.ReadUInt32BE(ep));

            // Pascal string padded to 4-byte boundary.
            Require(ep + 1 <= extraEnd, "Truncated PSD layer name.");
            int nameLen = s.ReadUInt8(ep);
            Require(ep + 1 + nameLen <= extraEnd, "PSD layer name overflows extra data.");
            byte[] nameBytes = nameLen > 0 ? s.ReadBytesAt(ep + 1, nameLen) : [];
            string layerName = nameBytes.Length > 0 ? DecodeLayerName(nameBytes) : $"layer_{i}";
            int paddedNameLen = ((nameLen + 1) + 3) & ~3;
            ep = checked(ep + paddedNameLen);

            int divider = 0;
            while (ep + 12 <= extraEnd)
            {
                byte[] sig = s.ReadBytesAt(ep, 4);
                if (!sig.AsSpan().SequenceEqual("8BIM"u8) && !sig.AsSpan().SequenceEqual("8B64"u8))
                    break;
                byte[] key = s.ReadBytesAt(ep + 4, 4);
                uint dataLen = s.ReadUInt32BE(ep + 8);
                long dataPos = ep + 12;
                long nextEp = checked(dataPos + ((dataLen + 1L) & ~1L));
                if (nextEp > extraEnd) break;

                if (key.AsSpan().SequenceEqual("luni"u8) && dataLen >= 4)
                {
                    uint charCount = s.ReadUInt32BE(dataPos);
                    if (charCount > 0 && 4L + charCount * 2L <= dataLen)
                    {
                        byte[] uBytes = s.ReadBytesAt(dataPos + 4, (int)(charCount * 2));
                        string unicodeName = Encoding.BigEndianUnicode.GetString(uBytes).TrimEnd('\0');
                        if (!string.IsNullOrEmpty(unicodeName)) layerName = unicodeName;
                    }
                }
                else if ((key.AsSpan().SequenceEqual("lsct"u8) || key.AsSpan().SequenceEqual("lsdk"u8)) && dataLen >= 4)
                {
                    divider = s.ReadInt32BE(dataPos);
                }

                ep = nextEp;
            }

            pos = extraEnd;
            int lw = Math.Max(0, checked(right - left));
            int lh = Math.Max(0, checked(bottom - top));
            temp.Add((top, left, lw, lh, channels, blend, opacity, (flags & 2) == 0, layerName, divider));
        }

        long dataCursor = pos;
        var records = new List<LayerRecord>(count);
        for (int i = 0; i < temp.Count; i++)
        {
            var t = temp[i];
            long start = dataCursor;
            foreach (var ch in t.Channels)
                dataCursor = checked(dataCursor + ch.Length);
            Require(dataCursor <= layerInfoEnd, "PSD channel image data exceeds layer info block.");
            records.Add(new LayerRecord(i, t.Left, t.Top, t.Width, t.Height, t.Channels,
                t.Blend, t.Opacity, t.Visible, t.Name, t.Divider, start));
        }

        return new ParsedPsd(width, height, mode, records);
    }

    private static byte[] DecodeChannelPlane(byte[] raw, int width, int height, int planeSize, CancellationToken ct)
    {
        int compression = BinaryPrimitives.ReadUInt16BigEndian(raw.AsSpan(0, 2));
        if (compression == 0)
        {
            Require(2 + planeSize <= raw.Length, "PSD raw channel plane is truncated.");
            return raw.AsSpan(2, planeSize).ToArray();
        }
        if (compression == 1)
        {
            long tableBytes = checked(height * 2L);
            Require(2 + tableBytes <= raw.Length, "PSD RLE row table is truncated.");
            var rowCounts = new int[height];
            for (int y = 0; y < height; y++)
                rowCounts[y] = BinaryPrimitives.ReadUInt16BigEndian(raw.AsSpan(2 + y * 2, 2));

            long pos = 2 + tableBytes;
            var plane = new byte[planeSize];
            int dst = 0;
            for (int y = 0; y < height; y++)
            {
                if ((y & 0x3F) == 0) ct.ThrowIfCancellationRequested();
                int lineCount = rowCounts[y];
                long lineEnd = pos + lineCount;
                Require(lineCount >= 0 && lineEnd <= raw.Length, "PSD RLE channel row overflows.");
                int written = 0;
                while (pos < lineEnd)
                {
                    sbyte header = unchecked((sbyte)raw[pos++]);
                    if (header >= 0)
                    {
                        int n = header + 1;
                        Require(written + n <= width && pos + n <= lineEnd, "PSD RLE literal overflow.");
                        raw.AsSpan((int)pos, n).CopyTo(plane.AsSpan(dst));
                        pos += n;
                        dst += n;
                        written += n;
                    }
                    else if (header > -128)
                    {
                        int n = 1 - header;
                        Require(written + n <= width && pos < lineEnd, "PSD RLE repeat overflow.");
                        plane.AsSpan(dst, n).Fill(raw[pos++]);
                        dst += n;
                        written += n;
                    }
                }
                Require(written == width, "PSD RLE channel row did not fill scanline.");
            }
            return plane;
        }
        throw new FormatFailure(DiagnosticCode.UnsupportedVariant, $"Unsupported PSD layer compression {compression}.");
    }

    private static SpriteBlendMode MapBlendMode(ReadOnlySpan<byte> key)
    {
        if (key.SequenceEqual("mul "u8)) return SpriteBlendMode.Multiply;
        if (key.SequenceEqual("scrn"u8)) return SpriteBlendMode.Screen;
        if (key.SequenceEqual("lddg"u8) || key.SequenceEqual("add "u8)) return SpriteBlendMode.Add;
        if (key.SequenceEqual("over"u8)) return SpriteBlendMode.Overlay;
        if (key.SequenceEqual("dark"u8)) return SpriteBlendMode.Darken;
        if (key.SequenceEqual("lite"u8)) return SpriteBlendMode.Lighten;
        return SpriteBlendMode.Normal;
    }

    private static string DecodeLayerName(byte[] bytes)
    {
        try { return Utf8.GetString(bytes); }
        catch (DecoderFallbackException) { return Sjis.GetString(bytes); }
    }

    private static bool TrySkipBlock(IBinarySource s, ref long pos)
    {
        if (pos + 4 > s.Length) return false;
        uint len = s.ReadUInt32BE(pos);
        long next = checked(pos + 4L + len);
        if (next > s.Length) return false;
        pos = next;
        return true;
    }
}
