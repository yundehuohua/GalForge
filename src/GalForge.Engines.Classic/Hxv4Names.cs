using System.Buffers.Binary;
using System.Numerics;
using System.Text;

namespace GalForge.Engines.Classic;

internal static class Hxv4Names
{
    private const string Salt = "xp3hnp";

    private static readonly uint[] Blake2sIv =
    [
        0x6A09E667, 0xBB67AE85, 0x3C6EF372, 0xA54FF53A,
        0x510E527F, 0x9B05688C, 0x1F83D9AB, 0x5BE0CD19,
    ];

    private static readonly byte[][] Sigma =
    [
        [0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15],
        [14, 10, 4, 8, 9, 15, 13, 6, 1, 12, 0, 2, 11, 7, 5, 3],
        [11, 8, 12, 0, 5, 2, 15, 13, 10, 14, 3, 6, 7, 1, 9, 4],
        [7, 9, 3, 1, 13, 12, 11, 14, 2, 6, 5, 10, 4, 0, 15, 8],
        [9, 0, 5, 7, 2, 4, 10, 15, 14, 1, 11, 12, 6, 8, 3, 13],
        [2, 12, 6, 10, 0, 11, 8, 3, 4, 13, 7, 5, 15, 14, 1, 9],
        [12, 5, 1, 15, 14, 13, 4, 10, 0, 7, 6, 3, 9, 2, 8, 11],
        [13, 11, 7, 14, 12, 1, 3, 9, 5, 0, 15, 4, 8, 6, 2, 10],
        [6, 15, 14, 9, 11, 3, 0, 8, 12, 2, 13, 7, 1, 4, 10, 5],
        [10, 2, 8, 4, 7, 6, 1, 5, 15, 11, 9, 14, 3, 12, 13, 0],
    ];

    public static byte[] PathHash(string path)
    {
        string text = (path == "/" ? string.Empty : path) + Salt;
        ulong value = SipHash24Zero(Encoding.Unicode.GetBytes(text));
        byte[] result = new byte[8];
        BinaryPrimitives.WriteUInt64BigEndian(result, value);
        return result;
    }

    public static byte[] FilenameHash(string name)
    {
        byte[] result = new byte[32];
        HashFilename(name.AsSpan(), result);
        return result;
    }

    internal static void HashFilename(ReadOnlySpan<char> name, Span<byte> result)
    {
        const int saltLength = 6;
        int chars = name.Length + saltLength;
        Span<byte> data = chars <= 256 ? stackalloc byte[chars * 2] : new byte[chars * 2];
        int position = 0;
        foreach (char ch in name)
        {
            data[position++] = (byte)ch;
            data[position++] = (byte)(ch >> 8);
        }
        foreach (char ch in Salt)
        {
            data[position++] = (byte)ch;
            data[position++] = (byte)(ch >> 8);
        }

        Span<uint> state =
        [
            0x6B08E647, 0xBB67AE85, 0x3C6EF372, 0xA54FF53A,
            0x510E527F, 0x9B05688C, 0x1F83D9AB, 0x5BE0CD19,
            0, 0, 0, 0,
        ];
        uint total = 0;
        Span<byte> block = stackalloc byte[64];
        Span<uint> message = stackalloc uint[16];
        for (int offset = 0; offset < data.Length; offset += 64)
        {
            int take = Math.Min(64, data.Length - offset);
            total = unchecked(total + (uint)take);
            state[8] = total;
            state[10] = offset + take == data.Length ? uint.MaxValue : 0;
            block.Clear();
            data.Slice(offset, take).CopyTo(block);
            for (int index = 0; index < 16; index++)
                message[index] = BinaryPrimitives.ReadUInt32LittleEndian(block.Slice(index * 4, 4));
            Compress(state, message);
        }
        for (int index = 0; index < 8; index++)
            BinaryPrimitives.WriteUInt32LittleEndian(result.Slice(index * 4, 4), state[index]);
    }

    private static void Compress(Span<uint> state, ReadOnlySpan<uint> message)
    {
        Span<uint> work = stackalloc uint[16];
        for (int index = 0; index < 8; index++) work[index] = state[index];
        for (int index = 0; index < 8; index++) work[8 + index] = Blake2sIv[index];
        work[12] ^= state[8];
        work[13] ^= state[9];
        work[14] ^= state[10];
        work[15] ^= state[11];

        foreach (byte[] sigma in Sigma)
        {
            Mix(work, 0, 4, 8, 12, message[sigma[0]], message[sigma[1]]);
            Mix(work, 1, 5, 9, 13, message[sigma[2]], message[sigma[3]]);
            Mix(work, 2, 6, 10, 14, message[sigma[4]], message[sigma[5]]);
            Mix(work, 3, 7, 11, 15, message[sigma[6]], message[sigma[7]]);
            Mix(work, 0, 5, 10, 15, message[sigma[8]], message[sigma[9]]);
            Mix(work, 1, 6, 11, 12, message[sigma[10]], message[sigma[11]]);
            Mix(work, 2, 7, 8, 13, message[sigma[12]], message[sigma[13]]);
            Mix(work, 3, 4, 9, 14, message[sigma[14]], message[sigma[15]]);
        }
        for (int index = 0; index < 8; index++) state[index] ^= work[index] ^ work[index + 8];
    }

    private static void Mix(
        Span<uint> work,
        int a,
        int b,
        int c,
        int d,
        uint x,
        uint y)
    {
        work[a] = unchecked(work[a] + work[b] + x);
        work[d] = BitOperations.RotateRight(work[d] ^ work[a], 16);
        work[c] = unchecked(work[c] + work[d]);
        work[b] = BitOperations.RotateRight(work[b] ^ work[c], 12);
        work[a] = unchecked(work[a] + work[b] + y);
        work[d] = BitOperations.RotateRight(work[d] ^ work[a], 8);
        work[c] = unchecked(work[c] + work[d]);
        work[b] = BitOperations.RotateRight(work[b] ^ work[c], 7);
    }

    private static ulong SipHash24Zero(ReadOnlySpan<byte> data)
    {
        ulong v0 = 0x736F6D6570736575UL;
        ulong v1 = 0x646F72616E646F6DUL;
        ulong v2 = 0x6C7967656E657261UL;
        ulong v3 = 0x7465646279746573UL;
        int full = data.Length / 8 * 8;
        for (int offset = 0; offset < full; offset += 8)
        {
            ulong message = BinaryPrimitives.ReadUInt64LittleEndian(data.Slice(offset, 8));
            v3 ^= message;
            SipRound(ref v0, ref v1, ref v2, ref v3);
            SipRound(ref v0, ref v1, ref v2, ref v3);
            v0 ^= message;
        }
        ulong tail = (ulong)data.Length << 56;
        ReadOnlySpan<byte> remaining = data[full..];
        for (int index = 0; index < remaining.Length; index++)
            tail |= (ulong)remaining[index] << (index * 8);
        v3 ^= tail;
        SipRound(ref v0, ref v1, ref v2, ref v3);
        SipRound(ref v0, ref v1, ref v2, ref v3);
        v0 ^= tail;
        v2 ^= 0xFF;
        for (int round = 0; round < 4; round++)
            SipRound(ref v0, ref v1, ref v2, ref v3);
        return v0 ^ v1 ^ v2 ^ v3;
    }

    private static void SipRound(ref ulong v0, ref ulong v1, ref ulong v2, ref ulong v3)
    {
        v0 += v1;
        v1 = BitOperations.RotateLeft(v1, 13) ^ v0;
        v0 = BitOperations.RotateLeft(v0, 32);
        v2 += v3;
        v3 = BitOperations.RotateLeft(v3, 16) ^ v2;
        v0 += v3;
        v3 = BitOperations.RotateLeft(v3, 21) ^ v0;
        v2 += v1;
        v1 = BitOperations.RotateLeft(v1, 17) ^ v2;
        v2 = BitOperations.RotateLeft(v2, 32);
    }
}
