using System.Buffers.Binary;

namespace GalForge.Engines.Tests.Classic;

public class WcgImageTests
{
    [Fact]
    public async Task DecodesRunsAndAlpha()
    {
        const int width = 9, height = 6;
        byte[] rgba = BuildTestImage(width, height);
        byte[] wcg = EncodeWcg(rgba, width, height);
        using var source = new MemoryBinarySource(wcg);
        var decoder = new WcgImageDecoder();
        Assert.True(decoder.Probe("image.wcg", source, Default.Limits).IsMatch);
        var result = await decoder.DecodeAsync("image.wcg", source, Default);
        Assert.True(result.IsSuccess, result.Error?.Message);
        using var set = result.Value;
        var image = Assert.Single(set.Images);
        Assert.Equal((width, height), (image.Width, image.Height));
        Assert.Equal(rgba, image.Pixels);
    }

    [Fact]
    public async Task ProbeRejectsInvalidHeader()
    {
        byte[] rgba = BuildTestImage(2, 2);
        byte[] wcg = EncodeWcg(rgba, 2, 2);
        wcg[2] = 0x72;
        using var badFlags = new MemoryBinarySource(wcg);
        Assert.False(new WcgImageDecoder().Probe("image.wcg", badFlags, Default.Limits).IsMatch);
        Assert.False((await new WcgImageDecoder().DecodeAsync("image.wcg", badFlags, Default)).IsSuccess);

        byte[] good = EncodeWcg(rgba, 2, 2);
        using var truncated = new MemoryBinarySource(good[..^4]);
        var result = await new WcgImageDecoder().DecodeAsync("image.wcg", truncated, Default);
        Assert.False(result.IsSuccess);
    }

    private static byte[] BuildTestImage(int width, int height)
    {
        var rgba = new byte[width * height * 4];
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                int p = (y * width + x) * 4;
                if (x < width / 2)
                {
                    rgba[p] = (byte)(17 + x * 23);
                    rgba[p + 1] = (byte)(31 + y * 19);
                    rgba[p + 2] = (byte)(x * 17 + y * 11);
                    rgba[p + 3] = (byte)(255 - y * 37);
                }
                else
                {
                    rgba[p] = (byte)(200 - x * 9);
                    rgba[p + 1] = (byte)(50 + y * 29);
                    rgba[p + 2] = (byte)(80 + x * 13);
                    rgba[p + 3] = 0;
                }
            }
        }
        return rgba;
    }

    private static byte[] EncodeWcg(byte[] rgba, int width, int height)
    {
        var bgra = new byte[rgba.Length];
        for (int i = 0; i < rgba.Length; i += 4)
        {
            bgra[i] = rgba[i + 2];
            bgra[i + 1] = rgba[i + 1];
            bgra[i + 2] = rgba[i];
            bgra[i + 3] = rgba[i + 3];
        }

        using var output = new MemoryStream();
        output.Write("WG"u8);
        output.Write([0x71, 0x02, 0x20, 0x00, 0x00, 0x40]);
        WriteU32(output, (uint)width);
        WriteU32(output, (uint)height);
        PackStream(output, bgra, width * height, channelOffset: 1, mask: 0xff00);
        PackStream(output, bgra, width * height, channelOffset: 0, mask: 0);
        return output.ToArray();
    }

    private static void PackStream(Stream output, byte[] bgra, int pixels, int channelOffset, ushort mask)
    {
        long headerPos = output.Position;
        output.Write(new byte[12]);

        var words = new ushort[pixels];
        var frequency = new Dictionary<ushort, int>();
        for (int i = 0; i < pixels; i++)
        {
            int o = i * 4;
            words[i] = (ushort)(bgra[o + channelOffset * 2] | bgra[o + channelOffset * 2 + 1] << 8);
            ushort color = (ushort)(words[i] ^ mask);
            frequency[color] = frequency.GetValueOrDefault(color) + 1;
        }

        var colors = frequency.OrderByDescending(static kv => kv.Value).ThenBy(static kv => kv.Key).Select(static kv => kv.Key).ToList();
        var indices = new Dictionary<ushort, int>();
        for (int i = 0; i < colors.Count; i++)
        {
            indices[colors[i]] = i;
            output.Write(BitConverter.GetBytes(colors[i]));
        }

        bool small = colors.Count < 0x1002;
        int baseLength = small ? 3 : 4;
        int baseIndexLength = small ? 7 : 15;
        var bits = new BitWriter(output);

        for (int i = 0; i < pixels;)
        {
            ushort word = words[i++];
            int count = 1;
            while (i < pixels && words[i] == word && count < 17)
            {
                count++;
                i++;
            }
            if (count > 1)
            {
                bits.PutBits(baseLength, 0);
                bits.PutBits(4, (uint)(count - 2));
            }
            int color = indices[(ushort)(word ^ mask)];
            int length = BitLength(color);
            if (length < baseIndexLength)
            {
                bits.PutBits(baseLength, (uint)length);
                if (length == 1) bits.PutBit(color != 0);
                else bits.PutBits(length - 1, (uint)color);
            }
            else
            {
                bits.PutBits(baseLength, (uint)baseIndexLength);
                for (int k = baseIndexLength; k < length; k++) bits.PutBit(true);
                bits.PutBit(false);
                bits.PutBits(length - 1, (uint)color);
            }
        }
        bits.Flush();

        long endPos = output.Position;
        uint dataSize = (uint)(endPos - headerPos - 12 - colors.Count * 2);
        output.Position = headerPos;
        WriteU32(output, (uint)pixels * 2);
        WriteU32(output, dataSize);
        output.Write(BitConverter.GetBytes((ushort)colors.Count));
        output.Write(BitConverter.GetBytes((ushort)(small ? 7 : 14)));
        output.Position = endPos;
    }

    private static int BitLength(int value)
    {
        int length = 0;
        do { length++; value >>= 1; } while (value != 0);
        return length;
    }

    private static void WriteU32(Stream stream, uint value)
    {
        Span<byte> buf = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(buf, value);
        stream.Write(buf);
    }

    private sealed class BitWriter(Stream stream)
    {
        private int _bits = 1;

        public void PutBit(bool bit)
        {
            _bits = (_bits << 1) | (bit ? 1 : 0);
            if ((_bits & 0x100) != 0)
            {
                stream.WriteByte((byte)(_bits & 0xff));
                _bits = 1;
            }
        }

        public void PutBits(int length, uint value)
        {
            value <<= 32 - length;
            while (length-- > 0)
            {
                PutBit((value & 0x80000000) != 0);
                value <<= 1;
            }
        }

        public void Flush()
        {
            if (_bits == 1) return;
            do { _bits <<= 1; } while ((_bits & 0x100) == 0);
            stream.WriteByte((byte)(_bits & 0xff));
            _bits = 1;
        }
    }
}
