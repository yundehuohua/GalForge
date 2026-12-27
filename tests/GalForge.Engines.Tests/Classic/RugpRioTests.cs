using System.Buffers.Binary;

namespace GalForge.Engines.Tests.Classic;

public sealed class RugpRioTests
{
    private sealed class MemoryCompanionResolver(Dictionary<string, byte[]> files) : ICompanionResolver
    {
        public ValueTask<Result<IBinarySource>> TryOpenCompanionAsync(string relativeName, OperationContext context)
        {
            if (files.TryGetValue(relativeName, out byte[]? data))
                return ValueTask.FromResult(Result<IBinarySource>.Ok(new MemoryBinarySource(data)));
            return ValueTask.FromResult(Result<IBinarySource>.Fail(DiagnosticCode.MissingCompanion, $"Missing companion '{relativeName}'.", relativeName));
        }

        public ValueTask<IReadOnlyList<string>> ListSiblingsAsync(string directoryRelativePath, CancellationToken cancellationToken = default)
            => ValueTask.FromResult<IReadOnlyList<string>>(files.Keys.ToArray());
    }

    private static byte[] InterleaveColumns(ReadOnlySpan<byte> data, int lanes)
    {
        int count = Math.DivRem(data.Length, lanes, out int tail);
        byte[] output = new byte[data.Length];
        int src = 0;
        for (int row = 0; row < count; row++)
        {
            for (int lane = 0; lane < lanes; lane++)
                output[row + count * lane] = data[src++];
        }
        if (tail > 0)
            data[(data.Length - tail)..].CopyTo(output.AsSpan(data.Length - tail, tail));
        return output;
    }

    private static byte[] EncryptIciPayload(ReadOnlySpan<byte> plain)
    {
        byte[] s3 = plain.ToArray();
        int full = s3.Length - s3.Length % 3;
        for (int i = 0; i < full; i += 3)
        {
            s3[i] ^= 0x18;
            s3[i + 1] ^= 0x3F;
            s3[i + 2] ^= 0xE2;
        }
        byte[] s2 = InterleaveColumns(s3, 3);

        byte acc = 0;
        for (int i = s2.Length - 1; i >= 0; i--)
        {
            byte orig = s2[i];
            s2[i] = unchecked((byte)(orig + acc));
            acc = unchecked((byte)(acc + orig));
        }
        byte[] s1 = InterleaveColumns(s2, 5);

        acc = 0;
        for (int i = 0; i < s1.Length; i++)
        {
            byte orig = (byte)(s1[i] ^ 0xA5);
            s1[i] = unchecked((byte)(orig + acc));
            acc = unchecked((byte)(acc + orig));
        }
        return InterleaveColumns(s1, 6);
    }

    private static byte[] EncodeEncryptedBlock(ReadOnlySpan<byte> plain, uint key)
    {
        int size = plain.Length;
        using var ms = new MemoryStream((int)RugpRioArchiveFormat.EncryptedStorageSize(size));
        Span<byte> hdr = stackalloc byte[8];
        BinaryPrimitives.WriteUInt32LittleEndian(hdr[..4], (~(uint)size) ^ RugpRioArchiveFormat.EncryptedSizeXor1);
        BinaryPrimitives.WriteUInt32LittleEndian(hdr[4..], ((uint)size << 3) ^ RugpRioArchiveFormat.EncryptedSizeXor2);
        ms.Write(hdr);

        uint state = key;
        int pos = 0;
        Span<byte> chkBuf = stackalloc byte[2];
        while (pos < size)
        {
            int portion = Math.Min(0x20, size - pos);
            ushort checksum = 0;
            for (int i = 0; i < portion; i++)
            {
                byte p = plain[pos + i];
                ms.WriteByte((byte)(p ^ (state & 0xFF)));
                checksum = unchecked((ushort)(checksum + p * (portion - i)));
                state = RugpRioArchiveFormat.AdvanceKey(state);
            }
            pos += portion;
            if (portion == 0x20)
            {
                BinaryPrimitives.WriteUInt16LittleEndian(chkBuf, checksum);
                ms.Write(chkBuf);
            }
        }
        return ms.ToArray();
    }

    private static uint EncodeExtentOffset(uint units) => unchecked(units + RugpRioArchiveFormat.ExtentOffsetBias);

    private static uint EncodeExtentSize(uint size)
    {
        uint low19 = size & 0x7FFFFu;
        uint high13 = size >> 19;
        uint a = (low19 << 13) | unchecked((high13 + (low19 & 0xFFFu)) & 0x1FFFu);
        return unchecked(a + RugpRioArchiveFormat.ExtentSizeBias);
    }

    private static void WriteCount(BinaryWriter bw, int count)
    {
        bw.Write((ushort)count);
    }

    private static void WriteRioString(BinaryWriter bw, string value)
    {
        byte[] bytes = Encoding.ASCII.GetBytes(value);
        bw.Write((byte)bytes.Length);
        bw.Write(bytes);
    }

    private static byte[] BuildSyntheticMultiVolumeRio(out byte[] iciBytes, out byte[] rioVol0, out byte[] rioVol1, out byte[] payload0, out byte[] payload1)
    {
        payload0 = "Hello from rUGP RIO volume 0!"u8.ToArray();
        payload1 = "Hello from rUGP RIO split volume 002!"u8.ToArray();

        // Build volume 0: [0..63] random-looking non-zero header, [64..64+len0] payload0, [256..] encrypted TOC
        rioVol0 = new byte[4096];
        for (int i = 0; i < 64; i++) rioVol0[i] = (byte)((i * 37 + 19) & 0xFF);
        payload0.CopyTo(rioVol0, 64);

        // Build volume 1 (.rio.002): starts at global byte offset 4096, payload1 at local offset 32 (global 4128)
        rioVol1 = new byte[1024];
        payload1.CopyTo(rioVol1, 32);

        // Build unencrypted TOC structure for shift=1 (units = bytes / 2)
        // Use unencrypted-style class names in an encrypted-signature (0x1EDB927C) TOC?
        // Note: 0x1EDB927C sets _field4C |= 0x0C, which expects scrambled class names.
        // Instead, encode a valid scrambled class name for "CObjectOcean" / "CRsa":
        // Actually, let's build an ICI + TOC with shift=1 using scrambled class name bytes via a small bit-packer!
        byte[] EncodeScrambled(string cls)
        {
            // Bit-packer matching RugpRioArchiveFormat.DecodeScrambledClassName
            char[] map1 = ['e', 'a', 'i', 't', 'r', 'o', 's', 'd', 'u', 'c', 'm', 'n', 'S', 'g', 'l', 'R'];
            char[] map2 = ['\x01', 'C', 'O', 'F', 'L', 'f', 'B', 'M', 'x', 'p', 'h', 'y', 'A', 'V', 'b', 'I'];
            char[] map3 =
            [
                'E', 'H', 'T', 'D', 'P', 'W', 'X', 'k', 'q', 'v', 'N', 'j', 'w', 'G', 'z', '0',
                '2', 'U', '_', 'K', '1', '5', 'J', 'Q', 'Z', '4', '6', '7', '8', '3', '9', '\0'
            ];

            var bits = new List<int>();
            void Push(int val, int count)
            {
                for (int i = 0; i < count; i++) bits.Add((val >> i) & 1);
            }

            int start = 0;
            if (cls.StartsWith('C'))
            {
                Push(0, 1);
                start = 1;
            }
            else
            {
                Push(1, 1);
            }

            for (int i = start; i <= cls.Length; i++)
            {
                char ch = i < cls.Length ? cls[i] : '\0';
                int i1 = Array.IndexOf(map1, ch);
                if (i1 >= 0)
                {
                    Push(0, 1);
                    Push(i1, 4);
                    continue;
                }
                int i2 = Array.IndexOf(map2, ch);
                if (i2 > 0)
                {
                    Push(1, 1);
                    Push(0, 1);
                    Push(i2, 4);
                    continue;
                }
                int i3 = Array.IndexOf(map3, ch);
                if (i3 >= 0)
                {
                    Push(1, 1);
                    Push(1, 1);
                    Push(i3, 5);
                    continue;
                }
                Push(1, 1);
                Push(0, 1);
                Push(0, 4);
                Push((byte)ch, 8);
            }

            byte[] outBytes = new byte[(bits.Count + 7) / 8];
            for (int i = 0; i < bits.Count; i++)
                outBytes[i >> 3] |= (byte)(bits[i] << (i & 7));
            return outBytes;
        }

        // Verify scrambled round-trip
        byte[] scrambledRelic = EncodeScrambled("CrelicUnitedGameProject");
        byte[] scrambledRsa = EncodeScrambled("CRsa");

        int tocPhysical = 256;
        using var tocMs = new MemoryStream();
        using (var bw = new BinaryWriter(tocMs, Encoding.ASCII, leaveOpen: true))
        {
            bw.Write(RugpRioArchiveFormat.EncryptedSignature); // 0x1EDB927C
            bw.Write((ushort)0xFFFF); // new class tag
            bw.Write((ushort)1);      // schema
            bw.Write((byte)scrambledRelic.Length);
            bw.Write(scrambledRelic);

            // Root class list: 2 nodes (one in vol0 at offset 64, one in vol1 at global offset 4128)
            WriteCount(bw, 2);

            // Node 0: CRsa in vol0 (offset=64 -> units=32 for shift=1)
            bw.Write((ushort)0x0008); // flags: mode 0, has offset/size, 16-bit pad
            bw.Write((ushort)0);      // mode 0 pad
            bw.Write((ushort)0xFFFF); // new class tag -> CRsa (LoadArray index 2)
            bw.Write((ushort)1);      // schema
            bw.Write((byte)scrambledRsa.Length);
            bw.Write(scrambledRsa);
            bw.Write(EncodeExtentOffset(32)); // 32 << 1 = 64
            bw.Write(EncodeExtentSize((uint)payload0.Length));
            WriteCount(bw, 0); // 0 children

            // Node 1: CRsa in vol1 (global offset=4128 -> units=2064 for shift=1)
            bw.Write((ushort)0x0008);
            bw.Write((ushort)0);
            bw.Write((ushort)(0x8000 | 2)); // back-reference to CRsa at LoadArray[2]
            bw.Write(EncodeExtentOffset(2064)); // 2064 << 1 = 4128 (vol1 local 32)
            bw.Write(EncodeExtentSize((uint)payload1.Length));
            WriteCount(bw, 0);

            // Encrypted CrelicUnitedGameProject body (version 0x20 with minimal null references)
            using var relicMs = new MemoryStream();
            using (var rbw = new BinaryWriter(relicMs, Encoding.ASCII, leaveOpen: true))
            {
                rbw.Write(0x20);          // version 0x20 -> 5 null RIO refs
                rbw.Write((byte)0);       // field60 short_count = 0
                for (int i = 0; i < 5; i++) rbw.Write((ushort)0); // null refs
            }
            bw.Write(EncodeEncryptedBlock(relicMs.ToArray(), RugpRioArchiveFormat.RioKey));
        }
        byte[] tocBytes = tocMs.ToArray();
        tocBytes.CopyTo(rioVol0, tocPhysical);

        // Build ICI plaintext (CObjectArcMan + 2 CInstallSource records)
        using var iciPlainMs = new MemoryStream();
        using (var bw = new BinaryWriter(iciPlainMs, Encoding.ASCII, leaveOpen: true))
        {
            bw.Write(RugpRioArchiveFormat.IciSignature); // 0x673CE92A
            bw.Write((ushort)0x0010); // version
            bw.Write((ushort)0xFFFF);
            bw.Write((ushort)1);      // schema
            byte[] arcMan = "CObjectArcMan"u8.ToArray();
            bw.Write((ushort)arcMan.Length);
            bw.Write(arcMan);
            WriteCount(bw, 0);        // empty class list

            bw.Write(9);              // objectVersion = 9
            bw.Write(0);
            bw.Write((byte)0);
            bw.Write((byte)0);
            bw.Write(0); bw.Write(0); bw.Write(0); // 3 int32s
            bw.Write(tocPhysical >> 1); // TocOffsetUnits (shift=1 -> 128)
            bw.Write(tocBytes.Length);  // TocSize
            bw.Write(0);                // unk
            bw.Write(0);                // objectVersion >= 8 int32

            WriteRioString(bw, "TestTitle"); // title
            bw.Write(0);
            WriteRioString(bw, "");
            bw.Write(0);
            WriteRioString(bw, "");
            WriteRioString(bw, "");
            WriteRioString(bw, "");
            bw.Write(0);
            WriteRioString(bw, "");
            WriteCount(bw, 0);          // strCount = 0
            bw.Write(0);
            WriteRioString(bw, "test.rio"); // rioFileName (ver >= 9)
            WriteRioString(bw, "");         // ver >= 7
            bw.Write(0);                    // ver >= 5

            void WriteInstallSource(string name, long offsetUnits, long sizeBytes)
            {
                bw.Write((byte)1);          // present flag
                bw.Write((ushort)6);        // CInstallSource version 6
                for (int k = 0; k < 5; k++) WriteRioString(bw, "");
                bw.Write(0L); bw.Write(0L);
                bw.Write(0);
                WriteRioString(bw, name);
                bw.Write(offsetUnits);
                bw.Write(sizeBytes);
                bw.Write(0);
                WriteRioString(bw, "");
                for (int k = 0; k < 5; k++) bw.Write(0);
                WriteRioString(bw, "");
                WriteCount(bw, 0);
                long blockCount = (sizeBytes + 0xFFFFL) >> 16;
                long bitmapLen = (blockCount + 7L) >> 3;
                bw.Write(new byte[bitmapLen]);
            }

            WriteCount(bw, 2);
            WriteInstallSource("test.rio", 0, rioVol0.Length);
            WriteInstallSource("test.rio.002", rioVol0.Length >> 1, rioVol1.Length);
        }

        byte[] scrambledIci = EncryptIciPayload(iciPlainMs.ToArray());
        iciBytes = EncodeEncryptedBlock(scrambledIci, RugpRioArchiveFormat.IciKey);
        return tocBytes;
    }

    [Fact]
    public void IciAndEncryptedBlockRoundTripMatchesReferenceConstants()
    {
        byte[] sample = Encoding.UTF8.GetBytes("rUGP ICI payload test with multiple 32-byte checksum blocks for verification 0123456789ABCDEF!");
        byte[] encrypted = EncodeEncryptedBlock(EncryptIciPayload(sample), RugpRioArchiveFormat.IciKey);

        byte[] decodedBlock = RugpRioArchiveFormat.DecodeEncryptedBlock(encrypted, RugpRioArchiveFormat.IciKey, 0, out int end);
        Assert.Equal(encrypted.Length, end);
        byte[] plain = RugpRioArchiveFormat.DecryptIciPayload(decodedBlock);
        Assert.Equal(sample, plain);

        Assert.Equal(123456u, RugpRioArchiveFormat.DecodeExtentOffsetUnits(EncodeExtentOffset(123456u)));
        Assert.Equal(987654u, RugpRioArchiveFormat.DecodeExtentSize(EncodeExtentSize(987654u)));
    }

    [Fact]
    public async Task OpensMultiVolumeEncryptedIciAndRioAndDegradesWhenVolumeMissing()
    {
        BuildSyntheticMultiVolumeRio(out byte[] iciBytes, out byte[] vol0, out byte[] vol1, out byte[] payload0, out byte[] payload1);

        var format = new RugpRioArchiveFormat();
        using var iciSrc = new MemoryBinarySource(iciBytes);
        Assert.True(format.Probe("test.rio.ici", iciSrc, Default.Limits).IsMatch);

        var resolver = new MemoryCompanionResolver(new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase)
        {
            ["test.rio"] = vol0,
            ["test.rio.002"] = vol1,
            ["test.rio.ici"] = iciBytes
        });
        var ctx = Default.WithCompanionResolver(resolver);

        // Open via .rio.ici
        var openIci = await format.OpenAsync("test.rio.ici", iciSrc, ctx);
        Assert.True(openIci.IsSuccess, openIci.Error?.Message);
        await using (var session = openIci.Value)
        {
            Assert.Equal("2", session.Metadata["rugp.declaredVolumes"]);
            var entries = new List<ArchiveEntry>();
            await foreach (var e in session.EnumerateEntriesAsync(ctx)) entries.Add(e);
            Assert.Equal(2, entries.Count);

            using var s0 = (await session.OpenEntrySourceAsync(entries[0].Id, ctx)).Value;
            using var s1 = (await session.OpenEntrySourceAsync(entries[1].Id, ctx)).Value;
            Assert.Equal(payload0, await s0.ReadAllBytesBoundedAsync(1024));
            Assert.Equal(payload1, await s1.ReadAllBytesBoundedAsync(1024));
        }

        // Open directly via .rio
        using var rioSrc = new MemoryBinarySource(vol0);
        Assert.True(format.Probe("test.rio", rioSrc, Default.Limits).IsMatch);
        var openRio = await format.OpenAsync("test.rio", rioSrc, ctx);
        Assert.True(openRio.IsSuccess, openRio.Error?.Message);
        await using (var session = openRio.Value)
        {
            var entries = new List<ArchiveEntry>();
            await foreach (var e in session.EnumerateEntriesAsync(ctx)) entries.Add(e);
            Assert.Equal(2, entries.Count);
        }

        // Missing secondary volume (.rio.002): volume 0 stays extractable, volume 1 degrades cleanly
        var partialResolver = new MemoryCompanionResolver(new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase)
        {
            ["test.rio"] = vol0,
            ["test.rio.ici"] = iciBytes
        });
        var partialCtx = Default.WithCompanionResolver(partialResolver);
        using var iciSrc2 = new MemoryBinarySource(iciBytes);
        await using var partialSession = (await format.OpenAsync("test.rio.ici", iciSrc2, partialCtx)).Value;
        var partialEntries = new List<ArchiveEntry>();
        await foreach (var e in partialSession.EnumerateEntriesAsync(partialCtx)) partialEntries.Add(e);
        Assert.Equal(2, partialEntries.Count);
        Assert.True(partialEntries[0].Capabilities.HasFlag(ArchiveEntryCapabilities.Extract));
        Assert.Equal(ArchiveEntryCapabilities.None, partialEntries[1].Capabilities);
        var missingRes = await partialSession.OpenEntrySourceAsync(partialEntries[1].Id, partialCtx);
        Assert.False(missingRes.IsSuccess);
        Assert.Equal(DiagnosticCode.MissingCompanion, missingRes.Error!.Code);
    }

    [Fact]
    public async Task OpensUnencryptedRioArchive()
    {
        byte[] payload = "UnencryptedRIOObjectBytes"u8.ToArray();
        using var ms = new MemoryStream();
        using (var bw = new BinaryWriter(ms, Encoding.ASCII, leaveOpen: true))
        {
            bw.Write(RugpRioArchiveFormat.RioSignature); // 0x596E32CD
            bw.Write((ushort)0xFFFF);
            bw.Write((ushort)1);
            byte[] rootCls = "CObjectOcean"u8.ToArray();
            bw.Write((ushort)rootCls.Length);
            bw.Write(rootCls);

            // Class list: 1 named node at fixed offset 256
            WriteCount(bw, 1);
            WriteRioString(bw, "hero_cg");
            bw.Write((ushort)0x0008);
            bw.Write((ushort)0);
            bw.Write((ushort)0xFFFF);
            bw.Write((ushort)1);
            byte[] leafCls = "CS5i"u8.ToArray();
            bw.Write((ushort)leafCls.Length);
            bw.Write(leafCls);
            bw.Write(256); // offset
            bw.Write(payload.Length);
            WriteCount(bw, 0);

            while (ms.Position < 256) bw.Write((byte)0);
            bw.Write(payload);
        }

        byte[] rioBytes = ms.ToArray();
        var format = new RugpRioArchiveFormat();
        using var src = new MemoryBinarySource(rioBytes);
        Assert.True(format.Probe("classic.rio", src, Default.Limits).IsMatch);
        await using var session = (await format.OpenAsync("classic.rio", src, Default)).Value;
        var entries = new List<ArchiveEntry>();
        await foreach (var e in session.EnumerateEntriesAsync(Default)) entries.Add(e);
        var entry = Assert.Single(entries);
        Assert.Contains("hero_cg", entry.NormalizedPath);
        Assert.EndsWith(".s5i", entry.NormalizedPath);

        using var opened = (await session.OpenEntrySourceAsync(entry.Id, Default)).Value;
        Assert.Equal(payload, await opened.ReadAllBytesBoundedAsync(256));
    }

    private static byte[] BuildObjectHeader(string className, ushort schema = 0)
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms, Encoding.ASCII, leaveOpen: true);
        bw.Write(RugpRioArchiveFormat.ObjectSignature); // 0x29F6CBA4
        bw.Write((ushort)0xFFFF);
        bw.Write(schema);
        byte[] nameBytes = Encoding.ASCII.GetBytes(className);
        bw.Write((ushort)nameBytes.Length);
        bw.Write(nameBytes);
        return ms.ToArray();
    }

    [Fact]
    public async Task DecodesRugpS5iImage()
    {
        // 2x1 BGRA image with schema=1 (includes 4-byte rawSize before pixels)
        using var ms = new MemoryStream();
        ms.Write(BuildObjectHeader("CS5i", schema: 1));
        using (var bw = new BinaryWriter(ms, Encoding.ASCII, leaveOpen: true))
        {
            bw.Write(new byte[8]);       // +0..+7 header fields
            bw.Write((ushort)2);         // width
            bw.Write((ushort)1);         // height
            bw.Write(new byte[8]);       // +12..+19 padding to 0x14
            bw.Write(8);                 // rawSize = 2*1*4
            // Pixel 0: BGRA(10, 20, 30, 255) -> RGBA(30, 20, 10, 255)
            bw.Write(new byte[] { 10, 20, 30, 255, 40, 50, 60, 128 });
        }

        var decoder = new RugpS5iImageDecoder();
        using var src = new MemoryBinarySource(ms.ToArray());
        Assert.True(decoder.Probe("sprite.s5i", src, Default.Limits).IsMatch);
        var res = await decoder.DecodeAsync("sprite.s5i", src, Default);
        Assert.True(res.IsSuccess, res.Error?.Message);
        var img = Assert.Single(res.Value.Images);
        Assert.Equal(2, img.Width);
        Assert.Equal(1, img.Height);
        Assert.Equal(new byte[] { 30, 20, 10, 255, 60, 50, 40, 128 }, img.Pixels);
    }

    [Fact]
    public async Task DecodesRugpRipSiaImage()
    {
        // CRip mode=1 (SIA grayscale RLE): 4x1 scanline [0, 0, 200, 200]
        byte[] siaData = [2, 200, 2];
        using var ms = new MemoryStream();
        ms.Write(BuildObjectHeader("CRip", schema: 0));
        using (var bw = new BinaryWriter(ms, Encoding.ASCII, leaveOpen: true))
        {
            bw.Write(1);          // version
            bw.Write((ushort)3);  // ox
            bw.Write((ushort)5);  // oy
            bw.Write((ushort)4);  // width
            bw.Write((ushort)1);  // height
            bw.Write((ushort)4);  // w
            bw.Write((ushort)1);  // h
            bw.Write(1);          // flags: mode=1 (SIA)
            bw.Write(siaData.Length);
            bw.Write(0);
            bw.Write(siaData);
        }

        var decoder = new RugpRipImageDecoder();
        using var src = new MemoryBinarySource(ms.ToArray());
        Assert.True(decoder.Probe("mask.rip", src, Default.Limits).IsMatch);
        var res = await decoder.DecodeAsync("mask.rip", src, Default);
        Assert.True(res.IsSuccess, res.Error?.Message);
        var img = Assert.Single(res.Value.Images);
        Assert.Equal(4, img.Width);
        Assert.Equal(1, img.Height);
        Assert.Equal(3, img.OffsetX);
        Assert.Equal(5, img.OffsetY);
        Assert.Equal(0, img.Pixels[0]);
        Assert.Equal(200, img.Pixels[8]);
        Assert.Equal(255, img.Pixels[15]);
    }

    [Fact]
    public async Task DecodesRugpRhaAudioToMp3()
    {
        // Build schema 0x010B RHA with 1 MPEG-1 Layer III 128kbps 44.1kHz frame (frameLen = 413 bytes)
        // rhaHeader bits: RhaToMp3Header(h) = ((h & 0xF) << 4) | ((h & 0x7F0) << 5) | ((h & 0x800) << 8) | 0xFFF30004
        // To get 0xFFFB9004 (MPEG1 Layer III, no CRC, 128kbps=index 9, 44.1kHz=freq 0, no pad):
        // bit 19 = 1 -> h & 0x800 = 0x800
        // bits 15..12 = 9 (128kbps) -> (h & 0x7F0) << 5 gives bit 15..12 => h bits 10..7 = 9 => 9 << 7 = 0x480
        // Set bit 12 (0x1000) to zero-pad 13 bytes at end of frame.
        ushort rhaHeader = 0x1C80; // 0x1000 (zero pad) | 0x0800 (MPEG1) | 0x0480 (128kbps)
        uint mp3Header = RugpRhaAudioDecoder.RhaToMp3Header(rhaHeader);
        int frameLen = RugpRhaAudioDecoder.GetFrameLength(mp3Header);
        Assert.Equal(413, frameLen);

        int padLen = 13;
        int rawPayloadLen = frameLen - padLen;
        using var ms = new MemoryStream();
        using (var bw = new BinaryWriter(ms, Encoding.ASCII, leaveOpen: true))
        {
            bw.Write((byte)0x01); bw.Write((byte)0x0B); // schema 0x010B BE
            bw.Write((byte)(rhaHeader >> 8)); bw.Write((byte)(rhaHeader & 0xFF)); // rhaHeader BE
            bw.Write((ushort)padLen); // LE pad length
            byte[] body = new byte[rawPayloadLen];
            for (int i = 0; i < body.Length; i++) body[i] = (byte)(i & 0x7F);
            bw.Write(body);
        }

        var decoder = new RugpRhaAudioDecoder();
        using var src = new MemoryBinarySource(ms.ToArray());
        Assert.True(decoder.Probe("voice.rha", src, Default.Limits).IsMatch);
        var res = await decoder.DecodeAsync("voice.rha", src, Default);
        Assert.True(res.IsSuccess, res.Error?.Message);
        Assert.Equal("mp3", res.Value.ContainerFormat);
        Assert.Equal(4 + frameLen, res.Value.Data.Length);
        Assert.Equal(mp3Header, BinaryPrimitives.ReadUInt32BigEndian(res.Value.Data.AsSpan(0, 4)));
        // Trailing 13 bytes must be zero-filled
        for (int i = 4 + rawPayloadLen; i < res.Value.Data.Length; i++)
            Assert.Equal(0, res.Value.Data[i]);
    }

    [Fact]
    public async Task RejectsTruncatedRhaFrameAndSeparatesStreamVersionFromObjectSchema()
    {
        // Truncated RHA stream must fail cleanly (not silently return partial MP3).
        ushort rhaHeader = 0x1C80;
        byte[] truncatedRha = [0x01, 0x0B, (byte)(rhaHeader >> 8), (byte)(rhaHeader & 0xFF), 0x00, 0x00, 1, 2, 3, 4];
        var rhaDecoder = new RugpRhaAudioDecoder();
        using (var src = new MemoryBinarySource(truncatedRha))
        {
            var res = await rhaDecoder.DecodeAsync("trunc.rha", src, Default);
            Assert.False(res.IsSuccess);
            Assert.Equal(DiagnosticCode.MalformedData, res.Error!.Code);
        }

        // Stream version 0x10 with objectSchema = 1 must parse as objectSchema = 1 (not schema 0x10).
        using var ms = new MemoryStream();
        using (var bw = new BinaryWriter(ms, Encoding.ASCII, leaveOpen: true))
        {
            bw.Write(RugpRioArchiveFormat.ObjectSignature);
            bw.Write((ushort)0x0010); // stream version 0x10
            bw.Write((ushort)0xFFFF); // new class tag
            bw.Write((ushort)1);      // objectSchema = 1 (< 2)
            byte[] cls = "CRip007"u8.ToArray();
            bw.Write((ushort)cls.Length);
            bw.Write(cls);
        }
        using var objSrc = new MemoryBinarySource(ms.ToArray());
        Assert.True(RugpS5iImageDecoder.TryReadObjectClass(objSrc, Default.Limits, out string name, out _, out int streamVer, out int objSchema));
        Assert.Equal("CRip007", name);
        Assert.Equal(0x10, streamVer);
        Assert.Equal(1, objSchema);
    }
}
