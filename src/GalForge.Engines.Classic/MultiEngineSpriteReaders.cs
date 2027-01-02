using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml;
using GalForge.Core.Media;
using GalForge.Core.Studio;

namespace GalForge.Engines.Classic;

/// <summary>
/// FAVORITE / FVP <c>hzc1</c> + <c>NVSG</c> multi-frame sprite reader.
/// Pairs <c>*_表情</c> / face-overlay strips with their companion base body when present.
/// </summary>
public sealed class FvpNvsgSpriteMetadataReader()
    : SpriteReader("metadata.fvp.nvsg", "FAVORITE / FVP NVSG Sprite", "FAVORITE / FVP", ".hzc", ".nvsg")
{
    private const int HzcHeaderSize = 12;
    private const int MinNvsgHeaderSize = 32;
    private const int MaxNvsgHeaderSize = 4096;

    private static readonly string[] OverlaySuffixes =
        ["_表情", "_目", "_口", "_顔", "_差分", "_face", "_diff"];

    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("hzc1"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (s.Length < HzcHeaderSize + MinNvsgHeaderSize || !Magic(s, "hzc1"u8))
            return false;
        uint unpackedLen = s.ReadUInt32LE(4);
        uint nvsgHeaderLen = s.ReadUInt32LE(8);
        if (unpackedLen == 0 || nvsgHeaderLen < MinNvsgHeaderSize || nvsgHeaderLen > MaxNvsgHeaderSize)
            return false;
        if (HzcHeaderSize + (long)nvsgHeaderLen > s.Length || !Magic(s, "NVSG"u8, HzcHeaderSize))
            return false;

        ushort type = s.ReadUInt16LE(HzcHeaderSize + 6);
        ushort width = s.ReadUInt16LE(HzcHeaderSize + 8);
        ushort height = s.ReadUInt16LE(HzcHeaderSize + 10);
        uint frameCount = s.ReadUInt32LE(HzcHeaderSize + 20);
        return type == 2 && width > 0 && height > 0 && frameCount >= 2;
    }

    protected override async ValueTask<SpriteCompositionDefinition> Parse(string name, IBinarySource s, OperationContext c)
    {
        int faceW = s.ReadUInt16LE(HzcHeaderSize + 8);
        int faceH = s.ReadUInt16LE(HzcHeaderSize + 10);
        int faceOffX = BinaryPrimitives.ReadInt16LittleEndian(s.ReadBytesAt(HzcHeaderSize + 12, 2));
        int faceOffY = BinaryPrimitives.ReadInt16LittleEndian(s.ReadBytesAt(HzcHeaderSize + 14, 2));
        int frameCount = Size(s.ReadUInt32LE(HzcHeaderSize + 20), c.Limits.MaxEntryCount);
        Require(faceW > 0 && faceH > 0 && frameCount >= 2, "Invalid NVSG multi-frame sprite header.");

        string? baseName = null;
        int baseW = 0, baseH = 0;
        if (c.CompanionResolver is { } resolver)
        {
            foreach (string candidate in CandidateBaseNames(name))
            {
                c.CancellationToken.ThrowIfCancellationRequested();
                var opened = await resolver.TryOpenCompanionAsync(candidate, c).ConfigureAwait(false);
                if (!opened.IsSuccess) continue;
                await using var baseSrc = opened.Value;
                if (TryReadNvsgDimensions(baseSrc, out baseW, out baseH))
                {
                    baseName = candidate;
                    break;
                }
            }
        }

        var layers = new List<SpriteLayerDefinition>(frameCount + (baseName is null ? 0 : 1));
        var faceChoices = new List<SpriteVariantChoice>(frameCount);
        var meta = new Dictionary<string, string>(StringComparer.Ordinal) { ["explicit_z"] = "1" };

        int canvasW, canvasH;
        string axisId, axisTitle;
        if (baseName is not null)
        {
            int minX = Math.Min(0, faceOffX);
            int minY = Math.Min(0, faceOffY);
            int maxR = Math.Max(baseW, checked(faceOffX + faceW));
            int maxB = Math.Max(baseH, checked(faceOffY + faceH));
            canvasW = Math.Max(1, checked(maxR - minX));
            canvasH = Math.Max(1, checked(maxB - minY));
            Pixels(canvasW, canvasH, c.Limits);

            layers.Add(new(
                "base",
                Path.GetFileNameWithoutExtension(baseName),
                baseName,
                -minX,
                -minY,
                0,
                Visible: true,
                Metadata: SizeMeta(baseW, baseH)));

            for (int i = 0; i < frameCount; i++)
            {
                string id = $"face_{i}";
                string label = $"表情 {i + 1:D2}";
                layers.Add(new(
                    id,
                    label,
                    name,
                    faceOffX - minX,
                    faceOffY - minY,
                    i + 1,
                    Visible: i == 0,
                    SubImageIndex: i,
                    Metadata: SizeMeta(faceW, faceH)));
                faceChoices.Add(new(label, [id]));
            }
            axisId = "face";
            axisTitle = "表情";
        }
        else
        {
            canvasW = faceW;
            canvasH = faceH;
            Pixels(canvasW, canvasH, c.Limits);
            for (int i = 0; i < frameCount; i++)
            {
                string id = $"frame_{i}";
                string label = $"差分 {i + 1:D2}";
                layers.Add(new(
                    id,
                    label,
                    name,
                    0,
                    0,
                    i,
                    Visible: i == 0,
                    SubImageIndex: i,
                    Metadata: SizeMeta(faceW, faceH)));
                faceChoices.Add(new(label, [id]));
            }
            axisId = "frames";
            axisTitle = "差分帧";
        }

        string displayName = baseName is not null
            ? Path.GetFileNameWithoutExtension(baseName)
            : Path.GetFileNameWithoutExtension(name);
        if (string.IsNullOrWhiteSpace(displayName)) displayName = name;

        return new SpriteCompositionDefinition(
            name,
            displayName,
            canvasW,
            canvasH,
            [],
            layers,
            SourceFormatId: FormatId,
            Metadata: meta)
        {
            VariantAxes = [new(axisId, axisTitle, faceChoices)]
        };
    }

    private static IEnumerable<string> CandidateBaseNames(string name)
    {
        string file = Path.GetFileName(name.Replace('\\', '/'));
        string ext = Path.GetExtension(file);
        string stem = Path.GetFileNameWithoutExtension(file);
        foreach (string suffix in OverlaySuffixes)
        {
            if (stem.Length > suffix.Length && stem.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            {
                string baseStem = stem[..^suffix.Length];
                yield return baseStem + ext;
                if (!string.IsNullOrEmpty(ext))
                    yield return baseStem;
            }
        }
    }

    private static bool TryReadNvsgDimensions(IBinarySource s, out int width, out int height)
    {
        width = 0;
        height = 0;
        if (s.Length < HzcHeaderSize + MinNvsgHeaderSize || !Magic(s, "hzc1"u8))
            return false;
        uint headerLen = s.ReadUInt32LE(8);
        if (headerLen < MinNvsgHeaderSize || headerLen > MaxNvsgHeaderSize ||
            HzcHeaderSize + (long)headerLen > s.Length || !Magic(s, "NVSG"u8, HzcHeaderSize))
            return false;
        width = s.ReadUInt16LE(HzcHeaderSize + 8);
        height = s.ReadUInt16LE(HzcHeaderSize + 10);
        return width > 0 && height > 0;
    }

    private static Dictionary<string, string> SizeMeta(int w, int h) => new(StringComparer.Ordinal)
    {
        ["width"] = w.ToString(CultureInfo.InvariantCulture),
        ["height"] = h.ToString(CultureInfo.InvariantCulture)
    };
}

/// <summary>
/// Escu:de <c>LSF\0</c> layered sprite / Event CG composition reader (28-byte header + 164-byte layer records).
/// </summary>
public sealed class EscudeLsfSpriteMetadataReader()
    : SpriteReader("metadata.escude.lsf", "Escu:de LSF Sprite", "Escu:de", ".lsf")
{
    private const int HeaderSize = 28;
    private const int RecordSize = 164;

    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("LSF\0"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (s.Length < HeaderSize + RecordSize || !Magic(s, "LSF\0"u8))
            return false;
        int count = s.ReadUInt16LE(10);
        if (count <= 0 || count > limits.MaxEntryCount)
            return false;
        if (HeaderSize + (long)count * RecordSize != s.Length)
            return false;
        int canvasW = s.ReadInt32LE(12);
        int canvasH = s.ReadInt32LE(16);
        return canvasW > 0 && canvasH > 0 &&
               canvasW <= limits.MaxImageDimension && canvasH <= limits.MaxImageDimension;
    }

    protected override ValueTask<SpriteCompositionDefinition> Parse(string name, IBinarySource s, OperationContext c)
    {
        byte[] raw = Bytes(s, 0, s.Length, c.Limits.MaxMetadataBytes, c.CancellationToken);
        Require(raw.Length >= HeaderSize + RecordSize && raw.AsSpan(0, 4).SequenceEqual("LSF\0"u8),
            "Invalid Escu:de LSF header.");
        int count = Size(U16(raw, 10), c.Limits.MaxEntryCount);
        Require(HeaderSize + (long)count * RecordSize == raw.Length, "LSF length does not match layer count.");
        int canvasW = Size(I32(raw, 12), c.Limits.MaxImageDimension);
        int canvasH = Size(I32(raw, 16), c.Limits.MaxImageDimension);
        Pixels(canvasW, canvasH, c.Limits);

        var layers = new List<SpriteLayerDefinition>(count);
        var stateGroups = new SortedDictionary<int, SortedDictionary<int, List<string>>>();
        for (int i = 0; i < count; i++)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            int p = HeaderSize + i * RecordSize;
            string layerName = NameLenient(raw.AsSpan(p, 128)).Trim();
            if (string.IsNullOrEmpty(layerName)) continue;

            int left = I32(raw, p + 0x80);
            int top = I32(raw, p + 0x84);
            int right = I32(raw, p + 0x88);
            int bottom = I32(raw, p + 0x8C);
            int state = raw[p + 0x98];
            int index = raw[p + 0x99];
            int mode = raw[p + 0x9A];
            byte opacityByte = raw[p + 0x9B];

            SpriteBlendMode blend = mode switch
            {
                1 => SpriteBlendMode.Add,
                2 => SpriteBlendMode.Screen,
                3 => SpriteBlendMode.Multiply,
                _ => SpriteBlendMode.Normal
            };
            string layerId = $"layer_{i}";
            int lw = Math.Max(1, right - left);
            int lh = Math.Max(1, bottom - top);
            layers.Add(new(
                layerId,
                layerName,
                layerName,
                left,
                top,
                i,
                Visible: false,
                Opacity: opacityByte / 255f,
                BlendMode: blend,
                Metadata: new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["width"] = lw.ToString(CultureInfo.InvariantCulture),
                    ["height"] = lh.ToString(CultureInfo.InvariantCulture),
                    ["lsf.state"] = state.ToString(CultureInfo.InvariantCulture),
                    ["lsf.index"] = index.ToString(CultureInfo.InvariantCulture)
                }));

            if (!stateGroups.TryGetValue(state, out var byIndex))
                stateGroups[state] = byIndex = [];
            if (!byIndex.TryGetValue(index, out var ids))
                byIndex[index] = ids = [];
            ids.Add(layerId);
        }

        Require(layers.Count > 0, "LSF contains no named layers.");

        var axes = new List<SpriteVariantAxis>(stateGroups.Count);
        var initialVisible = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (state, byIndex) in stateGroups)
        {
            var choices = new List<SpriteVariantChoice>(byIndex.Count + (state > 0 ? 1 : 0));
            if (state > 0)
                choices.Add(new("无", []));
            bool picked = false;
            foreach (var (idx, ids) in byIndex)
            {
                string choiceName = state == 0 ? $"底图 {idx}" : $"差分 {idx}";
                choices.Add(new(choiceName, ids.ToArray()));
                if (!picked)
                {
                    foreach (var id in ids) initialVisible.Add(id);
                    picked = true;
                }
            }
            string axisId = state == 0 ? "base" : $"part_{state}";
            string axisTitle = state == 0 ? "底图" : $"部件 {state}";
            axes.Add(new(axisId, axisTitle, choices));
        }

        for (int i = 0; i < layers.Count; i++)
            layers[i] = layers[i] with { Visible = initialVisible.Contains(layers[i].LayerId) };

        var def = new SpriteCompositionDefinition(
            name,
            Path.GetFileNameWithoutExtension(name),
            canvasW,
            canvasH,
            [],
            layers,
            SourceFormatId: FormatId,
            Metadata: new Dictionary<string, string>(StringComparer.Ordinal) { ["explicit_z"] = "1" })
        {
            VariantAxes = axes.Count > 0 ? axes : null
        };
        return ValueTask.FromResult(def);
    }
}

/// <summary>
/// MAGES / 5pb. <c>.lay</c> tiled character sprite reader backed by a companion PNG atlas.
/// </summary>
public sealed class MagesLaySpriteMetadataReader()
    : SpriteReader("metadata.mages.lay", "MAGES LAY Sprite", "MAGES / 5pb.", ".lay"), IEmbeddedSpriteLayerReader
{
    private const int CanvasWidth = 1920;
    private const int CanvasHeight = 1080;
    private const int BlockSize = 32;

    private sealed record LayEntry(uint Id, int First, int Count);
    private sealed record LayCoord(float TargetX, float TargetY, float SourceX, float SourceY);
    private sealed record LayBox(string LayerId, uint Id, LayEntry Entry, int MinX, int MinY, int BoxW, int BoxH);

    public override FormatProbeHints ProbeHints => FormatProbeHints.ByExtension;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (!Extension(name) || s.Length < 8 + 24 + 16 || l.MaxProbeBytes < 8) return false;
        int layerCount = s.ReadInt32LE(0);
        int coordCount = s.ReadInt32LE(4);
        if (layerCount < 2 || layerCount > l.MaxEntryCount || coordCount <= 0 || coordCount > 1_000_000) return false;
        long baseSize = checked(8L + (long)layerCount * 12L + (long)coordCount * 16L);
        long tailSize = checked(baseSize + coordCount);
        if ((s.Length != baseSize && s.Length != tailSize) || baseSize > l.MaxIndexBytes) return false;
        if (l.MaxProbeBytes >= 20)
        {
            int first = s.ReadInt32LE(12);
            int cnt = s.ReadInt32LE(16);
            if (first < 0 || cnt < 0 || (long)first + cnt > coordCount) return false;
        }
        return true;
    }

    protected override ValueTask<SpriteCompositionDefinition> Parse(string name, IBinarySource s, OperationContext c)
    {
        var (layers, coords) = ParseLayout(s, c);
        string baseName = Path.GetFileNameWithoutExtension(name).TrimEnd('_');
        if (string.IsNullOrEmpty(baseName)) baseName = "layer";
        string atlasPng = baseName + ".png";

        var boxes = BuildLayerBoxes(layers, coords);
        Require(boxes.Count > 0, "MAGES LAY contains no visible tiles inside canvas.");

        var baseBoxes = boxes.Where(b => (b.Id >> 28) == 0).ToList();
        var faceBoxes = boxes.Where(b => (b.Id >> 28) == 2).ToList();
        var overlayBoxes = boxes.Where(b => (b.Id >> 28) is 4 or 6).ToList();
        var faceOutfitByRaw = new Dictionary<uint, string>();
        foreach (var fb in faceBoxes)
            faceOutfitByRaw[fb.Id] = $"f{fb.Id & 0xFFu}";

        bool scopeByOutfit = faceBoxes.Count > 0 && overlayBoxes.Count > 0;
        var initialVisible = new HashSet<string>(StringComparer.Ordinal);
        var axes = new List<SpriteVariantAxis>();

        if (baseBoxes.Count == 1)
        {
            initialVisible.Add(baseBoxes[0].LayerId);
        }
        else if (baseBoxes.Count > 1)
        {
            initialVisible.Add(baseBoxes[0].LayerId);
            axes.Add(new("dress", "底图", baseBoxes.Select(b => new SpriteVariantChoice($"{b.Id:X8}", [b.LayerId])).ToArray()));
        }

        if (faceBoxes.Count > 0)
        {
            initialVisible.Add(faceBoxes[0].LayerId);
            var faceChoices = faceBoxes
                .Select(b => new SpriteVariantChoice($"f{b.Id & 0xFFu:D2}", [b.LayerId])
                {
                    Outfit = scopeByOutfit ? faceOutfitByRaw[b.Id] : null
                })
                .ToArray();
            axes.Add(new("face", "表情", faceChoices));
        }

        if (scopeByOutfit)
        {
            var overlayChoices = new List<SpriteVariantChoice>();
            var matchedOutfits = new HashSet<string>(StringComparer.Ordinal);
            foreach (var ob in overlayBoxes)
            {
                uint targetFaceId = ((ob.Id >> 8) & 0xFu) | 0x20000000u;
                string? outfit = null;
                if (faceOutfitByRaw.TryGetValue(targetFaceId, out string? exact))
                    outfit = exact;
                else if (faceOutfitByRaw.TryGetValue(targetFaceId - 1, out string? prev))
                    outfit = prev;
                if (outfit is null) continue;
                if (matchedOutfits.Add(outfit))
                    overlayChoices.Add(new("闭口/默认", []) { Outfit = outfit });
                overlayChoices.Add(new($"o{ob.Id & 0xFFu:D2}", [ob.LayerId]) { Outfit = outfit });
            }
            if (overlayChoices.Count > 0)
                axes.Add(new("overlay", "口型与差分", overlayChoices));
        }
        else if (overlayBoxes.Count > 0)
        {
            var choices = new List<SpriteVariantChoice> { new("默认", []) };
            foreach (var ob in overlayBoxes)
                choices.Add(new($"o{ob.Id & 0xFFu:D2}", [ob.LayerId]));
            axes.Add(new("overlay", "口型与差分", choices));
        }

        foreach (var b in boxes)
        {
            uint top = b.Id >> 28;
            if (top is not (0 or 2 or 4 or 6))
                initialVisible.Add(b.LayerId);
        }

        var defs = new List<SpriteLayerDefinition>(boxes.Count);
        int z = 0;
        foreach (var b in boxes.OrderBy(x => x.Id >> 28).ThenBy(x => x.Id))
        {
            defs.Add(new(
                b.LayerId,
                $"{b.Id:X8}",
                atlasPng,
                b.MinX,
                b.MinY,
                z++,
                Visible: initialVisible.Contains(b.LayerId),
                Metadata: new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["width"] = b.BoxW.ToString(CultureInfo.InvariantCulture),
                    ["height"] = b.BoxH.ToString(CultureInfo.InvariantCulture)
                }));
        }

        return ValueTask.FromResult(new SpriteCompositionDefinition(
            name,
            baseName,
            CanvasWidth,
            CanvasHeight,
            [],
            defs,
            SourceFormatId: FormatId,
            Metadata: new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["explicit_z"] = "1",
                ["lay.atlas"] = atlasPng
            })
        {
            VariantAxes = axes.Count > 0 ? axes : null
        });
    }

    public IEnumerable<(string LayerId, DecodedImage Image)> ReadEmbeddedLayers(
        IBinarySource source, SpriteCompositionDefinition definition, OperationContext context)
    {
        if (context.CompanionResolver is null ||
            definition.Metadata is null ||
            !definition.Metadata.TryGetValue("lay.atlas", out string? atlasPng))
            yield break;

        var opened = context.CompanionResolver.TryOpenCompanionAsync(atlasPng, context).AsTask().GetAwaiter().GetResult();
        if (!opened.IsSuccess) yield break;

        int srcW, srcH;
        byte[] srcRgba;
        using (var pngSource = opened.Value)
        {
            byte[] pngBytes = Bytes(pngSource, 0, pngSource.Length, context.Limits.MaxMemoryCacheBytes, context.CancellationToken);
            (srcW, srcH, srcRgba) = SkiaImageRgba.Decode(pngBytes, context.Limits, context.CancellationToken);
        }

        var (layers, coords) = ParseLayout(source, context);
        var boxes = BuildLayerBoxes(layers, coords);
        foreach (var b in boxes)
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            int len = Pixels(b.BoxW, b.BoxH, context.Limits);
            byte[] dst = new byte[len];
            int end = b.Entry.First + b.Entry.Count;
            for (int i = b.Entry.First; i < end; i++)
            {
                var t = coords[i];
                int sx0 = (int)t.SourceX;
                int sy0 = (int)t.SourceY;
                int dx0 = (int)(t.TargetX + CanvasWidth / 2) - b.MinX;
                int dy0 = (int)(t.TargetY + CanvasHeight / 2) - b.MinY;
                for (int y = 0; y < BlockSize; y++)
                {
                    int sy = sy0 + y, dy = dy0 + y;
                    if ((uint)sy >= (uint)srcH || (uint)dy >= (uint)b.BoxH) continue;
                    for (int x = 0; x < BlockSize; x++)
                    {
                        int sx = sx0 + x, dx = dx0 + x;
                        if ((uint)sx >= (uint)srcW || (uint)dx >= (uint)b.BoxW) continue;
                        int sp = (sy * srcW + sx) * 4;
                        int dp = (dy * b.BoxW + dx) * 4;
                        byte sa = srcRgba[sp + 3];
                        if (sa == 0) continue;
                        if (sa == 255 || dst[dp + 3] == 0)
                        {
                            dst[dp] = srcRgba[sp];
                            dst[dp + 1] = srcRgba[sp + 1];
                            dst[dp + 2] = srcRgba[sp + 2];
                            dst[dp + 3] = sa;
                        }
                        else
                        {
                            int da = dst[dp + 3];
                            int invSa = 255 - sa;
                            int outA = sa + (da * invSa + 127) / 255;
                            if (outA > 0)
                            {
                                dst[dp] = (byte)((srcRgba[sp] * sa + dst[dp] * da * invSa / 255) / outA);
                                dst[dp + 1] = (byte)((srcRgba[sp + 1] * sa + dst[dp + 1] * da * invSa / 255) / outA);
                                dst[dp + 2] = (byte)((srcRgba[sp + 2] * sa + dst[dp + 2] * da * invSa / 255) / outA);
                                dst[dp + 3] = (byte)outA;
                            }
                        }
                    }
                }
            }
            yield return (b.LayerId, new DecodedImage(b.BoxW, b.BoxH, dst));
        }
    }

    private static (List<LayEntry> Layers, LayCoord[] Coords) ParseLayout(IBinarySource s, OperationContext c)
    {
        int layerCount = Size(s.ReadInt32LE(0), c.Limits.MaxEntryCount);
        int coordCount = Size(s.ReadInt32LE(4), 1_000_000);
        long baseBytes = checked((long)layerCount * 12L + (long)coordCount * 16L);
        int indexBytes = Size(baseBytes, c.Limits.MaxIndexBytes);
        byte[] data = Bytes(s, 8, indexBytes, c.Limits.MaxIndexBytes, c.CancellationToken);

        var layers = new List<LayEntry>(layerCount);
        int pos = 0;
        for (int i = 0; i < layerCount; i++, pos += 12)
        {
            uint id = U32(data, pos);
            int first = I32(data, pos + 4);
            int count = I32(data, pos + 8);
            Require(first >= 0 && count >= 0 && (long)first + count <= coordCount, "Invalid MAGES LAY tile range.");
            layers.Add(new(id, first, count));
        }

        var coords = new LayCoord[coordCount];
        for (int i = 0; i < coordCount; i++, pos += 16)
        {
            float tx = BitConverter.Int32BitsToSingle(I32(data, pos)) + 1f;
            float ty = BitConverter.Int32BitsToSingle(I32(data, pos + 4)) + 1f;
            float sx = BitConverter.Int32BitsToSingle(I32(data, pos + 8)) - 1f;
            float sy = BitConverter.Int32BitsToSingle(I32(data, pos + 12)) - 1f;
            Require(float.IsFinite(tx) && float.IsFinite(ty) && float.IsFinite(sx) && float.IsFinite(sy), "Invalid MAGES LAY coordinate.");
            coords[i] = new(tx, ty, sx, sy);
        }
        return (layers, coords);
    }

    private static List<LayBox> BuildLayerBoxes(List<LayEntry> layers, LayCoord[] coords)
    {
        var boxes = new List<LayBox>(layers.Count);
        for (int idx = 0; idx < layers.Count; idx++)
        {
            var layer = layers[idx];
            int minX = int.MaxValue, minY = int.MaxValue, maxX = int.MinValue, maxY = int.MinValue;
            int end = layer.First + layer.Count;
            for (int i = layer.First; i < end; i++)
            {
                int dx0 = (int)(coords[i].TargetX + CanvasWidth / 2);
                int dy0 = (int)(coords[i].TargetY + CanvasHeight / 2);
                int x0 = Math.Max(0, dx0);
                int y0 = Math.Max(0, dy0);
                int x1 = Math.Min(CanvasWidth, dx0 + BlockSize);
                int y1 = Math.Min(CanvasHeight, dy0 + BlockSize);
                if (x1 <= x0 || y1 <= y0) continue;
                if (x0 < minX) minX = x0;
                if (y0 < minY) minY = y0;
                if (x1 > maxX) maxX = x1;
                if (y1 > maxY) maxY = y1;
            }
            if (maxX <= minX || maxY <= minY) continue;
            boxes.Add(new($"lay_{layer.Id:X8}_{idx}", layer.Id, layer, minX, minY, maxX - minX, maxY - minY));
        }
        return boxes;
    }
}

/// <summary>
/// Entis GLS / Cotopha <c>&lt;layer_set&gt;</c> XML sprite reader using ERI <c>#hot-spot</c> offsets.
/// </summary>
public sealed class EntisLayerSetMetadataReader()
    : SpriteReader("metadata.entis.layerset", "Entis GLS Layer Set", "Entis GLS", ".xml")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.ByExtension;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (!Extension(name)) return false;
        string text = Text(s, limits.MaxProbeBytes, probe: true);
        return text.Contains("<layer_set", StringComparison.OrdinalIgnoreCase) &&
               text.Contains("<layer", StringComparison.OrdinalIgnoreCase) &&
               text.Contains("file=", StringComparison.OrdinalIgnoreCase);
    }

    protected override async ValueTask<SpriteCompositionDefinition> Parse(string name, IBinarySource s, OperationContext c)
    {
        Require(c.CompanionResolver is not null, "Entis layer_set requires a companion resolver.");
        string text = Text(s, c.Limits.MaxMetadataBytes);
        var entries = new List<(string File, string? Action, string? Expr)>();
        var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, IgnoreComments = true };
        using (var sr = new StringReader(text))
        using (var reader = XmlReader.Create(sr, settings))
        {
            while (reader.Read())
            {
                c.CancellationToken.ThrowIfCancellationRequested();
                if (reader.NodeType == XmlNodeType.Element &&
                    reader.LocalName.Equals("layer", StringComparison.OrdinalIgnoreCase))
                {
                    string? file = reader.GetAttribute("file");
                    if (string.IsNullOrWhiteSpace(file)) continue;
                    Size(entries.Count + 1, c.Limits.MaxEntryCount);
                    entries.Add((file.Trim(), reader.GetAttribute("action"), reader.GetAttribute("expr")));
                }
            }
        }
        Require(entries.Count > 0, "Entis layer_set XML contains no <layer> entries.");

        var resolved = new List<(string File, string? Expr, int W, int H, int Ox, int Oy)>(entries.Count);
        var geomCache = new Dictionary<string, (int W, int H, int Ox, int Oy)?>(StringComparer.OrdinalIgnoreCase);
        foreach (var (file, _, expr) in entries)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            if (!geomCache.TryGetValue(file, out var geom))
            {
                var opened = await c.CompanionResolver!.TryOpenCompanionAsync(file, c).ConfigureAwait(false);
                if (opened.IsSuccess)
                {
                    await using var src = opened.Value;
                    if (EntisEriImageDecoder.TryReadHeaderGeometry(src, c.Limits, c.CancellationToken, out int ew, out int eh, out int eox, out int eoy))
                        geom = (ew, eh, eox, eoy);
                    else if (PngCoordinateMetadata.TryRead(src, c.Limits, out var ci))
                        geom = (ci.Width, ci.Height, ci.OffsetX, ci.OffsetY);
                }
                geomCache[file] = geom;
            }
            if (geom is { } g)
                resolved.Add((file, string.IsNullOrWhiteSpace(expr) ? null : expr.Trim(), g.W, g.H, g.Ox, g.Oy));
        }
        Require(resolved.Count > 0, "Entis layer_set XML did not resolve any companion layers.");

        int minX = resolved.Min(r => r.Ox);
        int minY = resolved.Min(r => r.Oy);
        int maxR = resolved.Max(r => checked(r.Ox + r.W));
        int maxB = resolved.Max(r => checked(r.Oy + r.H));
        int canvasW = Math.Max(1, checked(maxR - minX));
        int canvasH = Math.Max(1, checked(maxB - minY));
        Pixels(canvasW, canvasH, c.Limits);

        var layers = new List<SpriteLayerDefinition>(resolved.Count);
        var exprOrder = new List<string>();
        var exprGroups = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < resolved.Count; i++)
        {
            var r = resolved[i];
            string id = $"layer_{i}";
            if (r.Expr is not null)
            {
                if (!exprGroups.TryGetValue(r.Expr, out var ids))
                {
                    exprGroups[r.Expr] = ids = [];
                    exprOrder.Add(r.Expr);
                }
                ids.Add(id);
            }
            layers.Add(new(
                id,
                Path.GetFileNameWithoutExtension(r.File),
                r.File,
                r.Ox - minX,
                r.Oy - minY,
                i,
                Visible: r.Expr is null,
                Metadata: new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["width"] = r.W.ToString(CultureInfo.InvariantCulture),
                    ["height"] = r.H.ToString(CultureInfo.InvariantCulture)
                }));
        }

        List<SpriteVariantAxis>? axes = null;
        if (exprOrder.Count > 0)
        {
            string firstExpr = exprOrder[0];
            var firstIds = exprGroups[firstExpr].ToHashSet(StringComparer.Ordinal);
            for (int i = 0; i < layers.Count; i++)
            {
                if (firstIds.Contains(layers[i].LayerId))
                    layers[i] = layers[i] with { Visible = true };
            }
            var choices = exprOrder.Select(e => new SpriteVariantChoice(e, exprGroups[e].ToArray())).ToArray();
            axes = [new("face", "表情", choices)];
        }

        return new SpriteCompositionDefinition(
            name,
            Path.GetFileNameWithoutExtension(name),
            canvasW,
            canvasH,
            [],
            layers,
            SourceFormatId: FormatId,
            Metadata: new Dictionary<string, string>(StringComparer.Ordinal) { ["explicit_z"] = "1" })
        {
            VariantAxes = axes
        };
    }
}

/// <summary>
/// QLIE <c>abmp10..12</c> multi-image sprite / animated CG container reader.
/// </summary>
public sealed class QlieAbmpSpriteMetadataReader()
    : SpriteReader("metadata.qlie.abmp", "QLIE ABMP Sprite", "QLIE", ".b"), IEmbeddedSpriteLayerReader
{
    private const int MinSpriteDimension = 300;
    private const int MaxProbeEntries = 256;
    private const int MaxProbeNestingDepth = 4;
    private const int MaxProbe1PcBytes = 8 * 1024 * 1024;
    private const int MaxJpegHeaderScanBytes = 64 * 1024;

    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("abmp"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (s.Length < 0x20 || limits.MaxProbeBytes < 0x10 || !IsValidAbmpHeader(s)) return false;
        if (IsUiWidgetName(name)) return false;

        try
        {
            int remainingBudget = MaxProbeEntries;
            int decodableImages = 0;
            int maxWidth = 0;
            int maxHeight = 0;
            InspectAbmpImages(s, limits, depth: 0, ref remainingBudget, ref decodableImages, ref maxWidth, ref maxHeight);
            return decodableImages >= 2 && maxWidth >= MinSpriteDimension && maxHeight >= MinSpriteDimension;
        }
        catch (Exception ex) when (BadInput(ex) || ex is IOException)
        {
            return false;
        }
    }

    private static bool IsValidAbmpHeader(IBinarySource s)
    {
        if (s.Length < 0x20 || !Magic(s, "abmp"u8)) return false;
        int d0 = s.ReadUInt8(4), d1 = s.ReadUInt8(5), nul = s.ReadUInt8(6);
        if (nul != 0 || d0 is < (byte)'0' or > (byte)'9' || d1 is < (byte)'0' or > (byte)'9') return false;
        int version = (d0 - '0') * 10 + (d1 - '0');
        return version is >= 10 and <= 12;
    }

    private static bool IsUiWidgetName(string name)
    {
        string stem = Path.GetFileNameWithoutExtension(name.Replace('\\', '/')).ToLowerInvariant();
        if (stem.Length == 0) return false;
        if (stem.Contains("button", StringComparison.Ordinal)) return true;
        if (stem.StartsWith("hscroll", StringComparison.Ordinal) ||
            stem.StartsWith("vscroll", StringComparison.Ordinal) ||
            stem.StartsWith("scrollbar", StringComparison.Ordinal) ||
            stem.StartsWith("scroll_", StringComparison.Ordinal) ||
            stem.StartsWith("slider", StringComparison.Ordinal) ||
            stem.StartsWith("checkbox", StringComparison.Ordinal) ||
            stem.StartsWith("windowframe", StringComparison.Ordinal) ||
            stem.StartsWith("meswindow", StringComparison.Ordinal) ||
            stem.StartsWith("messagewindow", StringComparison.Ordinal) ||
            stem.StartsWith("text_preview", StringComparison.Ordinal) ||
            stem.StartsWith("text_fontpreview", StringComparison.Ordinal) ||
            stem.StartsWith("volumedisp", StringComparison.Ordinal) ||
            stem.StartsWith("btn_", StringComparison.Ordinal))
        {
            return true;
        }
        if (stem.EndsWith("_btn", StringComparison.Ordinal) ||
            stem.Contains("voicebtn", StringComparison.Ordinal) ||
            stem.Contains("scrollbtn", StringComparison.Ordinal) ||
            stem.Contains("fontpreview", StringComparison.Ordinal) ||
            stem.Contains("cursor", StringComparison.Ordinal))
        {
            return true;
        }
        return stem is "click" or "caption" or "cation" or "opencaption" or "nextvoice" or "notext";
    }

    private static bool InspectAbmpImages(
        IBinarySource s,
        ResourceLimits limits,
        int depth,
        ref int remainingBudget,
        ref int decodableImages,
        ref int maxWidth,
        ref int maxHeight)
    {
        long pos = 0x10;
        byte[] typeBuf = new byte[0x10];
        while (pos + 0x10 <= s.Length && remainingBudget > 0)
        {
            s.ReadExactlyAt(pos, typeBuf);
            pos += 0x10;
            if (typeBuf.AsSpan().StartsWith("abdata"u8))
            {
                if (pos + 4 > s.Length) break;
                uint size = s.ReadUInt32LE(pos);
                long next = checked(pos + 4L + size);
                if (next > s.Length) break;
                pos = next;
            }
            else if (typeBuf.AsSpan().StartsWith("abimage10\0"u8) ||
                     typeBuf.AsSpan().StartsWith("absound10\0"u8))
            {
                bool isImage = typeBuf.AsSpan().StartsWith("abimage10\0"u8);
                if (pos + 1 > s.Length) break;
                int count = s.ReadUInt8(pos++);
                for (int i = 0; i < count && remainingBudget > 0; i++)
                {
                    remainingBudget--;
                    if (pos + 0x10 > s.Length) return false;
                    s.ReadExactlyAt(pos, typeBuf);
                    pos += 0x10;
                    int tagEnd = typeBuf.AsSpan().IndexOf((byte)0);
                    string tag = Encoding.ASCII.GetString(typeBuf, 0, tagEnd < 0 ? 0x10 : tagEnd);

                    if (tag == "abimgdat15")
                    {
                        if (pos + 6 > s.Length) return false;
                        int ver = s.ReadInt32LE(pos);
                        pos += 4;
                        int ulen = s.ReadUInt16LE(pos);
                        pos += 2;
                        if (ulen > 0) pos = checked(pos + (long)ulen * 2L);
                        if (pos + 2 > s.Length) return false;
                        int alen = s.ReadUInt16LE(pos);
                        pos += 2;
                        if (alen > 0) pos = checked(pos + alen);
                        pos = checked(pos + 1L + (ver == 2 ? 0x1D : 0x11));
                    }
                    else if (tag == "absnddat12")
                    {
                        if (pos + 6 > s.Length) return false;
                        pos += 4;
                        int ulen = s.ReadUInt16LE(pos);
                        pos += 2;
                        if (ulen > 0) pos = checked(pos + (long)ulen * 2L);
                        if (s.Length - pos <= 7) return false;
                        pos += 7;
                    }
                    else
                    {
                        if (pos + 2 > s.Length) return false;
                        int alen = s.ReadUInt16LE(pos);
                        pos += 2;
                        if (alen > 0) pos = checked(pos + alen);
                        if (tag != "abimgdat10" && tag != "absnddat10")
                        {
                            if (pos + 2 > s.Length) return false;
                            int skip = s.ReadUInt16LE(pos);
                            pos = checked(pos + 2L + skip);
                            if (tag == "abimgdat13") pos = checked(pos + 0x0C);
                            else if (tag == "abimgdat14") pos = checked(pos + 0x4C);
                        }
                        pos = checked(pos + 1L);
                    }

                    if (pos + 4 > s.Length) return false;
                    uint size = s.ReadUInt32LE(pos);
                    pos += 4;
                    long next = checked(pos + size);
                    if (next > s.Length) return false;
                    if (isImage && size > 0)
                    {
                        using IBinarySource slice = s.Slice(pos, size);
                        InspectImagePayload(slice, limits, depth, ref remainingBudget, ref decodableImages, ref maxWidth, ref maxHeight);
                        if (decodableImages >= 2 && maxWidth >= MinSpriteDimension && maxHeight >= MinSpriteDimension)
                            return true;
                    }
                    pos = next;
                }
            }
            else
            {
                break;
            }
        }
        return decodableImages >= 2 && maxWidth >= MinSpriteDimension && maxHeight >= MinSpriteDimension;
    }

    private static void InspectImagePayload(
        IBinarySource payload,
        ResourceLimits limits,
        int depth,
        ref int remainingBudget,
        ref int decodableImages,
        ref int maxWidth,
        ref int maxHeight)
    {
        if (payload.Length >= 0x20 && IsValidAbmpHeader(payload))
        {
            if (depth < MaxProbeNestingDepth)
                InspectAbmpImages(payload, limits, depth + 1, ref remainingBudget, ref decodableImages, ref maxWidth, ref maxHeight);
            return;
        }

        if (payload.Length >= 12 && payload.ReadUInt32LE(0) == 0xFF435031u)
        {
            uint unpackedLen = payload.ReadUInt32LE(8);
            if (payload.Length <= MaxProbe1PcBytes && unpackedLen >= 16 && unpackedLen <= limits.MaxMemoryCacheBytes)
            {
                byte[] packed = new byte[payload.Length];
                payload.ReadExactlyAt(0, packed);
                byte[] unpacked = Wave6Batch5Helper.Unpack1Pc(packed, limits.MaxMemoryCacheBytes, CancellationToken.None);
                using var mem = new MemoryBinarySource(unpacked);
                if (mem.Length >= 0x20 && IsValidAbmpHeader(mem))
                {
                    if (depth < MaxProbeNestingDepth)
                        InspectAbmpImages(mem, limits, depth + 1, ref remainingBudget, ref decodableImages, ref maxWidth, ref maxHeight);
                    return;
                }
                RecordIfValidDimensions(mem, limits, ref decodableImages, ref maxWidth, ref maxHeight);
            }
            return;
        }

        RecordIfValidDimensions(payload, limits, ref decodableImages, ref maxWidth, ref maxHeight);
    }

    private static void RecordIfValidDimensions(
        IBinarySource payload,
        ResourceLimits limits,
        ref int decodableImages,
        ref int maxWidth,
        ref int maxHeight)
    {
        if (!TryReadImageHeaderDimensions(payload, out int w, out int h)) return;
        if (w <= 0 || h <= 0 || w > limits.MaxImageDimension || h > limits.MaxImageDimension) return;
        if ((long)w * h * 4L > limits.MaxDecodedImageBytes) return;
        decodableImages++;
        if (w > maxWidth) maxWidth = w;
        if (h > maxHeight) maxHeight = h;
    }

    private static bool TryReadImageHeaderDimensions(IBinarySource s, out int width, out int height)
    {
        width = 0;
        height = 0;
        if (s.Length < 10) return false;

        int headLen = (int)Math.Min(s.Length, 32);
        Span<byte> head = stackalloc byte[32];
        int read = s.ReadExactlyAt(0, head[..headLen]);
        var span = head[..read];

        // PNG
        if (read >= 24 &&
            span[..8].SequenceEqual((ReadOnlySpan<byte>)[0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]) &&
            span.Slice(12, 4).SequenceEqual("IHDR"u8))
        {
            width = BinaryPrimitives.ReadInt32BigEndian(span.Slice(16, 4));
            height = BinaryPrimitives.ReadInt32BigEndian(span.Slice(20, 4));
            return width > 0 && height > 0;
        }

        // DPNG
        if (read >= 20 &&
            span[..4].SequenceEqual("DPNG"u8) &&
            BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(4, 4)) == 1)
        {
            width = BinaryPrimitives.ReadInt32LittleEndian(span.Slice(12, 4));
            height = BinaryPrimitives.ReadInt32LittleEndian(span.Slice(16, 4));
            return width > 0 && height > 0;
        }

        // BMP
        if (read >= 26 && span[..2].SequenceEqual("BM"u8))
        {
            uint dibSize = BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(14, 4));
            if (dibSize == 12 && read >= 22)
            {
                width = BinaryPrimitives.ReadUInt16LittleEndian(span.Slice(18, 2));
                height = BinaryPrimitives.ReadUInt16LittleEndian(span.Slice(20, 2));
                return width > 0 && height > 0;
            }
            if (dibSize >= 40 || dibSize > 12)
            {
                int rawW = BinaryPrimitives.ReadInt32LittleEndian(span.Slice(18, 4));
                int rawH = BinaryPrimitives.ReadInt32LittleEndian(span.Slice(22, 4));
                if (rawW <= 0 || rawH == 0 || rawH == int.MinValue) return false;
                width = rawW;
                height = Math.Abs(rawH);
                return true;
            }
            return false;
        }

        // GIF
        if (read >= 10 &&
            (span[..6].SequenceEqual("GIF87a"u8) || span[..6].SequenceEqual("GIF89a"u8)))
        {
            width = BinaryPrimitives.ReadUInt16LittleEndian(span.Slice(6, 2));
            height = BinaryPrimitives.ReadUInt16LittleEndian(span.Slice(8, 2));
            return width > 0 && height > 0;
        }

        // WebP
        if (read >= 25 && span[..4].SequenceEqual("RIFF"u8) && span.Slice(8, 4).SequenceEqual("WEBP"u8))
        {
            if (read >= 30 && span.Slice(12, 4).SequenceEqual("VP8X"u8))
            {
                width = 1 + (span[24] | (span[25] << 8) | (span[26] << 16));
                height = 1 + (span[27] | (span[28] << 8) | (span[29] << 16));
                return width > 0 && height > 0;
            }
            if (read >= 30 && span.Slice(12, 4).SequenceEqual("VP8 "u8) &&
                span[23] == 0x9D && span[24] == 0x01 && span[25] == 0x2A)
            {
                width = BinaryPrimitives.ReadUInt16LittleEndian(span.Slice(26, 2)) & 0x3FFF;
                height = BinaryPrimitives.ReadUInt16LittleEndian(span.Slice(28, 2)) & 0x3FFF;
                return width > 0 && height > 0;
            }
            if (span.Slice(12, 4).SequenceEqual("VP8L"u8) && span[20] == 0x2F)
            {
                uint bits = BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(21, 4));
                width = (int)(bits & 0x3FFF) + 1;
                height = (int)((bits >> 14) & 0x3FFF) + 1;
                return width > 0 && height > 0;
            }
            return false;
        }

        // JPEG
        if (read >= 4 && span[0] == 0xFF && span[1] == 0xD8 && span[2] == 0xFF)
        {
            int scanLen = (int)Math.Min(s.Length, MaxJpegHeaderScanBytes);
            byte[] buf = new byte[scanLen];
            int filled = s.ReadExactlyAt(0, buf);
            int p = 2;
            while (p + 1 < filled)
            {
                while (p < filled && buf[p] == 0xFF) p++;
                if (p >= filled) break;
                byte marker = buf[p++];
                if (marker is 0xD9 or 0xDA) break;
                if (marker == 0x01 || marker is >= 0xD0 and <= 0xD7) continue;
                if (p + 2 > filled) break;
                int segLen = BinaryPrimitives.ReadUInt16BigEndian(buf.AsSpan(p, 2));
                if (segLen < 2) break;
                if (marker is >= 0xC0 and <= 0xCF && marker is not (0xC4 or 0xC8 or 0xCC))
                {
                    if (p + 7 > filled) break;
                    height = BinaryPrimitives.ReadUInt16BigEndian(buf.AsSpan(p + 3, 2));
                    width = BinaryPrimitives.ReadUInt16BigEndian(buf.AsSpan(p + 5, 2));
                    return width > 0 && height > 0;
                }
                p += segLen;
            }
            return false;
        }

        return false;
    }

    protected override ValueTask<SpriteCompositionDefinition> Parse(string name, IBinarySource s, OperationContext c)
    {
        var specs = new List<(string Name, int Width, int Height)>();
        foreach (var (entryName, payload) in EnumerateLeafPayloads(name, s, c, depth: 0))
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            using var img = TryDecodePayload(entryName, payload, c);
            if (img is not null)
                specs.Add((entryName, img.Width, img.Height));
            else
                specs.Add((string.Empty, 0, 0));
        }

        int maxW = 1, maxH = 1;
        var layers = new List<SpriteLayerDefinition>(specs.Count);
        for (int i = 0; i < specs.Count; i++)
        {
            var spec = specs[i];
            if (spec.Width <= 0 || spec.Height <= 0) continue;
            if (spec.Width > maxW) maxW = spec.Width;
            if (spec.Height > maxH) maxH = spec.Height;
            layers.Add(new(
                $"abmp_{i}",
                Path.GetFileNameWithoutExtension(spec.Name),
                name,
                0,
                0,
                layers.Count,
                Visible: layers.Count == 0,
                SubImageIndex: i,
                Metadata: new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["width"] = spec.Width.ToString(CultureInfo.InvariantCulture),
                    ["height"] = spec.Height.ToString(CultureInfo.InvariantCulture)
                }));
        }

        Require(layers.Count >= 2, "ABMP container did not yield at least 2 decodable images.");
        return ValueTask.FromResult(new SpriteCompositionDefinition(
            name,
            Path.GetFileNameWithoutExtension(name),
            maxW,
            maxH,
            [],
            layers,
            SourceFormatId: FormatId,
            Metadata: new Dictionary<string, string>(StringComparer.Ordinal) { ["explicit_z"] = "1" }));
    }

    public IEnumerable<(string LayerId, DecodedImage Image)> ReadEmbeddedLayers(
        IBinarySource source, SpriteCompositionDefinition definition, OperationContext context)
    {
        var wanted = new Dictionary<int, string>();
        foreach (var layer in definition.Layers)
        {
            if (layer.SubImageIndex is int idx && idx >= 0)
                wanted[idx] = layer.LayerId;
        }
        int current = 0;
        foreach (var (entryName, payload) in EnumerateLeafPayloads(definition.Name, source, context, depth: 0))
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            if (wanted.TryGetValue(current++, out string? layerId))
            {
                var decoded = TryDecodePayload(entryName, payload, context);
                if (decoded is not null)
                    yield return (layerId, decoded);
            }
        }
    }

    private static IEnumerable<(string Name, byte[] Payload)> EnumerateLeafPayloads(
        string name, IBinarySource source, OperationContext c, int depth)
    {
        if (depth > 4) yield break;
        IReadOnlyList<QlieAbmpArchiveFormat.AbmpImageEntry> entries;
        try { entries = QlieAbmpArchiveFormat.EnumerateImageEntries(name, source, c); }
        catch (OperationCanceledException) { throw; }
        catch { yield break; }

        foreach (var entry in entries)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            byte[] payload;
            try
            {
                payload = Bytes(source, entry.Offset, entry.Size, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
                if (entry.Is1Pc)
                    payload = Wave6Batch5Helper.Unpack1Pc(payload, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
            }
            catch (OperationCanceledException) { throw; }
            catch { continue; }

            if (payload.Length >= 0x20 && payload.AsSpan(0, 4).SequenceEqual("abmp"u8) &&
                payload[6] == 0 && payload[4] is >= (byte)'0' and <= (byte)'9' && payload[5] is >= (byte)'0' and <= (byte)'9')
            {
                using var nested = new MemoryBinarySource(payload);
                foreach (var child in EnumerateLeafPayloads(entry.Name, nested, c, depth + 1))
                    yield return child;
            }
            else
            {
                yield return (entry.Name, payload);
            }
        }
    }

    private static DecodedImage? TryDecodePayload(string entryName, byte[] payload, OperationContext c)
    {
        try
        {
            if (payload.Length >= 4 && payload.AsSpan(0, 4).SequenceEqual("DPNG"u8))
            {
                using var mem = new MemoryBinarySource(payload);
                var res = new DpngImageDecoder().DecodeAsync(entryName, mem, c).AsTask().GetAwaiter().GetResult();
                if (res.IsSuccess && res.Value.Images.Count > 0)
                {
                    using var set = res.Value;
                    var img = set.Images[0];
                    return new DecodedImage(img.Width, img.Height, (byte[])img.Pixels.Clone());
                }
                return null;
            }
            var (w, h, rgba) = SkiaImageRgba.Decode(payload, c.Limits, c.CancellationToken);
            return new DecodedImage(w, h, rgba);
        }
        catch (OperationCanceledException) { throw; }
        catch { return null; }
    }
}

public sealed class KaguyaPl00SpriteMetadataReader() : FrameReader("metadata.kaguya.pl00", new KaguyaPl00ImageDecoder())
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("PL00"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits) =>
        base.Matches(name, s, limits) && s.Length >= 6 && s.ReadUInt16LE(4) >= 2;
}

public sealed class KaguyaPl10SpriteMetadataReader() : FrameReader("metadata.kaguya.pl10", new KaguyaPl10ImageDecoder())
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("PL10"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits) =>
        base.Matches(name, s, limits) && s.Length >= 6 && s.ReadUInt16LE(4) >= 2;
}

public sealed class Fc01McaSpriteMetadataReader() : FrameReader("metadata.fc01.mca", new Fc01McaImageDecoder())
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("MCA "u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits) =>
        base.Matches(name, s, limits) && s.Length >= 0x24 && s.ReadInt32LE(0x20) >= 2;
}

public sealed class IkuraTanSpriteMetadataReader() : FrameReader("metadata.ikura.tan", new IkuraTanImageDecoder())
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.ByExtension;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (!base.Matches(name, s, limits) || s.Length < 16) return false;
        int headerCount = s.ReadUInt16LE(0);
        long indexPos = 2L + (long)headerCount * 4L;
        return indexPos + 0x406 <= s.Length && s.ReadUInt16LE(indexPos + 0x404) >= 2;
    }
}

/// <summary>
/// LiLiM multi-frame <c>.abm</c> (types 1 &amp; 2) sprite reader with embedded frame decoding.
/// </summary>
public sealed class LilimAbmSpriteMetadataReader()
    : SpriteReader("metadata.lilim.abm", "LiLiM ABM Sprite", "LiLiM", ".abm"), IEmbeddedSpriteLayerReader
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.ByExtension;

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        if (!Extension(name) || s.Length < 0x46 || l.MaxProbeBytes < 0x46 || !Magic(s, "BM"u8)) return false;
        int type = (sbyte)s.ReadUInt8(0x1C);
        if (type is not (1 or 2)) return false;
        if (type == 1 && Wave6Batch4Helper.IsStandardOneBitBmp(s)) return false;
        int count = s.ReadInt16LE(0x3A);
        if (count < 2 || count > l.MaxEntryCount) return false;
        long tableBytes = (long)count * 4L;
        if (tableBytes > l.MaxIndexBytes || 0x42L + tableBytes >= s.Length) return false;
        uint w = s.ReadUInt32LE(0x12), h = s.ReadUInt32LE(0x16);
        if (w == 0 || h == 0 || w > l.MaxImageDimension || h > l.MaxImageDimension) return false;
        if ((long)w * h * 4L > l.MaxDecodedImageBytes) return false;
        long firstOff = s.ReadUInt32LE(0x42);
        return firstOff >= 0x42L + tableBytes && firstOff < s.Length;
    }

    protected override ValueTask<SpriteCompositionDefinition> Parse(string name, IBinarySource s, OperationContext c)
    {
        int count = Size(s.ReadInt16LE(0x3A), c.Limits.MaxEntryCount);
        int w = Size(s.ReadUInt32LE(0x12), c.Limits.MaxImageDimension);
        int h = Size(s.ReadUInt32LE(0x16), c.Limits.MaxImageDimension);
        Pixels(w, h, c.Limits);

        var layers = new List<SpriteLayerDefinition>(count);
        var choices = new List<SpriteVariantChoice>(count);
        for (int i = 0; i < count; i++)
        {
            string id = $"frame_{i}";
            string label = $"帧 {i + 1:D2}";
            layers.Add(new(
                id,
                label,
                name,
                0,
                0,
                i,
                Visible: i == 0,
                SubImageIndex: i,
                Metadata: new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["width"] = w.ToString(CultureInfo.InvariantCulture),
                    ["height"] = h.ToString(CultureInfo.InvariantCulture)
                }));
            choices.Add(new(label, [id]));
        }

        return ValueTask.FromResult(new SpriteCompositionDefinition(
            name,
            Path.GetFileNameWithoutExtension(name),
            w,
            h,
            [],
            layers,
            SourceFormatId: FormatId,
            Metadata: new Dictionary<string, string>(StringComparer.Ordinal) { ["explicit_z"] = "1" })
        {
            VariantAxes = [new("frames", "差分帧", choices)]
        });
    }

    public IEnumerable<(string LayerId, DecodedImage Image)> ReadEmbeddedLayers(
        IBinarySource source, SpriteCompositionDefinition definition, OperationContext context)
    {
        int type = (sbyte)source.ReadUInt8(0x1C);
        int count = Size(source.ReadInt16LE(0x3A), context.Limits.MaxEntryCount);
        int w = Size(source.ReadUInt32LE(0x12), context.Limits.MaxImageDimension);
        int h = Size(source.ReadUInt32LE(0x16), context.Limits.MaxImageDimension);
        int bgraLen = Pixels(w, h, context.Limits);
        byte[] offsetTable = Bytes(source, 0x42, (long)count * 4L, context.Limits.MaxIndexBytes, context.CancellationToken);
        byte[] full = Bytes(source, 0, source.Length, context.Limits.MaxMemoryCacheBytes, context.CancellationToken);
        int baseOff = checked((int)U32(offsetTable, 0));

        for (int i = 0; i < count; i++)
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            int start = checked((int)U32(offsetTable, i * 4));
            byte[] rgba;
            if (type == 1)
            {
                int bgrLen = checked(w * h * 3);
                Bounds(baseOff, bgrLen, full.Length);
                byte[] bgr = new byte[bgrLen];
                Buffer.BlockCopy(full, baseOff, bgr, 0, bgrLen);
                if (i != 0)
                    Wave6Batch4Helper.ReadAbmStream24(full, start, bgr, bgrLen, context.CancellationToken);
                rgba = Wave6Batch4Helper.Bgr24ToRgba(bgr, w, h);
            }
            else
            {
                byte[] canvas = new byte[bgraLen];
                var baseFrame = Wave6Batch4Helper.ReadAbmV2Frame(full, baseOff, context.Limits, context.CancellationToken);
                Wave6Batch4Helper.BlitAbmFrame(canvas, w, h, baseFrame.X, baseFrame.Y, baseFrame.W, baseFrame.H, baseFrame.Bgra);
                if (i != 0)
                {
                    var delta = Wave6Batch4Helper.ReadAbmV2Frame(full, start, context.Limits, context.CancellationToken);
                    Wave6Batch4Helper.BlitAbmFrame(canvas, w, h, delta.X, delta.Y, delta.W, delta.H, delta.Bgra);
                }
                rgba = Wave6Batch4Helper.Bgra32ToRgba(canvas);
            }
            yield return ($"frame_{i}", new DecodedImage(w, h, rgba));
        }
    }
}

/// <summary>
/// BGI / Ethornell base-body + same-canvas sibling overlay sprite reader.
/// Pairs <c>*_base</c>, <c>*_BASE</c>, and digit-joined <c>*&lt;digit&gt;base</c> body bitmaps with
/// matching-dimension 32bpp sibling overlays composited at (0, 0).
/// </summary>
public sealed partial class BgiBaseSpriteMetadataReader()
    : SpriteReader("metadata.bgi.base", "BGI / Ethornell Base Sprite", "BGI / Ethornell", ".bgi", ".bg", ".cbg")
{
    private const int MaxSiblingsScanned = 16384;
    private const int MaxIncludedOverlays = 512;
    private const int MinSpriteDimension = 200;

    private static readonly string[] ExcludedStemTokens =
        ["_tmb", "tmb_", "thumb", "mask", "button", "window", "scroll", "cursor", "icon", "logo", "title", "menu", "panel"];

    private static readonly string[] ExcludedOverlayTokens = ["tmb", "thumb", "mask"];

    [GeneratedRegex(@"(\d+|\D+)", RegexOptions.CultureInvariant)]
    private static partial Regex NaturalTokenRegex();

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits)
    {
        if (!TryExtractBasePrefix(name, out _, out _))
            return false;
        if (!TryReadBgiHeader(s, limits, out int width, out int height, out int depth))
            return false;
        return depth is 24 or 32 &&
               width >= MinSpriteDimension &&
               height >= MinSpriteDimension &&
               width <= limits.MaxImageDimension &&
               height <= limits.MaxImageDimension &&
               (long)width * height * 4L <= limits.MaxDecodedImageBytes;
    }

    protected override async ValueTask<SpriteCompositionDefinition> Parse(string name, IBinarySource s, OperationContext c)
    {
        Require(c.CompanionResolver is not null, "BGI base sprite requires a companion resolver.");
        Require(TryExtractBasePrefix(name, out string prefix, out bool requiresSeparator), "Not a BGI base sprite filename.");
        Require(TryReadBgiHeader(s, c.Limits, out int baseW, out int baseH, out int baseDepth) && baseDepth is 24 or 32,
            "Invalid BGI base sprite header.");
        Pixels(baseW, baseH, c.Limits);

        string selfFile = Path.GetFileName(name.Replace('\\', '/'));
        string selfStem = Path.GetFileNameWithoutExtension(selfFile);

        var siblings = await c.CompanionResolver!.ListSiblingsAsync(string.Empty, c.CancellationToken).ConfigureAwait(false);
        var candidates = new List<(string File, string Stem, string Label)>();
        int scanned = 0;
        foreach (string sib in siblings)
        {
            if (scanned++ >= MaxSiblingsScanned) break;
            string sibFile = Path.GetFileName(sib.Replace('\\', '/'));
            if (string.Equals(sibFile, selfFile, StringComparison.OrdinalIgnoreCase)) continue;
            if (TryExtractBasePrefix(sibFile, out _, out _)) continue;

            string sibStem = Path.GetFileNameWithoutExtension(sibFile);
            string label;
            if (requiresSeparator)
            {
                if (sibStem.Length <= prefix.Length + 1) continue;
                if (!sibStem.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
                if (sibStem[prefix.Length] is not ('_' or '-')) continue;
                label = sibStem[(prefix.Length + 1)..];
            }
            else
            {
                if (sibStem.Length <= prefix.Length) continue;
                if (!sibStem.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
                string rest = sibStem[prefix.Length..];
                if (!(char.IsAsciiLetter(rest[0]) || rest[0] is '_' or '-')) continue;
                label = rest.TrimStart('_', '-');
            }

            if (label.Length == 0 || label[^1] is '_' or '+') continue;
            if (ContainsAnyToken(label, ExcludedOverlayTokens)) continue;
            candidates.Add((sibFile, sibStem, label));
        }

        candidates.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(NaturalSortKey(a.Stem), NaturalSortKey(b.Stem)));

        var overlays = new List<(string File, string Stem, string Label)>();
        foreach (var candidate in candidates)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            if (overlays.Count >= MaxIncludedOverlays) break;
            var opened = await c.CompanionResolver.TryOpenCompanionAsync(candidate.File, c).ConfigureAwait(false);
            if (!opened.IsSuccess) continue;
            await using var sibSrc = opened.Value;
            if (TryReadBgiHeader(sibSrc, c.Limits, out int sw, out int sh, out int sdepth) &&
                sw == baseW && sh == baseH && sdepth == 32)
            {
                overlays.Add(candidate);
            }
        }

        Require(overlays.Count > 0, "No matching same-canvas BGI overlay siblings found.");

        var layers = new List<SpriteLayerDefinition>(overlays.Count + 1)
        {
            new("base", selfStem, selfFile, 0, 0, 0, Visible: true, SubImageIndex: 0, Metadata: SizeMeta(baseW, baseH))
        };
        var faceChoices = new List<SpriteVariantChoice>(overlays.Count);
        var usedChoiceNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        for (int i = 0; i < overlays.Count; i++)
        {
            var ov = overlays[i];
            string id = $"face_{i}";
            layers.Add(new(id, ov.Stem, ov.File, 0, 0, i + 1, Visible: i == 0, Metadata: SizeMeta(baseW, baseH)));
            string choiceName = ov.Label;
            if (!usedChoiceNames.Add(choiceName))
            {
                choiceName = $"{ov.Label}_{i}";
                usedChoiceNames.Add(choiceName);
            }
            faceChoices.Add(new(choiceName, ["base", id]));
        }

        string displayName = prefix.TrimEnd('_', '-');
        if (string.IsNullOrWhiteSpace(displayName)) displayName = selfStem;

        return new SpriteCompositionDefinition(
            name,
            displayName,
            baseW,
            baseH,
            [],
            layers,
            SourceFormatId: FormatId,
            Metadata: new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["explicit_z"] = "1",
                ["batch_dedup_key"] = $"bgi.base:{prefix.ToLowerInvariant()}"
            })
        {
            VariantAxes = [new("face", "表情", faceChoices)]
        };
    }

    internal static bool TryExtractBasePrefix(string name, out string prefix, out bool requiresSeparator)
    {
        prefix = string.Empty;
        requiresSeparator = true;
        string file = Path.GetFileName(name.Replace('\\', '/'));
        string stem = Path.GetFileNameWithoutExtension(file);
        if (stem.Length < 7) return false;
        if (stem.StartsWith("SG", StringComparison.Ordinal) && char.IsAsciiLetterUpper(stem[2]))
            return false;
        if (ContainsAnyToken(stem, ExcludedStemTokens))
            return false;

        if ((stem.EndsWith("_base", StringComparison.OrdinalIgnoreCase) ||
             stem.EndsWith("-base", StringComparison.OrdinalIgnoreCase)) &&
            stem.Length - 5 >= 2)
        {
            prefix = stem[..^5];
            requiresSeparator = true;
            return true;
        }

        if (stem.EndsWith("base", StringComparison.OrdinalIgnoreCase) && stem.Length - 4 >= 4)
        {
            string candidate = stem[..^4];
            if (char.IsAsciiDigit(candidate[^1]) && (candidate.Contains('_') || candidate.Contains('-')))
            {
                prefix = candidate;
                requiresSeparator = false;
                return true;
            }
        }

        return false;
    }

    private static bool TryReadBgiHeader(IBinarySource s, ResourceLimits limits, out int width, out int height, out int depth)
    {
        width = 0;
        height = 0;
        depth = 0;
        if (limits.MaxProbeBytes >= 48 && s.Length >= 48 && Magic(s, "CompressedBG___\0"u8))
        {
            int w = s.ReadUInt16LE(16);
            int h = s.ReadUInt16LE(18);
            int d = s.ReadUInt16LE(20);
            ushort ver = s.ReadUInt16LE(46);
            if (w > 0 && h > 0 && d is 8 or 24 or 32 && ver <= 2)
            {
                width = w;
                height = h;
                depth = d;
                return true;
            }
            return false;
        }

        if (limits.MaxProbeBytes >= 16 && s.Length > 16 && s.ReadInt64LE(8) == 0 && s.ReadUInt16LE(6) <= 1)
        {
            int w = s.ReadUInt16LE(0);
            int h = s.ReadUInt16LE(2);
            int d = s.ReadUInt16LE(4);
            if (w > 0 && h > 0 && d is 8 or 24 or 32 && 16L + (long)w * h * (d / 8) == s.Length)
            {
                width = w;
                height = h;
                depth = d;
                return true;
            }
        }

        return false;
    }

    private static bool ContainsAnyToken(string value, string[] tokens)
    {
        foreach (string token in tokens)
        {
            if (value.Contains(token, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static string NaturalSortKey(string value) =>
        NaturalTokenRegex().Replace(value, m =>
            char.IsAsciiDigit(m.Value[0]) ? m.Value.PadLeft(10, '0') : m.Value);

    private static Dictionary<string, string> SizeMeta(int w, int h) => new(StringComparer.Ordinal)
    {
        ["width"] = w.ToString(CultureInfo.InvariantCulture),
        ["height"] = h.ToString(CultureInfo.InvariantCulture)
    };
}
