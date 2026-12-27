using System.Globalization;
using System.Runtime.InteropServices;
using GalForge.Infrastructure.Security;
using SkiaSharp;

namespace GalForge.Engines.Classic;

/// <summary>
/// Clean-room MIT Live2D Cubism 3/4/5 (.moc3 + .model3.json + .motion3.json + .exp3.json)
/// skeletal deformer evaluator and SkiaSharp renderer. Requires no proprietary Live2D Cubism Core DLL.
/// </summary>
public sealed class Live2DMoc3Renderer()
    : ClassicFormat("animation.live2d.moc3", "Live2D Cubism Animation", "Live2D", ".moc3", ".model3.json"),
      ISkeletonAnimationProvider
{
    private const int SectionTableOffset = 0x40;
    private const int MaxRenderDimension = 4096;

    protected override bool Matches(string name, IBinarySource source, ResourceLimits limits)
    {
        if (limits.MaxProbeBytes < 8 || source.Length < 16) return false;
        if (name.EndsWith(".moc3", StringComparison.OrdinalIgnoreCase))
            return source.Length >= 64 && Magic(source, "MOC3"u8);

        if (name.EndsWith(".model3.json", StringComparison.OrdinalIgnoreCase))
        {
            int len = (int)Math.Min(source.Length, Math.Min(65536, limits.MaxProbeBytes));
            byte[] bytes = source.ReadBytesAt(0, len);
            int skip = bytes.AsSpan().StartsWith("\uFEFF"u8) ? 3 : 0;
            return LooksLikeModel3Json(bytes.AsSpan(skip));
        }
        return false;
    }

    private static bool LooksLikeModel3Json(ReadOnlySpan<byte> utf8)
    {
        if (utf8.IsEmpty || utf8.IndexOf((byte)0) >= 0) return false;
        try
        {
            var reader = new Utf8JsonReader(utf8, isFinalBlock: true, state: default);
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject) return false;
            int depth = 0;
            bool inFileRefs = false;
            while (reader.Read())
            {
                if (reader.TokenType == JsonTokenType.StartObject)
                {
                    depth++;
                }
                else if (reader.TokenType == JsonTokenType.EndObject)
                {
                    if (depth == 1 && inFileRefs) inFileRefs = false;
                    depth--;
                    if (depth < 0) break;
                }
                else if (reader.TokenType == JsonTokenType.PropertyName)
                {
                    if (depth == 0 && reader.ValueTextEquals("FileReferences"u8))
                    {
                        if (!reader.Read()) break;
                        if (reader.TokenType == JsonTokenType.StartObject)
                        {
                            depth++;
                            inFileRefs = true;
                        }
                        else
                        {
                            reader.TrySkip();
                        }
                    }
                    else if (depth == 1 && inFileRefs && reader.ValueTextEquals("Moc"u8))
                    {
                        return reader.Read() && reader.TokenType == JsonTokenType.String;
                    }
                    else if (depth == 0)
                    {
                        if (!reader.Read()) break;
                        reader.TrySkip();
                    }
                }
            }
        }
        catch (JsonException)
        {
            // Fallback for truncated 64 KiB prefix of valid large manifests.
            return utf8.IndexOf("\"FileReferences\""u8) >= 0 && utf8.IndexOf("\"Moc\""u8) >= 0;
        }
        return false;
    }

    public async ValueTask<Result<ISkeletonAnimationSession>> OpenAnimationAsync(
        string virtualName,
        IBinarySource source,
        OperationContext context)
    {
        var loadedTextures = new List<SKBitmap>();
        bool ownershipTransferred = false;

        try
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            Require(Matches(virtualName, source, context.Limits), "Not a valid Live2D Cubism 3/4/5 model.");

            string leaf = Path.GetFileName(virtualName);
            bool isManifest = leaf.EndsWith(".model3.json", StringComparison.OrdinalIgnoreCase);
            var resolver = context.CompanionResolver;

            byte[] mocBytes;
            var texturePaths = new List<string>();
            var motionEntries = new List<(string Name, string Path)>();
            var expressionEntries = new List<(string Name, string Path)>();

            if (isManifest)
            {
                Require(resolver is not null, "Rendering Live2D .model3.json requires a CompanionResolver.");
                byte[] manifestBytes = Bytes(source, 0, source.Length, Math.Min(context.Limits.MaxMetadataBytes, context.Limits.MaxMemoryCacheBytes), context.CancellationToken);
                var manifest = ParseModel3Manifest(manifestBytes);

                mocBytes = await ReadCompanionBytesAsync(resolver!, manifest.MocPath, context).ConfigureAwait(false);
                texturePaths.AddRange(manifest.TexturePaths);
                motionEntries.AddRange(manifest.Motions);
                expressionEntries.AddRange(manifest.Expressions);
            }
            else
            {
                mocBytes = Bytes(source, 0, source.Length, context.Limits.MaxMemoryCacheBytes, context.CancellationToken);

                if (resolver is not null)
                {
                    string stem = Path.GetFileNameWithoutExtension(leaf);
                    var siblings = await resolver.ListSiblingsAsync(string.Empty, context.CancellationToken).ConfigureAwait(false);
                    string manifestName = stem + ".model3.json";
                    string? matchedManifest = siblings.FirstOrDefault(s => string.Equals(s, manifestName, StringComparison.OrdinalIgnoreCase));
                    bool usedManifest = false;

                    if (matchedManifest is not null)
                    {
                        var openedManifest = await resolver.TryOpenCompanionAsync(matchedManifest, context).ConfigureAwait(false);
                        if (openedManifest.IsSuccess)
                        {
                            using var ms = openedManifest.Value;
                            try
                            {
                                byte[] mBytes = Bytes(ms, 0, ms.Length, Math.Min(context.Limits.MaxMetadataBytes, context.Limits.MaxMemoryCacheBytes), context.CancellationToken);
                                var manifest = ParseModel3Manifest(mBytes);
                                var safeMoc = SafePathValidator.NormalizeRelativePath(manifest.MocPath);
                                if (safeMoc.IsSuccess && safeMoc.Value.Equals(leaf, StringComparison.OrdinalIgnoreCase))
                                {
                                    texturePaths.AddRange(manifest.TexturePaths);
                                    motionEntries.AddRange(manifest.Motions);
                                    expressionEntries.AddRange(manifest.Expressions);
                                    usedManifest = true;
                                }
                            }
                            catch (Exception ex) when (BadInput(ex) || ex is FormatFailure)
                            {
                                // Fall back to AGE/stem naming conventions.
                            }
                        }
                    }

                    if (!usedManifest)
                    {
                        var numbered = new List<(int Num, string Name)>();
                        foreach (string sib in siblings)
                        {
                            if (!sib.StartsWith(stem, StringComparison.OrdinalIgnoreCase) || sib.Length > stem.Length + 24)
                                continue;
                            string suffix = sib[stem.Length..];
                            if (suffix.EndsWith(".png", StringComparison.OrdinalIgnoreCase))
                            {
                                string id = suffix[..^4];
                                if (id.Length == 0) numbered.Add((0, sib));
                                else if (id.Length == 2 && int.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out int num))
                                    numbered.Add((num, sib));
                            }
                            else if (suffix.EndsWith(".motion3.json", StringComparison.OrdinalIgnoreCase))
                            {
                                string clipName = suffix.Length == ".motion3.json".Length ? "Default" : suffix[..^".motion3.json".Length].TrimStart('_', '-', '.');
                                if (string.IsNullOrWhiteSpace(clipName)) clipName = "Default";
                                motionEntries.Add((clipName, sib));
                            }
                            else if (suffix.EndsWith(".exp3.json", StringComparison.OrdinalIgnoreCase))
                            {
                                string expName = suffix[..^".exp3.json".Length].TrimStart('_', '-', '.');
                                if (string.IsNullOrWhiteSpace(expName)) expName = Path.GetFileNameWithoutExtension(sib);
                                expressionEntries.Add((expName, sib));
                            }
                        }

                        numbered.Sort(static (a, b) => a.Num.CompareTo(b.Num));
                        foreach (var (_, texName) in numbered)
                            texturePaths.Add(texName);
                    }
                }
            }

            var model = Moc3Model.Parse(mocBytes, context.Limits, context.CancellationToken);

            // Deduplicate textures by normalized path & enforce cumulative decoded-image memory budget.
            int maxCompanions = Math.Min(context.Limits.MaxEntryCount, 512);
            Size(texturePaths.Count, maxCompanions);
            Size(motionEntries.Count, maxCompanions);
            Size(expressionEntries.Count, maxCompanions);

            long textureMemoryUsed = 0;
            var ownedBitmaps = new List<SKBitmap>();
            var textureCache = new Dictionary<string, SKBitmap>(StringComparer.OrdinalIgnoreCase);
            SKBitmap? sharedPlaceholder = null;
            SKBitmap GetPlaceholder()
            {
                if (sharedPlaceholder is null)
                {
                    sharedPlaceholder = CreatePlaceholderTexture();
                    ownedBitmaps.Add(sharedPlaceholder);
                }
                return sharedPlaceholder;
            }

            if (resolver is not null)
            {
                foreach (string texPath in texturePaths)
                {
                    context.CancellationToken.ThrowIfCancellationRequested();
                    var safeTex = SafePathValidator.NormalizeRelativePath(texPath);
                    if (!safeTex.IsSuccess) continue;

                    if (textureCache.TryGetValue(safeTex.Value, out var cached))
                    {
                        loadedTextures.Add(cached);
                        continue;
                    }

                    var opened = await resolver.TryOpenCompanionAsync(safeTex.Value, context).ConfigureAwait(false);
                    if (!opened.IsSuccess)
                    {
                        var ph = GetPlaceholder();
                        textureCache[safeTex.Value] = ph;
                        loadedTextures.Add(ph);
                        continue;
                    }

                    using var texSrc = opened.Value;
                    byte[] texBytes = Bytes(texSrc, 0, texSrc.Length, context.Limits.MaxMemoryCacheBytes, context.CancellationToken);
                    var bmp = DecodeSkBitmap(texBytes, context.Limits, ref textureMemoryUsed);
                    if (bmp is not null)
                    {
                        ownedBitmaps.Add(bmp);
                        textureCache[safeTex.Value] = bmp;
                        loadedTextures.Add(bmp);
                    }
                    else
                    {
                        var ph = GetPlaceholder();
                        textureCache[safeTex.Value] = ph;
                        loadedTextures.Add(ph);
                    }
                }
            }

            var motions = new Dictionary<string, Motion3Clip>(StringComparer.OrdinalIgnoreCase);
            var motionOrder = new List<AnimationClipInfo>();
            if (resolver is not null)
            {
                foreach (var (clipName, clipPath) in motionEntries)
                {
                    context.CancellationToken.ThrowIfCancellationRequested();
                    var safe = SafePathValidator.NormalizeRelativePath(clipPath);
                    if (!safe.IsSuccess) continue;

                    var opened = await resolver.TryOpenCompanionAsync(safe.Value, context).ConfigureAwait(false);
                    if (!opened.IsSuccess) continue;

                    using var mSrc = opened.Value;
                    try
                    {
                        byte[] mBytes = Bytes(mSrc, 0, mSrc.Length, Math.Min(context.Limits.MaxMetadataBytes, context.Limits.MaxMemoryCacheBytes), context.CancellationToken);
                        var clip = Motion3Clip.Parse(clipName, mBytes);
                        string uniqueName = clipName;
                        int suffixIdx = 2;
                        while (motions.ContainsKey(uniqueName))
                            uniqueName = $"{clipName} #{suffixIdx++}";
                        motions[uniqueName] = clip;
                        motionOrder.Add(new AnimationClipInfo(uniqueName, clip.Duration, clip.Fps));
                    }
                    catch (Exception ex) when (BadInput(ex))
                    {
                    }
                }
            }

            var expressions = new Dictionary<string, Expression3Data>(StringComparer.OrdinalIgnoreCase);
            var expressionNames = new List<string> { "(默认表情)" };
            if (resolver is not null)
            {
                foreach (var (expName, expPath) in expressionEntries)
                {
                    context.CancellationToken.ThrowIfCancellationRequested();
                    var safe = SafePathValidator.NormalizeRelativePath(expPath);
                    if (!safe.IsSuccess) continue;

                    var opened = await resolver.TryOpenCompanionAsync(safe.Value, context).ConfigureAwait(false);
                    if (!opened.IsSuccess) continue;

                    using var eSrc = opened.Value;
                    try
                    {
                        byte[] eBytes = Bytes(eSrc, 0, eSrc.Length, Math.Min(context.Limits.MaxMetadataBytes, context.Limits.MaxMemoryCacheBytes), context.CancellationToken);
                        var exp = Expression3Data.Parse(expName, eBytes);
                        if (expressions.TryAdd(expName, exp))
                            expressionNames.Add(expName);
                    }
                    catch (Exception ex) when (BadInput(ex))
                    {
                    }
                }
            }

            if (motionOrder.Count == 0)
                motionOrder.Add(new AnimationClipInfo("默认姿势 (Setup Pose)", 0f, 30f));

            // Construct session BEFORE transferring bitmap ownership so construction failures never leak SKBitmaps.
            var session = new Live2DSession(
                this,
                Path.GetFileNameWithoutExtension(leaf),
                model,
                loadedTextures,
                ownedBitmaps,
                motions,
                motionOrder,
                expressions,
                expressionNames,
                context.Limits,
                context.CancellationToken);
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
                foreach (var bmp in new HashSet<SKBitmap>(loadedTextures, ReferenceEqualityComparer.Instance))
                    bmp.Dispose();
            }
        }
    }

    private static async ValueTask<byte[]> ReadCompanionBytesAsync(
        ICompanionResolver resolver,
        string rawPath,
        OperationContext context)
    {
        var safe = SafePathValidator.NormalizeRelativePath(rawPath);
        if (!safe.IsSuccess)
            throw new FormatFailure(DiagnosticCode.PathValidationFailed, $"Unsafe Live2D path '{rawPath}'.");

        var opened = await resolver.TryOpenCompanionAsync(safe.Value, context).ConfigureAwait(false);
        if (!opened.IsSuccess)
            throw new FormatFailure(opened.Error?.Code ?? DiagnosticCode.MissingCompanion, opened.Error?.Message ?? $"Missing companion '{rawPath}'.");

        using var src = opened.Value;
        return Bytes(src, 0, src.Length, context.Limits.MaxMemoryCacheBytes, context.CancellationToken);
    }

    private static SKBitmap? DecodeSkBitmap(byte[] bytes, ResourceLimits limits, ref long textureMemoryUsed)
    {
        using var ms = new MemoryStream(bytes, writable: false);
        using var codec = SKCodec.Create(ms);
        if (codec is null || codec.Info.Width <= 0 || codec.Info.Height <= 0)
            return null;

        int w = codec.Info.Width;
        int h = codec.Info.Height;
        if (w > limits.MaxImageDimension || h > limits.MaxImageDimension)
            throw new FormatFailure(DiagnosticCode.ResourceLimitExceeded, $"Live2D texture dimensions {w}x{h} exceed limit {limits.MaxImageDimension}.");

        long decodedBytes = checked((long)w * h * 4L);
        long nextTotal = checked(textureMemoryUsed + decodedBytes);
        Size(nextTotal, limits.MaxDecodedImageBytes);

        var info = new SKImageInfo(w, h, SKColorType.Bgra8888, SKAlphaType.Premul);
        var bmp = new SKBitmap(info);
        try
        {
            if (codec.GetPixels(info, bmp.GetPixels()) != SKCodecResult.Success)
            {
                bmp.Dispose();
                return null;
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

    private static SKBitmap CreatePlaceholderTexture()
    {
        var bmp = new SKBitmap(new SKImageInfo(4, 4, SKColorType.Bgra8888, SKAlphaType.Premul));
        bmp.Erase(new SKColor(220, 220, 220, 255));
        return bmp;
    }

    private sealed record Model3Manifest(
        string MocPath,
        List<string> TexturePaths,
        List<(string Name, string Path)> Motions,
        List<(string Name, string Path)> Expressions);

    private static Model3Manifest ParseModel3Manifest(byte[] data)
    {
        int skip = data.AsSpan().StartsWith("\uFEFF"u8) ? 3 : 0;
        using var doc = JsonDocument.Parse(data.AsMemory(skip), new JsonDocumentOptions { MaxDepth = 24 });
        var root = doc.RootElement;
        Require(root.TryGetProperty("FileReferences", out var refs) && refs.ValueKind == JsonValueKind.Object, "Missing Live2D FileReferences.");
        Require(refs.TryGetProperty("Moc", out var mocEl) && mocEl.ValueKind == JsonValueKind.String, "Missing Live2D Moc path.");

        string mocPath = mocEl.GetString()!;
        var textures = new List<string>();
        if (refs.TryGetProperty("Textures", out var texArr) && texArr.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in texArr.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(item.GetString()))
                    textures.Add(item.GetString()!);
            }
        }

        var motions = new List<(string Name, string Path)>();
        if (refs.TryGetProperty("Motions", out var motObj) && motObj.ValueKind == JsonValueKind.Object)
        {
            foreach (var group in motObj.EnumerateObject())
            {
                if (group.Value.ValueKind != JsonValueKind.Array) continue;
                int idx = 0;
                foreach (var item in group.Value.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.Object &&
                        item.TryGetProperty("File", out var fileEl) &&
                        fileEl.ValueKind == JsonValueKind.String &&
                        !string.IsNullOrWhiteSpace(fileEl.GetString()))
                    {
                        string path = fileEl.GetString()!;
                        string clipName = string.IsNullOrWhiteSpace(group.Name)
                            ? Path.GetFileNameWithoutExtension(path)
                            : (idx == 0 ? group.Name : $"{group.Name}_{idx + 1}");
                        motions.Add((clipName, path));
                        idx++;
                    }
                }
            }
        }

        var expressions = new List<(string Name, string Path)>();
        if (refs.TryGetProperty("Expressions", out var expArr) && expArr.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in expArr.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                if (item.TryGetProperty("File", out var fileEl) && fileEl.ValueKind == JsonValueKind.String)
                {
                    string path = fileEl.GetString()!;
                    string name = item.TryGetProperty("Name", out var nameEl) && nameEl.ValueKind == JsonValueKind.String
                        ? nameEl.GetString()!
                        : Path.GetFileNameWithoutExtension(path);
                    expressions.Add((name, path));
                }
            }
        }

        return new Model3Manifest(mocPath, textures, motions, expressions);
    }

    // -------------------------------------------------------------------------
    // Clean-Room MOC3 Binary Parser (v1..v5)
    // -------------------------------------------------------------------------

    internal sealed class Moc3Model
    {
        public byte Version;
        public float PixelsPerUnit;
        public float OriginX;
        public float OriginY;
        public float CanvasWidth;
        public float CanvasHeight;
        public bool ReverseY;

        public string[] PartIds = [];
        public int[] PartKfBindIdx = [];
        public int[] PartKfBegin = [];
        public int[] PartKfCount = [];
        public bool[] PartVisible = [];
        public bool[] PartEnabled = [];
        public int[] PartParentIdx = [];
        public float[] PartKfDrawOrders = [];

        public int[] DefParentPart = [];
        public int[] DefParentDef = [];
        public int[] DefTypes = [];
        public int[] DefSpecIdx = [];
        public bool[] DefVisible = [];
        public bool[] DefEnabled = [];

        public int[] WarpKfBindIdx = [];
        public int[] WarpKfBegin = [];
        public int[] WarpKfCount = [];
        public int[] WarpVertCount = [];
        public int[] WarpRows = [];
        public int[] WarpCols = [];
        public float[] WarpKfOpacities = [];
        public int[] WarpKfPosBegin = [];

        public int[] RotKfBindIdx = [];
        public int[] RotKfBegin = [];
        public int[] RotKfCount = [];
        public float[] RotBaseAngles = [];
        public float[] RotKfOpacities = [];
        public float[] RotKfAngles = [];
        public float[] RotKfOriginX = [];
        public float[] RotKfOriginY = [];
        public float[] RotKfScales = [];
        public bool[] RotKfReflectX = [];
        public bool[] RotKfReflectY = [];

        public string[] MeshIds = [];
        public int[] MeshKfBindIdx = [];
        public int[] MeshKfBegin = [];
        public int[] MeshKfCount = [];
        public bool[] MeshVisible = [];
        public bool[] MeshEnabled = [];
        public int[] MeshParentPart = [];
        public int[] MeshParentDef = [];
        public uint[] MeshTextureNo = [];
        public byte[] MeshDrawableFlags = [];
        public int[] MeshVertCount = [];
        public int[] MeshUvBegin = [];
        public int[] MeshPosIdxBegin = [];
        public int[] MeshPosIdxCount = [];
        public int[] MeshMaskBegin = [];
        public int[] MeshMaskCount = [];
        public float[] MeshKfOpacities = [];
        public float[] MeshKfDrawOrders = [];
        public int[] MeshKfPosBegin = [];

        public string[] ParamIds = [];
        public float[] ParamMax = [];
        public float[] ParamMin = [];
        public float[] ParamDefault = [];
        public int[] ParamBindToParamIndex = [];

        public float[] KeyformPositions = [];
        public int[] ParamBindIndices = [];
        public int[] KfBindParamBegin = [];
        public int[] KfBindParamCount = [];
        public int[] ParamBindKeyBegin = [];
        public int[] ParamBindKeyCount = [];
        public float[] Keys = [];
        public float[] Uvs = [];
        public short[] PosIndices = [];
        public int[] DrawableMasks = [];

        public Dictionary<string, int> ParamIndexById = new(StringComparer.Ordinal);
        public Dictionary<string, int> PartIndexById = new(StringComparer.Ordinal);

        public static Moc3Model Parse(byte[] data, ResourceLimits limits, CancellationToken ct)
        {
            Require(data.Length >= SectionTableOffset + 81 * 4, "Truncated MOC3 file.");
            Require(data[0] == (byte)'M' && data[1] == (byte)'O' && data[2] == (byte)'C' && data[3] == (byte)'3', "Invalid MOC3 magic.");

            byte version = data[4];
            bool bigEndian = data[5] != 0;
            Require(version is >= 1 and <= 5, $"Unsupported MOC3 version {version}.");

            uint ReadU32(int off)
            {
                Require(off >= 0 && off + 4 <= data.Length, "MOC3 read out of range.");
                return bigEndian
                    ? BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(off, 4))
                    : BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(off, 4));
            }

            int ReadI32(int off) => unchecked((int)ReadU32(off));

            short ReadI16(int off)
            {
                Require(off >= 0 && off + 2 <= data.Length, "MOC3 read out of range.");
                return bigEndian
                    ? BinaryPrimitives.ReadInt16BigEndian(data.AsSpan(off, 2))
                    : BinaryPrimitives.ReadInt16LittleEndian(data.AsSpan(off, 2));
            }

            float ReadF32(int off) => BitConverter.Int32BitsToSingle(ReadI32(off));

            int[] ReadI32Array(uint sectionOff, int count)
            {
                if (count == 0) return [];
                int off = checked((int)sectionOff);
                Require(off >= 0 && checked((long)off + (long)count * 4L) <= data.Length, "MOC3 int32 array out of bounds.");
                int[] arr = new int[count];
                for (int i = 0; i < count; i++) arr[i] = ReadI32(off + i * 4);
                return arr;
            }

            uint[] ReadU32Array(uint sectionOff, int count)
            {
                if (count == 0) return [];
                int off = checked((int)sectionOff);
                Require(off >= 0 && checked((long)off + (long)count * 4L) <= data.Length, "MOC3 uint32 array out of bounds.");
                uint[] arr = new uint[count];
                for (int i = 0; i < count; i++) arr[i] = ReadU32(off + i * 4);
                return arr;
            }

            float[] ReadF32Array(uint sectionOff, int count)
            {
                if (count == 0) return [];
                int off = checked((int)sectionOff);
                Require(off >= 0 && checked((long)off + (long)count * 4L) <= data.Length, "MOC3 float array out of bounds.");
                float[] arr = new float[count];
                for (int i = 0; i < count; i++) arr[i] = ReadF32(off + i * 4);
                return arr;
            }

            bool[] ReadBool32Array(uint sectionOff, int count)
            {
                if (count == 0) return [];
                int off = checked((int)sectionOff);
                Require(off >= 0 && checked((long)off + (long)count * 4L) <= data.Length, "MOC3 bool32 array out of bounds.");
                bool[] arr = new bool[count];
                for (int i = 0; i < count; i++) arr[i] = ReadU32(off + i * 4) != 0;
                return arr;
            }

            byte[] ReadByteArray(uint sectionOff, int count)
            {
                if (count == 0) return [];
                int off = checked((int)sectionOff);
                Require(off >= 0 && checked((long)off + count) <= data.Length, "MOC3 byte array out of bounds.");
                return data.AsSpan(off, count).ToArray();
            }

            short[] ReadI16Array(uint sectionOff, int count)
            {
                if (count == 0) return [];
                int off = checked((int)sectionOff);
                Require(off >= 0 && checked((long)off + (long)count * 2L) <= data.Length, "MOC3 int16 array out of bounds.");
                short[] arr = new short[count];
                for (int i = 0; i < count; i++) arr[i] = ReadI16(off + i * 2);
                return arr;
            }

            string[] ReadIdArray(uint sectionOff, int count)
            {
                if (count == 0) return [];
                int off = checked((int)sectionOff);
                Require(off >= 0 && checked((long)off + (long)count * 64L) <= data.Length, "MOC3 ID array out of bounds.");
                string[] arr = new string[count];
                for (int i = 0; i < count; i++)
                {
                    ReadOnlySpan<byte> slot = data.AsSpan(off + i * 64, 64);
                    int nul = slot.IndexOf((byte)0);
                    arr[i] = Encoding.UTF8.GetString(nul >= 0 ? slot[..nul] : slot);
                }
                return arr;
            }

            uint[] offs = new uint[81];
            for (int i = 0; i < offs.Length; i++)
                offs[i] = ReadU32(SectionTableOffset + i * 4);

            int countOff = checked((int)offs[0]);
            Require(countOff >= 0 && countOff + 23 * 4 <= data.Length, "MOC3 CountInfo out of bounds.");
            int nParts = checked((int)ReadU32(countOff + 0 * 4));
            int nDefs = checked((int)ReadU32(countOff + 1 * 4));
            int nWarp = checked((int)ReadU32(countOff + 2 * 4));
            int nRot = checked((int)ReadU32(countOff + 3 * 4));
            int nMesh = checked((int)ReadU32(countOff + 4 * 4));
            int nParams = checked((int)ReadU32(countOff + 5 * 4));
            int nPartKf = checked((int)ReadU32(countOff + 6 * 4));
            int nWarpKf = checked((int)ReadU32(countOff + 7 * 4));
            int nRotKf = checked((int)ReadU32(countOff + 8 * 4));
            int nMeshKf = checked((int)ReadU32(countOff + 9 * 4));
            int nKfPos = checked((int)ReadU32(countOff + 10 * 4));
            int nParamBindIdx = checked((int)ReadU32(countOff + 11 * 4));
            int nKfBind = checked((int)ReadU32(countOff + 12 * 4));
            int nParamBind = checked((int)ReadU32(countOff + 13 * 4));
            int nKeys = checked((int)ReadU32(countOff + 14 * 4));
            int nUvs = checked((int)ReadU32(countOff + 15 * 4));
            int nPosIdx = checked((int)ReadU32(countOff + 16 * 4));
            int nMasks = checked((int)ReadU32(countOff + 17 * 4));

            Size(nMesh + nDefs + nParts + nParams, limits.MaxEntryCount);
            ct.ThrowIfCancellationRequested();

            int canvasOff = checked((int)offs[1]);
            Require(canvasOff >= 0 && canvasOff + 21 <= data.Length, "MOC3 CanvasInfo out of bounds.");

            var m = new Moc3Model
            {
                Version = version,
                PixelsPerUnit = ReadF32(canvasOff + 0),
                OriginX = ReadF32(canvasOff + 4),
                OriginY = ReadF32(canvasOff + 8),
                CanvasWidth = ReadF32(canvasOff + 12),
                CanvasHeight = ReadF32(canvasOff + 16),
                ReverseY = (data[canvasOff + 20] & 1) != 0,

                PartIds = ReadIdArray(offs[3], nParts),
                PartKfBindIdx = ReadI32Array(offs[4], nParts),
                PartKfBegin = ReadI32Array(offs[5], nParts),
                PartKfCount = ReadI32Array(offs[6], nParts),
                PartVisible = ReadBool32Array(offs[7], nParts),
                PartEnabled = ReadBool32Array(offs[8], nParts),
                PartParentIdx = ReadI32Array(offs[9], nParts),

                DefVisible = ReadBool32Array(offs[13], nDefs),
                DefEnabled = ReadBool32Array(offs[14], nDefs),
                DefParentPart = ReadI32Array(offs[15], nDefs),
                DefParentDef = ReadI32Array(offs[16], nDefs),
                DefTypes = ReadI32Array(offs[17], nDefs),
                DefSpecIdx = ReadI32Array(offs[18], nDefs),

                WarpKfBindIdx = ReadI32Array(offs[19], nWarp),
                WarpKfBegin = ReadI32Array(offs[20], nWarp),
                WarpKfCount = ReadI32Array(offs[21], nWarp),
                WarpVertCount = ReadI32Array(offs[22], nWarp),
                WarpRows = ReadI32Array(offs[23], nWarp),
                WarpCols = ReadI32Array(offs[24], nWarp),

                RotKfBindIdx = ReadI32Array(offs[25], nRot),
                RotKfBegin = ReadI32Array(offs[26], nRot),
                RotKfCount = ReadI32Array(offs[27], nRot),
                RotBaseAngles = ReadF32Array(offs[28], nRot),

                MeshIds = ReadIdArray(offs[33], nMesh),
                MeshKfBindIdx = ReadI32Array(offs[34], nMesh),
                MeshKfBegin = ReadI32Array(offs[35], nMesh),
                MeshKfCount = ReadI32Array(offs[36], nMesh),
                MeshVisible = ReadBool32Array(offs[37], nMesh),
                MeshEnabled = ReadBool32Array(offs[38], nMesh),
                MeshParentPart = ReadI32Array(offs[39], nMesh),
                MeshParentDef = ReadI32Array(offs[40], nMesh),
                MeshTextureNo = ReadU32Array(offs[41], nMesh),
                MeshDrawableFlags = ReadByteArray(offs[42], nMesh),
                MeshVertCount = ReadI32Array(offs[43], nMesh),
                MeshUvBegin = ReadI32Array(offs[44], nMesh),
                MeshPosIdxBegin = ReadI32Array(offs[45], nMesh),
                MeshPosIdxCount = ReadI32Array(offs[46], nMesh),
                MeshMaskBegin = ReadI32Array(offs[47], nMesh),
                MeshMaskCount = ReadI32Array(offs[48], nMesh),

                ParamIds = ReadIdArray(offs[50], nParams),
                ParamMax = ReadF32Array(offs[51], nParams),
                ParamMin = ReadF32Array(offs[52], nParams),
                ParamDefault = ReadF32Array(offs[53], nParams),

                PartKfDrawOrders = ReadF32Array(offs[58], nPartKf),

                WarpKfOpacities = ReadF32Array(offs[59], nWarpKf),
                WarpKfPosBegin = ReadI32Array(offs[60], nWarpKf),

                RotKfOpacities = ReadF32Array(offs[61], nRotKf),
                RotKfAngles = ReadF32Array(offs[62], nRotKf),
                RotKfOriginX = ReadF32Array(offs[63], nRotKf),
                RotKfOriginY = ReadF32Array(offs[64], nRotKf),
                RotKfScales = ReadF32Array(offs[65], nRotKf),
                RotKfReflectX = ReadBool32Array(offs[66], nRotKf),
                RotKfReflectY = ReadBool32Array(offs[67], nRotKf),

                MeshKfOpacities = ReadF32Array(offs[68], nMeshKf),
                MeshKfDrawOrders = ReadF32Array(offs[69], nMeshKf),
                MeshKfPosBegin = ReadI32Array(offs[70], nMeshKf),

                KeyformPositions = ReadF32Array(offs[71], nKfPos),
                ParamBindIndices = ReadI32Array(offs[72], nParamBindIdx),
                KfBindParamBegin = ReadI32Array(offs[73], nKfBind),
                KfBindParamCount = ReadI32Array(offs[74], nKfBind),
                ParamBindKeyBegin = ReadI32Array(offs[75], nParamBind),
                ParamBindKeyCount = ReadI32Array(offs[76], nParamBind),
                Keys = ReadF32Array(offs[77], nKeys),
                Uvs = ReadF32Array(offs[78], nUvs),
                PosIndices = ReadI16Array(offs[79], nPosIdx),
                DrawableMasks = ReadI32Array(offs[80], nMasks)
            };

            int[] paramBindSrcBegin = ReadI32Array(offs[56], nParams);
            int[] paramBindSrcCount = ReadI32Array(offs[57], nParams);
            m.ParamBindToParamIndex = new int[nParamBind];
            Array.Fill(m.ParamBindToParamIndex, -1);
            for (int p = 0; p < nParams; p++)
            {
                ct.ThrowIfCancellationRequested();
                m.ParamIndexById.TryAdd(m.ParamIds[p], p);
                int b = paramBindSrcBegin[p];
                int c = paramBindSrcCount[p];
                Require(c >= 0 && b >= 0 && checked((long)b + c) <= nParamBind, "MOC3 parameter binding range out of bounds.");
                for (int k = 0; k < c; k++)
                {
                    if ((k & 1023) == 0) ct.ThrowIfCancellationRequested();
                    m.ParamBindToParamIndex[b + k] = p;
                }
            }

            // Validate keyform binding indices, key ranges, and cross-array bounds before rendering.
            for (int kb = 0; kb < nKfBind; kb++)
            {
                ct.ThrowIfCancellationRequested();
                int pBeg = m.KfBindParamBegin[kb];
                int pCnt = m.KfBindParamCount[kb];
                Require(pCnt >= 0 && pBeg >= 0 && checked((long)pBeg + pCnt) <= nParamBindIdx, "MOC3 keyform binding parameter range out of bounds.");
                long product = 1;
                var seenParams = new HashSet<int>();
                for (int i = 0; i < pCnt; i++)
                {
                    int pbIdx = m.ParamBindIndices[pBeg + i];
                    Require((uint)pbIdx < (uint)nParamBind, "MOC3 parameter binding index out of bounds.");
                    int kBeg = m.ParamBindKeyBegin[pbIdx];
                    int kCnt = m.ParamBindKeyCount[pbIdx];
                    Require(kCnt > 0 && kBeg >= 0 && checked((long)kBeg + kCnt) <= nKeys, "MOC3 parameter key range out of bounds.");
                    int pIdx = m.ParamBindToParamIndex[pbIdx];
                    if (pIdx >= 0) Require(seenParams.Add(pIdx), "MOC3 keyform binding contains duplicate parameter.");
                    product = checked(product * kCnt);
                    Require(product <= 65536L, "MOC3 keyform binding combination product exceeds safety limit.");
                }
            }

            for (int w = 0; w < nWarp; w++)
            {
                ct.ThrowIfCancellationRequested();
                int vc = m.WarpVertCount[w];
                int kfB = m.WarpKfBegin[w], kfC = m.WarpKfCount[w];
                Require(vc >= 0 && kfB >= 0 && kfC >= 0 && checked((long)kfB + kfC) <= nWarpKf, "MOC3 warp deformer keyform range out of bounds.");
                for (int k = 0; k < kfC; k++)
                {
                    int pb = m.WarpKfPosBegin[kfB + k];
                    Require(pb >= 0 && checked((long)pb + (long)vc * 2L) <= nKfPos, "MOC3 warp keyform positions out of bounds.");
                }
            }

            for (int r = 0; r < nRot; r++)
            {
                ct.ThrowIfCancellationRequested();
                int kfB = m.RotKfBegin[r], kfC = m.RotKfCount[r];
                Require(kfB >= 0 && kfC >= 0 && checked((long)kfB + kfC) <= nRotKf, "MOC3 rotation deformer keyform range out of bounds.");
            }

            for (int mi = 0; mi < nMesh; mi++)
            {
                ct.ThrowIfCancellationRequested();
                int vc = m.MeshVertCount[mi];
                int uvB = m.MeshUvBegin[mi];
                int idxB = m.MeshPosIdxBegin[mi], idxC = m.MeshPosIdxCount[mi];
                int mskB = m.MeshMaskBegin[mi], mskC = m.MeshMaskCount[mi];
                int kfB = m.MeshKfBegin[mi], kfC = m.MeshKfCount[mi];
                Require(vc >= 0 && uvB >= 0 && checked((long)uvB + (long)vc * 2L) <= nUvs, "MOC3 mesh UV range out of bounds.");
                Require(idxB >= 0 && idxC >= 0 && checked((long)idxB + idxC) <= nPosIdx, "MOC3 mesh index range out of bounds.");
                Require(mskB >= 0 && mskC >= 0 && checked((long)mskB + mskC) <= nMasks, "MOC3 mesh mask range out of bounds.");
                Require(kfB >= 0 && kfC >= 0 && checked((long)kfB + kfC) <= nMeshKf, "MOC3 mesh keyform range out of bounds.");
                for (int k = 0; k < kfC; k++)
                {
                    int pb = m.MeshKfPosBegin[kfB + k];
                    Require(pb >= 0 && checked((long)pb + (long)vc * 2L) <= nKfPos, "MOC3 mesh keyform positions out of bounds.");
                }
            }

            for (int p = 0; p < nParts; p++)
                m.PartIndexById.TryAdd(m.PartIds[p], p);

            if (!float.IsFinite(m.PixelsPerUnit) || m.PixelsPerUnit <= 0f) m.PixelsPerUnit = 1000f;
            if (!float.IsFinite(m.CanvasWidth) || m.CanvasWidth <= 0f) m.CanvasWidth = 1024f;
            if (!float.IsFinite(m.CanvasHeight) || m.CanvasHeight <= 0f) m.CanvasHeight = 1024f;

            return m;
        }
    }

    // -------------------------------------------------------------------------
    // .motion3.json & .exp3.json Parsers & Curve Evaluators
    // -------------------------------------------------------------------------

    internal sealed class Motion3Clip(string name, float duration, float fps, List<Motion3Curve> curves)
    {
        public string Name { get; } = name;
        public float Duration { get; } = duration;
        public float Fps { get; } = fps;
        public List<Motion3Curve> Curves { get; } = curves;

        public static Motion3Clip Parse(string name, byte[] data)
        {
            int skip = data.AsSpan().StartsWith("\uFEFF"u8) ? 3 : 0;
            using var doc = JsonDocument.Parse(data.AsMemory(skip), new JsonDocumentOptions { MaxDepth = 16 });
            var root = doc.RootElement;

            float duration = 0f;
            float fps = 30f;
            if (root.TryGetProperty("Meta", out var meta) && meta.ValueKind == JsonValueKind.Object)
            {
                if (meta.TryGetProperty("Duration", out var dEl) && dEl.TryGetSingle(out float d)) duration = Math.Max(0f, d);
                if (meta.TryGetProperty("Fps", out var fEl) && fEl.TryGetSingle(out float f) && f > 0f) fps = f;
            }

            var curves = new List<Motion3Curve>();
            if (root.TryGetProperty("Curves", out var curvesEl) && curvesEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var cEl in curvesEl.EnumerateArray())
                {
                    if (cEl.ValueKind != JsonValueKind.Object) continue;
                    string target = cEl.TryGetProperty("Target", out var tEl) && tEl.ValueKind == JsonValueKind.String ? tEl.GetString()! : "Parameter";
                    string id = cEl.TryGetProperty("Id", out var iEl) && iEl.ValueKind == JsonValueKind.String ? iEl.GetString()! : string.Empty;
                    if (string.IsNullOrEmpty(id)) continue;

                    if (cEl.TryGetProperty("Segments", out var segEl) && segEl.ValueKind == JsonValueKind.Array)
                    {
                        var segs = new List<float>();
                        foreach (var v in segEl.EnumerateArray())
                        {
                            if (v.TryGetSingle(out float fv)) segs.Add(fv);
                        }
                        if (segs.Count >= 2)
                            curves.Add(new Motion3Curve(target, id, segs.ToArray()));
                    }
                }
            }

            return new Motion3Clip(name, duration, fps, curves);
        }
    }

    internal sealed class Motion3Curve(string target, string id, float[] segments)
    {
        public string Target { get; } = target;
        public string Id { get; } = id;

        public float Evaluate(float time)
        {
            if (segments.Length < 2) return 0f;
            float t0 = segments[0];
            float v0 = segments[1];
            if (time <= t0) return v0;

            int idx = 2;
            while (idx < segments.Length)
            {
                int segType = (int)segments[idx++];
                switch (segType)
                {
                    case 0: // Linear: t1, v1
                    {
                        if (idx + 1 >= segments.Length) return v0;
                        float t1 = segments[idx++];
                        float v1 = segments[idx++];
                        if (time <= t1)
                        {
                            float u = t1 > t0 ? (time - t0) / (t1 - t0) : 0f;
                            return v0 + (v1 - v0) * Math.Clamp(u, 0f, 1f);
                        }
                        t0 = t1; v0 = v1;
                        break;
                    }
                    case 1: // Bezier: cx1, cy1, cx2, cy2, t1, v1
                    {
                        if (idx + 5 >= segments.Length) return v0;
                        float cx1 = segments[idx++], cy1 = segments[idx++];
                        float cx2 = segments[idx++], cy2 = segments[idx++];
                        float t1 = segments[idx++], v1 = segments[idx++];
                        if (time <= t1)
                        {
                            float s = SolveCubicBezierTime(t0, cx1, cx2, t1, time);
                            float inv = 1f - s;
                            return inv * inv * inv * v0 + 3f * inv * inv * s * cy1 + 3f * inv * s * s * cy2 + s * s * s * v1;
                        }
                        t0 = t1; v0 = v1;
                        break;
                    }
                    case 2: // Stepped: t1, v1
                    {
                        if (idx + 1 >= segments.Length) return v0;
                        float t1 = segments[idx++];
                        float v1 = segments[idx++];
                        if (time < t1) return v0;
                        t0 = t1; v0 = v1;
                        break;
                    }
                    case 3: // InverseStepped: t1, v1
                    {
                        if (idx + 1 >= segments.Length) return v0;
                        float t1 = segments[idx++];
                        float v1 = segments[idx++];
                        if (time <= t1) return v1;
                        t0 = t1; v0 = v1;
                        break;
                    }
                    default:
                        return v0;
                }
            }

            return v0;
        }

        private static float SolveCubicBezierTime(float x0, float x1, float x2, float x3, float targetX)
        {
            if (x3 <= x0) return 0f;
            float lo = 0f, hi = 1f;
            for (int i = 0; i < 16; i++)
            {
                float mid = (lo + hi) * 0.5f;
                float inv = 1f - mid;
                float x = inv * inv * inv * x0 + 3f * inv * inv * mid * x1 + 3f * inv * mid * mid * x2 + mid * mid * mid * x3;
                if (x < targetX) lo = mid;
                else hi = mid;
            }
            return (lo + hi) * 0.5f;
        }
    }

    internal sealed record Expression3Param(string Id, float Value, string Blend);

    internal sealed class Expression3Data(string name, List<Expression3Param> parameters)
    {
        public string Name { get; } = name;
        public List<Expression3Param> Parameters { get; } = parameters;

        public static Expression3Data Parse(string name, byte[] data)
        {
            int skip = data.AsSpan().StartsWith("\uFEFF"u8) ? 3 : 0;
            using var doc = JsonDocument.Parse(data.AsMemory(skip), new JsonDocumentOptions { MaxDepth = 16 });
            var list = new List<Expression3Param>();
            if (doc.RootElement.TryGetProperty("Parameters", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in arr.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object) continue;
                    string id = item.TryGetProperty("Id", out var idEl) && idEl.ValueKind == JsonValueKind.String ? idEl.GetString()! : string.Empty;
                    float val = item.TryGetProperty("Value", out var valEl) && valEl.TryGetSingle(out float v) ? v : 0f;
                    string blend = item.TryGetProperty("Blend", out var bEl) && bEl.ValueKind == JsonValueKind.String ? bEl.GetString()! : "Add";
                    if (!string.IsNullOrEmpty(id)) list.Add(new Expression3Param(id, val, blend));
                }
            }
            return new Expression3Data(name, list);
        }
    }

    // -------------------------------------------------------------------------
    // Live2D Interactive Rendering Session
    // -------------------------------------------------------------------------

    private sealed class Live2DSession : ISkeletonAnimationSession
    {
        private readonly Live2DMoc3Renderer _provider;
        private readonly Moc3Model _m;
        private readonly List<SKBitmap> _textures;
        private readonly List<SKBitmap> _ownedBitmaps;
        private readonly Dictionary<string, Motion3Clip> _motions;
        private readonly Dictionary<string, Expression3Data> _expressions;
        private readonly ResourceLimits _limits;
        private readonly float[] _paramValues;
        private readonly float[] _partOpacities;
        private readonly float _frameScale = 1f;
        private readonly float _frameOffsetX;
        private readonly float _frameOffsetY;
        private int _disposed;

        public string EngineFamily => _provider.EngineFamily;
        public string FormatId => _provider.FormatId;
        public string DisplayName { get; }
        public int DefaultWidth { get; }
        public int DefaultHeight { get; }
        public IReadOnlyList<AnimationClipInfo> Animations { get; }
        public IReadOnlyList<string> SkinsOrExpressions { get; }
        public IReadOnlyDictionary<string, string> Metadata { get; }

        public Live2DSession(
            Live2DMoc3Renderer provider,
            string displayName,
            Moc3Model model,
            List<SKBitmap> textures,
            List<SKBitmap> ownedBitmaps,
            Dictionary<string, Motion3Clip> motions,
            List<AnimationClipInfo> animationList,
            Dictionary<string, Expression3Data> expressions,
            List<string> expressionNames,
            ResourceLimits limits,
            CancellationToken cancellationToken)
        {
            _provider = provider;
            DisplayName = displayName;
            _m = model;
            _textures = textures;
            _ownedBitmaps = ownedBitmaps;
            _motions = motions;
            _expressions = expressions;
            _limits = limits;
            Animations = animationList;
            SkinsOrExpressions = expressionNames;

            int maxDim = Math.Min(MaxRenderDimension, Math.Max(64, limits.MaxImageDimension));
            int rawW = Math.Clamp((int)MathF.Round(model.CanvasWidth), 64, maxDim);
            int rawH = Math.Clamp((int)MathF.Round(model.CanvasHeight), 64, maxDim);
            DefaultWidth = rawW;
            DefaultHeight = rawH;

            _paramValues = new float[model.ParamDefault.Length];
            _partOpacities = new float[model.PartIds.Length];

            // Compute a static setup-pose framing adjustment ONLY when the default pose extends outside
            // the declared canvas (e.g. game-camera battle sprites), keeping normal in-bounds models 1:1
            // and avoiding any frame-to-frame camera jitter during animation playback.
            (_frameScale, _frameOffsetX, _frameOffsetY) = ComputeSetupPoseFraming(cancellationToken);

            Metadata = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["live2d.mocVersion"] = model.Version.ToString(CultureInfo.InvariantCulture),
                ["live2d.parts"] = model.PartIds.Length.ToString(CultureInfo.InvariantCulture),
                ["live2d.deformers"] = model.DefTypes.Length.ToString(CultureInfo.InvariantCulture),
                ["live2d.artMeshes"] = model.MeshIds.Length.ToString(CultureInfo.InvariantCulture),
                ["live2d.parameters"] = model.ParamIds.Length.ToString(CultureInfo.InvariantCulture),
                ["live2d.textures"] = textures.Count.ToString(CultureInfo.InvariantCulture),
                ["live2d.motions"] = motions.Count.ToString(CultureInfo.InvariantCulture)
            };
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
                // Charge surface + readback buffer (2x RGBA8888) against MaxDecodedImageBytes.
                Size(checked((long)outW * outH * 8L), _limits.MaxDecodedImageBytes);

                // 1. Reset parameters & part opacities to defaults.
                Array.Copy(_m.ParamDefault, _paramValues, _paramValues.Length);
                Array.Fill(_partOpacities, 1f);

                // 2. Apply motion curves at timeSeconds.
                if (!string.IsNullOrEmpty(animationName) && _motions.TryGetValue(animationName, out var clip))
                {
                    float t = clip.Duration > 0f
                        ? (timeSeconds >= 0f && timeSeconds <= clip.Duration
                            ? timeSeconds
                            : (timeSeconds % clip.Duration + clip.Duration) % clip.Duration)
                        : 0f;
                    foreach (var curve in clip.Curves)
                    {
                        if (curve.Target.Equals("Parameter", StringComparison.OrdinalIgnoreCase) &&
                            _m.ParamIndexById.TryGetValue(curve.Id, out int pIdx))
                        {
                            _paramValues[pIdx] = Math.Clamp(curve.Evaluate(t), _m.ParamMin[pIdx], _m.ParamMax[pIdx]);
                        }
                        else if (curve.Target.Equals("PartOpacity", StringComparison.OrdinalIgnoreCase) &&
                                 _m.PartIndexById.TryGetValue(curve.Id, out int partIdx))
                        {
                            _partOpacities[partIdx] = Math.Clamp(curve.Evaluate(t), 0f, 1f);
                        }
                    }
                }

                // 3. Apply optional expression overrides.
                if (!string.IsNullOrEmpty(skinOrExpression) && _expressions.TryGetValue(skinOrExpression, out var exp))
                {
                    foreach (var p in exp.Parameters)
                    {
                        if (!_m.ParamIndexById.TryGetValue(p.Id, out int pIdx)) continue;
                        float cur = _paramValues[pIdx];
                        float next = p.Blend.ToLowerInvariant() switch
                        {
                            "overwrite" => p.Value,
                            "multiply" => cur * p.Value,
                            _ => cur + p.Value
                        };
                        _paramValues[pIdx] = Math.Clamp(next, _m.ParamMin[pIdx], _m.ParamMax[pIdx]);
                    }
                }

                // 4. Evaluate all WarpDeformers and RotationDeformers in local space.
                int nWarp = _m.WarpRows.Length;
                int nRot = _m.RotBaseAngles.Length;
                var warpGrids = new float[nWarp][];
                var warpOpacities = new float[nWarp];
                for (int w = 0; w < nWarp; w++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var weights = EvaluateKeyformWeights(_m.WarpKfBindIdx[w], _m.WarpKfBegin[w], _m.WarpKfCount[w]);
                    int vc = _m.WarpVertCount[w];
                    float[] grid = new float[vc * 2];
                    float op = 0f;
                    foreach (var (kfIdx, wt) in weights)
                    {
                        op += _m.WarpKfOpacities[kfIdx] * wt;
                        int pb = _m.WarpKfPosBegin[kfIdx];
                        for (int k = 0; k < vc * 2; k++)
                            grid[k] += _m.KeyformPositions[pb + k] * wt;
                    }
                    warpGrids[w] = grid;
                    warpOpacities[w] = op;
                }

                var rotParams = new RotEval[nRot];
                for (int r = 0; r < nRot; r++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var weights = EvaluateKeyformWeights(_m.RotKfBindIdx[r], _m.RotKfBegin[r], _m.RotKfCount[r]);
                    float op = 0f, ang = 0f, ox = 0f, oy = 0f, sc = 0f;
                    bool rx = false, ry = false;
                    float bestW = -1f;
                    foreach (var (kfIdx, wt) in weights)
                    {
                        op += _m.RotKfOpacities[kfIdx] * wt;
                        ang += _m.RotKfAngles[kfIdx] * wt;
                        ox += _m.RotKfOriginX[kfIdx] * wt;
                        oy += _m.RotKfOriginY[kfIdx] * wt;
                        sc += _m.RotKfScales[kfIdx] * wt;
                        if (wt > bestW)
                        {
                            bestW = wt;
                            rx = _m.RotKfReflectX[kfIdx];
                            ry = _m.RotKfReflectY[kfIdx];
                        }
                    }
                    rotParams[r] = new RotEval(op, ang - _m.RotBaseAngles[r], ox, oy, sc, rx, ry);
                }

                // 5. Evaluate ArtMeshes -> transformed canvas pixel positions, drawOrder, opacity.
                int nMesh = _m.MeshIds.Length;
                var evaluatedMeshes = new EvaluatedMesh?[nMesh];
                var drawList = new List<EvaluatedMesh>(nMesh);

                float scaleX = outW / _m.CanvasWidth;
                float scaleY = outH / _m.CanvasHeight;

                for (int mi = 0; mi < nMesh; mi++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!_m.MeshVisible[mi] || !_m.MeshEnabled[mi]) continue;
                    int vc = _m.MeshVertCount[mi];
                    int ic = _m.MeshPosIdxCount[mi];
                    if (vc < 3 || ic < 3) continue;

                    var weights = EvaluateKeyformWeights(_m.MeshKfBindIdx[mi], _m.MeshKfBegin[mi], _m.MeshKfCount[mi]);
                    float opacity = 0f;
                    float drawOrder = 0f;
                    float[] localPos = new float[vc * 2];
                    foreach (var (kfIdx, wt) in weights)
                    {
                        opacity += _m.MeshKfOpacities[kfIdx] * wt;
                        drawOrder += _m.MeshKfDrawOrders[kfIdx] * wt;
                        int pb = _m.MeshKfPosBegin[kfIdx];
                        for (int k = 0; k < vc * 2; k++)
                            localPos[k] += _m.KeyformPositions[pb + k] * wt;
                    }

                    opacity *= ComputePartOpacity(_m.MeshParentPart[mi]);
                    opacity *= ComputeDeformerOpacity(_m.MeshParentDef[mi], warpOpacities, rotParams);
                    opacity = Math.Clamp(opacity, 0f, 1f);
                    if (opacity <= 0.001f) continue;

                    var screenPts = new SKPoint[vc];
                    int parentDef = _m.MeshParentDef[mi];
                    for (int v = 0; v < vc; v++)
                    {
                        var (ux, uy) = TransformPointThroughDeformers(localPos[v * 2], localPos[v * 2 + 1], parentDef, warpGrids, rotParams);
                        float rawX = _m.OriginX + ux * _m.PixelsPerUnit;
                        float rawY = _m.ReverseY ? (_m.OriginY - uy * _m.PixelsPerUnit) : (_m.OriginY + uy * _m.PixelsPerUnit);
                        float px = (rawX * _frameScale + _frameOffsetX) * scaleX;
                        float py = (rawY * _frameScale + _frameOffsetY) * scaleY;
                        screenPts[v] = new SKPoint(px, py);
                    }

                    int texIdx = (int)_m.MeshTextureNo[mi];
                    SKBitmap? tex = (uint)texIdx < (uint)_textures.Count ? _textures[texIdx] : null;
                    float texW = tex?.Width ?? 1f;
                    float texH = tex?.Height ?? 1f;

                    var uvPts = new SKPoint[vc];
                    int uvBeg = _m.MeshUvBegin[mi];
                    for (int v = 0; v < vc; v++)
                    {
                        float u = _m.Uvs[uvBeg + v * 2];
                        float vCoord = _m.Uvs[uvBeg + v * 2 + 1];
                        uvPts[v] = new SKPoint(u * texW, vCoord * texH);
                    }

                    var indices = new ushort[ic];
                    int idxBeg = _m.MeshPosIdxBegin[mi];
                    for (int k = 0; k < ic; k++)
                    {
                        short raw = _m.PosIndices[idxBeg + k];
                        indices[k] = raw >= 0 && raw < vc ? (ushort)raw : (ushort)0;
                    }

                    var eval = new EvaluatedMesh(
                        mi,
                        drawOrder,
                        opacity,
                        tex,
                        _m.MeshDrawableFlags[mi],
                        screenPts,
                        uvPts,
                        indices,
                        _m.MeshMaskBegin[mi],
                        _m.MeshMaskCount[mi]);
                    evaluatedMeshes[mi] = eval;
                    drawList.Add(eval);
                }

                drawList.Sort(static (a, b) =>
                {
                    int cmp = a.DrawOrder.CompareTo(b.DrawOrder);
                    return cmp != 0 ? cmp : a.Index.CompareTo(b.Index);
                });

                // 6. Rasterize via SkiaSharp (Premul canvas -> straight-alpha RGBA8888 output).
                using var surface = SKSurface.Create(new SKImageInfo(outW, outH, SKColorType.Rgba8888, SKAlphaType.Premul));
                Require(surface is not null, "Failed to allocate Live2D Skia render surface.");
                var canvas = surface!.Canvas;
                canvas.Clear(SKColors.Transparent);

                foreach (var mesh in drawList)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (mesh.Texture is null) continue;

                    if (mesh.MaskCount > 0)
                    {
                        bool inverted = (mesh.Flags & 0x08) != 0;
                        int saveOuter = canvas.SaveLayer();
                        DrawArtMesh(canvas, mesh);

                        using var maskLayerPaint = new SKPaint { BlendMode = inverted ? SKBlendMode.DstOut : SKBlendMode.DstIn };
                        int saveMask = canvas.SaveLayer(maskLayerPaint);
                        for (int k = 0; k < mesh.MaskCount; k++)
                        {
                            int maskIdx = _m.DrawableMasks[mesh.MaskBegin + k];
                            if ((uint)maskIdx < (uint)evaluatedMeshes.Length && evaluatedMeshes[maskIdx] is { Texture: not null } maskMesh)
                                DrawArtMesh(canvas, maskMesh, forceNormalOpaque: false);
                        }
                        canvas.RestoreToCount(saveMask);
                        canvas.RestoreToCount(saveOuter);
                    }
                    else
                    {
                        DrawArtMesh(canvas, mesh);
                    }
                }

                using var snapshot = surface.Snapshot();
                byte[] straightRgba = new byte[checked(outW * outH * 4)];
                var dstInfo = new SKImageInfo(outW, outH, SKColorType.Rgba8888, SKAlphaType.Unpremul);
                GCHandle pin = GCHandle.Alloc(straightRgba, GCHandleType.Pinned);
                try
                {
                    Require(snapshot.ReadPixels(dstInfo, pin.AddrOfPinnedObject(), outW * 4, 0, 0), "Failed to read Live2D rendered pixels.");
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
                return Result<DecodedImage>.Fail(DiagnosticCode.MalformedData, $"Live2D 渲染失败：{ex.Message}", DisplayName);
            }
        }

        private (float Scale, float OffsetX, float OffsetY) ComputeSetupPoseFraming(CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            Array.Copy(_m.ParamDefault, _paramValues, _paramValues.Length);
            Array.Fill(_partOpacities, 1f);

            int nWarp = _m.WarpRows.Length;
            int nRot = _m.RotBaseAngles.Length;
            var warpGrids = new float[nWarp][];
            for (int w = 0; w < nWarp; w++)
            {
                ct.ThrowIfCancellationRequested();
                var weights = EvaluateKeyformWeights(_m.WarpKfBindIdx[w], _m.WarpKfBegin[w], _m.WarpKfCount[w]);
                int vc = _m.WarpVertCount[w];
                float[] grid = new float[vc * 2];
                foreach (var (kfIdx, wt) in weights)
                {
                    int pb = _m.WarpKfPosBegin[kfIdx];
                    for (int k = 0; k < vc * 2; k++)
                        grid[k] += _m.KeyformPositions[pb + k] * wt;
                }
                warpGrids[w] = grid;
            }

            var rotParams = new RotEval[nRot];
            for (int r = 0; r < nRot; r++)
            {
                var weights = EvaluateKeyformWeights(_m.RotKfBindIdx[r], _m.RotKfBegin[r], _m.RotKfCount[r]);
                float op = 0f, ang = 0f, ox = 0f, oy = 0f, sc = 0f;
                bool rx = false, ry = false;
                float bestW = -1f;
                foreach (var (kfIdx, wt) in weights)
                {
                    op += _m.RotKfOpacities[kfIdx] * wt;
                    ang += _m.RotKfAngles[kfIdx] * wt;
                    ox += _m.RotKfOriginX[kfIdx] * wt;
                    oy += _m.RotKfOriginY[kfIdx] * wt;
                    sc += _m.RotKfScales[kfIdx] * wt;
                    if (wt > bestW)
                    {
                        bestW = wt;
                        rx = _m.RotKfReflectX[kfIdx];
                        ry = _m.RotKfReflectY[kfIdx];
                    }
                }
                rotParams[r] = new RotEval(op, ang - _m.RotBaseAngles[r], ox, oy, sc, rx, ry);
            }

            float minX = float.PositiveInfinity, minY = float.PositiveInfinity;
            float maxX = float.NegativeInfinity, maxY = float.NegativeInfinity;
            for (int mi = 0; mi < _m.MeshIds.Length; mi++)
            {
                if (!_m.MeshVisible[mi] || !_m.MeshEnabled[mi]) continue;
                int vc = _m.MeshVertCount[mi];
                if (vc < 3) continue;
                var weights = EvaluateKeyformWeights(_m.MeshKfBindIdx[mi], _m.MeshKfBegin[mi], _m.MeshKfCount[mi]);
                float[] localPos = new float[vc * 2];
                foreach (var (kfIdx, wt) in weights)
                {
                    int pb = _m.MeshKfPosBegin[kfIdx];
                    for (int k = 0; k < vc * 2; k++)
                        localPos[k] += _m.KeyformPositions[pb + k] * wt;
                }
                int parentDef = _m.MeshParentDef[mi];
                for (int v = 0; v < vc; v++)
                {
                    var (ux, uy) = TransformPointThroughDeformers(localPos[v * 2], localPos[v * 2 + 1], parentDef, warpGrids, rotParams);
                    float rx = _m.OriginX + ux * _m.PixelsPerUnit;
                    float ry = _m.ReverseY ? (_m.OriginY - uy * _m.PixelsPerUnit) : (_m.OriginY + uy * _m.PixelsPerUnit);
                    if (float.IsFinite(rx) && float.IsFinite(ry))
                    {
                        if (rx < minX) minX = rx;
                        if (rx > maxX) maxX = rx;
                        if (ry < minY) minY = ry;
                        if (ry > maxY) maxY = ry;
                    }
                }
            }

            if (!float.IsFinite(minX) || maxX <= minX || maxY <= minY)
                return (1f, 0f, 0f);

            const float tol = 2f;
            bool outOfBounds = minX < -tol || minY < -tol || maxX > _m.CanvasWidth + tol || maxY > _m.CanvasHeight + tol;
            if (!outOfBounds)
                return (1f, 0f, 0f);

            float bw = maxX - minX;
            float bh = maxY - minY;
            float padX = _m.CanvasWidth * 0.06f;
            float padY = _m.CanvasHeight * 0.06f;
            float fitScale = MathF.Min((_m.CanvasWidth - 2f * padX) / bw, (_m.CanvasHeight - 2f * padY) / bh);
            fitScale = Math.Clamp(fitScale, 0.05f, 1.0f);
            float cx = (minX + maxX) * 0.5f;
            float cy = (minY + maxY) * 0.5f;
            return (fitScale, _m.CanvasWidth * 0.5f - cx * fitScale, _m.CanvasHeight * 0.5f - cy * fitScale);
        }

        private static void DrawArtMesh(SKCanvas canvas, EvaluatedMesh mesh, bool forceNormalOpaque = false)
        {
            if (mesh.Texture is null) return;
            using var shader = SKShader.CreateBitmap(mesh.Texture, SKShaderTileMode.Clamp, SKShaderTileMode.Clamp);
            using var paint = new SKPaint
            {
                Shader = shader,
                IsAntialias = true,
                Color = new SKColor(255, 255, 255, forceNormalOpaque ? (byte)255 : (byte)Math.Clamp((int)MathF.Round(mesh.Opacity * 255f), 0, 255)),
                BlendMode = forceNormalOpaque
                    ? SKBlendMode.SrcOver
                    : (mesh.Flags & 0x03) switch
                    {
                        1 => SKBlendMode.Plus,
                        2 => SKBlendMode.Multiply,
                        _ => SKBlendMode.SrcOver
                    }
            };

            using var verts = SKVertices.CreateCopy(SKVertexMode.Triangles, mesh.Positions, mesh.TexCoords, null, mesh.Indices);
            canvas.DrawVertices(verts, SKBlendMode.Modulate, paint);
        }

        private readonly record struct RotEval(float Opacity, float AngleDeg, float OriginX, float OriginY, float Scale, bool ReflectX, bool ReflectY);

        private sealed record EvaluatedMesh(
            int Index,
            float DrawOrder,
            float Opacity,
            SKBitmap? Texture,
            byte Flags,
            SKPoint[] Positions,
            SKPoint[] TexCoords,
            ushort[] Indices,
            int MaskBegin,
            int MaskCount);

        private float ComputePartOpacity(int partIdx)
        {
            float op = 1f;
            int guard = 0;
            while (partIdx >= 0 && partIdx < _m.PartIds.Length && guard++ < 64)
            {
                if (!_m.PartVisible[partIdx] || !_m.PartEnabled[partIdx]) return 0f;
                op *= _partOpacities[partIdx];
                partIdx = _m.PartParentIdx[partIdx];
            }
            return op;
        }

        private float ComputeDeformerOpacity(int defIdx, float[] warpOp, RotEval[] rotParams)
        {
            float op = 1f;
            int guard = 0;
            while (defIdx >= 0 && defIdx < _m.DefTypes.Length && guard++ < 64)
            {
                if (!_m.DefVisible[defIdx] || !_m.DefEnabled[defIdx]) return 0f;
                int spec = _m.DefSpecIdx[defIdx];
                if (_m.DefTypes[defIdx] == 0 && (uint)spec < (uint)warpOp.Length)
                    op *= warpOp[spec];
                else if (_m.DefTypes[defIdx] == 1 && (uint)spec < (uint)rotParams.Length)
                    op *= rotParams[spec].Opacity;
                defIdx = _m.DefParentDef[defIdx];
            }
            return op;
        }

        private (float X, float Y) TransformPointThroughDeformers(
            float x,
            float y,
            int defIdx,
            float[][] warpGrids,
            RotEval[] rotParams)
        {
            int guard = 0;
            while (defIdx >= 0 && defIdx < _m.DefTypes.Length && guard++ < 64)
            {
                int type = _m.DefTypes[defIdx];
                int spec = _m.DefSpecIdx[defIdx];
                int parentDef = _m.DefParentDef[defIdx];

                if (type == 0) // WarpDeformer
                {
                    (x, y) = EvalWarpGrid(warpGrids[spec], _m.WarpRows[spec], _m.WarpCols[spec], x, y);
                    defIdx = parentDef;
                }
                else // RotationDeformer
                {
                    var rot = rotParams[spec];
                    float rx = rot.ReflectX ? -x : x;
                    float ry = rot.ReflectY ? -y : y;
                    rx *= rot.Scale;
                    ry *= rot.Scale;

                    float angleDeg = rot.AngleDeg;
                    float ox = rot.OriginX;
                    float oy = rot.OriginY;

                    if (parentDef >= 0 && parentDef < _m.DefTypes.Length && _m.DefTypes[parentDef] == 0)
                    {
                        int pSpec = _m.DefSpecIdx[parentDef];
                        var (wox, woy) = EvalWarpGrid(warpGrids[pSpec], _m.WarpRows[pSpec], _m.WarpCols[pSpec], ox, oy);
                        var (wux, wuy) = EvalWarpGrid(warpGrids[pSpec], _m.WarpRows[pSpec], _m.WarpCols[pSpec], ox, oy + 0.01f);
                        float localWarpRad = MathF.Atan2(wuy - woy, wux - wox) - MathF.PI * 0.5f;
                        float totalRad = -angleDeg * (MathF.PI / 180f) + localWarpRad;
                        float c = MathF.Cos(totalRad), s = MathF.Sin(totalRad);
                        x = wox + rx * c - ry * s;
                        y = woy + rx * s + ry * c;
                        defIdx = _m.DefParentDef[parentDef];
                    }
                    else
                    {
                        float rad = -angleDeg * (MathF.PI / 180f);
                        float c = MathF.Cos(rad), s = MathF.Sin(rad);
                        x = ox + rx * c - ry * s;
                        y = oy + rx * s + ry * c;
                        defIdx = parentDef;
                    }
                }
            }
            return (x, y);
        }

        private static (float X, float Y) EvalWarpGrid(float[] grid, int rows, int cols, float u, float v)
        {
            if (rows <= 0 || cols <= 0 || grid.Length < (rows + 1) * (cols + 1) * 2)
                return (u, v);

            float fx = u * cols;
            float fy = v * rows;
            int cx = Math.Clamp((int)MathF.Floor(fx), 0, cols - 1);
            int cy = Math.Clamp((int)MathF.Floor(fy), 0, rows - 1);
            float tx = fx - cx;
            float ty = fy - cy;

            int stride = cols + 1;
            int i00 = (cy * stride + cx) * 2;
            int i10 = (cy * stride + cx + 1) * 2;
            int i01 = ((cy + 1) * stride + cx) * 2;
            int i11 = ((cy + 1) * stride + cx + 1) * 2;

            float topX = grid[i00] + (grid[i10] - grid[i00]) * tx;
            float topY = grid[i00 + 1] + (grid[i10 + 1] - grid[i00 + 1]) * tx;
            float botX = grid[i01] + (grid[i11] - grid[i01]) * tx;
            float botY = grid[i01 + 1] + (grid[i11 + 1] - grid[i01 + 1]) * tx;

            return (topX + (botX - topX) * ty, topY + (botY - topY) * ty);
        }

        private List<(int KeyformIndex, float Weight)> EvaluateKeyformWeights(int kfBindIdx, int kfBegin, int kfCount)
        {
            if (kfCount <= 1 || kfBindIdx < 0 || kfBindIdx >= _m.KfBindParamBegin.Length)
                return [(kfBegin, 1f)];

            int pBegin = _m.KfBindParamBegin[kfBindIdx];
            int pCount = _m.KfBindParamCount[kfBindIdx];
            if (pCount <= 0)
                return [(kfBegin, 1f)];

            var active = new List<(int Offset, float Weight)> { (0, 1f) };
            int stride = 1;

            for (int i = 0; i < pCount; i++)
            {
                int pbIdx = _m.ParamBindIndices[pBegin + i];
                int kBegin = _m.ParamBindKeyBegin[pbIdx];
                int kCount = _m.ParamBindKeyCount[pbIdx];
                if (kCount <= 0) continue;

                int paramIdx = _m.ParamBindToParamIndex[pbIdx];
                float val = (uint)paramIdx < (uint)_paramValues.Length ? _paramValues[paramIdx] : 0f;

                int lo = 0, hi = 0;
                float t = 0f;
                if (kCount > 1)
                {
                    if (val <= _m.Keys[kBegin])
                    {
                        lo = hi = 0;
                        t = 0f;
                    }
                    else if (val >= _m.Keys[kBegin + kCount - 1])
                    {
                        lo = hi = kCount - 1;
                        t = 0f;
                    }
                    else
                    {
                        for (int k = 0; k < kCount - 1; k++)
                        {
                            float k0 = _m.Keys[kBegin + k];
                            float k1 = _m.Keys[kBegin + k + 1];
                            if (val >= k0 && val <= k1)
                            {
                                lo = k;
                                hi = k + 1;
                                t = k1 > k0 ? (val - k0) / (k1 - k0) : 0f;
                                break;
                            }
                        }
                    }
                }

                var next = new List<(int Offset, float Weight)>(Math.Min(4096, active.Count * (lo == hi ? 1 : 2)));
                foreach (var (off, wt) in active)
                {
                    if (lo == hi || t <= 0.00001f)
                    {
                        next.Add((checked(off + lo * stride), wt));
                    }
                    else if (t >= 0.99999f)
                    {
                        next.Add((checked(off + hi * stride), wt));
                    }
                    else
                    {
                        next.Add((checked(off + lo * stride), wt * (1f - t)));
                        next.Add((checked(off + hi * stride), wt * t));
                    }
                    Require(next.Count <= 4096, "MOC3 keyform interpolation active combination limit exceeded.");
                }
                active = next;
                stride = checked(stride * kCount);
            }

            var result = new List<(int, float)>(active.Count);
            foreach (var (off, wt) in active)
            {
                int idx = kfBegin + off;
                if (idx >= kfBegin && idx < kfBegin + kfCount)
                    result.Add((idx, wt));
            }
            if (result.Count == 0) result.Add((kfBegin, 1f));
            return result;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            foreach (var bmp in _ownedBitmaps)
                bmp.Dispose();
            _ownedBitmaps.Clear();
            _textures.Clear();
        }
    }
}
