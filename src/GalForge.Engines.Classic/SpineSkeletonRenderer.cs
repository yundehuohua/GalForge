using System.Globalization;
using System.Runtime.InteropServices;
using GalForge.Infrastructure.Security;
using SkiaSharp;

namespace GalForge.Engines.Classic;

/// <summary>
/// Clean-room MIT Spine 3.x / 4.x skeletal animation parser (.json and binary .skel) and SkiaSharp
/// pose/animation renderer supporting bone hierarchies, skins, region & weighted mesh attachments,
/// blend modes, clipping, and bone/slot/deform/drawOrder animation timelines.
/// </summary>
public sealed class SpineSkeletonRenderer()
    : ClassicFormat("animation.spine.skeleton", "Spine Skeletal Animation", "Spine", ".skel", ".json"),
      ISkeletonAnimationProvider,
      IImageDecoder
{
    private const int MaxRenderDimension = 4096;

    protected override bool Matches(string name, IBinarySource source, ResourceLimits limits)
    {
        if (source.Length < 16 || limits.MaxProbeBytes < 16) return false;

        if (name.EndsWith(".skel", StringComparison.OrdinalIgnoreCase))
            return LooksLikeSpineBinary(source, limits);

        if (name.EndsWith(".json", StringComparison.OrdinalIgnoreCase) &&
            !name.EndsWith(".model.json", StringComparison.OrdinalIgnoreCase) &&
            !name.EndsWith(".model3.json", StringComparison.OrdinalIgnoreCase) &&
            !name.EndsWith(".motion3.json", StringComparison.OrdinalIgnoreCase) &&
            !name.EndsWith(".exp3.json", StringComparison.OrdinalIgnoreCase))
        {
            int len = (int)Math.Min(source.Length, Math.Min(65536, limits.MaxProbeBytes));
            byte[] head = source.ReadBytesAt(0, len);
            int skip = head.AsSpan().StartsWith("\uFEFF"u8) ? 3 : 0;
            return LooksLikeSpineJson(head.AsSpan(skip));
        }

        return false;
    }

    private static bool LooksLikeSpineJson(ReadOnlySpan<byte> utf8)
    {
        if (utf8.IsEmpty || utf8.IndexOf((byte)0) >= 0) return false;
        bool hasSkeleton = false;
        bool hasBones = false;
        try
        {
            var reader = new Utf8JsonReader(utf8, isFinalBlock: true, state: default);
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject) return false;
            while (reader.Read())
            {
                if (reader.TokenType == JsonTokenType.EndObject) break;
                if (reader.TokenType != JsonTokenType.PropertyName) continue;
                bool isSkel = reader.ValueTextEquals("skeleton"u8);
                bool isBones = reader.ValueTextEquals("bones"u8);
                if (!reader.Read()) break;
                if (isSkel && reader.TokenType == JsonTokenType.StartObject) hasSkeleton = true;
                else if (isBones && reader.TokenType == JsonTokenType.StartArray) hasBones = true;
                if (hasSkeleton && hasBones) return true;
                if (!reader.TrySkip()) break;
            }
        }
        catch (JsonException)
        {
        }
        return hasSkeleton && hasBones;
    }

    private static bool LooksLikeSpineBinary(IBinarySource source, ResourceLimits limits)
    {
        int len = (int)Math.Min(source.Length, Math.Min(256, limits.MaxProbeBytes));
        if (len < 16) return false;
        byte[] buf = source.ReadBytesAt(0, len);
        try
        {
            // Spine 4.x starts with 8-byte hash + varint string version ("4.0." / "4.1." / "4.2.").
            // Spine 3.x starts with varint string hash + varint string version ("3.6." / "3.7." / "3.8.").
            if (TryPeekSpine4Header(buf, out string v4) && v4.StartsWith("4.", StringComparison.Ordinal))
                return true;
            if (TryPeekSpine3Header(buf, out string v3) && v3.StartsWith("3.", StringComparison.Ordinal))
                return true;
        }
        catch
        {
        }
        return false;
    }

    private static bool TryPeekSpine4Header(byte[] buf, out string version)
    {
        version = string.Empty;
        if (buf.Length < 14) return false;
        int pos = 8; // 64-bit hash
        if (!TryReadVarString(buf, ref pos, out string v) || v.Length is < 3 or > 16) return false;
        version = v;
        return char.IsAsciiDigit(v[0]) && v[1] == '.';
    }

    private static bool TryPeekSpine3Header(byte[] buf, out string version)
    {
        version = string.Empty;
        int pos = 0;
        if (!TryReadVarString(buf, ref pos, out string hash) || hash.Length > 64) return false;
        if (!TryReadVarString(buf, ref pos, out string v) || v.Length is < 3 or > 16) return false;
        version = v;
        return char.IsAsciiDigit(v[0]) && v[1] == '.';
    }

    private static bool TryReadVarString(byte[] buf, ref int pos, out string value)
    {
        value = string.Empty;
        if (!TryReadVarInt(buf, ref pos, out int byteLen) || byteLen < 0 || byteLen > 128) return false;
        if (byteLen == 0) return true;
        int strLen = byteLen - 1;
        if (strLen == 0) return true;
        if (pos + strLen > buf.Length) return false;
        for (int i = 0; i < strLen; i++)
        {
            if (buf[pos + i] is < 0x20 or > 0x7E) return false;
        }
        value = Encoding.ASCII.GetString(buf, pos, strLen);
        pos += strLen;
        return true;
    }

    private static bool TryReadVarInt(byte[] buf, ref int pos, out int value)
    {
        value = 0;
        int shift = 0;
        while (pos < buf.Length && shift < 35)
        {
            byte b = buf[pos++];
            value |= (b & 0x7F) << shift;
            if ((b & 0x80) == 0) return true;
            shift += 7;
        }
        return false;
    }

    public async ValueTask<Result<DecodedImageSet>> DecodeAsync(
        string virtualName,
        IBinarySource source,
        OperationContext context)
    {
        var opened = await OpenAnimationAsync(virtualName, source, context).ConfigureAwait(false);
        if (!opened.IsSuccess) return opened.MapFailure<DecodedImageSet>();

        using var session = opened.Value;
        string? firstAnim = session.Animations.Count > 0 ? session.Animations[0].Name : null;
        string? firstSkin = session.SkinsOrExpressions.Count > 0 ? session.SkinsOrExpressions[0] : null;
        var frame = session.RenderFrame(firstAnim, firstSkin, 0f, 0, 0, context.CancellationToken);
        if (!frame.IsSuccess) return frame.MapFailure<DecodedImageSet>();
        return Result<DecodedImageSet>.Ok(new DecodedImageSet([frame.Value], session.Metadata));
    }

    public async ValueTask<Result<ISkeletonAnimationSession>> OpenAnimationAsync(
        string virtualName,
        IBinarySource source,
        OperationContext context)
    {
        var pageBitmaps = new Dictionary<string, SKBitmap>(StringComparer.OrdinalIgnoreCase);
        bool ownershipTransferred = false;

        try
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            Require(Matches(virtualName, source, context.Limits), "Not a valid Spine skeleton file.");

            byte[] skelBytes = Bytes(source, 0, source.Length, context.Limits.MaxMemoryCacheBytes, context.CancellationToken);
            string leaf = Path.GetFileName(virtualName);
            bool isBinary = leaf.EndsWith(".skel", StringComparison.OrdinalIgnoreCase);

            SpineData data = isBinary
                ? SpineBinaryParser.Parse(skelBytes, context.Limits, context.CancellationToken)
                : SpineJsonParser.Parse(skelBytes, context.Limits, context.CancellationToken);

            var atlasRegions = new Dictionary<string, SpineAtlasRegion>(StringComparer.OrdinalIgnoreCase);
            if (context.CompanionResolver is { } resolver)
            {
                string stem = Path.GetFileNameWithoutExtension(leaf);
                string[] atlasCandidates = [$"{stem}.atlas", $"{stem}.atlas.txt"];
                IBinarySource? atlasSource = null;

                foreach (string candidate in atlasCandidates)
                {
                    var res = await resolver.TryOpenCompanionAsync(candidate, context).ConfigureAwait(false);
                    if (res.IsSuccess)
                    {
                        atlasSource = res.Value;
                        break;
                    }
                }

                if (atlasSource is null)
                {
                    var siblings = await resolver.ListSiblingsAsync(string.Empty, context.CancellationToken).ConfigureAwait(false);
                    string? anyAtlas = siblings.FirstOrDefault(s =>
                        s.EndsWith(".atlas", StringComparison.OrdinalIgnoreCase) ||
                        s.EndsWith(".atlas.txt", StringComparison.OrdinalIgnoreCase));
                    if (anyAtlas is not null)
                    {
                        var res = await resolver.TryOpenCompanionAsync(anyAtlas, context).ConfigureAwait(false);
                        if (res.IsSuccess) atlasSource = res.Value;
                    }
                }

                if (atlasSource is not null)
                {
                    using (atlasSource)
                    {
                        byte[] atlasBytes = Bytes(atlasSource, 0, atlasSource.Length, context.Limits.MaxMetadataBytes, context.CancellationToken);
                        int skip = atlasBytes.AsSpan().StartsWith("\uFEFF"u8) ? 3 : 0;
                        string atlasText = Encoding.UTF8.GetString(atlasBytes, skip, atlasBytes.Length - skip);
                        var parsedPages = ParseLightAtlas(atlasText);
                        int maxPages = Math.Min(context.Limits.MaxEntryCount, 256);
                        Size(parsedPages.Count, maxPages);
                        long textureMemoryUsed = 0;

                        foreach (var page in parsedPages)
                        {
                            context.CancellationToken.ThrowIfCancellationRequested();
                            var safe = SafePathValidator.NormalizeRelativePath(page.ImagePath);
                            if (!safe.IsSuccess) continue;
                            if (!pageBitmaps.ContainsKey(safe.Value))
                            {
                                var texRes = await resolver.TryOpenCompanionAsync(safe.Value, context).ConfigureAwait(false);
                                if (texRes.IsSuccess)
                                {
                                    using var texSrc = texRes.Value;
                                    byte[] texBytes = Bytes(texSrc, 0, texSrc.Length, context.Limits.MaxMemoryCacheBytes, context.CancellationToken);
                                    var bmp = DecodeSkBitmap(texBytes, page.Pma, context.Limits, ref textureMemoryUsed);
                                    if (bmp is not null) pageBitmaps[safe.Value] = bmp;
                                }
                            }
                            foreach (var reg in page.Regions)
                            {
                                Size(atlasRegions.Count + 1, context.Limits.MaxEntryCount);
                                atlasRegions.TryAdd(reg.Name, reg with { PagePath = safe.Value, Premul = page.Pma });
                            }
                        }
                    }
                }
            }

            var session = new SpineSession(
                this,
                Path.GetFileNameWithoutExtension(leaf),
                data,
                atlasRegions,
                pageBitmaps,
                context.Limits);
            ownershipTransferred = true;
            return Result<ISkeletonAnimationSession>.Ok(session);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (BadInput(ex) || ex is FormatFailure or IOException)
        {
            return Failure<ISkeletonAnimationSession>(ex, virtualName);
        }
        finally
        {
            if (!ownershipTransferred)
            {
                foreach (var bmp in pageBitmaps.Values)
                    bmp.Dispose();
            }
        }
    }

    private static SKBitmap? DecodeSkBitmap(byte[] bytes, bool isPremultiplied, ResourceLimits limits, ref long textureMemoryUsed)
    {
        using var ms = new MemoryStream(bytes, writable: false);
        using var codec = SKCodec.Create(ms);
        if (codec is null || codec.Info.Width <= 0 || codec.Info.Height <= 0) return null;

        int w = codec.Info.Width;
        int h = codec.Info.Height;
        if (w > limits.MaxImageDimension || h > limits.MaxImageDimension)
            throw new FormatFailure(DiagnosticCode.ResourceLimitExceeded, $"Spine atlas texture dimensions {w}x{h} exceed limit {limits.MaxImageDimension}.");

        long decodedBytes = checked((long)w * h * 4L);
        long nextTotal = checked(textureMemoryUsed + decodedBytes);
        Size(nextTotal, limits.MaxDecodedImageBytes);

        // If the atlas specifies pma: true, decode raw bytes as Unpremul first so Skia does not
        // premultiply a second time, then copy pixels into a Premul bitmap.
        var decodeAlpha = isPremultiplied ? SKAlphaType.Unpremul : SKAlphaType.Premul;
        var decodeInfo = new SKImageInfo(w, h, SKColorType.Bgra8888, decodeAlpha);
        var bmp = new SKBitmap(decodeInfo);
        try
        {
            if (codec.GetPixels(decodeInfo, bmp.GetPixels()) != SKCodecResult.Success)
            {
                bmp.Dispose();
                return null;
            }
            if (isPremultiplied)
            {
                var premulBmp = new SKBitmap(new SKImageInfo(w, h, SKColorType.Bgra8888, SKAlphaType.Premul));
                try
                {
                    bmp.GetPixelSpan().CopyTo(premulBmp.GetPixelSpan());
                    bmp.Dispose();
                    bmp = premulBmp;
                }
                catch
                {
                    premulBmp.Dispose();
                    throw;
                }
            }
            textureMemoryUsed = nextTotal;
            return bmp;
        }
        catch
        {
            bmp.Dispose();
            throw;
        }
    }

    // -------------------------------------------------------------------------
    // Lightweight Atlas Parser (reusing Spine 3.x / 4.x text atlas grammar)
    // -------------------------------------------------------------------------

    internal sealed record SpineAtlasRegion(
        string Name,
        string PagePath,
        int X,
        int Y,
        int Width,
        int Height,
        int OrigWidth,
        int OrigHeight,
        int OffsetX,
        int OffsetY,
        int RotateDegrees,
        bool Premul);

    private sealed record LightAtlasPage(string ImagePath, bool Pma, List<SpineAtlasRegion> Regions);

    private static List<LightAtlasPage> ParseLightAtlas(string text)
    {
        var pages = new List<LightAtlasPage>();
        string? curPage = null;
        bool curPma = false;
        var curRegions = new List<SpineAtlasRegion>();

        string? rName = null;
        int rx = 0, ry = 0, rw = 0, rh = 0, ow = 0, oh = 0, ox = 0, oy = 0, rot = 0;

        void FlushRegion()
        {
            if (rName is not null && rw > 0 && rh > 0)
            {
                curRegions.Add(new SpineAtlasRegion(
                    rName, curPage ?? string.Empty, rx, ry, rw, rh,
                    ow > 0 ? ow : rw, oh > 0 ? oh : rh, ox, oy, rot, curPma));
            }
            rName = null;
            rx = ry = rw = rh = ow = oh = ox = oy = rot = 0;
        }

        void FlushPage()
        {
            FlushRegion();
            if (curPage is not null && curRegions.Count > 0)
                pages.Add(new LightAtlasPage(curPage, curPma, new List<SpineAtlasRegion>(curRegions)));
            curPage = null;
            curPma = false;
            curRegions.Clear();
        }

        foreach (string rawLine in text.Split('\n'))
        {
            string line = rawLine.Trim();
            if (line.Length == 0)
            {
                FlushPage();
                continue;
            }

            int colon = line.IndexOf(':');
            if (curPage is null)
            {
                if (colon < 0) curPage = line;
                continue;
            }

            if (colon < 0)
            {
                FlushRegion();
                rName = line;
                continue;
            }

            string key = line[..colon].Trim();
            string val = line[(colon + 1)..].Trim();
            if (rName is null)
            {
                if (key == "pma") curPma = val.Equals("true", StringComparison.OrdinalIgnoreCase);
            }
            else
            {
                var parts = val.Split(',', StringSplitOptions.TrimEntries);
                if (key == "bounds" && parts.Length == 4)
                {
                    int.TryParse(parts[0], out rx);
                    int.TryParse(parts[1], out ry);
                    int.TryParse(parts[2], out rw);
                    int.TryParse(parts[3], out rh);
                }
                else if (key == "offsets" && parts.Length == 4)
                {
                    int.TryParse(parts[0], out ox);
                    int.TryParse(parts[1], out oy);
                    int.TryParse(parts[2], out ow);
                    int.TryParse(parts[3], out oh);
                }
                else if (key == "xy" && parts.Length == 2)
                {
                    int.TryParse(parts[0], out rx);
                    int.TryParse(parts[1], out ry);
                }
                else if (key == "size" && parts.Length == 2)
                {
                    int.TryParse(parts[0], out rw);
                    int.TryParse(parts[1], out rh);
                }
                else if (key == "orig" && parts.Length == 2)
                {
                    int.TryParse(parts[0], out ow);
                    int.TryParse(parts[1], out oh);
                }
                else if (key == "offset" && parts.Length == 2)
                {
                    int.TryParse(parts[0], out ox);
                    int.TryParse(parts[1], out oy);
                }
                else if (key == "rotate")
                {
                    if (val.Equals("true", StringComparison.OrdinalIgnoreCase)) rot = 90;
                    else if (val.Equals("false", StringComparison.OrdinalIgnoreCase)) rot = 0;
                    else int.TryParse(val, out rot);
                }
            }
        }

        FlushPage();
        return pages;
    }

    // -------------------------------------------------------------------------
    // Spine Data Model
    // -------------------------------------------------------------------------

    internal sealed class SpineData
    {
        public string Version = "4.0";
        public float X, Y, Width, Height;
        public List<SpineBone> Bones = [];
        public List<SpineSlot> Slots = [];
        public Dictionary<string, Dictionary<(int SlotIdx, string Name), SpineAttachment>> Skins = new(StringComparer.Ordinal);
        public List<SpineAnimation> Animations = [];
    }

    internal sealed record SpineBone(
        string Name,
        int ParentIndex,
        float Length,
        float X,
        float Y,
        float Rotation,
        float ScaleX,
        float ScaleY,
        float ShearX,
        float ShearY);

    internal sealed record SpineSlot(
        string Name,
        int BoneIndex,
        uint Rgba,
        string? AttachmentName,
        string BlendMode);

    internal abstract record SpineAttachment(string Name, string Path);

    internal sealed record RegionAttachment(
        string Name,
        string Path,
        float X,
        float Y,
        float Rotation,
        float ScaleX,
        float ScaleY,
        float Width,
        float Height,
        uint Rgba) : SpineAttachment(Name, Path);

    internal sealed record MeshAttachment(
        string Name,
        string Path,
        float[] Uvs,
        int[] Triangles,
        float[] Vertices,
        bool IsWeighted,
        uint Rgba) : SpineAttachment(Name, Path);

    internal sealed record ClippingAttachment(
        string Name,
        string EndSlotName,
        float[] Vertices,
        bool IsWeighted) : SpineAttachment(Name, Name);

    internal sealed record Keyframe1(float Time, float Value, bool Stepped, float Cx1, float Cy1, float Cx2, float Cy2, bool HasBezier);
    internal sealed record Keyframe2(float Time, float V1, float V2, bool Stepped, float Cx1 = 0f, float Cy1 = 0f, float Cx2 = 0f, float Cy2 = 0f, bool HasBezier = false);
    internal sealed record KeyframeColor(float Time, uint Rgba, bool Stepped);
    internal sealed record KeyframeAttachment(float Time, string? AttachmentName);
    internal sealed record KeyframeDeform(float Time, int Offset, float[] Vertices, bool Stepped);
    internal sealed record KeyframeDrawOrder(float Time, List<(int SlotIndex, int Offset)> Offsets);

    internal sealed class SpineAnimation(string name)
    {
        public string Name { get; } = name;
        public float Duration;
        public Dictionary<int, List<Keyframe1>> BoneRotate = new();
        public Dictionary<int, List<Keyframe2>> BoneTranslate = new();
        public Dictionary<int, List<Keyframe1>> BoneTranslateX = new();
        public Dictionary<int, List<Keyframe1>> BoneTranslateY = new();
        public Dictionary<int, List<Keyframe2>> BoneScale = new();
        public Dictionary<int, List<Keyframe1>> BoneScaleX = new();
        public Dictionary<int, List<Keyframe1>> BoneScaleY = new();
        public Dictionary<int, List<Keyframe2>> BoneShear = new();
        public Dictionary<int, List<KeyframeColor>> SlotColor = new();
        public Dictionary<int, List<KeyframeAttachment>> SlotAttachment = new();
        public Dictionary<(string Skin, int SlotIdx, string AttachName), List<KeyframeDeform>> Deforms = new();
        public List<KeyframeDrawOrder> DrawOrder = [];
    }

    // -------------------------------------------------------------------------
    // Spine JSON Parser (3.x and 4.x)
    // -------------------------------------------------------------------------

    private static class SpineJsonParser
    {
        public static SpineData Parse(byte[] bytes, ResourceLimits limits, CancellationToken ct)
        {
            int skip = bytes.AsSpan().StartsWith("\uFEFF"u8) ? 3 : 0;
            using var doc = JsonDocument.Parse(bytes.AsMemory(skip), new JsonDocumentOptions { MaxDepth = 32 });
            var root = doc.RootElement;
            Require(root.ValueKind == JsonValueKind.Object, "Invalid Spine JSON root.");

            var data = new SpineData();
            if (root.TryGetProperty("skeleton", out var skel) && skel.ValueKind == JsonValueKind.Object)
            {
                data.Version = Str(skel, "spine") ?? "4.0";
                data.X = Flt(skel, "x", 0f);
                data.Y = Flt(skel, "y", 0f);
                data.Width = Flt(skel, "width", 0f);
                data.Height = Flt(skel, "height", 0f);
            }

            var boneIdxByName = new Dictionary<string, int>(StringComparer.Ordinal);
            if (root.TryGetProperty("bones", out var bonesEl) && bonesEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var b in bonesEl.EnumerateArray())
                {
                    ct.ThrowIfCancellationRequested();
                    string name = Str(b, "name") ?? $"bone_{data.Bones.Count}";
                    string? parentName = Str(b, "parent");
                    int parentIdx = parentName is not null && boneIdxByName.TryGetValue(parentName, out int pi) ? pi : -1;
                    boneIdxByName[name] = data.Bones.Count;
                    data.Bones.Add(new SpineBone(
                        name,
                        parentIdx,
                        Flt(b, "length", 0f),
                        Flt(b, "x", 0f),
                        Flt(b, "y", 0f),
                        Flt(b, "rotation", 0f),
                        Flt(b, "scaleX", 1f),
                        Flt(b, "scaleY", 1f),
                        Flt(b, "shearX", 0f),
                        Flt(b, "shearY", 0f)));
                }
            }

            var slotIdxByName = new Dictionary<string, int>(StringComparer.Ordinal);
            if (root.TryGetProperty("slots", out var slotsEl) && slotsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var s in slotsEl.EnumerateArray())
                {
                    ct.ThrowIfCancellationRequested();
                    string name = Str(s, "name") ?? $"slot_{data.Slots.Count}";
                    string boneName = Str(s, "bone") ?? string.Empty;
                    int boneIdx = boneIdxByName.TryGetValue(boneName, out int bi) ? bi : 0;
                    uint rgba = ParseHexColor(Str(s, "color"), 0xFFFFFFFFu);
                    string? attachment = Str(s, "attachment");
                    string blend = Str(s, "blend") ?? "normal";
                    slotIdxByName[name] = data.Slots.Count;
                    data.Slots.Add(new SpineSlot(name, boneIdx, rgba, attachment, blend));
                }
            }

            // Skins: Spine 3.8+/4.x uses array [{name, attachments}], Spine 3.7- uses object {skinName: {slotName: {...}}}.
            if (root.TryGetProperty("skins", out var skinsEl))
            {
                if (skinsEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (var skinObj in skinsEl.EnumerateArray())
                    {
                        string skinName = Str(skinObj, "name") ?? "default";
                        if (skinObj.TryGetProperty("attachments", out var attMap) && attMap.ValueKind == JsonValueKind.Object)
                            data.Skins[skinName] = ParseSkinAttachments(attMap, slotIdxByName, ct);
                        else
                            data.Skins[skinName] = new Dictionary<(int, string), SpineAttachment>();
                    }
                }
                else if (skinsEl.ValueKind == JsonValueKind.Object)
                {
                    foreach (var prop in skinsEl.EnumerateObject())
                    {
                        if (prop.Value.ValueKind == JsonValueKind.Object)
                            data.Skins[prop.Name] = ParseSkinAttachments(prop.Value, slotIdxByName, ct);
                    }
                }
            }

            if (root.TryGetProperty("animations", out var animsEl) && animsEl.ValueKind == JsonValueKind.Object)
            {
                foreach (var animProp in animsEl.EnumerateObject())
                {
                    ct.ThrowIfCancellationRequested();
                    if (animProp.Value.ValueKind != JsonValueKind.Object) continue;
                    data.Animations.Add(ParseAnimation(animProp.Name, animProp.Value, boneIdxByName, slotIdxByName));
                }
            }

            return data;
        }

        private static Dictionary<(int SlotIdx, string Name), SpineAttachment> ParseSkinAttachments(
            JsonElement attMap,
            Dictionary<string, int> slotIdxByName,
            CancellationToken ct)
        {
            var dict = new Dictionary<(int, string), SpineAttachment>();
            foreach (var slotProp in attMap.EnumerateObject())
            {
                ct.ThrowIfCancellationRequested();
                if (!slotIdxByName.TryGetValue(slotProp.Name, out int slotIdx)) continue;
                if (slotProp.Value.ValueKind != JsonValueKind.Object) continue;

                foreach (var attProp in slotProp.Value.EnumerateObject())
                {
                    var obj = attProp.Value;
                    if (obj.ValueKind != JsonValueKind.Object) continue;
                    string type = Str(obj, "type") ?? "region";
                    string path = Str(obj, "path") ?? Str(obj, "name") ?? attProp.Name;
                    uint rgba = ParseHexColor(Str(obj, "color"), 0xFFFFFFFFu);

                    if (type == "region")
                    {
                        dict[(slotIdx, attProp.Name)] = new RegionAttachment(
                            attProp.Name, path,
                            Flt(obj, "x", 0f), Flt(obj, "y", 0f),
                            Flt(obj, "rotation", 0f),
                            Flt(obj, "scaleX", 1f), Flt(obj, "scaleY", 1f),
                            Flt(obj, "width", 0f), Flt(obj, "height", 0f),
                            rgba);
                    }
                    else if (type is "mesh" or "linkedmesh")
                    {
                        float[] uvs = FltArray(obj, "uvs");
                        int[] tris = IntArray(obj, "triangles");
                        float[] verts = FltArray(obj, "vertices");
                        bool weighted = verts.Length > uvs.Length;
                        if (uvs.Length >= 6 && tris.Length >= 3 && verts.Length >= 6)
                        {
                            dict[(slotIdx, attProp.Name)] = new MeshAttachment(
                                attProp.Name, path, uvs, tris, verts, weighted, rgba);
                        }
                    }
                    else if (type == "clipping")
                    {
                        int vertexCount = (int)Flt(obj, "vertexCount", 0f);
                        float[] verts = FltArray(obj, "vertices");
                        string endSlot = Str(obj, "end") ?? string.Empty;
                        bool weighted = vertexCount > 0 && verts.Length > vertexCount * 2;
                        if (verts.Length >= 6)
                            dict[(slotIdx, attProp.Name)] = new ClippingAttachment(attProp.Name, endSlot, verts, weighted);
                    }
                }
            }
            return dict;
        }

        private static SpineAnimation ParseAnimation(
            string name,
            JsonElement obj,
            Dictionary<string, int> boneIdxByName,
            Dictionary<string, int> slotIdxByName)
        {
            var anim = new SpineAnimation(name);
            float maxTime = 0f;

            void Touch(float t) { if (t > maxTime) maxTime = t; }

            if (obj.TryGetProperty("bones", out var bonesEl) && bonesEl.ValueKind == JsonValueKind.Object)
            {
                foreach (var boneProp in bonesEl.EnumerateObject())
                {
                    if (!boneIdxByName.TryGetValue(boneProp.Name, out int boneIdx)) continue;
                    var bObj = boneProp.Value;
                    if (bObj.ValueKind != JsonValueKind.Object) continue;

                    if (bObj.TryGetProperty("rotate", out var rotArr) && rotArr.ValueKind == JsonValueKind.Array)
                    {
                        var list = ParseKeyframe1List(rotArr, "value", "angle", 0f, Touch);
                        if (list.Count > 0) anim.BoneRotate[boneIdx] = list;
                    }
                    if (bObj.TryGetProperty("translate", out var trArr) && trArr.ValueKind == JsonValueKind.Array)
                    {
                        var list = ParseKeyframe2List(trArr, "x", "y", 0f, 0f, Touch);
                        if (list.Count > 0) anim.BoneTranslate[boneIdx] = list;
                    }
                    if (bObj.TryGetProperty("translatex", out var trxArr) && trxArr.ValueKind == JsonValueKind.Array)
                    {
                        var list = ParseKeyframe1List(trxArr, "value", "x", 0f, Touch);
                        if (list.Count > 0) anim.BoneTranslateX[boneIdx] = list;
                    }
                    if (bObj.TryGetProperty("translatey", out var tryArr) && tryArr.ValueKind == JsonValueKind.Array)
                    {
                        var list = ParseKeyframe1List(tryArr, "value", "y", 0f, Touch);
                        if (list.Count > 0) anim.BoneTranslateY[boneIdx] = list;
                    }
                    if (bObj.TryGetProperty("scale", out var scArr) && scArr.ValueKind == JsonValueKind.Array)
                    {
                        var list = ParseKeyframe2List(scArr, "x", "y", 1f, 1f, Touch);
                        if (list.Count > 0) anim.BoneScale[boneIdx] = list;
                    }
                    if (bObj.TryGetProperty("scalex", out var scxArr) && scxArr.ValueKind == JsonValueKind.Array)
                    {
                        var list = ParseKeyframe1List(scxArr, "value", "x", 1f, Touch);
                        if (list.Count > 0) anim.BoneScaleX[boneIdx] = list;
                    }
                    if (bObj.TryGetProperty("scaley", out var scyArr) && scyArr.ValueKind == JsonValueKind.Array)
                    {
                        var list = ParseKeyframe1List(scyArr, "value", "y", 1f, Touch);
                        if (list.Count > 0) anim.BoneScaleY[boneIdx] = list;
                    }
                    if (bObj.TryGetProperty("shear", out var shArr) && shArr.ValueKind == JsonValueKind.Array)
                    {
                        var list = ParseKeyframe2List(shArr, "x", "y", 0f, 0f, Touch);
                        if (list.Count > 0) anim.BoneShear[boneIdx] = list;
                    }
                }
            }

            if (obj.TryGetProperty("slots", out var slotsEl) && slotsEl.ValueKind == JsonValueKind.Object)
            {
                foreach (var slotProp in slotsEl.EnumerateObject())
                {
                    if (!slotIdxByName.TryGetValue(slotProp.Name, out int slotIdx)) continue;
                    var sObj = slotProp.Value;
                    if (sObj.ValueKind != JsonValueKind.Object) continue;

                    if (sObj.TryGetProperty("attachment", out var attArr) && attArr.ValueKind == JsonValueKind.Array)
                    {
                        var list = new List<KeyframeAttachment>();
                        foreach (var kf in attArr.EnumerateArray())
                        {
                            float t = Flt(kf, "time", 0f);
                            Touch(t);
                            list.Add(new KeyframeAttachment(t, Str(kf, "name")));
                        }
                        if (list.Count > 0) anim.SlotAttachment[slotIdx] = list;
                    }

                    JsonElement colorArr = default;
                    if ((sObj.TryGetProperty("rgba", out colorArr) || sObj.TryGetProperty("color", out colorArr)) &&
                        colorArr.ValueKind == JsonValueKind.Array)
                    {
                        var list = new List<KeyframeColor>();
                        foreach (var kf in colorArr.EnumerateArray())
                        {
                            float t = Flt(kf, "time", 0f);
                            Touch(t);
                            uint col = ParseHexColor(Str(kf, "color"), 0xFFFFFFFFu);
                            bool stepped = IsStepped(kf);
                            list.Add(new KeyframeColor(t, col, stepped));
                        }
                        if (list.Count > 0) anim.SlotColor[slotIdx] = list;
                    }
                }
            }

            if (obj.TryGetProperty("deform", out var deformEl) && deformEl.ValueKind == JsonValueKind.Object)
            {
                foreach (var skinProp in deformEl.EnumerateObject())
                {
                    if (skinProp.Value.ValueKind != JsonValueKind.Object) continue;
                    foreach (var slotProp in skinProp.Value.EnumerateObject())
                    {
                        if (!slotIdxByName.TryGetValue(slotProp.Name, out int slotIdx)) continue;
                        if (slotProp.Value.ValueKind != JsonValueKind.Object) continue;
                        foreach (var attProp in slotProp.Value.EnumerateObject())
                        {
                            if (attProp.Value.ValueKind != JsonValueKind.Array) continue;
                            var list = new List<KeyframeDeform>();
                            foreach (var kf in attProp.Value.EnumerateArray())
                            {
                                float t = Flt(kf, "time", 0f);
                                Touch(t);
                                int offset = (int)Flt(kf, "offset", 0f);
                                float[] verts = FltArray(kf, "vertices");
                                list.Add(new KeyframeDeform(t, offset, verts, IsStepped(kf)));
                            }
                            if (list.Count > 0) anim.Deforms[(skinProp.Name, slotIdx, attProp.Name)] = list;
                        }
                    }
                }
            }

            if (obj.TryGetProperty("drawOrder", out var doArr) && doArr.ValueKind == JsonValueKind.Array)
            {
                foreach (var kf in doArr.EnumerateArray())
                {
                    float t = Flt(kf, "time", 0f);
                    Touch(t);
                    var offsets = new List<(int, int)>();
                    if (kf.TryGetProperty("offsets", out var offArr) && offArr.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var item in offArr.EnumerateArray())
                        {
                            string sName = Str(item, "slot") ?? string.Empty;
                            if (slotIdxByName.TryGetValue(sName, out int sIdx))
                                offsets.Add((sIdx, (int)Flt(item, "offset", 0f)));
                        }
                    }
                    anim.DrawOrder.Add(new KeyframeDrawOrder(t, offsets));
                }
            }

            anim.Duration = maxTime;
            return anim;
        }

        private static List<Keyframe1> ParseKeyframe1List(JsonElement arr, string key1, string key2, float def, Action<float> touch)
        {
            var list = new List<Keyframe1>();
            foreach (var kf in arr.EnumerateArray())
            {
                float t = Flt(kf, "time", 0f);
                touch(t);
                float v = kf.TryGetProperty(key1, out var el1) && el1.TryGetSingle(out float v1)
                    ? v1
                    : (kf.TryGetProperty(key2, out var el2) && el2.TryGetSingle(out float v2) ? v2 : def);
                bool stepped = IsStepped(kf);
                bool hasBezier = TryGetBezier(kf, out float cx1, out float cy1, out float cx2, out float cy2);
                list.Add(new Keyframe1(t, v, stepped, cx1, cy1, cx2, cy2, hasBezier));
            }
            return list;
        }

        private static List<Keyframe2> ParseKeyframe2List(JsonElement arr, string k1, string k2, float d1, float d2, Action<float> touch)
        {
            var list = new List<Keyframe2>();
            foreach (var kf in arr.EnumerateArray())
            {
                float t = Flt(kf, "time", 0f);
                touch(t);
                bool hasBezier = TryGetBezier(kf, out float cx1, out float cy1, out float cx2, out float cy2);
                list.Add(new Keyframe2(t, Flt(kf, k1, d1), Flt(kf, k2, d2), IsStepped(kf), cx1, cy1, cx2, cy2, hasBezier));
            }
            return list;
        }

        private static bool IsStepped(JsonElement kf) =>
            kf.TryGetProperty("curve", out var c) && c.ValueKind == JsonValueKind.String &&
            c.GetString()!.Equals("stepped", StringComparison.OrdinalIgnoreCase);

        private static bool TryGetBezier(JsonElement kf, out float cx1, out float cy1, out float cx2, out float cy2)
        {
            cx1 = cy1 = cx2 = cy2 = 0f;
            if (!kf.TryGetProperty("curve", out var c) || c.ValueKind != JsonValueKind.Array || c.GetArrayLength() < 4)
                return false;
            var e = c.EnumerateArray();
            if (!e.MoveNext() || !e.Current.TryGetSingle(out cx1)) return false;
            if (!e.MoveNext() || !e.Current.TryGetSingle(out cy1)) return false;
            if (!e.MoveNext() || !e.Current.TryGetSingle(out cx2)) return false;
            if (!e.MoveNext() || !e.Current.TryGetSingle(out cy2)) return false;
            return true;
        }

        private static string? Str(JsonElement obj, string key) =>
            obj.TryGetProperty(key, out var el) && el.ValueKind == JsonValueKind.String ? el.GetString() : null;

        private static float Flt(JsonElement obj, string key, float fallback) =>
            obj.TryGetProperty(key, out var el) && el.TryGetSingle(out float v) ? v : fallback;

        private static float[] FltArray(JsonElement obj, string key)
        {
            if (!obj.TryGetProperty(key, out var el) || el.ValueKind != JsonValueKind.Array) return [];
            var arr = new float[el.GetArrayLength()];
            int i = 0;
            foreach (var item in el.EnumerateArray())
                arr[i++] = item.TryGetSingle(out float v) ? v : 0f;
            return arr;
        }

        private static int[] IntArray(JsonElement obj, string key)
        {
            if (!obj.TryGetProperty(key, out var el) || el.ValueKind != JsonValueKind.Array) return [];
            var arr = new int[el.GetArrayLength()];
            int i = 0;
            foreach (var item in el.EnumerateArray())
                arr[i++] = item.TryGetInt32(out int v) ? v : 0;
            return arr;
        }

        private static uint ParseHexColor(string? hex, uint fallback)
        {
            if (string.IsNullOrWhiteSpace(hex)) return fallback;
            string s = hex.Trim();
            if (s.Length == 6) s += "FF";
            return s.Length == 8 && uint.TryParse(s, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint val)
                ? val
                : fallback;
        }
    }

    // -------------------------------------------------------------------------
    // Spine Binary (.skel) Parser (3.8 & 4.0/4.1)
    // -------------------------------------------------------------------------

    private static class SpineBinaryParser
    {
        public static SpineData Parse(byte[] bytes, ResourceLimits limits, CancellationToken ct)
        {
            var r = new BigEndianReader(bytes);
            var data = new SpineData();

            bool isV4 = TryPeekSpine4Header(bytes, out _);
            if (isV4)
            {
                _ = r.ReadI64(); // 64-bit hash
                data.Version = r.ReadString() ?? "4.0";
            }
            else
            {
                _ = r.ReadString(); // hash string
                data.Version = r.ReadString() ?? "3.8";
            }

            data.X = r.ReadFloat();
            data.Y = r.ReadFloat();
            data.Width = r.ReadFloat();
            data.Height = r.ReadFloat();
            if (data.Version.StartsWith("4.2", StringComparison.Ordinal))
                _ = r.ReadFloat(); // referenceScale

            bool nonessential = r.ReadBool();
            if (nonessential)
            {
                _ = r.ReadFloat(); // fps
                _ = r.ReadString(); // imagesPath
                _ = r.ReadString(); // audioPath
            }

            // Shared string table (Spine 3.8+ & 4.x)
            int strCount = r.ReadVarInt();
            Size(strCount, limits.MaxEntryCount * 4L);
            string[] strings = new string[strCount];
            for (int i = 0; i < strCount; i++)
                strings[i] = r.ReadString() ?? string.Empty;

            // Bones
            int boneCount = r.ReadVarInt();
            Size(boneCount, limits.MaxEntryCount);
            for (int i = 0; i < boneCount; i++)
            {
                ct.ThrowIfCancellationRequested();
                string name = r.ReadString() ?? $"bone_{i}";
                int parent = i == 0 ? -1 : r.ReadVarInt();
                float rotation = r.ReadFloat();
                float x = r.ReadFloat();
                float y = r.ReadFloat();
                float sx = r.ReadFloat();
                float sy = r.ReadFloat();
                float shx = r.ReadFloat();
                float shy = r.ReadFloat();
                float length = r.ReadFloat();
                _ = r.ReadVarInt(); // transformMode (or inherit)
                _ = r.ReadBool();   // skinRequired
                if (nonessential) _ = r.ReadU32(); // color
                data.Bones.Add(new SpineBone(name, parent, length, x, y, rotation, sx, sy, shx, shy));
            }

            // Slots
            int slotCount = r.ReadVarInt();
            Size(slotCount, limits.MaxEntryCount);
            for (int i = 0; i < slotCount; i++)
            {
                ct.ThrowIfCancellationRequested();
                string name = r.ReadString() ?? $"slot_{i}";
                int boneIdx = r.ReadVarInt();
                uint rgba = r.ReadU32();
                _ = r.ReadU32(); // dark color
                string? attachment = r.ReadStringRef(strings);
                int blendVal = r.ReadVarInt();
                string blend = blendVal switch { 1 => "additive", 2 => "multiply", 3 => "screen", _ => "normal" };
                data.Slots.Add(new SpineSlot(name, boneIdx, rgba, attachment, blend));
            }

            // Skip IK / Transform / Path / Physics constraints cleanly (setup pose & animations remain valid).
            SkipConstraints(r, data.Version, strings, nonessential);

            // Default skin + named skins
            data.Skins["default"] = ReadSkin(r, data, strings, defaultSkin: true, nonessential, limits, ct);
            int skinCount = r.ReadVarInt();
            Require(skinCount >= 0 && skinCount <= r.Remaining, "Spine binary skin count exceeds remaining stream.");
            Size(skinCount, limits.MaxEntryCount);
            for (int i = 0; i < skinCount; i++)
            {
                ct.ThrowIfCancellationRequested();
                string skinName = r.ReadStringRef(strings) ?? $"skin_{i}";
                data.Skins[skinName] = ReadSkin(r, data, strings, defaultSkin: false, nonessential, limits, ct);
            }

            // Events
            if (r.Remaining > 0)
            {
                int eventCount = r.ReadVarInt();
                Require(eventCount >= 0 && eventCount <= r.Remaining, "Spine binary event count exceeds remaining stream.");
                Size(eventCount, limits.MaxEntryCount);
                for (int i = 0; i < eventCount; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    _ = r.ReadStringRef(strings);
                    _ = r.ReadVarInt();
                    _ = r.ReadFloat();
                    _ = r.ReadString();
                    string? audioPath = r.ReadString();
                    if (!string.IsNullOrEmpty(audioPath))
                    {
                        _ = r.ReadFloat();
                        _ = r.ReadFloat();
                    }
                }
            }

            // Animations (Spine 4.0 / 4.1 binary timelines)
            if (r.Remaining > 0)
            {
                int animCount = r.ReadVarInt();
                Require(animCount >= 0 && animCount <= r.Remaining, "Spine binary animation count exceeds remaining stream.");
                Size(animCount, limits.MaxEntryCount);
                if (animCount > 0 && !data.Version.StartsWith("4.", StringComparison.Ordinal))
                {
                    throw new FormatFailure(
                        DiagnosticCode.UnsupportedVariant,
                        $"Spine 二进制版本 {data.Version} 的动画时间轴解析仅支持 4.x；请使用 4.x .skel 或 JSON 格式。");
                }
                for (int i = 0; i < animCount; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    string animName = r.ReadString() ?? $"anim_{i}";
                    var anim = ReadAnimationV4(r, animName, data, strings, limits, ct);
                    data.Animations.Add(anim);
                }
            }

            return data;
        }

        private static SpineAnimation ReadAnimationV4(
            BigEndianReader r,
            string animName,
            SpineData data,
            string[] strings,
            ResourceLimits limits,
            CancellationToken ct)
        {
            var anim = new SpineAnimation(animName);
            float maxTime = 0f;
            void Touch(float t) { if (t > maxTime) maxTime = t; }

            _ = r.ReadVarInt(); // numTimelines

            int slotCount = r.ReadVarInt();
            Require(slotCount >= 0 && slotCount <= r.Remaining, "Spine binary slot timeline count exceeds stream.");
            Size(slotCount, limits.MaxEntryCount);
            for (int i = 0; i < slotCount; i++)
            {
                ct.ThrowIfCancellationRequested();
                int slotIdx = r.ReadVarInt();
                int tlCount = r.ReadVarInt();
                Require(tlCount >= 0 && tlCount <= r.Remaining);
                for (int tl = 0; tl < tlCount; tl++)
                {
                    byte tlType = r.ReadByte();
                    int frameCount = r.ReadVarInt();
                    Require(frameCount >= 0 && frameCount <= r.Remaining);
                    Size(frameCount, limits.MaxEntryCount);
                    if (tlType == 0)
                    {
                        var list = new List<KeyframeAttachment>(frameCount);
                        for (int f = 0; f < frameCount; f++)
                        {
                            float t = r.ReadFloat(); Touch(t);
                            string? att = r.ReadStringRef(strings);
                            list.Add(new KeyframeAttachment(t, att));
                        }
                        anim.SlotAttachment[slotIdx] = list;
                    }
                    else if (tlType is 1 or 2 or 3 or 4)
                    {
                        int bezierCount = r.ReadVarInt();
                        Require(bezierCount >= 0 && bezierCount <= r.Remaining);
                        var list = new List<KeyframeColor>(frameCount);
                        for (int f = 0; f < frameCount; f++)
                        {
                            float t = r.ReadFloat(); Touch(t);
                            uint rgba = tlType is 1 or 3
                                ? r.ReadU32()
                                : (((uint)r.ReadByte() << 24) | ((uint)r.ReadByte() << 16) | ((uint)r.ReadByte() << 8) | 0xFFu);
                            if (tlType is 3 or 4) { _ = r.ReadByte(); _ = r.ReadByte(); _ = r.ReadByte(); }
                            bool stepped = false;
                            if (f < frameCount - 1)
                            {
                                byte curveType = r.ReadByte();
                                if (curveType == 1) stepped = true;
                                else if (curveType == 2)
                                {
                                    int channels = tlType switch { 1 => 4, 2 => 3, 3 => 7, _ => 6 };
                                    for (int c = 0; c < channels * 4; c++) _ = r.ReadFloat();
                                }
                            }
                            list.Add(new KeyframeColor(t, rgba, stepped));
                        }
                        anim.SlotColor[slotIdx] = list;
                    }
                    else if (tlType == 5)
                    {
                        _ = r.ReadVarInt();
                        for (int f = 0; f < frameCount; f++)
                        {
                            _ = r.ReadFloat(); _ = r.ReadByte();
                            if (f < frameCount - 1) SkipCurve(r, 1);
                        }
                    }
                    else
                    {
                        throw new FormatFailure(DiagnosticCode.UnsupportedVariant, $"Unsupported Spine 4.x slot timeline type {tlType}.");
                    }
                }
            }

            int boneCount = r.ReadVarInt();
            Require(boneCount >= 0 && boneCount <= r.Remaining, "Spine binary bone timeline count exceeds stream.");
            Size(boneCount, limits.MaxEntryCount);
            for (int i = 0; i < boneCount; i++)
            {
                ct.ThrowIfCancellationRequested();
                int boneIdx = r.ReadVarInt();
                int tlCount = r.ReadVarInt();
                Require(tlCount >= 0 && tlCount <= r.Remaining);
                for (int tl = 0; tl < tlCount; tl++)
                {
                    byte tlType = r.ReadByte();
                    int frameCount = r.ReadVarInt();
                    _ = r.ReadVarInt(); // bezierCount
                    Require(frameCount >= 0 && frameCount <= r.Remaining);
                    Size(frameCount, limits.MaxEntryCount);
                    switch (tlType)
                    {
                        case 0: anim.BoneRotate[boneIdx] = ReadBinaryCurve1(r, frameCount, Touch); break;
                        case 1: anim.BoneTranslate[boneIdx] = ReadBinaryCurve2(r, frameCount, Touch); break;
                        case 2: anim.BoneTranslateX[boneIdx] = ReadBinaryCurve1(r, frameCount, Touch); break;
                        case 3: anim.BoneTranslateY[boneIdx] = ReadBinaryCurve1(r, frameCount, Touch); break;
                        case 4: anim.BoneScale[boneIdx] = ReadBinaryCurve2(r, frameCount, Touch); break;
                        case 5: anim.BoneScaleX[boneIdx] = ReadBinaryCurve1(r, frameCount, Touch); break;
                        case 6: anim.BoneScaleY[boneIdx] = ReadBinaryCurve1(r, frameCount, Touch); break;
                        case 7: anim.BoneShear[boneIdx] = ReadBinaryCurve2(r, frameCount, Touch); break;
                        case 8:
                        case 9: _ = ReadBinaryCurve1(r, frameCount, Touch); break;
                        default:
                            throw new FormatFailure(DiagnosticCode.UnsupportedVariant, $"Unsupported Spine 4.x bone timeline type {tlType}.");
                    }
                }
            }

            int ikCount = r.ReadVarInt();
            if (ikCount != 0) throw new FormatFailure(DiagnosticCode.UnsupportedVariant, "Spine binary IK animation timelines are not yet supported.");
            int trCount = r.ReadVarInt();
            if (trCount != 0) throw new FormatFailure(DiagnosticCode.UnsupportedVariant, "Spine binary Transform constraint animation timelines are not yet supported.");
            int pathCount = r.ReadVarInt();
            if (pathCount != 0) throw new FormatFailure(DiagnosticCode.UnsupportedVariant, "Spine binary Path constraint animation timelines are not yet supported.");

            int deformSkinCount = r.ReadVarInt();
            Require(deformSkinCount >= 0 && deformSkinCount <= r.Remaining);
            for (int s = 0; s < deformSkinCount; s++)
            {
                int skinIdx = r.ReadVarInt();
                string skinName = skinIdx == 0 ? "default" : (skinIdx < data.Skins.Count ? data.Skins.Keys.ElementAt(skinIdx) : "default");
                int dsCount = r.ReadVarInt();
                Require(dsCount >= 0 && dsCount <= r.Remaining);
                for (int sl = 0; sl < dsCount; sl++)
                {
                    int slotIdx = r.ReadVarInt();
                    int attCount = r.ReadVarInt();
                    Require(attCount >= 0 && attCount <= r.Remaining);
                    for (int a = 0; a < attCount; a++)
                    {
                        string attName = r.ReadStringRef(strings) ?? string.Empty;
                        int frameCount = r.ReadVarInt();
                        _ = r.ReadVarInt();
                        Require(frameCount >= 0 && frameCount <= r.Remaining);
                        var list = new List<KeyframeDeform>(frameCount);
                        for (int f = 0; f < frameCount; f++)
                        {
                            float t = r.ReadFloat(); Touch(t);
                            int end = r.ReadVarInt();
                            int start = 0;
                            float[] verts = [];
                            if (end > 0)
                            {
                                start = r.ReadVarInt();
                                Require(end <= r.Remaining / 4 && end <= limits.MaxEntryCount * 8);
                                verts = ReadFloatArray(r, end, limits, ct);
                            }
                            bool stepped = false;
                            if (f < frameCount - 1) stepped = SkipCurve(r, 1);
                            list.Add(new KeyframeDeform(t, start, verts, stepped));
                        }
                        anim.Deforms[(skinName, slotIdx, attName)] = list;
                    }
                }
            }

            int drawOrderCount = r.ReadVarInt();
            Require(drawOrderCount >= 0 && drawOrderCount <= r.Remaining);
            for (int i = 0; i < drawOrderCount; i++)
            {
                float t = r.ReadFloat(); Touch(t);
                int offCount = r.ReadVarInt();
                Require(offCount >= 0 && offCount <= r.Remaining);
                var offsets = new List<(int, int)>(offCount);
                for (int o = 0; o < offCount; o++)
                    offsets.Add((r.ReadVarInt(), r.ReadVarInt()));
                anim.DrawOrder.Add(new KeyframeDrawOrder(t, offsets));
            }

            int evCount = r.ReadVarInt();
            Require(evCount >= 0 && evCount <= r.Remaining);
            for (int i = 0; i < evCount; i++)
            {
                float t = r.ReadFloat(); Touch(t);
                _ = r.ReadVarInt();
                _ = r.ReadVarInt();
                _ = r.ReadFloat();
                if (r.ReadBool()) _ = r.ReadString();
            }

            anim.Duration = maxTime;
            return anim;
        }

        private static bool SkipCurve(BigEndianReader r, int channels)
        {
            byte curveType = r.ReadByte();
            if (curveType == 1) return true;
            if (curveType == 2)
            {
                for (int i = 0; i < channels * 4; i++) _ = r.ReadFloat();
            }
            return false;
        }

        private static List<Keyframe1> ReadBinaryCurve1(BigEndianReader r, int frameCount, Action<float> touch)
        {
            var list = new List<Keyframe1>(frameCount);
            for (int f = 0; f < frameCount; f++)
            {
                float t = r.ReadFloat(); touch(t);
                float v = r.ReadFloat();
                bool stepped = false, hasBezier = false;
                float cx1 = 0f, cy1 = 0f, cx2 = 0f, cy2 = 0f;
                if (f < frameCount - 1)
                {
                    byte curveType = r.ReadByte();
                    if (curveType == 1) stepped = true;
                    else if (curveType == 2)
                    {
                        hasBezier = true;
                        cx1 = r.ReadFloat(); cy1 = r.ReadFloat(); cx2 = r.ReadFloat(); cy2 = r.ReadFloat();
                    }
                }
                list.Add(new Keyframe1(t, v, stepped, cx1, cy1, cx2, cy2, hasBezier));
            }
            return list;
        }

        private static List<Keyframe2> ReadBinaryCurve2(BigEndianReader r, int frameCount, Action<float> touch)
        {
            var list = new List<Keyframe2>(frameCount);
            for (int f = 0; f < frameCount; f++)
            {
                float t = r.ReadFloat(); touch(t);
                float v1 = r.ReadFloat();
                float v2 = r.ReadFloat();
                bool stepped = false, hasBezier = false;
                float cx1 = 0f, cy1 = 0f, cx2 = 0f, cy2 = 0f;
                if (f < frameCount - 1)
                {
                    byte curveType = r.ReadByte();
                    if (curveType == 1) stepped = true;
                    else if (curveType == 2)
                    {
                        hasBezier = true;
                        cx1 = r.ReadFloat(); cy1 = r.ReadFloat(); cx2 = r.ReadFloat(); cy2 = r.ReadFloat();
                        _ = r.ReadFloat(); _ = r.ReadFloat(); _ = r.ReadFloat(); _ = r.ReadFloat();
                    }
                }
                list.Add(new Keyframe2(t, v1, v2, stepped, cx1, cy1, cx2, cy2, hasBezier));
            }
            return list;
        }

        private static void SkipConstraints(BigEndianReader r, string version, string[] strings, bool nonessential)
        {
            bool v4 = version.StartsWith("4.", StringComparison.Ordinal);
            int ikCount = r.ReadVarInt();
            for (int i = 0; i < ikCount; i++)
            {
                _ = r.ReadString();
                _ = r.ReadVarInt(); // order
                _ = r.ReadBool();   // skin
                int bc = r.ReadVarInt();
                for (int b = 0; b < bc; b++) _ = r.ReadVarInt();
                _ = r.ReadVarInt(); // target
                _ = r.ReadFloat();  // mix
                _ = r.ReadFloat();  // softness
                _ = r.ReadByte();   // bendDirection
                _ = r.ReadBool();   // compress
                _ = r.ReadBool();   // stretch
                _ = r.ReadBool();   // uniform
            }

            int trCount = r.ReadVarInt();
            for (int i = 0; i < trCount; i++)
            {
                _ = r.ReadString();
                _ = r.ReadVarInt();
                _ = r.ReadBool();
                int bc = r.ReadVarInt();
                for (int b = 0; b < bc; b++) _ = r.ReadVarInt();
                _ = r.ReadVarInt(); // target
                _ = r.ReadBool();   // local
                _ = r.ReadBool();   // relative
                _ = r.ReadFloat(); _ = r.ReadFloat(); _ = r.ReadFloat();
                _ = r.ReadFloat(); _ = r.ReadFloat(); _ = r.ReadFloat();
                _ = r.ReadFloat(); _ = r.ReadFloat(); _ = r.ReadFloat(); _ = r.ReadFloat();
                if (v4) { _ = r.ReadFloat(); _ = r.ReadFloat(); }
            }

            int pathCount = r.ReadVarInt();
            for (int i = 0; i < pathCount; i++)
            {
                _ = r.ReadString();
                _ = r.ReadVarInt();
                _ = r.ReadBool();
                int bc = r.ReadVarInt();
                for (int b = 0; b < bc; b++) _ = r.ReadVarInt();
                _ = r.ReadVarInt(); // target slot
                _ = r.ReadVarInt(); _ = r.ReadVarInt(); _ = r.ReadVarInt();
                _ = r.ReadFloat(); _ = r.ReadFloat(); _ = r.ReadFloat();
                _ = r.ReadFloat(); _ = r.ReadFloat();
                if (v4) _ = r.ReadFloat();
            }
        }

        private static Dictionary<(int, string), SpineAttachment> ReadSkin(
            BigEndianReader r,
            SpineData data,
            string[] strings,
            bool defaultSkin,
            bool nonessential,
            ResourceLimits limits,
            CancellationToken ct)
        {
            var dict = new Dictionary<(int, string), SpineAttachment>();
            int slotCount;
            if (defaultSkin)
            {
                slotCount = r.ReadVarInt();
            }
            else
            {
                int boneCnt = r.ReadVarInt(); Require(boneCnt >= 0 && boneCnt <= r.Remaining); for (int i = 0; i < boneCnt; i++) _ = r.ReadVarInt();
                int ikCnt = r.ReadVarInt(); Require(ikCnt >= 0 && ikCnt <= r.Remaining); for (int i = 0; i < ikCnt; i++) _ = r.ReadVarInt();
                int trCnt = r.ReadVarInt(); Require(trCnt >= 0 && trCnt <= r.Remaining); for (int i = 0; i < trCnt; i++) _ = r.ReadVarInt();
                int pathCnt = r.ReadVarInt(); Require(pathCnt >= 0 && pathCnt <= r.Remaining); for (int i = 0; i < pathCnt; i++) _ = r.ReadVarInt();
                slotCount = r.ReadVarInt();
            }

            Require(slotCount >= 0 && slotCount <= r.Remaining, "Spine binary skin slot count exceeds stream.");
            Size(slotCount, limits.MaxEntryCount);

            for (int s = 0; s < slotCount; s++)
            {
                ct.ThrowIfCancellationRequested();
                int slotIdx = r.ReadVarInt();
                int attCount = r.ReadVarInt();
                Require(attCount >= 0 && attCount <= r.Remaining, "Spine binary attachment count exceeds stream.");
                Size(attCount, limits.MaxEntryCount);
                for (int a = 0; a < attCount; a++)
                {
                    ct.ThrowIfCancellationRequested();
                    string keyName = r.ReadStringRef(strings) ?? $"att_{a}";
                    string name = r.ReadStringRef(strings) ?? keyName;
                    byte type = r.ReadByte();
                    switch (type)
                    {
                        case 0:
                        {
                            string path = r.ReadStringRef(strings) ?? name;
                            float rot = r.ReadFloat(), x = r.ReadFloat(), y = r.ReadFloat();
                            float sx = r.ReadFloat(), sy = r.ReadFloat(), w = r.ReadFloat(), h = r.ReadFloat();
                            uint rgba = r.ReadU32();
                            dict[(slotIdx, keyName)] = new RegionAttachment(name, path, x, y, rot, sx, sy, w, h, rgba);
                            break;
                        }
                        case 2:
                        {
                            string path = r.ReadStringRef(strings) ?? name;
                            uint rgba = r.ReadU32();
                            int vc = r.ReadVarInt();
                            Require(vc >= 0 && checked((long)vc * 8L) <= r.Remaining, "Spine mesh vertex count exceeds remaining stream.");
                            Size(vc, limits.MaxEntryCount * 4L);
                            float[] uvs = ReadFloatArray(r, checked(vc * 2), limits, ct);
                            int triLen = r.ReadVarInt();
                            Require(triLen >= 0 && checked((long)triLen * 2L) <= r.Remaining, "Spine mesh triangle count exceeds remaining stream.");
                            Size(triLen, limits.MaxEntryCount * 8L);
                            int[] tris = new int[triLen];
                            for (int t = 0; t < triLen; t++)
                            {
                                if ((t & 1023) == 0) ct.ThrowIfCancellationRequested();
                                tris[t] = r.ReadU16();
                            }
                            var (verts, weighted) = ReadVertices(r, vc, limits, ct);
                            _ = r.ReadVarInt();
                            if (nonessential)
                            {
                                int edgeCnt = r.ReadVarInt();
                                Require(edgeCnt >= 0 && checked((long)edgeCnt * 2L) <= r.Remaining);
                                for (int e = 0; e < edgeCnt; e++) _ = r.ReadU16();
                                _ = r.ReadFloat(); _ = r.ReadFloat();
                            }
                            dict[(slotIdx, keyName)] = new MeshAttachment(name, path, uvs, tris, verts, weighted, rgba);
                            break;
                        }
                        case 6:
                        {
                            int endSlotIdx = r.ReadVarInt();
                            int vc = r.ReadVarInt();
                            Require(vc >= 0 && vc <= limits.MaxEntryCount * 4);
                            var (verts, weighted) = ReadVertices(r, vc, limits, ct);
                            if (nonessential) _ = r.ReadU32();
                            string endSlotName = (uint)endSlotIdx < (uint)data.Slots.Count ? data.Slots[endSlotIdx].Name : string.Empty;
                            dict[(slotIdx, keyName)] = new ClippingAttachment(name, endSlotName, verts, weighted);
                            break;
                        }
                        default:
                            throw new FormatFailure(
                                DiagnosticCode.UnsupportedVariant,
                                $"Unsupported Spine binary attachment type {type} on slot {slotIdx} ('{keyName}').");
                    }
                }
            }
            return dict;
        }

        private static float[] ReadFloatArray(BigEndianReader r, int count, ResourceLimits limits, CancellationToken ct)
        {
            Require(count >= 0 && checked((long)count * 4L) <= r.Remaining, "Spine float array exceeds remaining stream.");
            Size(count, limits.MaxEntryCount * 16L);
            var arr = new float[count];
            for (int i = 0; i < count; i++)
            {
                if ((i & 1023) == 0) ct.ThrowIfCancellationRequested();
                arr[i] = r.ReadFloat();
            }
            return arr;
        }

        private static (float[] Vertices, bool Weighted) ReadVertices(BigEndianReader r, int vertexCount, ResourceLimits limits, CancellationToken ct)
        {
            bool weighted = r.ReadBool();
            if (!weighted)
                return (ReadFloatArray(r, checked(vertexCount * 2), limits, ct), false);

            Require(vertexCount >= 0 && vertexCount <= r.Remaining, "Spine weighted vertex count exceeds remaining stream.");
            var list = new List<float>(Math.Min(vertexCount * 8, 4096));
            long maxFloats = Math.Max(65536L, (long)limits.MaxEntryCount * 16L);
            for (int i = 0; i < vertexCount; i++)
            {
                if ((i & 255) == 0) ct.ThrowIfCancellationRequested();
                int boneCount = r.ReadVarInt();
                Require(boneCount >= 0 && checked((long)boneCount * 13L) <= r.Remaining, "Spine weighted bone count exceeds remaining stream.");
                list.Add(boneCount);
                for (int b = 0; b < boneCount; b++)
                {
                    list.Add(r.ReadVarInt());
                    list.Add(r.ReadFloat());
                    list.Add(r.ReadFloat());
                    list.Add(r.ReadFloat());
                }
                Size(list.Count, maxFloats);
            }
            return (list.ToArray(), true);
        }

        private sealed class BigEndianReader(byte[] data)
        {
            private int _pos;
            public int Remaining => data.Length - _pos;

            public byte ReadByte()
            {
                Require(_pos < data.Length, "Truncated Spine binary stream.");
                return data[_pos++];
            }

            public bool ReadBool() => ReadByte() != 0;

            public ushort ReadU16()
            {
                Require(_pos + 2 <= data.Length, "Truncated Spine binary stream.");
                ushort v = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(_pos, 2));
                _pos += 2;
                return v;
            }

            public uint ReadU32()
            {
                Require(_pos + 4 <= data.Length, "Truncated Spine binary stream.");
                uint v = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(_pos, 4));
                _pos += 4;
                return v;
            }

            public long ReadI64()
            {
                Require(_pos + 8 <= data.Length, "Truncated Spine binary stream.");
                long v = BinaryPrimitives.ReadInt64BigEndian(data.AsSpan(_pos, 8));
                _pos += 8;
                return v;
            }

            public float ReadFloat() => BitConverter.Int32BitsToSingle(unchecked((int)ReadU32()));

            public int ReadVarInt()
            {
                uint result = 0;
                int shift = 0;
                while (true)
                {
                    byte b = ReadByte();
                    if (shift == 28)
                        Require((b & 0xF8) == 0, "Overflowing Spine varint.");
                    result |= (uint)(b & 0x7F) << shift;
                    if ((b & 0x80) == 0) return checked((int)result);
                    shift += 7;
                    Require(shift <= 28, "Invalid Spine varint.");
                }
            }

            public string? ReadString()
            {
                int byteLen = ReadVarInt();
                if (byteLen == 0) return null;
                int strLen = byteLen - 1;
                if (strLen == 0) return string.Empty;
                Require(_pos + strLen <= data.Length, "Truncated Spine string.");
                string s = Encoding.UTF8.GetString(data, _pos, strLen);
                _pos += strLen;
                return s;
            }

            public string? ReadStringRef(string[] strings)
            {
                int idx = ReadVarInt();
                if (idx == 0) return null;
                idx--;
                Require((uint)idx < (uint)strings.Length, "Spine string ref out of bounds.");
                return strings[idx];
            }
        }
    }

    // -------------------------------------------------------------------------
    // Spine Interactive Skeletal Rendering Session
    // -------------------------------------------------------------------------

    private sealed class SpineSession : ISkeletonAnimationSession
    {
        private readonly SpineSkeletonRenderer _provider;
        private readonly SpineData _data;
        private readonly Dictionary<string, SpineAtlasRegion> _regions;
        private readonly Dictionary<string, SKBitmap> _pages;
        private readonly Dictionary<string, SpineAnimation> _animByName;
        private readonly ResourceLimits _limits;
        private int _disposed;

        public string EngineFamily => _provider.EngineFamily;
        public string FormatId => _provider.FormatId;
        public string DisplayName { get; }
        public int DefaultWidth { get; }
        public int DefaultHeight { get; }
        public IReadOnlyList<AnimationClipInfo> Animations { get; }
        public IReadOnlyList<string> SkinsOrExpressions { get; }
        public IReadOnlyDictionary<string, string> Metadata { get; }

        public SpineSession(
            SpineSkeletonRenderer provider,
            string displayName,
            SpineData data,
            Dictionary<string, SpineAtlasRegion> regions,
            Dictionary<string, SKBitmap> pages,
            ResourceLimits limits)
        {
            _provider = provider;
            DisplayName = displayName;
            _data = data;
            _regions = regions;
            _pages = pages;
            _limits = limits;

            _animByName = new Dictionary<string, SpineAnimation>(StringComparer.OrdinalIgnoreCase);
            var anims = new List<AnimationClipInfo>(data.Animations.Count + 1);
            foreach (var a in data.Animations)
            {
                if (_animByName.TryAdd(a.Name, a))
                    anims.Add(new AnimationClipInfo(a.Name, a.Duration, 30f));
            }
            if (anims.Count == 0)
                anims.Add(new AnimationClipInfo("默认姿势 (Setup Pose)", 0f, 30f));
            Animations = anims;

            var skins = data.Skins.Keys.ToList();
            if (skins.Count == 0) skins.Add("default");
            SkinsOrExpressions = skins;

            int maxDim = Math.Min(MaxRenderDimension, Math.Max(128, limits.MaxImageDimension));
            int w = data.Width > 16f ? (int)MathF.Ceiling(data.Width + 64f) : 1024;
            int h = data.Height > 16f ? (int)MathF.Ceiling(data.Height + 64f) : 1024;
            DefaultWidth = Math.Clamp(w, 128, maxDim);
            DefaultHeight = Math.Clamp(h, 128, maxDim);

            Metadata = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["spine.version"] = data.Version,
                ["spine.bones"] = data.Bones.Count.ToString(CultureInfo.InvariantCulture),
                ["spine.slots"] = data.Slots.Count.ToString(CultureInfo.InvariantCulture),
                ["spine.skins"] = data.Skins.Count.ToString(CultureInfo.InvariantCulture),
                ["spine.animations"] = data.Animations.Count.ToString(CultureInfo.InvariantCulture),
                ["spine.atlasRegions"] = regions.Count.ToString(CultureInfo.InvariantCulture)
            };
        }

        private struct WorldBone
        {
            public float A, B, C, D, WorldX, WorldY;
        }

        public Result<DecodedImage> RenderFrame(
            string? animationName,
            string? skinOrExpression,
            float timeSeconds,
            int targetWidth = 0,
            int targetHeight = 0,
            CancellationToken cancellationToken = default)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                int maxDim = Math.Min(MaxRenderDimension, Math.Max(16, _limits.MaxImageDimension));
                int outW = targetWidth > 0 ? Math.Clamp(targetWidth, 16, maxDim) : Math.Min(DefaultWidth, maxDim);
                int outH = targetHeight > 0 ? Math.Clamp(targetHeight, 16, maxDim) : Math.Min(DefaultHeight, maxDim);
                Size(checked((long)outW * outH * 8L), _limits.MaxDecodedImageBytes);

                SpineAnimation? anim = !string.IsNullOrEmpty(animationName) && _animByName.TryGetValue(animationName, out var found)
                    ? found
                    : null;
                float t = anim is not null && anim.Duration > 0f
                    ? (timeSeconds >= 0f && timeSeconds <= anim.Duration
                        ? timeSeconds
                        : (timeSeconds % anim.Duration + anim.Duration) % anim.Duration)
                    : 0f;

                // 1. Evaluate bone local & world 2D affine transforms.
                int nBones = _data.Bones.Count;
                var world = new WorldBone[nBones];
                for (int i = 0; i < nBones; i++)
                {
                    var b = _data.Bones[i];
                    float x = b.X, y = b.Y, rot = b.Rotation, sx = b.ScaleX, sy = b.ScaleY, shx = b.ShearX, shy = b.ShearY;

                    if (anim is not null)
                    {
                        if (anim.BoneRotate.TryGetValue(i, out var rList)) rot += Eval1(rList, t, 0f);
                        if (anim.BoneTranslate.TryGetValue(i, out var tList)) { var (dx, dy) = Eval2(tList, t, 0f, 0f); x += dx; y += dy; }
                        if (anim.BoneTranslateX.TryGetValue(i, out var txList)) x += Eval1(txList, t, 0f);
                        if (anim.BoneTranslateY.TryGetValue(i, out var tyList)) y += Eval1(tyList, t, 0f);
                        if (anim.BoneScale.TryGetValue(i, out var sList)) { var (msx, msy) = Eval2(sList, t, 1f, 1f); sx *= msx; sy *= msy; }
                        if (anim.BoneScaleX.TryGetValue(i, out var sxList)) sx *= Eval1(sxList, t, 1f);
                        if (anim.BoneScaleY.TryGetValue(i, out var syList)) sy *= Eval1(syList, t, 1f);
                        if (anim.BoneShear.TryGetValue(i, out var shList)) { var (dshx, dshy) = Eval2(shList, t, 0f, 0f); shx += dshx; shy += dshy; }
                    }

                    float radX = (rot + shx) * (MathF.PI / 180f);
                    float radY = (rot + 90f + shy) * (MathF.PI / 180f);
                    float la = MathF.Cos(radX) * sx;
                    float lb = MathF.Cos(radY) * sy;
                    float lc = MathF.Sin(radX) * sx;
                    float ld = MathF.Sin(radY) * sy;

                    if (b.ParentIndex < 0 || b.ParentIndex >= i)
                    {
                        world[i] = new WorldBone { A = la, B = lb, C = lc, D = ld, WorldX = x, WorldY = y };
                    }
                    else
                    {
                        var p = world[b.ParentIndex];
                        world[i] = new WorldBone
                        {
                            A = p.A * la + p.B * lc,
                            B = p.A * lb + p.B * ld,
                            C = p.C * la + p.D * lc,
                            D = p.C * lb + p.D * ld,
                            WorldX = p.A * x + p.B * y + p.WorldX,
                            WorldY = p.C * x + p.D * y + p.WorldY
                        };
                    }
                }

                // 2. Determine slot draw order.
                int nSlots = _data.Slots.Count;
                int[] drawOrder = new int[nSlots];
                for (int i = 0; i < nSlots; i++) drawOrder[i] = i;
                if (anim is not null && anim.DrawOrder.Count > 0)
                    ApplyDrawOrder(anim.DrawOrder, t, drawOrder);

                // 3. Collect renderable geometry in Spine world coordinates (+Y up) to fit camera cleanly.
                string skinName = !string.IsNullOrEmpty(skinOrExpression) && _data.Skins.ContainsKey(skinOrExpression)
                    ? skinOrExpression
                    : (_data.Skins.ContainsKey("default") ? "default" : _data.Skins.Keys.FirstOrDefault() ?? "default");

                var commands = new List<RenderCommand>(nSlots);
                float minX = float.PositiveInfinity, maxX = float.NegativeInfinity;
                float minY = float.PositiveInfinity, maxY = float.NegativeInfinity;

                foreach (int slotIdx in drawOrder)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var slot = _data.Slots[slotIdx];
                    string? attName = slot.AttachmentName;
                    if (anim is not null && anim.SlotAttachment.TryGetValue(slotIdx, out var attList))
                        attName = EvalAttachment(attList, t, attName);
                    if (string.IsNullOrEmpty(attName))
                    {
                        commands.Add(new RenderCommand(slot.Name, [], [], [], null, 0u, "normal", IsClipStart: false, ClipEndSlot: null));
                        continue;
                    }

                    uint slotRgba = slot.Rgba;
                    if (anim is not null && anim.SlotColor.TryGetValue(slotIdx, out var colList))
                        slotRgba = EvalColor(colList, t, slotRgba);

                    SpineAttachment? att = ResolveAttachment(skinName, slotIdx, attName);
                    if (att is null)
                    {
                        commands.Add(new RenderCommand(slot.Name, [], [], [], null, 0u, "normal", IsClipStart: false, ClipEndSlot: null));
                        continue;
                    }

                    if (att is RegionAttachment reg)
                    {
                        if ((uint)slot.BoneIndex >= (uint)world.Length) continue;
                        var wb = world[slot.BoneIndex];
                        _regions.TryGetValue(reg.Path, out var atlasReg);
                        var pts = ComputeRegionWorldVerts(reg, atlasReg, wb);
                        foreach (var pt in pts) ExpandBounds(pt, ref minX, ref maxX, ref minY, ref maxY);

                        var uvs = ComputeRegionTexCoords(atlasReg);
                        SKBitmap? pageBmp = atlasReg is not null && _pages.TryGetValue(atlasReg.PagePath, out var pb) ? pb : null;
                        uint combinedColor = MultiplyRgba(slotRgba, reg.Rgba);
                        commands.Add(new RenderCommand(slot.Name, pts, uvs, [0, 1, 2, 2, 3, 0], pageBmp, combinedColor, slot.BlendMode, IsClipStart: false, ClipEndSlot: null));
                    }
                    else if (att is MeshAttachment mesh)
                    {
                        float[]? deform = null;
                        if (anim is not null &&
                            (anim.Deforms.TryGetValue((skinName, slotIdx, attName), out var dList) ||
                             anim.Deforms.TryGetValue(("default", slotIdx, attName), out dList)))
                        {
                            deform = EvalDeform(dList, t, mesh.IsWeighted ? mesh.Vertices.Length : mesh.Uvs.Length);
                        }

                        var pts = ComputeMeshWorldVerts(mesh, slot.BoneIndex, world, deform);
                        foreach (var pt in pts) ExpandBounds(pt, ref minX, ref maxX, ref minY, ref maxY);

                        _regions.TryGetValue(mesh.Path, out var atlasReg);
                        var uvs = ComputeMeshTexCoords(mesh.Uvs, atlasReg);
                        SKBitmap? pageBmp = atlasReg is not null && _pages.TryGetValue(atlasReg.PagePath, out var pb) ? pb : null;
                        var tris = new ushort[mesh.Triangles.Length];
                        for (int k = 0; k < tris.Length; k++)
                            tris[k] = mesh.Triangles[k] >= 0 && mesh.Triangles[k] < pts.Length ? (ushort)mesh.Triangles[k] : (ushort)0;

                        uint combinedColor = MultiplyRgba(slotRgba, mesh.Rgba);
                        commands.Add(new RenderCommand(slot.Name, pts, uvs, tris, pageBmp, combinedColor, slot.BlendMode, IsClipStart: false, ClipEndSlot: null));
                    }
                    else if (att is ClippingAttachment clip)
                    {
                        var pts = ComputeVertexListWorld(clip.Vertices, clip.IsWeighted, slot.BoneIndex, world, null);
                        commands.Add(new RenderCommand(slot.Name, pts, [], [], null, 0xFFFFFFFFu, "normal", IsClipStart: true, ClipEndSlot: clip.EndSlotName));
                    }
                }

                // 4. Compute camera transform (use skeleton bounds when available, else auto-fit geometry).
                float camX, camY, camW, camH;
                if (_data.Width > 16f && _data.Height > 16f)
                {
                    camX = _data.X - 32f;
                    camY = _data.Y - 32f;
                    camW = _data.Width + 64f;
                    camH = _data.Height + 64f;
                }
                else if (float.IsFinite(minX) && maxX > minX && maxY > minY)
                {
                    float padX = MathF.Max(32f, (maxX - minX) * 0.1f);
                    float padY = MathF.Max(32f, (maxY - minY) * 0.1f);
                    camX = minX - padX;
                    camY = minY - padY;
                    camW = (maxX - minX) + padX * 2f;
                    camH = (maxY - minY) + padY * 2f;
                }
                else
                {
                    camX = -outW * 0.5f;
                    camY = -outH * 0.5f;
                    camW = outW;
                    camH = outH;
                }

                float scale = MathF.Min(outW / camW, outH / camH);
                float offsetX = (outW - camW * scale) * 0.5f - camX * scale;
                float offsetY = (outH + camH * scale) * 0.5f + camY * scale;

                SKPoint ToScreen(SKPoint p) => new(offsetX + p.X * scale, offsetY - p.Y * scale);

                // 5. Render via SkiaSharp.
                using var surface = SKSurface.Create(new SKImageInfo(outW, outH, SKColorType.Rgba8888, SKAlphaType.Premul));
                Require(surface is not null, "Failed to allocate Spine Skia render surface.");
                var canvas = surface!.Canvas;
                canvas.Clear(SKColors.Transparent);

                int clipSaveCount = -1;
                string? activeClipEndSlot = null;

                foreach (var cmd in commands)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (cmd.IsClipStart)
                    {
                        if (clipSaveCount >= 0) canvas.RestoreToCount(clipSaveCount);
                        clipSaveCount = canvas.Save();
                        using var path = new SKPath();
                        if (cmd.WorldPositions.Length >= 3)
                        {
                            path.MoveTo(ToScreen(cmd.WorldPositions[0]));
                            for (int p = 1; p < cmd.WorldPositions.Length; p++)
                                path.LineTo(ToScreen(cmd.WorldPositions[p]));
                            path.Close();
                            canvas.ClipPath(path, SKClipOperation.Intersect, true);
                        }
                        activeClipEndSlot = cmd.ClipEndSlot;
                        continue;
                    }

                    byte a = (byte)(cmd.Rgba & 0xFF);
                    if (a > 0 && cmd.WorldPositions.Length >= 3 && cmd.Indices.Length >= 3)
                    {
                        var screenPts = new SKPoint[cmd.WorldPositions.Length];
                        for (int p = 0; p < screenPts.Length; p++)
                            screenPts[p] = ToScreen(cmd.WorldPositions[p]);

                        var skColor = new SKColor(
                            (byte)((cmd.Rgba >> 24) & 0xFF),
                            (byte)((cmd.Rgba >> 16) & 0xFF),
                            (byte)((cmd.Rgba >> 8) & 0xFF),
                            a);

                        var blendMode = cmd.BlendMode.ToLowerInvariant() switch
                        {
                            "additive" => SKBlendMode.Plus,
                            "multiply" => SKBlendMode.Multiply,
                            "screen" => SKBlendMode.Screen,
                            _ => SKBlendMode.SrcOver
                        };

                        if (cmd.PageBitmap is not null && cmd.TexCoords.Length == screenPts.Length)
                        {
                            using var shader = SKShader.CreateBitmap(cmd.PageBitmap, SKShaderTileMode.Clamp, SKShaderTileMode.Clamp);
                            using var paint = new SKPaint { Shader = shader, Color = skColor, IsAntialias = true, BlendMode = blendMode };
                            using var verts = SKVertices.CreateCopy(SKVertexMode.Triangles, screenPts, cmd.TexCoords, null, cmd.Indices);
                            canvas.DrawVertices(verts, SKBlendMode.Modulate, paint);
                        }
                        else
                        {
                            using var paint = new SKPaint { Color = skColor.WithAlpha((byte)(a / 2)), IsAntialias = true, Style = SKPaintStyle.Fill };
                            using var verts = SKVertices.CreateCopy(SKVertexMode.Triangles, screenPts, null, null, cmd.Indices);
                            canvas.DrawVertices(verts, SKBlendMode.SrcOver, paint);
                        }
                    }

                    if (activeClipEndSlot is not null &&
                        cmd.SlotName.Equals(activeClipEndSlot, StringComparison.OrdinalIgnoreCase))
                    {
                        canvas.RestoreToCount(clipSaveCount);
                        clipSaveCount = -1;
                        activeClipEndSlot = null;
                    }
                }

                if (clipSaveCount >= 0) canvas.RestoreToCount(clipSaveCount);

                using var snapshot = surface.Snapshot();
                byte[] straightRgba = new byte[checked(outW * outH * 4)];
                var dstInfo = new SKImageInfo(outW, outH, SKColorType.Rgba8888, SKAlphaType.Unpremul);
                GCHandle pin = GCHandle.Alloc(straightRgba, GCHandleType.Pinned);
                try
                {
                    Require(snapshot.ReadPixels(dstInfo, pin.AddrOfPinnedObject(), outW * 4, 0, 0), "Failed to read Spine rendered pixels.");
                }
                finally
                {
                    pin.Free();
                }

                return Result<DecodedImage>.Ok(new DecodedImage(outW, outH, straightRgba) { Name = DisplayName });
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                return Result<DecodedImage>.Fail(DiagnosticCode.MalformedData, $"Spine 渲染失败：{ex.Message}", DisplayName);
            }
        }

        private sealed record RenderCommand(
            string SlotName,
            SKPoint[] WorldPositions,
            SKPoint[] TexCoords,
            ushort[] Indices,
            SKBitmap? PageBitmap,
            uint Rgba,
            string BlendMode,
            bool IsClipStart,
            string? ClipEndSlot);

        private SpineAttachment? ResolveAttachment(string skinName, int slotIdx, string attName)
        {
            if (_data.Skins.TryGetValue(skinName, out var skin) && skin.TryGetValue((slotIdx, attName), out var att))
                return att;
            if (!skinName.Equals("default", StringComparison.Ordinal) &&
                _data.Skins.TryGetValue("default", out var defSkin) &&
                defSkin.TryGetValue((slotIdx, attName), out att))
                return att;
            return null;
        }

        private static SKPoint[] ComputeRegionWorldVerts(RegionAttachment reg, SpineAtlasRegion? atlasReg, WorldBone wb)
        {
            float localX0, localY0, localX1, localY1;
            if (atlasReg is not null && atlasReg.OrigWidth > 0 && atlasReg.OrigHeight > 0)
            {
                float sx = reg.Width / atlasReg.OrigWidth * reg.ScaleX;
                float sy = reg.Height / atlasReg.OrigHeight * reg.ScaleY;
                localX0 = (-atlasReg.OrigWidth * 0.5f + atlasReg.OffsetX) * sx;
                localY0 = (-atlasReg.OrigHeight * 0.5f + atlasReg.OffsetY) * sy;
                localX1 = localX0 + atlasReg.Width * sx;
                localY1 = localY0 + atlasReg.Height * sy;
            }
            else
            {
                float hw = reg.Width * 0.5f * reg.ScaleX;
                float hh = reg.Height * 0.5f * reg.ScaleY;
                localX0 = -hw; localY0 = -hh;
                localX1 = hw; localY1 = hh;
            }

            float rad = reg.Rotation * (MathF.PI / 180f);
            float c = MathF.Cos(rad), s = MathF.Sin(rad);

            // Bottom-left, top-left, top-right, bottom-right in Spine (+Y up)
            ReadOnlySpan<(float X, float Y)> local = [(localX0, localY0), (localX0, localY1), (localX1, localY1), (localX1, localY0)];
            var pts = new SKPoint[4];
            for (int i = 0; i < 4; i++)
            {
                float lx = local[i].X * c - local[i].Y * s + reg.X;
                float ly = local[i].X * s + local[i].Y * c + reg.Y;
                pts[i] = new SKPoint(wb.A * lx + wb.B * ly + wb.WorldX, wb.C * lx + wb.D * ly + wb.WorldY);
            }
            return pts;
        }

        private static SKPoint[] ComputeRegionTexCoords(SpineAtlasRegion? reg)
        {
            if (reg is null) return [];
            float x0 = reg.X, y0 = reg.Y;
            float pw = reg.RotateDegrees is 90 or 270 ? reg.Height : reg.Width;
            float ph = reg.RotateDegrees is 90 or 270 ? reg.Width : reg.Height;
            float x1 = x0 + pw, y1 = y0 + ph;

            // Matches vertex order: BL, TL, TR, BR
            return reg.RotateDegrees switch
            {
                90 => [new(x1, y1), new(x0, y1), new(x0, y0), new(x1, y0)],
                180 => [new(x1, y0), new(x1, y1), new(x0, y1), new(x0, y0)],
                270 => [new(x0, y0), new(x1, y0), new(x1, y1), new(x0, y1)],
                _ => [new(x0, y1), new(x0, y0), new(x1, y0), new(x1, y1)]
            };
        }

        private static SKPoint[] ComputeMeshWorldVerts(MeshAttachment mesh, int slotBoneIdx, WorldBone[] world, float[]? deform)
            => ComputeVertexListWorld(mesh.Vertices, mesh.IsWeighted, slotBoneIdx, world, deform);

        private static SKPoint[] ComputeVertexListWorld(float[] vertices, bool weighted, int slotBoneIdx, WorldBone[] world, float[]? deform)
        {
            if (!weighted)
            {
                int vc = vertices.Length / 2;
                var pts = new SKPoint[vc];
                var wb = (uint)slotBoneIdx < (uint)world.Length ? world[slotBoneIdx] : new WorldBone { A = 1, D = 1 };
                for (int i = 0; i < vc; i++)
                {
                    float lx = vertices[i * 2] + (deform is not null && i * 2 < deform.Length ? deform[i * 2] : 0f);
                    float ly = vertices[i * 2 + 1] + (deform is not null && i * 2 + 1 < deform.Length ? deform[i * 2 + 1] : 0f);
                    pts[i] = new SKPoint(wb.A * lx + wb.B * ly + wb.WorldX, wb.C * lx + wb.D * ly + wb.WorldY);
                }
                return pts;
            }

            var list = new List<SKPoint>();
            int idx = 0;
            int deformIdx = 0;
            while (idx < vertices.Length)
            {
                int boneCount = (int)vertices[idx++];
                float wx = 0f, wy = 0f;
                for (int b = 0; b < boneCount && idx + 2 < vertices.Length; b++)
                {
                    int bIdx = (int)vertices[idx++];
                    float vx = vertices[idx++] + (deform is not null && deformIdx < deform.Length ? deform[deformIdx] : 0f);
                    float vy = vertices[idx++] + (deform is not null && deformIdx + 1 < deform.Length ? deform[deformIdx + 1] : 0f);
                    float wt = vertices[idx++];
                    deformIdx += 2;
                    if ((uint)bIdx < (uint)world.Length)
                    {
                        var wb = world[bIdx];
                        wx += (wb.A * vx + wb.B * vy + wb.WorldX) * wt;
                        wy += (wb.C * vx + wb.D * vy + wb.WorldY) * wt;
                    }
                }
                list.Add(new SKPoint(wx, wy));
            }
            return list.ToArray();
        }

        private static SKPoint[] ComputeMeshTexCoords(float[] uvs, SpineAtlasRegion? reg)
        {
            int vc = uvs.Length / 2;
            var pts = new SKPoint[vc];
            if (reg is null) return pts;
            for (int i = 0; i < vc; i++)
            {
                float u = uvs[i * 2];
                float v = uvs[i * 2 + 1];
                pts[i] = reg.RotateDegrees switch
                {
                    90 => new SKPoint(reg.X + v * reg.Height, reg.Y + (1f - u) * reg.Width),
                    180 => new SKPoint(reg.X + (1f - u) * reg.Width, reg.Y + (1f - v) * reg.Height),
                    270 => new SKPoint(reg.X + (1f - v) * reg.Height, reg.Y + u * reg.Width),
                    _ => new SKPoint(reg.X + u * reg.Width, reg.Y + v * reg.Height)
                };
            }
            return pts;
        }

        private static void ExpandBounds(SKPoint pt, ref float minX, ref float maxX, ref float minY, ref float maxY)
        {
            if (pt.X < minX) minX = pt.X;
            if (pt.X > maxX) maxX = pt.X;
            if (pt.Y < minY) minY = pt.Y;
            if (pt.Y > maxY) maxY = pt.Y;
        }

        private static uint MultiplyRgba(uint c1, uint c2)
        {
            byte r = (byte)(((c1 >> 24) & 0xFF) * ((c2 >> 24) & 0xFF) / 255);
            byte g = (byte)(((c1 >> 16) & 0xFF) * ((c2 >> 16) & 0xFF) / 255);
            byte b = (byte)(((c1 >> 8) & 0xFF) * ((c2 >> 8) & 0xFF) / 255);
            byte a = (byte)((c1 & 0xFF) * (c2 & 0xFF) / 255);
            return ((uint)r << 24) | ((uint)g << 16) | ((uint)b << 8) | a;
        }

        private static float SolveBezierUnit(float cx1, float cy1, float cx2, float cy2, float targetX)
        {
            float lo = 0f, hi = 1f;
            for (int i = 0; i < 16; i++)
            {
                float mid = (lo + hi) * 0.5f;
                float inv = 1f - mid;
                float x = 3f * inv * inv * mid * cx1 + 3f * inv * mid * mid * cx2 + mid * mid * mid;
                if (x < targetX) lo = mid;
                else hi = mid;
            }
            float s = (lo + hi) * 0.5f;
            float invS = 1f - s;
            return 3f * invS * invS * s * cy1 + 3f * invS * s * s * cy2 + s * s * s;
        }

        private static float EvalBezierValue(float t0, float v0, float t1, float v1, float cx1, float cy1, float cx2, float cy2, float time)
        {
            bool isAbsolute = cx1 > 1.001f || cx2 > 1.001f || (t1 > 1.001f && cx1 > t0 && cx2 <= t1 && (MathF.Abs(cy1) > 1.001f || MathF.Abs(cy2) > 1.001f));
            if (isAbsolute)
            {
                float lo = 0f, hi = 1f;
                for (int i = 0; i < 16; i++)
                {
                    float mid = (lo + hi) * 0.5f;
                    float inv = 1f - mid;
                    float x = inv * inv * inv * t0 + 3f * inv * inv * mid * cx1 + 3f * inv * mid * mid * cx2 + mid * mid * mid * t1;
                    if (x < time) lo = mid;
                    else hi = mid;
                }
                float s = (lo + hi) * 0.5f;
                float invS = 1f - s;
                return invS * invS * invS * v0 + 3f * invS * invS * s * cy1 + 3f * invS * s * s * cy2 + s * s * s * v1;
            }
            float u = t1 > t0 ? Math.Clamp((time - t0) / (t1 - t0), 0f, 1f) : 0f;
            float eased = SolveBezierUnit(cx1, cy1, cx2, cy2, u);
            return v0 + (v1 - v0) * eased;
        }

        private static float Eval1(List<Keyframe1> list, float time, float fallback)
        {
            if (list.Count == 0 || time < list[0].Time) return fallback;
            if (time >= list[^1].Time) return list[^1].Value;
            for (int i = 0; i < list.Count - 1; i++)
            {
                var k0 = list[i];
                var k1 = list[i + 1];
                if (time >= k0.Time && time <= k1.Time)
                {
                    if (k0.Stepped || k1.Time <= k0.Time) return k0.Value;
                    if (k0.HasBezier)
                        return EvalBezierValue(k0.Time, k0.Value, k1.Time, k1.Value, k0.Cx1, k0.Cy1, k0.Cx2, k0.Cy2, time);
                    float u = (time - k0.Time) / (k1.Time - k0.Time);
                    return k0.Value + (k1.Value - k0.Value) * u;
                }
            }
            return list[^1].Value;
        }

        private static (float, float) Eval2(List<Keyframe2> list, float time, float fallback1, float fallback2)
        {
            if (list.Count == 0 || time < list[0].Time) return (fallback1, fallback2);
            if (time >= list[^1].Time) return (list[^1].V1, list[^1].V2);
            for (int i = 0; i < list.Count - 1; i++)
            {
                var k0 = list[i];
                var k1 = list[i + 1];
                if (time >= k0.Time && time <= k1.Time)
                {
                    if (k0.Stepped || k1.Time <= k0.Time) return (k0.V1, k0.V2);
                    float u = (time - k0.Time) / (k1.Time - k0.Time);
                    if (k0.HasBezier)
                        u = SolveBezierUnit(k0.Cx1, k0.Cy1, k0.Cx2, k0.Cy2, u);
                    return (k0.V1 + (k1.V1 - k0.V1) * u, k0.V2 + (k1.V2 - k0.V2) * u);
                }
            }
            return (list[^1].V1, list[^1].V2);
        }

        private static string? EvalAttachment(List<KeyframeAttachment> list, float time, string? fallback)
        {
            if (list.Count == 0 || time < list[0].Time) return fallback;
            string? cur = list[0].AttachmentName;
            for (int i = 1; i < list.Count; i++)
            {
                if (time < list[i].Time) break;
                cur = list[i].AttachmentName;
            }
            return cur;
        }

        private static uint EvalColor(List<KeyframeColor> list, float time, uint fallback)
        {
            if (list.Count == 0 || time < list[0].Time) return fallback;
            if (time >= list[^1].Time) return list[^1].Rgba;
            for (int i = 0; i < list.Count - 1; i++)
            {
                var k0 = list[i];
                var k1 = list[i + 1];
                if (time >= k0.Time && time <= k1.Time)
                {
                    if (k0.Stepped || k1.Time <= k0.Time) return k0.Rgba;
                    float u = (time - k0.Time) / (k1.Time - k0.Time);
                    byte Lerp(uint a, uint b, int shift)
                    {
                        float va = (a >> shift) & 0xFF;
                        float vb = (b >> shift) & 0xFF;
                        return (byte)Math.Clamp((int)MathF.Round(va + (vb - va) * u), 0, 255);
                    }
                    return ((uint)Lerp(k0.Rgba, k1.Rgba, 24) << 24)
                         | ((uint)Lerp(k0.Rgba, k1.Rgba, 16) << 16)
                         | ((uint)Lerp(k0.Rgba, k1.Rgba, 8) << 8)
                         | Lerp(k0.Rgba, k1.Rgba, 0);
                }
            }
            return list[^1].Rgba;
        }

        private static float[]? EvalDeform(List<KeyframeDeform> list, float time, int length)
        {
            if (list.Count == 0 || time < list[0].Time) return null;
            float[] dst = new float[length];
            KeyframeDeform k0 = list[0];
            KeyframeDeform? k1 = null;
            for (int i = 0; i < list.Count; i++)
            {
                if (time < list[i].Time) { k1 = list[i]; break; }
                k0 = list[i];
            }

            for (int i = 0; i < k0.Vertices.Length && k0.Offset + i < length; i++)
                dst[k0.Offset + i] = k0.Vertices[i];

            if (k1 is not null && !k0.Stepped && k1.Time > k0.Time)
            {
                float u = (time - k0.Time) / (k1.Time - k0.Time);
                float[] next = new float[length];
                for (int i = 0; i < k1.Vertices.Length && k1.Offset + i < length; i++)
                    next[k1.Offset + i] = k1.Vertices[i];
                for (int i = 0; i < length; i++)
                    dst[i] += (next[i] - dst[i]) * u;
            }
            return dst;
        }

        private static void ApplyDrawOrder(List<KeyframeDrawOrder> list, float time, int[] drawOrder)
        {
            KeyframeDrawOrder? active = null;
            foreach (var kf in list)
            {
                if (time >= kf.Time) active = kf;
                else break;
            }
            if (active is null || active.Offsets.Count == 0) return;

            int n = drawOrder.Length;
            int[] result = new int[n];
            Array.Fill(result, -1);
            var unchanged = new bool[n];
            Array.Fill(unchanged, true);

            foreach (var (slotIdx, off) in active.Offsets)
            {
                int target = slotIdx + off;
                if ((uint)slotIdx < (uint)n && (uint)target < (uint)n)
                {
                    result[target] = slotIdx;
                    unchanged[slotIdx] = false;
                }
            }

            int cursor = 0;
            for (int i = 0; i < n; i++)
            {
                if (!unchanged[i]) continue;
                while (cursor < n && result[cursor] != -1) cursor++;
                if (cursor < n) result[cursor++] = i;
            }

            for (int i = 0; i < n; i++)
                drawOrder[i] = result[i] >= 0 ? result[i] : i;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            foreach (var bmp in _pages.Values)
                bmp.Dispose();
            _pages.Clear();
        }
    }
}
