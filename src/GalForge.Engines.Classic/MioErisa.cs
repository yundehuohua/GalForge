namespace GalForge.Engines.Classic;

/// <summary>ERISA bitstream reader ported from GARbro's MIT-licensed Entis reader.</summary>
internal abstract class MioEntropyContext
{
    private readonly byte[] _input = new byte[0x10004];
    private int _inputPosition;
    private int _inputLength;
    private uint _word;
    private int _wordBits;
    private int _buffered;
    private int _next;

    public void Attach(byte[] data, int offset, int length)
    {
        Require(length >= 0 && checked(offset + length) <= data.Length);
        int padded = (length + 3) & ~3;
        Array.Clear(_input);
        Buffer.BlockCopy(data, offset, _input, 0, length);
        _inputPosition = 0;
        _inputLength = padded;
        _next = 0;
        _buffered = 0;
        _wordBits = 0;
    }

    public abstract int Decode(sbyte[] destination, int count);

    public void Flush()
    {
        _wordBits = 0;
        _buffered = 0;
    }

    protected int ReadNextData(byte[] destination, int count)
    {
        int available = Math.Min(count, _inputLength - _inputPosition);
        if (available <= 0) return 0;
        Buffer.BlockCopy(_input, _inputPosition, destination, 0, available);
        _inputPosition += available;
        return available;
    }

    protected bool EnsureWord() => Prefetch();
    protected uint CurrentWord => _word;
    protected void ShiftOne()
    {
        _wordBits--;
        _word <<= 1;
    }

    private bool Prefetch()
    {
        if (_wordBits != 0) return true;
        if (_buffered == 0)
        {
            _next = 0;
            _buffered = ReadNextData(_input, _inputLength);
            if (_buffered == 0) return false;
        }
        _wordBits = 32;
        _word = ((uint)_input[_next] << 24) |
                ((uint)_input[_next + 1] << 16) |
                ((uint)_input[_next + 2] << 8) |
                _input[_next + 3];
        _next += 4;
        _buffered -= 4;
        return true;
    }

    public int GetABit()
    {
        if (!Prefetch()) return 1;
        int value = (int)_word >> 31;
        _wordBits--;
        _word <<= 1;
        return value;
    }

    public uint GetNBits(int count)
    {
        uint code = 0;
        while (count > 0)
        {
            if (!Prefetch()) break;
            int take = Math.Min(count, _wordBits);
            code = (code << take) | (_word >> (32 - take));
            count -= take;
            _wordBits -= take;
            _word <<= take;
        }
        return code;
    }

    protected int GetGammaCode()
    {
        if (!Prefetch()) return 0;
        _wordBits--;
        uint value = _word;
        _word <<= 1;
        if ((value & 0x80000000) == 0) return 1;
        if (!Prefetch()) return 0;
        int code = 0;
        if ((~_word & 0x55000000) != 0 && _wordBits >= 8)
        {
            uint index = (_word >> 24) << 1;
            code = GammaLookup[(int)index];
            int bits = GammaLookup[(int)index + 1];
            _wordBits -= bits;
            _word <<= bits;
            return code;
        }

        int baseline = 2;
        while (true)
        {
            if (_wordBits >= 2)
            {
                value = _word;
                _word <<= 2;
                code = (code << 1) | (int)(value >> 31);
                _wordBits -= 2;
                if ((value & 0x40000000) == 0) return code + baseline;
                baseline <<= 1;
            }
            else
            {
                if (!Prefetch()) return 0;
                code = (code << 1) | (int)(_word >> 31);
                _wordBits--;
                _word <<= 1;
                if (!Prefetch()) return 0;
                value = _word;
                _wordBits--;
                _word <<= 1;
                if ((value & 0x80000000) == 0) return code + baseline;
                baseline <<= 1;
            }
        }
    }

    protected static void Require(bool valid, string message = "Invalid Entis audio stream.")
    {
        if (!valid) throw new InvalidDataException(message);
    }

    private static ReadOnlySpan<int> GammaLookup =>
    [
        2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2,
        2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2,
        2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2,
        2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2,
        2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2,
        2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2,
        2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2,
        2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2,
        4, 4, 4, 4, 4, 4, 4, 4, 4, 4, 4, 4, 4, 4, 4, 4,
        4, 4, 4, 4, 4, 4, 4, 4, 4, 4, 4, 4, 4, 4, 4, 4,
        8, 6, 8, 6, 8, 6, 8, 6, 16, 8, 255, 255, 17, 8, 255, 255,
        9, 6, 9, 6, 9, 6, 9, 6, 18, 8, 255, 255, 19, 8, 255, 255,
        5, 4, 5, 4, 5, 4, 5, 4, 5, 4, 5, 4, 5, 4, 5, 4,
        5, 4, 5, 4, 5, 4, 5, 4, 5, 4, 5, 4, 5, 4, 5, 4,
        10, 6, 10, 6, 10, 6, 10, 6, 20, 8, 255, 255, 21, 8, 255, 255,
        11, 6, 11, 6, 11, 6, 11, 6, 22, 8, 255, 255, 23, 8, 255, 255,
        3, 2, 3, 2, 3, 2, 3, 2, 3, 2, 3, 2, 3, 2, 3, 2,
        3, 2, 3, 2, 3, 2, 3, 2, 3, 2, 3, 2, 3, 2, 3, 2,
        3, 2, 3, 2, 3, 2, 3, 2, 3, 2, 3, 2, 3, 2, 3, 2,
        3, 2, 3, 2, 3, 2, 3, 2, 3, 2, 3, 2, 3, 2, 3, 2,
        3, 2, 3, 2, 3, 2, 3, 2, 3, 2, 3, 2, 3, 2, 3, 2,
        3, 2, 3, 2, 3, 2, 3, 2, 3, 2, 3, 2, 3, 2, 3, 2,
        3, 2, 3, 2, 3, 2, 3, 2, 3, 2, 3, 2, 3, 2, 3, 2,
        3, 2, 3, 2, 3, 2, 3, 2, 3, 2, 3, 2, 3, 2, 3, 2,
        6, 4, 6, 4, 6, 4, 6, 4, 6, 4, 6, 4, 6, 4, 6, 4,
        6, 4, 6, 4, 6, 4, 6, 4, 6, 4, 6, 4, 6, 4, 6, 4,
        12, 6, 12, 6, 12, 6, 12, 6, 24, 8, 255, 255, 25, 8, 255, 255,
        13, 6, 13, 6, 13, 6, 13, 6, 26, 8, 255, 255, 27, 8, 255, 255,
        7, 4, 7, 4, 7, 4, 7, 4, 7, 4, 7, 4, 7, 4, 7, 4,
        7, 4, 7, 4, 7, 4, 7, 4, 7, 4, 7, 4, 7, 4, 7, 4,
        14, 6, 14, 6, 14, 6, 14, 6, 28, 8, 255, 255, 29, 8, 255, 255,
        15, 6, 15, 6, 15, 6, 15, 6, 30, 8, 255, 255, 31, 8, 255, 255
    ];
}

internal class MioRleContext : MioEntropyContext
{
    private int _zeroFlag;
    private uint _length;

    public override int Decode(sbyte[] destination, int count)
    {
        int written = 0;
        if (_length == 0)
        {
            _length = (uint)GetGammaCode();
            if (_length == 0) return 0;
        }

        while (true)
        {
            int repeat = Math.Min((int)Math.Min(_length, int.MaxValue), count);
            Require(repeat > 0);
            _length -= (uint)repeat;
            count -= repeat;
            if (_zeroFlag == 0)
            {
                written += repeat;
                while (repeat-- > 0) destination[written - 1 - repeat] = 0;
            }
            else
            {
                for (int i = 0; i < repeat; i++)
                {
                    int sign = GetABit();
                    int code = GetGammaCode();
                    if (code == 0) return written;
                    destination[written++] = (sbyte)((code ^ sign) - sign);
                }
            }

            if (count == 0)
            {
                if (_length == 0) _zeroFlag = ~_zeroFlag;
                return written;
            }
            _zeroFlag = ~_zeroFlag;
            _length = (uint)GetGammaCode();
            if (_length == 0) return written;
        }
    }
}

internal sealed class MioHuffmanContext : MioRleContext
{
    private const int CodeFlag = int.MinValue;
    private const int HuffmanEscape = 0x7FFFFFFF;
    private const int HuffmanNull = 0x8000;
    private const int HuffmanMax = 0x4000;
    private const int HuffmanRoot = 0x200;

    private int _flags;
    private HuffmanTree[] _trees = [];
    private HuffmanTree _last = new();

    public void Prepare(int flags = 1)
    {
        _flags = flags;
        _trees = new HuffmanTree[0x101];
        if (flags == 0)
        {
            var shared = new HuffmanTree();
            for (int i = 0; i < _trees.Length; i++) _trees[i] = shared;
            _trees[0x100] = new HuffmanTree();
        }
        else
        {
            for (int i = 0; i < _trees.Length; i++) _trees[i] = new HuffmanTree();
        }
        _last = _trees[0];
    }

    public override int Decode(sbyte[] destination, int count)
    {
        HuffmanTree tree = _last;
        int written = 0;
        while (written < count)
        {
            int symbol = GetCode(tree);
            if (symbol == HuffmanEscape) break;
            destination[written++] = (sbyte)symbol;
            if (symbol == 0)
            {
                int length = GetLength(_trees[0x100]);
                if (length == HuffmanEscape) break;
                length--;
                while (length-- > 0 && written < count) destination[written++] = 0;
            }
            tree = _trees[symbol & 0xFF];
        }
        _last = tree;
        return written;
    }

    private int GetLength(HuffmanTree tree)
    {
        int code = ReadTree(tree);
        if (code != HuffmanEscape) return code;
        code = GetGammaCode();
        if (code == -1) return HuffmanEscape;
        tree.AddNewEntry(code);
        return code;
    }

    private int GetCode(HuffmanTree tree)
    {
        int code = ReadTree(tree);
        if (code != HuffmanEscape) return code;
        code = (int)GetNBits(8);
        tree.AddNewEntry(code);
        return code;
    }

    private int ReadTree(HuffmanTree tree)
    {
        if (tree.Escape == HuffmanNull) return HuffmanEscape;
        int entry = HuffmanRoot;
        int child = tree.Nodes[HuffmanRoot].ChildCode;
        do
        {
            if (!EnsureWord()) return HuffmanEscape;
            entry = child + (int)(CurrentWord >> 31);
            child = tree.Nodes[entry].ChildCode;
            ShiftOne();
        }
        while ((child & CodeFlag) == 0);

        if (_flags != 0 || tree.Nodes[HuffmanRoot].Weight < HuffmanMax - 1)
            tree.IncreaseOccurrence(entry);
        return child & ~CodeFlag;
    }

    private sealed class HuffmanNode
    {
        public ushort Weight;
        public ushort Parent;
        public int ChildCode;

        public void CopyFrom(HuffmanNode other)
        {
            Weight = other.Weight;
            Parent = other.Parent;
            ChildCode = other.ChildCode;
        }
    }

    private sealed class HuffmanTree
    {
        public readonly HuffmanNode[] Nodes = new HuffmanNode[0x201];
        private readonly int[] _lookup = new int[0x100];
        public int Escape;
        private int _pointer;

        public HuffmanTree()
        {
            for (int i = 0; i < Nodes.Length; i++) Nodes[i] = new HuffmanNode();
            for (int i = 0; i < _lookup.Length; i++) _lookup[i] = HuffmanNull;
            Escape = HuffmanNull;
            _pointer = HuffmanRoot;
            Nodes[HuffmanRoot].Weight = 0;
            Nodes[HuffmanRoot].Parent = HuffmanNull;
            Nodes[HuffmanRoot].ChildCode = HuffmanNull;
        }

        public void IncreaseOccurrence(int entry)
        {
            Nodes[entry].Weight++;
            Normalize(entry);
            if (Nodes[HuffmanRoot].Weight >= HuffmanMax) Rebuild();
        }

        private void Recount(int parent)
        {
            int child = Nodes[parent].ChildCode;
            Nodes[parent].Weight = (ushort)(Nodes[child].Weight + Nodes[child + 1].Weight);
        }

        private void Normalize(int entry)
        {
            while (entry < HuffmanRoot)
            {
                int swap = entry + 1;
                ushort weight = Nodes[entry].Weight;
                while (swap < HuffmanRoot)
                {
                    if (Nodes[swap].Weight >= weight) break;
                    swap++;
                }
                if (entry == --swap)
                {
                    entry = Nodes[entry].Parent;
                    Recount(entry);
                    continue;
                }

                if ((Nodes[entry].ChildCode & CodeFlag) == 0)
                {
                    int child = Nodes[entry].ChildCode;
                    Nodes[child].Parent = (ushort)swap;
                    Nodes[child + 1].Parent = (ushort)swap;
                }
                else
                {
                    int code = Nodes[entry].ChildCode & ~CodeFlag;
                    if (code != HuffmanEscape) _lookup[code & 0xFF] = swap;
                    else Escape = swap;
                }
                if ((Nodes[swap].ChildCode & CodeFlag) == 0)
                {
                    int child = Nodes[swap].ChildCode;
                    Nodes[child].Parent = (ushort)entry;
                    Nodes[child + 1].Parent = (ushort)entry;
                }
                else
                {
                    int code = Nodes[swap].ChildCode & ~CodeFlag;
                    if (code != HuffmanEscape) _lookup[code & 0xFF] = entry;
                    else Escape = entry;
                }

                HuffmanNode moved = Nodes[swap];
                ushort entryParent = Nodes[entry].Parent;
                ushort swapParent = Nodes[swap].Parent;
                Nodes[swap] = Nodes[entry];
                Nodes[entry] = moved;
                Nodes[swap].Parent = swapParent;
                Nodes[entry].Parent = entryParent;
                Recount(swapParent);
                entry = swapParent;
            }
        }

        public void AddNewEntry(int code)
        {
            if (_pointer > 0)
            {
                _pointer -= 2;
                int index = _pointer;
                HuffmanNode fresh = Nodes[index];
                fresh.Weight = 1;
                fresh.ChildCode = CodeFlag | code;
                _lookup[code & 0xFF] = index;
                HuffmanNode root = Nodes[HuffmanRoot];
                if (root.ChildCode != HuffmanNull)
                {
                    HuffmanNode parent = Nodes[index + 2];
                    HuffmanNode child = Nodes[index + 1];
                    child.CopyFrom(parent);
                    if ((child.ChildCode & CodeFlag) != 0)
                    {
                        int existing = child.ChildCode & ~CodeFlag;
                        if (existing != HuffmanEscape) _lookup[existing & 0xFF] = index + 1;
                        else Escape = index + 1;
                    }
                    parent.Weight = (ushort)(fresh.Weight + child.Weight);
                    parent.Parent = child.Parent;
                    parent.ChildCode = index;
                    fresh.Parent = child.Parent = (ushort)(index + 2);
                    Normalize(index + 2);
                }
                else
                {
                    fresh.Parent = HuffmanRoot;
                    Escape = index + 1;
                    HuffmanNode escape = Nodes[Escape];
                    escape.Weight = 1;
                    escape.Parent = HuffmanRoot;
                    escape.ChildCode = CodeFlag | HuffmanEscape;
                    root.Weight = 2;
                    root.ChildCode = index;
                }
            }
            else
            {
                HuffmanNode entry = Nodes[_pointer];
                if (entry.ChildCode == (CodeFlag | HuffmanEscape)) entry = Nodes[_pointer + 1];
                entry.ChildCode = CodeFlag | code;
            }
        }

        private void Rebuild()
        {
            int next = HuffmanRoot;
            for (int i = HuffmanRoot - 1; i >= _pointer; i--)
            {
                if ((Nodes[i].ChildCode & CodeFlag) != 0)
                {
                    Nodes[i].Weight = (ushort)((Nodes[i].Weight + 1) >> 1);
                    Nodes[next--].CopyFrom(Nodes[i]);
                }
            }
            next++;

            for (int i = _pointer; ; i += 2)
            {
                Nodes[i].CopyFrom(Nodes[next]);
                Nodes[i + 1].CopyFrom(Nodes[next + 1]);
                next += 2;
                HuffmanNode first = Nodes[i];
                HuffmanNode second = Nodes[i + 1];
                if ((first.ChildCode & CodeFlag) == 0)
                {
                    int child = first.ChildCode;
                    Nodes[child].Parent = (ushort)i;
                    Nodes[child + 1].Parent = (ushort)i;
                }
                else
                {
                    int code = first.ChildCode & ~CodeFlag;
                    if (code == HuffmanEscape) Escape = i;
                    else _lookup[code & 0xFF] = i;
                }
                if ((second.ChildCode & CodeFlag) == 0)
                {
                    int child = second.ChildCode;
                    Nodes[child].Parent = (ushort)(i + 1);
                    Nodes[child + 1].Parent = (ushort)(i + 1);
                }
                else
                {
                    int code = second.ChildCode & ~CodeFlag;
                    if (code == HuffmanEscape) Escape = i + 1;
                    else _lookup[code & 0xFF] = i + 1;
                }
                ushort weight = (ushort)(first.Weight + second.Weight);
                if (next <= HuffmanRoot)
                {
                    int j = next;
                    while (true)
                    {
                        if (weight <= Nodes[j].Weight)
                        {
                            Nodes[j - 1].Weight = weight;
                            Nodes[j - 1].ChildCode = i;
                            break;
                        }
                        Nodes[j - 1].CopyFrom(Nodes[j]);
                        if (++j > HuffmanRoot)
                        {
                            Nodes[HuffmanRoot].Weight = weight;
                            Nodes[HuffmanRoot].ChildCode = i;
                            break;
                        }
                    }
                    next--;
                }
                else
                {
                    Nodes[HuffmanRoot].Weight = weight;
                    Nodes[HuffmanRoot].Parent = HuffmanNull;
                    Nodes[HuffmanRoot].ChildCode = i;
                    first.Parent = HuffmanRoot;
                    second.Parent = HuffmanRoot;
                    break;
                }
            }
        }
    }
}

internal static class MioErisa
{
    private const int MaxDegree = 12;
    private const float CosPi4 = 0.70710678118654752440f;
    private const float TwoCosPi4 = 1.41421356237309504880f;
    private static readonly float[][] DctK = new float[MaxDegree][];
    private static readonly float[] DctK2 = new float[2];

    static MioErisa()
    {
        DctK[0] = null!;
        DctK[1] = DctK2;
        for (int degree = 2; degree < MaxDegree; degree++) DctK[degree] = new float[1 << degree];
        for (int degree = 1; degree < MaxDegree; degree++)
        {
            int count = 1 << degree;
            double step = 2.0 * Math.PI / (4.0 * count);
            double angle = Math.PI / (4.0 * count);
            for (int i = 0; i < count; i++, angle += step)
                DctK[degree][i] = (float)Math.Cos(angle);
        }
    }

    public readonly record struct Revolve(float Sin, float Cos);

    public static Revolve[] CreateRevolve(int degree)
    {
        int count = 1 << degree;
        int levels = 1;
        for (int n = count / 2; n >= 8; n /= 8) levels++;
        var result = new Revolve[levels * 8];
        double scale = Math.PI / (count * 2);
        int next = 0;
        int step = 2;
        do
        {
            for (int i = 0; i < 7; i++)
            {
                double cos = 1.0;
                double angle = 0.0;
                for (int j = 0; j < i; j++)
                {
                    angle += step;
                    cos = cos * result[next + j].Sin + result[next + j].Cos * Math.Cos(angle * scale);
                }
                double rotation = Math.Atan2(cos, Math.Cos((angle + step) * scale));
                result[next + i] = new Revolve((float)Math.Sin(rotation), (float)Math.Cos(rotation));
            }
            next += 7;
            step *= 8;
        }
        while (step < count);
        return result;
    }

    public static void OddGivensInverse(float[] source, int start, Revolve[] revolve, int degree)
    {
        int count = 1 << degree;
        int index = 1;
        int step = 2;
        int level = (count / 2) / 8;
        int resolve = 0;
        while (true)
        {
            resolve += 7;
            index += step * 7;
            step *= 8;
            if (level <= 8) break;
            level /= 8;
        }
        int point = index + step * (level - 2);
        for (int j = level - 2; j >= 0; j--)
        {
            float first = source[start + point];
            float second = source[start + point + step];
            source[start + point] = first * revolve[resolve + j].Cos + second * revolve[resolve + j].Sin;
            source[start + point + step] = second * revolve[resolve + j].Cos - first * revolve[resolve + j].Sin;
            point -= step;
        }
        for (; level <= (count / 2) / 8; level *= 8)
        {
            resolve -= 7;
            step /= 8;
            index -= step * 7;
            for (int i = 0; i < level; i++)
            {
                point = i * (step * 8) + index + step * 6;
                for (int j = 6; j >= 0; j--)
                {
                    float first = source[start + point];
                    float second = source[start + point + step];
                    source[start + point] = first * revolve[resolve + j].Cos + second * revolve[resolve + j].Sin;
                    source[start + point + step] = second * revolve[resolve + j].Cos - first * revolve[resolve + j].Sin;
                    point -= step;
                }
            }
        }
    }

    public static void FastIPlot(float[] source, int start, int degree)
    {
        int count = 1 << degree;
        for (int i = 0; i < count; i += 2)
        {
            float first = source[start + i];
            float second = source[start + i + 1];
            source[start + i] = 0.5f * (first + second);
            source[start + i + 1] = 0.5f * (first - second);
        }
    }

    public static void FastILot(float[] destination, float[] first, int firstStart,
        float[] second, int secondStart, int degree)
    {
        int count = 1 << degree;
        for (int i = 0; i < count; i += 2)
        {
            float left = first[firstStart + i];
            float right = second[secondStart + i + 1];
            destination[i] = left + right;
            destination[i + 1] = left - right;
        }
    }

    public static void FastIDct(float[] destination, float[] source, int sourceStart,
        int sourceStep, float[] work, int degree)
        => FastIDct(destination, 0, source, sourceStart, sourceStep, work, degree);

    private static void FastIDct(float[] destination, int destinationStart, float[] source,
        int sourceStart, int sourceStep, float[] work, int degree)
    {
        Require(degree is >= 2 and <= MaxDegree);
        if (degree == 2)
        {
            float first = source[sourceStart];
            float second = CosPi4 * source[sourceStart + sourceStep * 2];
            float even0 = first + second;
            float even1 = first - second;
            first = DctK2[0] * source[sourceStart + sourceStep];
            second = DctK2[1] * source[sourceStart + sourceStep * 3];
            float odd0 = first + second;
            float odd1 = TwoCosPi4 * (first - second) - odd0;
            destination[destinationStart] = even0 + odd0;
            destination[destinationStart + 3] = even0 - odd0;
            destination[destinationStart + 1] = even1 + odd1;
            destination[destinationStart + 2] = even1 - odd1;
            return;
        }

        int count = 1 << degree;
        int half = count >> 1;
        int sourceNextStep = sourceStep << 1;
        FastIDct(destination, destinationStart, source, sourceStart, sourceNextStep, work, degree - 1);
        float[] table = DctK[degree - 1];
        int oddDestination = destinationStart + half;
        int nextSource = sourceStart + sourceStep;
        for (int i = 0; i < half; i++)
        {
            work[i] = source[nextSource] * table[i];
            nextSource += sourceNextStep;
        }
        FastDct(destination, oddDestination, 1, work, 0, work, half, degree - 1);
        for (int i = 0; i < half; i++) destination[oddDestination + i] += destination[oddDestination + i];
        for (int i = 1; i < half; i++) destination[oddDestination + i] -= destination[oddDestination + i - 1];
        int quad = half >> 1;
        for (int i = 0; i < quad; i++)
        {
            float a = destination[destinationStart + i] + destination[half + i];
            float d = destination[destinationStart + i] - destination[half + i];
            float b = destination[half - 1 - i] + destination[destinationStart + count - 1 - i];
            float c = destination[half - 1 - i] - destination[destinationStart + count - 1 - i];
            destination[destinationStart + i] = a;
            destination[half - 1 - i] = b;
            destination[half + i] = c;
            destination[destinationStart + count - 1 - i] = d;
        }
    }

    private static void FastDct(float[] destination, int destinationStart, int destinationStep,
        float[] source, int sourceStart, float[] work, int workStart, int degree)
    {
        Require(degree is >= 2 and <= MaxDegree);
        if (degree == 2)
        {
            float a = source[sourceStart] + source[sourceStart + 3];
            float c = source[sourceStart] - source[sourceStart + 3];
            float b = source[sourceStart + 1] + source[sourceStart + 2];
            float d = source[sourceStart + 1] - source[sourceStart + 2];
            destination[destinationStart] = 0.5f * (a + b);
            destination[destinationStart + destinationStep * 2] = CosPi4 * (a - b);
            c *= DctK2[0];
            d *= DctK2[1];
            a = c + d;
            b = TwoCosPi4 * (c - d) - a;
            destination[destinationStart + destinationStep] = a;
            destination[destinationStart + destinationStep * 3] = b;
            return;
        }

        int count = 1 << degree;
        int half = count >> 1;
        for (int i = 0; i < half; i++)
        {
            work[workStart + i] = source[sourceStart + i] + source[sourceStart + count - i - 1];
            work[workStart + i + half] = source[sourceStart + i] - source[sourceStart + count - i - 1];
        }
        int nextStep = destinationStep << 1;
        FastDct(destination, destinationStart, nextStep, work, workStart, source, sourceStart, degree - 1);
        float[] table = DctK[degree - 1];
        sourceStart = workStart + half;
        destinationStart += destinationStep;
        for (int i = 0; i < half; i++) work[sourceStart + i] *= table[i];
        FastDct(destination, destinationStart, nextStep, work, sourceStart, work, workStart, degree - 1);
        int next = destinationStart;
        for (int i = 0; i < half; i++, next += nextStep) destination[next] += destination[next];
        next = destinationStart;
        for (int i = 1; i < half; i++, next += nextStep)
            destination[next + nextStep] -= destination[next];
    }

    public static void RoundR32ToWord(byte[] destination, int destinationIndex, int channels,
        float[] source, int count)
    {
        int step = channels * 2;
        for (int i = 0; i < count; i++, destinationIndex += step)
        {
            int value = Round(source[i]);
            short sample = (short)Math.Clamp(value, -0x8000, 0x7FFF);
            BinaryPrimitives.WriteInt16LittleEndian(destination.AsSpan(destinationIndex, 2), sample);
        }
    }

    private static int Round(float value) => value >= 0f
        ? (int)Math.Floor(value + 0.5f)
        : (int)Math.Ceiling(value - 0.5f);

    private static void Require(bool valid)
    {
        if (!valid) throw new InvalidDataException("Invalid ERISA transform degree.");
    }
}
