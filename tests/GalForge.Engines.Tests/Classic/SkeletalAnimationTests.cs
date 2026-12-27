using System.Buffers.Binary;
using SkiaSharp;

namespace GalForge.Engines.Tests.Classic;

public sealed class SkeletalAnimationTests
{
    private sealed class MemoryCompanionResolver(Dictionary<string, byte[]> files) : ICompanionResolver
    {
        public ValueTask<Result<IBinarySource>> TryOpenCompanionAsync(string relativeName, OperationContext context)
        {
            if (files.TryGetValue(relativeName, out byte[]? data))
                return ValueTask.FromResult(Result<IBinarySource>.Ok(new MemoryBinarySource(data)));
            return ValueTask.FromResult(Result<IBinarySource>.Fail(DiagnosticCode.MissingCompanion, relativeName, relativeName));
        }

        public ValueTask<IReadOnlyList<string>> ListSiblingsAsync(string directoryRelativePath, CancellationToken cancellationToken = default)
            => ValueTask.FromResult<IReadOnlyList<string>>(files.Keys.ToArray());
    }

    private static byte[] MakeSolidPng(int width, int height, SKColor color)
    {
        using var bmp = new SKBitmap(width, height, SKColorType.Rgba8888, SKAlphaType.Unpremul);
        bmp.Erase(color);
        using var img = SKImage.FromBitmap(bmp);
        using var data = img.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    /// <summary>
    /// Builds a minimal valid Cubism 3.3 (v2) MOC3 file with:
    /// - 1 Part ("Part0")
    /// - 1 RotationDeformer ("Rot0") bound to ParamAngle (-30..30) with 2 keyframes (origin shift + angle)
    /// - 1 ArtMesh ("Mesh0") quad (4 vertices, 2 triangles) parented to Rot0
    /// </summary>
    private static byte[] BuildSyntheticMoc3()
    {
        var buf = new List<byte>();
        void Align4() { while ((buf.Count & 3) != 0) buf.Add(0); }
        uint Mark() { Align4(); return (uint)buf.Count; }
        void WriteU32(uint v) => buf.AddRange(BitConverter.GetBytes(v));
        void WriteI32(int v) => buf.AddRange(BitConverter.GetBytes(v));
        void WriteI16(short v) => buf.AddRange(BitConverter.GetBytes(v));
        void WriteF32(float v) => buf.AddRange(BitConverter.GetBytes(v));
        void WriteId64(string id)
        {
            byte[] slot = new byte[64];
            Encoding.UTF8.GetBytes(id).CopyTo(slot, 0);
            buf.AddRange(slot);
        }

        // 0x00..0x3F: 64-byte header
        buf.AddRange("MOC3"u8);
        buf.Add(2); // version 2 (v3.3)
        buf.Add(0); // little-endian
        buf.AddRange(new byte[58]);

        // 0x40..: 81 uint32 section offsets (placeholder)
        int tablePos = buf.Count;
        uint[] offs = new uint[81];
        for (int i = 0; i < 81; i++) WriteU32(0);

        // [0] CountInfo (23 uint32)
        offs[0] = Mark();
        uint[] counts =
        [
            1, // 0: parts
            1, // 1: deformers
            0, // 2: warpDeformers
            1, // 3: rotationDeformers
            1, // 4: artMeshes
            1, // 5: parameters
            1, // 6: partKeyforms
            0, // 7: warpDeformerKeyforms
            2, // 8: rotationDeformerKeyforms
            1, // 9: artMeshKeyforms
            8, // 10: keyformPositions (4 vertices * 2 floats)
            1, // 11: parameterBindingIndices
            2, // 12: keyformBindings (0=unbound, 1=ParamAngle)
            1, // 13: parameterBindings
            2, // 14: keys (-30, +30)
            8, // 15: uvs (4 vertices * 2 floats)
            6, // 16: positionIndices (2 triangles)
            0, // 17: drawableMasks
            0, 0, 0, 0, 0
        ];
        foreach (uint c in counts) WriteU32(c);

        // [1] CanvasInfo (64 bytes)
        offs[1] = Mark();
        WriteF32(100f); // ppu
        WriteF32(64f);  // originX
        WriteF32(64f);  // originY
        WriteF32(128f); // canvasWidth
        WriteF32(128f); // canvasHeight
        buf.Add(0);     // ReverseY = false
        buf.AddRange(new byte[43]);

        // Parts [2..9]
        offs[2] = Mark(); buf.AddRange(new byte[8]);
        offs[3] = Mark(); WriteId64("Part0");
        offs[4] = Mark(); WriteI32(0);
        offs[5] = Mark(); WriteI32(0);
        offs[6] = Mark(); WriteI32(1);
        offs[7] = Mark(); WriteU32(1); // visible
        offs[8] = Mark(); WriteU32(1); // enabled
        offs[9] = Mark(); WriteI32(-1);

        // Deformers [10..18]
        offs[10] = Mark(); buf.AddRange(new byte[8]);
        offs[11] = Mark(); WriteId64("Rot0");
        offs[12] = Mark(); WriteI32(1);
        offs[13] = Mark(); WriteU32(1); // visible
        offs[14] = Mark(); WriteU32(1); // enabled
        offs[15] = Mark(); WriteI32(0); // parentPart
        offs[16] = Mark(); WriteI32(-1); // parentDef
        offs[17] = Mark(); WriteU32(1); // type = Rotation
        offs[18] = Mark(); WriteI32(0); // specIdx = 0

        // WarpDeformers [19..24] (0 count)
        for (int i = 19; i <= 24; i++) offs[i] = Mark();

        // RotationDeformers [25..28]
        offs[25] = Mark(); WriteI32(1); // kfBindIdx = 1
        offs[26] = Mark(); WriteI32(0); // kfBegin = 0
        offs[27] = Mark(); WriteI32(2); // kfCount = 2
        offs[28] = Mark(); WriteF32(0f); // baseAngle = 0

        // ArtMeshes [29..48]
        for (int i = 29; i <= 32; i++) { offs[i] = Mark(); buf.AddRange(new byte[8]); }
        offs[33] = Mark(); WriteId64("Mesh0");
        offs[34] = Mark(); WriteI32(0); // kfBindIdx = 0
        offs[35] = Mark(); WriteI32(0); // kfBegin = 0
        offs[36] = Mark(); WriteI32(1); // kfCount = 1
        offs[37] = Mark(); WriteU32(1); // visible
        offs[38] = Mark(); WriteU32(1); // enabled
        offs[39] = Mark(); WriteI32(0); // parentPart
        offs[40] = Mark(); WriteI32(0); // parentDef = Rot0
        offs[41] = Mark(); WriteU32(0); // tex 0
        offs[42] = Mark(); buf.Add(0); Align4(); // flags
        offs[43] = Mark(); WriteI32(4); // vertCount
        offs[44] = Mark(); WriteI32(0); // uvBegin
        offs[45] = Mark(); WriteI32(0); // posIdxBegin
        offs[46] = Mark(); WriteI32(6); // posIdxCount
        offs[47] = Mark(); WriteI32(0); // maskBegin
        offs[48] = Mark(); WriteI32(0); // maskCount

        // Parameters [49..57]
        offs[49] = Mark(); buf.AddRange(new byte[8]);
        offs[50] = Mark(); WriteId64("ParamAngle");
        offs[51] = Mark(); WriteF32(30f);  // max
        offs[52] = Mark(); WriteF32(-30f); // min
        offs[53] = Mark(); WriteF32(-30f); // default = -30 (kf0)
        offs[54] = Mark(); WriteU32(0);
        offs[55] = Mark(); WriteU32(0);
        offs[56] = Mark(); WriteI32(0); // paramBindSrcBegin
        offs[57] = Mark(); WriteI32(1); // paramBindSrcCount

        // PartKeyforms [58]
        offs[58] = Mark(); WriteF32(500f);

        // WarpKeyforms [59..60] (0 count)
        offs[59] = Mark(); offs[60] = Mark();

        // RotKeyforms [61..67] (2 keyforms: kf0 at origin (-0.3, 0), kf1 at origin (+0.3, 0))
        offs[61] = Mark(); WriteF32(1f); WriteF32(1f);    // opacities
        offs[62] = Mark(); WriteF32(0f); WriteF32(45f);   // angles
        offs[63] = Mark(); WriteF32(-0.3f); WriteF32(0.3f); // originX
        offs[64] = Mark(); WriteF32(0f); WriteF32(0f);    // originY
        offs[65] = Mark(); WriteF32(1f); WriteF32(1f);    // scales
        offs[66] = Mark(); WriteU32(0); WriteU32(0);      // reflectX
        offs[67] = Mark(); WriteU32(0); WriteU32(0);      // reflectY

        // ArtMeshKeyforms [68..70]
        offs[68] = Mark(); WriteF32(1f);   // opacity
        offs[69] = Mark(); WriteF32(500f); // drawOrder
        offs[70] = Mark(); WriteI32(0);    // posBegin

        // KeyformPositions [71] (4 vertices: 0.2x0.2 square centered at (0,0))
        offs[71] = Mark();
        float[] verts = [-0.15f, -0.15f, 0.15f, -0.15f, 0.15f, 0.15f, -0.15f, 0.15f];
        foreach (float f in verts) WriteF32(f);

        // ParamBindIndices [72]
        offs[72] = Mark(); WriteI32(0);

        // KeyformBindings [73..74] (0: count=0; 1: begin=0, count=1)
        offs[73] = Mark(); WriteI32(0); WriteI32(0);
        offs[74] = Mark(); WriteI32(0); WriteI32(1);

        // ParameterBindings [75..76] (0: begin=0, count=2)
        offs[75] = Mark(); WriteI32(0);
        offs[76] = Mark(); WriteI32(2);

        // Keys [77]
        offs[77] = Mark(); WriteF32(-30f); WriteF32(30f);

        // UVs [78]
        offs[78] = Mark();
        float[] uvs = [0f, 0f, 1f, 0f, 1f, 1f, 0f, 1f];
        foreach (float f in uvs) WriteF32(f);

        // PosIndices [79]
        offs[79] = Mark();
        short[] tris = [0, 1, 2, 0, 2, 3];
        foreach (short idx in tris) WriteI16(idx);

        // DrawableMasks [80]
        offs[80] = Mark();

        byte[] result = buf.ToArray();
        for (int i = 0; i < 81; i++)
            BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(tablePos + i * 4, 4), offs[i]);
        return result;
    }

    [Fact]
    public async Task Live2DRendererEvaluatesMotionAndExpressionOnSyntheticModel3()
    {
        byte[] moc = BuildSyntheticMoc3();
        byte[] tex = MakeSolidPng(32, 32, new SKColor(220, 40, 60, 255));
        byte[] model3 = Encoding.UTF8.GetBytes("""
        {
          "Version": 3,
          "FileReferences": {
            "Moc": "hero.moc3",
            "Textures": ["tex0.png"],
            "Motions": { "Idle": [{ "File": "idle.motion3.json" }] },
            "Expressions": [{ "Name": "Shift", "File": "shift.exp3.json" }]
          }
        }
        """);
        byte[] motion3 = Encoding.UTF8.GetBytes("""
        {
          "Version": 3,
          "Meta": { "Duration": 1.0, "Fps": 30.0 },
          "Curves": [
            { "Target": "Parameter", "Id": "ParamAngle", "Segments": [0.0, -30.0, 0, 1.0, 30.0] }
          ]
        }
        """);
        byte[] exp3 = Encoding.UTF8.GetBytes("""
        {
          "Type": "Live2D Expression",
          "Parameters": [{ "Id": "ParamAngle", "Value": 30.0, "Blend": "Overwrite" }]
        }
        """);

        var resolver = new MemoryCompanionResolver(new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase)
        {
            ["hero.moc3"] = moc,
            ["tex0.png"] = tex,
            ["idle.motion3.json"] = motion3,
            ["shift.exp3.json"] = exp3
        });

        var renderer = new Live2DMoc3Renderer();
        using var src = new MemoryBinarySource(model3);
        Assert.True(renderer.Probe("hero.model3.json", src, Default.Limits).IsMatch);

        var opened = await renderer.OpenAnimationAsync("hero.model3.json", src, Default.WithCompanionResolver(resolver));
        Assert.True(opened.IsSuccess, opened.Error?.Message);
        using var session = opened.Value;

        Assert.Contains(session.Animations, a => a.Name == "Idle");
        Assert.Contains("Shift", session.SkinsOrExpressions);

        using var f0 = session.RenderFrame("Idle", null, 0f).Value;
        using var f1 = session.RenderFrame("Idle", null, 0.99f).Value;
        using var fExp = session.RenderFrame(null, "Shift", 0f).Value;

        // At t=0 (ParamAngle=-30), square sits near left side (x=34, y=64); at t=0.99 (ParamAngle~+30), near right side (x=94, y=64).
        int leftIdx = (64 * 128 + 34) * 4;
        int rightIdx = (64 * 128 + 94) * 4;
        Assert.True(f0.Pixels[leftIdx + 3] > 200 && f0.Pixels[leftIdx] > 180, "Expected red sprite on left at t=0.");
        Assert.Equal(0, f0.Pixels[rightIdx + 3]);

        Assert.Equal(0, f1.Pixels[leftIdx + 3]);
        Assert.True(f1.Pixels[rightIdx + 3] > 200 && f1.Pixels[rightIdx] > 180, "Expected red sprite on right at t=0.99.");

        // Expression "Shift" overrides ParamAngle to +30 even without motion!
        Assert.True(fExp.Pixels[rightIdx + 3] > 200, "Expected expression override to shift sprite right.");
    }

    [Fact]
    public async Task SpineJsonRendererEvaluatesBonesRegionsMeshesAndAnimation()
    {
        byte[] pagePng = MakeSolidPng(64, 64, new SKColor(40, 180, 240, 255));
        byte[] atlas = Encoding.UTF8.GetBytes("""
        hero.png
        size: 64,64
        format: RGBA8888
        filter: Linear,Linear
        repeat: none
        body
          rotate: false
          xy: 0, 0
          size: 32, 32
          orig: 32, 32
          offset: 0, 0
          index: -1
        """);
        byte[] spineJson = Encoding.UTF8.GetBytes("""
        {
          "skeleton": { "spine": "4.1.0", "x": -100, "y": -100, "width": 200, "height": 200 },
          "bones": [
            { "name": "root" },
            { "name": "mover", "parent": "root", "x": -40, "y": 0 }
          ],
          "slots": [
            { "name": "body_slot", "bone": "mover", "attachment": "body" }
          ],
          "skins": [
            {
              "name": "default",
              "attachments": {
                "body_slot": {
                  "body": { "type": "region", "x": 0, "y": 0, "width": 32, "height": 32 }
                }
              }
            }
          ],
          "animations": {
            "move": {
              "bones": {
                "mover": {
                  "translate": [
                    { "time": 0, "x": 0, "y": 0 },
                    { "time": 1, "x": 80, "y": 0 }
                  ]
                }
              }
            }
          }
        }
        """);

        var resolver = new MemoryCompanionResolver(new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase)
        {
            ["hero.atlas"] = atlas,
            ["hero.png"] = pagePng
        });

        var renderer = new SpineSkeletonRenderer();
        using var src = new MemoryBinarySource(spineJson);
        Assert.True(renderer.Probe("hero.json", src, Default.Limits).IsMatch);

        var opened = await renderer.OpenAnimationAsync("hero.json", src, Default.WithCompanionResolver(resolver));
        Assert.True(opened.IsSuccess, opened.Error?.Message);
        using var session = opened.Value;

        Assert.Contains(session.Animations, a => a.Name == "move");
        using var f0 = session.RenderFrame("move", "default", 0f, 200, 200).Value;
        using var f1 = session.RenderFrame("move", "default", 1f, 200, 200).Value;

        // Compute horizontal center of non-transparent pixels in f0 vs f1
        static double CenterX(DecodedImage img)
        {
            double sum = 0; long cnt = 0;
            for (int y = 0; y < img.Height; y++)
            for (int x = 0; x < img.Width; x++)
            {
                if (img.Pixels[(y * img.Width + x) * 4 + 3] > 128)
                {
                    sum += x; cnt++;
                }
            }
            Assert.True(cnt > 100, "Expected rendered Spine pixels.");
            return sum / cnt;
        }

        double cx0 = CenterX(f0);
        double cx1 = CenterX(f1);
        Assert.True(cx1 - cx0 > 40.0, $"Expected Spine bone translation rightwards (cx0={cx0:F1}, cx1={cx1:F1}).");

        // Also verify IImageDecoder static preview path
        using var src2 = new MemoryBinarySource(spineJson);
        var decoded = await renderer.DecodeAsync("hero.json", src2, Default.WithCompanionResolver(resolver));
        Assert.True(decoded.IsSuccess, decoded.Error?.Message);
        Assert.Single(decoded.Value.Images);
    }

    [Fact]
    public async Task SpineBinarySkelRendererParsesAndRendersV4Skeleton()
    {
        byte[] pagePng = MakeSolidPng(64, 64, new SKColor(60, 220, 90, 255));
        byte[] atlas = Encoding.UTF8.GetBytes("""
        unit.png
        size: 64,64
        format: RGBA8888
        filter: Linear,Linear
        repeat: none
        plate
          rotate: false
          xy: 0, 0
          size: 40, 40
          orig: 40, 40
          offset: 0, 0
          index: -1
        """);

        // Build minimal valid Spine 4.1 binary .skel
        var ms = new MemoryStream();
        void WriteVarInt(int v)
        {
            uint u = (uint)v;
            while (u >= 0x80) { ms.WriteByte((byte)((u & 0x7F) | 0x80)); u >>= 7; }
            ms.WriteByte((byte)u);
        }
        void WriteStr(string? s)
        {
            if (s is null) { ms.WriteByte(0); return; }
            byte[] b = Encoding.UTF8.GetBytes(s);
            WriteVarInt(b.Length + 1);
            ms.Write(b);
        }
        void WriteF32BE(float f)
        {
            Span<byte> b = stackalloc byte[4];
            BinaryPrimitives.WriteInt32BigEndian(b, BitConverter.SingleToInt32Bits(f));
            ms.Write(b);
        }
        void WriteU32BE(uint u)
        {
            Span<byte> b = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(b, u);
            ms.Write(b);
        }

        ms.Write(new byte[8]); // 64-bit hash
        WriteStr("4.1.0");
        WriteF32BE(-50f); WriteF32BE(-50f); WriteF32BE(100f); WriteF32BE(100f); // x,y,w,h
        ms.WriteByte(0); // nonessential = false

        // String table: 1 entry ("plate" -> index 1)
        WriteVarInt(1);
        WriteStr("plate");

        // Bones: 1 root bone
        WriteVarInt(1);
        WriteStr("root");
        WriteF32BE(0); WriteF32BE(0); WriteF32BE(0); // rot, x, y
        WriteF32BE(1); WriteF32BE(1); WriteF32BE(0); WriteF32BE(0); // sx, sy, shx, shy
        WriteF32BE(0); // length
        WriteVarInt(0); // transformMode
        ms.WriteByte(0); // skinRequired

        // Slots: 1 slot
        WriteVarInt(1);
        WriteStr("slot0");
        WriteVarInt(0); // bone 0
        WriteU32BE(0xFFFFFFFFu); // rgba
        WriteU32BE(0u); // dark
        WriteVarInt(1); // attachment = strings[0] ("plate")
        WriteVarInt(0); // blend = normal

        // Constraints: 0 ik, 0 transform, 0 path
        WriteVarInt(0); WriteVarInt(0); WriteVarInt(0);

        // Default skin: 1 slot (slot 0), 1 region attachment ("plate")
        WriteVarInt(1); // slotCount
        WriteVarInt(0); // slotIdx
        WriteVarInt(1); // attCount
        WriteVarInt(1); // keyName = "plate"
        WriteVarInt(1); // name = "plate"
        ms.WriteByte(0); // type = Region
        WriteVarInt(1); // path = "plate"
        WriteF32BE(0); WriteF32BE(0); WriteF32BE(0); // rot, x, y
        WriteF32BE(1); WriteF32BE(1); WriteF32BE(40); WriteF32BE(40); // sx, sy, w, h
        WriteU32BE(0xFFFFFFFFu);

        // Named skins: 0
        WriteVarInt(0);

        // Events: 0
        WriteVarInt(0);

        // Animations: 1 ("slide") with bone 0 TranslateX timeline: 0.0 -> 0, 1.0 -> +40
        WriteVarInt(1); // animCount
        WriteStr("slide");
        WriteVarInt(1); // numTimelines
        WriteVarInt(0); // slot timelines
        WriteVarInt(1); // bone timelines (1 bone)
        WriteVarInt(0); // boneIdx = 0
        WriteVarInt(1); // tlCount = 1
        ms.WriteByte(2); // tlType = 2 (TranslateX)
        WriteVarInt(2); // frameCount = 2
        WriteVarInt(0); // bezierCount = 0
        WriteF32BE(0f); WriteF32BE(0f); ms.WriteByte(0); // frame 0: t=0, v=0, linear
        WriteF32BE(1f); WriteF32BE(40f);                 // frame 1: t=1, v=40
        WriteVarInt(0); WriteVarInt(0); WriteVarInt(0); // ik, transform, path
        WriteVarInt(0); // deform skins
        WriteVarInt(0); // drawOrder
        WriteVarInt(0); // events

        var resolver = new MemoryCompanionResolver(new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase)
        {
            ["unit.atlas"] = atlas,
            ["unit.png"] = pagePng
        });

        var renderer = new SpineSkeletonRenderer();
        byte[] skelBytes = ms.ToArray();
        using var src = new MemoryBinarySource(skelBytes);
        Assert.True(renderer.Probe("unit.skel", src, Default.Limits).IsMatch);

        var opened = await renderer.OpenAnimationAsync("unit.skel", src, Default.WithCompanionResolver(resolver));
        Assert.True(opened.IsSuccess, opened.Error?.Message);
        using var session = opened.Value;
        Assert.Contains(session.Animations, a => a.Name == "slide");

        using var f0 = session.RenderFrame("slide", "default", 0f, 128, 128).Value;
        using var f1 = session.RenderFrame("slide", "default", 1f, 128, 128).Value;

        static double CenterX(DecodedImage img)
        {
            double sum = 0; long cnt = 0;
            for (int y = 0; y < img.Height; y++)
            for (int x = 0; x < img.Width; x++)
            {
                if (img.Pixels[(y * img.Width + x) * 4 + 3] > 128)
                {
                    sum += x; cnt++;
                }
            }
            Assert.True(cnt > 50, "Expected rendered Spine binary pixels.");
            return sum / cnt;
        }

        double cx0 = CenterX(f0);
        double cx1 = CenterX(f1);
        Assert.True(cx1 - cx0 > 15.0, $"Expected animated Spine .skel bone to shift right (cx0={cx0:F1}, cx1={cx1:F1}).");
    }

    [Fact]
    public async Task Live2DEnforcesTextureDimensionAndDecodedMemoryBudgets()
    {
        byte[] moc = BuildSyntheticMoc3();
        byte[] tex = MakeSolidPng(64, 64, new SKColor(100, 150, 200, 255));
        byte[] model3 = Encoding.UTF8.GetBytes("""
        {
          "Version": 3,
          "FileReferences": { "Moc": "hero.moc3", "Textures": ["tex0.png"] }
        }
        """);
        var resolver = new MemoryCompanionResolver(new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase)
        {
            ["hero.moc3"] = moc,
            ["tex0.png"] = tex
        });

        var renderer = new Live2DMoc3Renderer();
        using var src = new MemoryBinarySource(model3);
        var tinyLimits = new OperationContext { Limits = new ResourceLimits { MaxImageDimension = 32 } }.WithCompanionResolver(resolver);
        var res = await renderer.OpenAnimationAsync("hero.model3.json", src, tinyLimits);
        Assert.False(res.IsSuccess);
        Assert.Equal(DiagnosticCode.ResourceLimitExceeded, res.Error!.Code);
    }

    [Fact]
    public void Live2DBezierCurveSolvesAsymmetricHorizontalTiming()
    {
        // Segment: t0=0, v0=0, Bezier cx1=0.9, cy1=0.0, cx2=0.95, cy2=0.0, t1=1.0, v1=100.0
        // Because cx1=0.9 pushes horizontal progress far right, at time=0.5 the solved parameter s is ~0.18
        // and evaluated value must be MUCH smaller than linear 50.0 (and different from naive u=0.5 -> 12.5).
        var curve = new Live2DMoc3Renderer.Motion3Curve("Parameter", "ParamAngle", [0f, 0f, 1f, 0.9f, 0f, 0.95f, 0f, 1f, 100f]);
        float valAtHalf = curve.Evaluate(0.5f);
        Assert.InRange(valAtHalf, 0f, 4f);
    }
}
