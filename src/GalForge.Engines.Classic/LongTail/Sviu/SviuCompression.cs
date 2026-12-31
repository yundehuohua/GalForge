// Format reference (MIT): GARbro-Mod ArcFormats/Sviu/ArcPKZ.cs (morkt).
namespace GalForge.Engines.Classic;

internal static class SviuCompression
{
    internal static void LzUnpack(ReadOnlySpan<byte> input, byte[] output, int dst, CancellationToken ct)
    {
        byte[] frame = new byte[0x800];
        int framePos = 0x7E8;
        int src = 0;
        int ctl = 1;

        while (dst < output.Length)
        {
            if ((dst & 0xFFFF) == 0) ct.ThrowIfCancellationRequested();
            if (ctl == 1)
            {
                if (src >= input.Length) break;
                ctl = input[src++] | 0x100;
            }
            if ((ctl & 1) != 0)
            {
                Require(src < input.Length, "Truncated SVIU LZ literal.");
                byte b = input[src++];
                output[dst++] = b;
                frame[framePos++ & 0x7FF] = b;
            }
            else
            {
                Require(src + 1 < input.Length, "Truncated SVIU LZ match.");
                byte lo = input[src++];
                byte hi = input[src++];
                int offset = lo | ((hi & 0xE0) << 3);
                int count = (hi & 0x1F) + 2;
                for (int i = 0; i < count && dst < output.Length; i++)
                {
                    byte b = frame[(offset + i) & 0x7FF];
                    output[dst++] = b;
                    frame[framePos++ & 0x7FF] = b;
                }
            }
            ctl >>= 1;
        }
    }

    internal static byte[] UnpackScriptIfNeeded(byte[] data, long maxBytes, CancellationToken ct)
    {
        if (data.Length < 0x20 || !data.AsSpan(0, 4).SequenceEqual("SVS1"u8))
            return data;
        if (I32(data, 0x10) == 0)
            return data;
        int unpackedSize = Size(I32(data, 0x0C), maxBytes);
        int headerSize = I32(data, 0x14);
        int packedSize = I32(data, 0x1C);
        Require(headerSize >= 0x20 && headerSize <= unpackedSize && packedSize >= 0 && headerSize <= data.Length - packedSize,
            "Invalid SVS1 script header.");
        byte[] output = new byte[unpackedSize];
        Buffer.BlockCopy(data, 0, output, 0, headerSize);
        BinaryPrimitives.WriteInt32LittleEndian(output.AsSpan(0x10, 4), 0);
        LzUnpack(data.AsSpan(headerSize, packedSize), output, headerSize, ct);
        return output;
    }
}
