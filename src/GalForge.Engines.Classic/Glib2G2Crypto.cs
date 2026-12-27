namespace GalForge.Engines.Classic;

/// <summary>
/// Clean-room port of the keyless GLib2 G2 header/index/entry cipher
/// (GARbro-Mod ArcFormats/Glib2/ArcG2.cs, MIT).
/// </summary>
internal static class Glib2G2Crypto
{
    internal const uint HeaderKey = 0x8465B49B;
    internal const int EntryChunkSize = 0x20000;

    private const string PermutationHashData =
        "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";

    private static readonly ushort[] PermutationHashes = DecodeHashes();

    private static readonly byte[][] MutationOrder =
    [
        [3, 2, 1, 0],
        [0, 2, 1, 3],
        [1, 0, 3, 2],
        [3, 0, 2, 1],
        [2, 1, 3, 0],
        [3, 2, 1, 0]
    ];

    internal static Glib2G2PermutationScheme? Create(uint key)
    {
        ushort hash = unchecked((ushort)((key * 0x5FUL) >> 13));
        int index = Array.IndexOf(PermutationHashes, hash);
        if (index < 0) return null;

        int srcOrder = index / 150;
        int dstOrder = index / 30 - 5 * srcOrder;
        if (dstOrder >= srcOrder) ++dstOrder;
        int secondAction = (index / 5) % 6;
        int firstAction = index % 5;
        if (firstAction >= secondAction) ++firstAction;
        return new(MutationOrder[srcOrder], MutationOrder[dstOrder], firstAction, secondAction);
    }

    private static ushort[] DecodeHashes()
    {
        byte[] bytes = Convert.FromBase64String(PermutationHashData);
        var result = new ushort[bytes.Length / 2];
        for (int i = 0; i < result.Length; i++)
            result[i] = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(i * 2, 2));
        return result;
    }
}

internal sealed class Glib2G2PermutationScheme(
    byte[] sourceOrder,
    byte[] destinationOrder,
    int firstAction,
    int secondAction)
{
    internal void Decrypt(ReadOnlySpan<byte> input, Span<byte> output) =>
        Transform(input, output, encrypt: false);

    internal void Encrypt(ReadOnlySpan<byte> input, Span<byte> output) =>
        Transform(input, output, encrypt: true);

    private void Transform(ReadOnlySpan<byte> input, Span<byte> output, bool encrypt)
    {
        if (output.Length < input.Length) throw new ArgumentException("Output buffer is too small.", nameof(output));
        int length = input.Length;
        int wordLength = length & ~3;
        for (int i = 0; i < wordLength; i++)
        {
            int block = i & ~3;
            int src = block + sourceOrder[i & 3];
            int dst = block + destinationOrder[i & 3];
            if (encrypt)
                output[src] = (byte)ApplyInverse(firstAction, i,
                    ApplyInverse(secondAction, i, input[dst]));
            else
                output[dst] = (byte)Apply(secondAction, i,
                    Apply(firstAction, i, input[src]));
        }
        for (int i = wordLength; i < length; i++)
        {
            if (encrypt)
                output[i] = (byte)ApplyInverse(firstAction, i,
                    ApplyInverse(secondAction, i, input[i]));
            else
                output[i] = (byte)Apply(secondAction, i,
                    Apply(firstAction, i, input[i]));
        }
    }

    private static int Apply(int action, int i, int value) => action switch
    {
        0 => RotateRight((byte)value, i),
        1 => value ^ i,
        2 => ~value,
        3 => ~(value - 100),
        4 => value + i,
        5 => RotateLeft((byte)value, 4),
        _ => throw new InvalidOperationException("Unknown GLib2 permutation action.")
    };

    private static int ApplyInverse(int action, int i, int value) => action switch
    {
        0 => RotateLeft((byte)value, i),
        1 => value ^ i,
        2 => ~value,
        3 => (~value) + 100,
        4 => value - i,
        5 => RotateLeft((byte)value, 4),
        _ => throw new InvalidOperationException("Unknown GLib2 permutation action.")
    };

    private static byte RotateRight(byte value, int count)
    {
        count &= 7;
        return (byte)((value >> count) | (value << (8 - count)));
    }

    private static byte RotateLeft(byte value, int count)
    {
        count &= 7;
        return (byte)((value << count) | (value >> (8 - count)));
    }
}
