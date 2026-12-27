namespace GalForge.Engines.Classic;

// Adaptive arithmetic coding shared by ERI raster blocks and ERISA-N archive entries.
internal sealed class ErisaRangeReader
{
    private const ushort Escape = 256;
    private readonly byte[] _input;
    private long _bit;
    private int _code, _width = 65535;

    public ErisaRangeReader(byte[] input, int startBit)
    {
        _input = input;
        Require(startBit >= 0 && startBit + 32L <= input.LongLength * 8);
        for (_bit = startBit; _bit < startBit + 32L; _bit++)
            _code = (_code << 1) | ((input[_bit / 8] >> (7 - (int)(_bit & 7))) & 1);
        Require(_code is >= 0 and < 65535, "Invalid ERISA initial interval.");
    }

    // Symbols are sorted by descending frequency, preserving the order of equal weights.
    internal sealed class Model
    {
        internal readonly record struct Symbol(ushort Id, ushort Weight);
        public readonly Symbol[] Symbols = new Symbol[257];
        public readonly Model?[] Children = new Model?[128];
        public readonly ushort[] Hits = new ushort[128];
        public int Count, Total;

        public Model(Model? prior = null)
        {
            if (prior == null)
            {
                for (ushort i = 0; i < 256; i++) Append(i);
            }
            else
            {
                for (int i = 0; i < prior.Count; i++)
                {
                    var (id, frequency) = prior.Symbols[i];
                    if (id != Escape && frequency >= 16) Append(id, (ushort)(frequency >> 4));
                }
            }
            Append(Escape);
        }

        public void Append(ushort id, ushort weight = 1)
        {
            Require(Count < Symbols.Length);
            Symbols[Count++] = new(id, weight);
            Total += weight;
        }

        public ushort Promote(int slot)
        {
            var value = Symbols[slot];
            int target = slot;
            while (target > 0 && Symbols[target - 1].Weight == value.Weight) target--;
            if (slot != target) Array.Copy(Symbols, target, Symbols, target + 1, slot - target);
            Symbols[target] = new(value.Id, (ushort)(value.Weight + 1));
            if (++Total >= 8192)
            {
                Total = 0;
                for (int i = 0; i < Count; i++)
                {
                    var (id, weight) = Symbols[i];
                    ushort half = (ushort)((weight + 1) / 2);
                    Symbols[i] = new(id, half);
                    Total += half;
                }
                for (int i = 0; i < Hits.Length; i++) Hits[i] >>= 1;
            }
            return value.Id;
        }
    }

    internal ushort Symbol(Model table)
    {
        int scaled = _code * table.Total / _width;
        Require(scaled < table.Total, "Invalid ERISA arithmetic code.");
        int lower = 0, slot = 0;
        while (lower + table.Symbols[slot].Weight <= scaled) lower += table.Symbols[slot++].Weight;
        _code -= (_width * lower + table.Total - 1) / table.Total;
        _width = _width * table.Symbols[slot].Weight / table.Total;
        Require(_width > 0 && _code >= 0);
        while (_width < 32768)
        {
            Require(_bit < _input.LongLength * 8 + 16, "Truncated ERISA stream.");
            int bit = _bit < _input.LongLength * 8 ? (_input[_bit / 8] >> (7 - (int)(_bit & 7))) & 1 : 0;
            _bit++;
            _width *= 2;
            _code = ((_code << 1) | bit) & 65535;
        }
        return table.Promote(slot);
    }
}
