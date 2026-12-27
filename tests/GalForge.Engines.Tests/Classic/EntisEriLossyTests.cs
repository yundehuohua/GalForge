using System.Buffers.Binary;

namespace GalForge.Engines.Tests.Classic;

public sealed class EntisEriLossyTests
{
    private sealed class BitWriter
    {
        private readonly List<byte> _bytes = [];
        private byte _cur;
        private int _bits;

        public void WriteBit(int b)
        {
            _cur = (byte)((_cur << 1) | (b & 1));
            _bits++;
            if (_bits == 8)
            {
                _bytes.Add(_cur);
                _cur = 0;
                _bits = 0;
            }
        }

        public void WriteOctet(int value)
        {
            for (int i = 7; i >= 0; i--)
                WriteBit((value >> i) & 1);
        }

        public void WriteNumber(int n)
        {
            if (n < 1) throw new ArgumentOutOfRangeException(nameof(n));
            int highest = 0;
            for (int t = n; t > 1; t >>= 1) highest++;
            for (int i = highest - 1; i >= 0; i--)
            {
                WriteBit(1);
                WriteBit((n >> i) & 1);
            }
            WriteBit(0);
        }

        public byte[] ToArray()
        {
            if (_bits > 0)
            {
                _bytes.Add((byte)(_cur << (8 - _bits)));
                _cur = 0;
                _bits = 0;
            }
            return _bytes.ToArray();
        }
    }

    /// <summary>
    /// Exact encoder counterpart to ErinaTree.Read for building clean-room test ERI bitstreams.
    /// </summary>
    private sealed class ErinaEncoder(bool freezeAtMax = false)
    {
        private const int Root = 512, Escape = int.MinValue;
        private readonly record struct Item(int Link, int Weight);
        private readonly Item[] _items = new Item[Root + 1];
        private readonly ushort[] _parent = new ushort[Root];
        private int _first = Root;

        public void Write(BitWriter bw, int value, bool length = false)
        {
            if (_first < Root)
            {
                int slot = FindLeaf(~value);
                if (slot >= 0)
                {
                    EmitPath(bw, slot);
                    IncrementAndUpdate(slot);
                    return;
                }

                int escSlot = FindLeaf(Escape);
                EmitPath(bw, escSlot);
                IncrementAndUpdate(escSlot);
            }

            if (length) bw.WriteNumber(value);
            else bw.WriteOctet(value);

            if (_first == 0)
            {
                int slot = _items[0].Link == Escape ? 1 : 0;
                _items[slot] = new(~value, _items[slot].Weight);
                return;
            }

            int branch = _first;
            _first -= 2;
            _items[_first] = new(~value, 1);
            Set(_first + 1, branch == Root ? new(Escape, 1) : _items[branch]);
            Merge(branch, _first);
            Update(branch);
        }

        private int FindLeaf(int targetLink)
        {
            for (int i = _first; i < Root; i++)
            {
                if (_items[i].Link == targetLink) return i;
            }
            return -1;
        }

        private void EmitPath(BitWriter bw, int slot)
        {
            var stack = new Stack<int>();
            int cur = slot;
            while (cur != Root)
            {
                int p = _parent[cur];
                stack.Push(cur - _items[p].Link);
                cur = p;
            }
            while (stack.Count > 0) bw.WriteBit(stack.Pop());
        }

        private void IncrementAndUpdate(int slot)
        {
            if (freezeAtMax && _items[Root].Weight >= 16383) return;
            var hit = _items[slot];
            _items[slot] = new(hit.Link, hit.Weight + 1);
            Update(slot);
            if (!freezeAtMax && _items[Root].Weight >= 16384) Rescale();
        }

        private void Set(int at, Item item)
        {
            _items[at] = item;
            if (item.Link >= 0)
                _parent[item.Link] = _parent[item.Link + 1] = (ushort)at;
        }

        private void Merge(int at, int children) =>
            Set(at, new(children, _items[children].Weight + _items[children + 1].Weight));

        private void Update(int at)
        {
            while (at != Root)
            {
                var item = _items[at];
                int next = at;
                while (next + 1 < Root && _items[next + 1].Weight < item.Weight) next++;
                if (next != at)
                {
                    Set(at, _items[next]);
                    Set(next, item);
                }
                at = _parent[next];
                Merge(at, _items[at].Link);
            }
        }

        private void Rescale()
        {
            Span<Item> queue = stackalloc Item[257];
            int count = 0;
            for (int i = _first; i < Root; i++)
            {
                var node = _items[i];
                if (node.Link < 0) queue[count++] = new(node.Link, (node.Weight + 1) / 2);
            }
            for (int i = _first; i < Root; i += 2)
            {
                Set(i, queue[0]);
                Set(i + 1, queue[1]);
                var parent = new Item(i, queue[0].Weight + queue[1].Weight);
                queue[2..count].CopyTo(queue);
                count--;
                int pos = 0;
                while (pos < count - 1 && queue[pos].Weight < parent.Weight) pos++;
                queue[pos..(count - 1)].CopyTo(queue[(pos + 1)..]);
                queue[pos] = parent;
            }
            Set(Root, queue[0]);
        }
    }

    private static byte[] MakeChunk(string tag, byte[] payload)
    {
        byte[] result = new byte[16 + payload.Length];
        Encoding.ASCII.GetBytes(tag.PadRight(8, ' ')).CopyTo(result, 0);
        BinaryPrimitives.WriteInt64LittleEndian(result.AsSpan(8, 8), payload.Length);
        payload.CopyTo(result, 16);
        return result;
    }

    private static byte[] BuildLossyEri(
        int width,
        int signedHeight,
        int bpp,
        int transform,
        int coding,
        int sampling,
        sbyte dcY,
        sbyte dcU = 0,
        sbyte dcV = 0,
        sbyte dcA = 0,
        sbyte opCoeff = 0)
    {
        int height = Math.Abs(signedHeight);
        int channels = bpp switch { 8 => 1, 24 => 3, 32 => 4, _ => throw new ArgumentOutOfRangeException(nameof(bpp)) };
        int formatType = bpp switch { 8 => 2, 24 => 1, 32 => 0x04000001, _ => 1 };
        int blocksetCount = EntisEriLossy.GetBlocksetCount(channels, sampling);
        bool isLot = transform is EntisEriLossy.TransformLot or EntisEriLossy.TransformLotMss;
        int wb = ((width + 15) >> 4) + (isLot ? 1 : 0);
        int hb = ((height + 15) >> 4) + (isLot ? 1 : 0);
        int totalBlocks = wb * hb;
        int rowLen = wb * 64 * blocksetCount;

        // Build frame bitstream
        var bw = new BitWriter();
        bw.WriteBit(0); // frame marker

        bool order0 = coding == -1;
        var iqEnc = new ErinaEncoder(freezeAtMax: order0);
        for (int i = 0; i < 128; i++)
            iqEnc.Write(bw, 0); // iqTable[i] = 0 -> (iqTable + 1) = 1

        // Gamma run-length encoded lossyOps (2 sbytes per macroblock)
        if (opCoeff == 0)
        {
            bw.WriteBit(0); // start with zero run
            bw.WriteNumber(totalBlocks * 2);
        }
        else
        {
            bw.WriteBit(1); // start with literal run
            bw.WriteNumber(totalBlocks * 2);
            for (int i = 0; i < totalBlocks * 2; i++)
            {
                bw.WriteBit(opCoeff < 0 ? 1 : 0);
                bw.WriteNumber(Math.Abs((int)opCoeff));
            }
        }

        // Coefficient stream (ERINA Order-0 or Order-1)
        var runsEnc = new ErinaEncoder(freezeAtMax: order0);
        ErinaEncoder? shared = order0 ? new ErinaEncoder(freezeAtMax: true) : null;
        var models = new ErinaEncoder?[256];
        int lastSym = 0;

        void EmitRow(sbyte[] samples)
        {
            int idx = 0;
            while (idx < samples.Length)
            {
                byte sym = unchecked((byte)samples[idx++]);
                var tree = order0 ? shared! : (models[lastSym] ??= new ErinaEncoder());
                tree.Write(bw, sym);
                lastSym = sym;
                if (sym == 0)
                {
                    int zeros = 0;
                    while (idx < samples.Length && samples[idx] == 0 && zeros < 254)
                    {
                        zeros++;
                        idx++;
                    }
                    runsEnc.Write(bw, zeros + 1, length: true);
                }
            }
        }

        for (int by = 0; by < hb; by++)
        {
            sbyte[] row = new sbyte[rowLen];
            for (int bx = 0; bx < wb; bx++)
            {
                int bOff = bx * 64 * blocksetCount;
                // Set DC coefficient (index 0 in zigzag) for each block.
                // Note: for DCT, blocks 1,2,3 of Y (and U/V/A in 4:4:4) add block 0's DC differentially!
                if (sampling == EntisEriLossy.SamplingYuv444)
                {
                    row[bOff + 0] = dcY;
                    if (isLot) { row[bOff + 64] = dcY; row[bOff + 128] = dcY; row[bOff + 192] = dcY; }
                    if (channels >= 3)
                    {
                        row[bOff + 256] = dcU;
                        row[bOff + 512] = dcV;
                        if (isLot)
                        {
                            row[bOff + 320] = dcU; row[bOff + 384] = dcU; row[bOff + 448] = dcU;
                            row[bOff + 576] = dcV; row[bOff + 640] = dcV; row[bOff + 704] = dcV;
                        }
                    }
                    if (channels == 4)
                    {
                        row[bOff + 768] = dcA;
                        if (isLot) { row[bOff + 832] = dcA; row[bOff + 896] = dcA; row[bOff + 960] = dcA; }
                    }
                }
                else // YUV 4:1:1
                {
                    row[bOff + 0] = dcY;
                    if (isLot) { row[bOff + 64] = dcY; row[bOff + 128] = dcY; row[bOff + 192] = dcY; }
                    if (channels >= 3)
                    {
                        row[bOff + 256] = dcU;
                        row[bOff + 320] = dcV;
                    }
                    if (channels == 4)
                    {
                        row[bOff + 384] = dcA;
                        if (isLot) { row[bOff + 448] = dcA; row[bOff + 512] = dcA; row[bOff + 576] = dcA; }
                    }
                }
            }
            EmitRow(row);
        }

        byte[] bitBytes = bw.ToArray();
        byte[] framePayload = new byte[4 + bitBytes.Length];
        framePayload[0] = 0x28; // ERI lossy version
        framePayload[1] = 0x00;
        framePayload[2] = 0x00;
        framePayload[3] = 0x08;
        bitBytes.CopyTo(framePayload, 4);

        // Build ImageInf (64 bytes, version 0x00020200)
        byte[] imgInf = new byte[64];
        BinaryPrimitives.WriteInt32LittleEndian(imgInf.AsSpan(0, 4), 0x00020200);
        BinaryPrimitives.WriteInt32LittleEndian(imgInf.AsSpan(4, 4), transform);
        BinaryPrimitives.WriteInt32LittleEndian(imgInf.AsSpan(8, 4), coding);
        BinaryPrimitives.WriteInt32LittleEndian(imgInf.AsSpan(12, 4), formatType);
        BinaryPrimitives.WriteInt32LittleEndian(imgInf.AsSpan(16, 4), width);
        BinaryPrimitives.WriteInt32LittleEndian(imgInf.AsSpan(20, 4), signedHeight);
        BinaryPrimitives.WriteInt32LittleEndian(imgInf.AsSpan(24, 4), bpp);
        BinaryPrimitives.WriteInt32LittleEndian(imgInf.AsSpan(28, 4), 0); // clipped
        BinaryPrimitives.WriteInt32LittleEndian(imgInf.AsSpan(32, 4), sampling);
        BinaryPrimitives.WriteInt32LittleEndian(imgInf.AsSpan(36, 4), 8); // quantumizedBits
        BinaryPrimitives.WriteInt32LittleEndian(imgInf.AsSpan(52, 4), 3); // degree = 3 (8x8 blocks)

        byte[] headerChunk = MakeChunk("Header  ", MakeChunk("ImageInf", imgInf));
        byte[] streamChunk = MakeChunk("Stream  ", MakeChunk("ImageFrm", framePayload));

        // Entis file header (64 bytes)
        byte[] fileHeader = new byte[64];
        "Entis\x1a\0\0"u8.CopyTo(fileHeader);
        BinaryPrimitives.WriteUInt32LittleEndian(fileHeader.AsSpan(8, 4), 0x00020100);
        "Entis Rasterized Image"u8.CopyTo(fileHeader.AsSpan(16));

        byte[] eri = new byte[fileHeader.Length + headerChunk.Length + streamChunk.Length];
        fileHeader.CopyTo(eri, 0);
        headerChunk.CopyTo(eri, fileHeader.Length);
        streamChunk.CopyTo(eri, fileHeader.Length + headerChunk.Length);
        return eri;
    }

    [Theory]
    [InlineData(EntisEriLossy.TransformDct, -1, EntisEriLossy.SamplingYuv444, 24)]
    [InlineData(EntisEriLossy.TransformDct, -4, EntisEriLossy.SamplingYuv411, 24)]
    [InlineData(EntisEriLossy.TransformDct, -4, EntisEriLossy.SamplingYuv444, 32)]
    [InlineData(EntisEriLossy.TransformDct, -1, EntisEriLossy.SamplingYuv411, 8)]
    [InlineData(EntisEriLossy.TransformLot, -4, EntisEriLossy.SamplingYuv444, 24)]
    [InlineData(EntisEriLossy.TransformLot, -4, EntisEriLossy.SamplingYuv411, 32)]
    public async Task DecodesLossyDctAndLotEriFramesAcrossSubsamplingAndChannelModes(
        int transform,
        int coding,
        int sampling,
        int bpp)
    {
        // DC=12 with opCoeff=-8 -> scale = 2^(-4) * 64 = 4, 12 * 4 = 48 -> 2D IDCT DC divides by 8 -> +6 per block (wait: verify bright solid!)
        // Use opCoeff = -4 -> scale = 2^(-2) * 64 = 16; dc = 20 -> 320 -> IDCT constant = 40 (well within 0..255).
        byte[] eri = BuildLossyEri(
            width: 16,
            signedHeight: -16, // top-down
            bpp: bpp,
            transform: transform,
            coding: coding,
            sampling: sampling,
            dcY: 20,
            dcU: 0,
            dcV: 0,
            dcA: 30,
            opCoeff: -8);

        var decoder = new EntisEriImageDecoder();
        using var src = new MemoryBinarySource(eri);
        Assert.True(decoder.Probe("lossy.eri", src, Default.Limits).IsMatch);

        var res = await decoder.DecodeAsync("lossy.eri", src, Default);
        Assert.True(res.IsSuccess, res.Error?.Message);
        var img = Assert.Single(res.Value.Images);
        Assert.Equal(16, img.Width);
        Assert.Equal(16, img.Height);
        Assert.Equal(16 * 16 * 4, img.Pixels.Length);

        // Verify center pixel reconstructed to non-zero neutral gray (R == G == B within +/-1) and expected alpha.
        int center = (8 * 16 + 8) * 4;
        byte r = img.Pixels[center];
        byte g = img.Pixels[center + 1];
        byte b = img.Pixels[center + 2];
        byte a = img.Pixels[center + 3];

        Assert.InRange(r, 10, 245);
        Assert.InRange(Math.Abs(r - g), 0, 2);
        Assert.InRange(Math.Abs(g - b), 0, 2);
        if (bpp != 32)
            Assert.Equal(255, a);
        else
            Assert.InRange(a, 10, 255);
    }

    [Fact]
    public void FastDctAndIdctRoundTripIsAccurate()
    {
        float[] input = new float[64];
        for (int i = 0; i < 64; i++)
            input[i] = (i % 8) * 12f + (i / 8) * 7f - 40f;

        float[] freq = new float[64];
        float[] work = new float[64];
        float[] rowTmp = new float[64];
        // 2D forward DCT using FastDct
        for (int y = 0; y < 8; y++)
            EntisEriLossy.FastDct(rowTmp, y * 8, 1, input, y * 8, work, 0, 3);
        for (int x = 0; x < 8; x++)
        {
            float[] col = new float[8];
            for (int y = 0; y < 8; y++) col[y] = rowTmp[y * 8 + x];
            EntisEriLossy.FastDct(freq, x, 8, col, 0, work, 0, 3);
        }

        // Inverse 2D DCT using FastIdct8x8 (note FastDct normalizes by 1/N per axis -> scale * 64)
        for (int i = 0; i < 64; i++) freq[i] *= 64f;
        EntisEriLossy.FastIdct8x8(freq);

        // Compare proportional reconstruction (Entis DCT uses non-unitary scale factor)
        float ratio = freq[0] / input[0];
        Assert.True(float.IsFinite(ratio) && MathF.Abs(ratio) > 0.01f);
        for (int i = 0; i < 64; i++)
        {
            float expected = input[i] * ratio;
            Assert.InRange(MathF.Abs(freq[i] - expected), 0f, 1.5f);
        }
    }

    [Fact]
    public async Task LossyEriDecodesNonZeroChromaOnOddDimensionsAndRejectsReferenceDelta()
    {
        // Odd dimensions 13x11 with non-zero V (red-shifted chroma) must reconstruct reddish pixels (R > B).
        byte[] eriColor = BuildLossyEri(
            width: 13,
            signedHeight: -11,
            bpp: 24,
            transform: EntisEriLossy.TransformDct,
            coding: -4,
            sampling: EntisEriLossy.SamplingYuv444,
            dcY: 20,
            dcU: -10,
            dcV: 25,
            opCoeff: -8);

        var decoder = new EntisEriImageDecoder();
        using (var src = new MemoryBinarySource(eriColor))
        {
            var res = await decoder.DecodeAsync("odd_color.eri", src, Default);
            Assert.True(res.IsSuccess, res.Error?.Message);
            var img = Assert.Single(res.Value.Images);
            Assert.Equal(13, img.Width);
            Assert.Equal(11, img.Height);
            int mid = (5 * 13 + 6) * 4;
            Assert.True(img.Pixels[mid] > img.Pixels[mid + 2] + 15,
                $"Expected red-shifted chroma (R={img.Pixels[mid]}, B={img.Pixels[mid + 2]}).");
        }

        // Lossy ERI with #reference-file must be cleanly rejected as UnsupportedVariant (M10).
        byte[] descChunk = MakeChunk("descript", Encoding.ASCII.GetBytes("#reference-file\r\nbase.eri\r\n"));
        byte[] headerWithRef = new byte[64 + 16 + (16 + 64 + descChunk.Length)];
        eriColor.AsSpan(0, 64).CopyTo(headerWithRef);
        // Rebuild file with descript inside Header chunk
        byte[] imgInf = eriColor.AsSpan(64 + 16 + 16, 64).ToArray();
        byte[] headerPayload = [.. MakeChunk("ImageInf", imgInf), .. descChunk];
        byte[] newHeaderChunk = MakeChunk("Header  ", headerPayload);
        byte[] streamSlice = eriColor[(64 + 16 + 16 + 64)..];
        byte[] eriWithRef = [.. eriColor[..64], .. newHeaderChunk, .. streamSlice];

        using (var src = new MemoryBinarySource(eriWithRef))
        {
            var res = await decoder.DecodeAsync("lossy_ref.eri", src, Default);
            Assert.False(res.IsSuccess);
            Assert.Equal(DiagnosticCode.UnsupportedVariant, res.Error!.Code);
        }
    }
}
