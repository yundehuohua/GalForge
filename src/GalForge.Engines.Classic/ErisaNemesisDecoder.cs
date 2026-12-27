using Model = GalForge.Engines.Classic.ErisaRangeReader.Model;

namespace GalForge.Engines.Classic;

/// <summary>ERISA-N entropy and phrase decompression for NOA filedata records (mode 0x80000010).</summary>
internal sealed class ErisaNemesisDecoder
{
    private const int Escape = 256;
    private const int MaxContexts = 2048;
    private static ReadOnlySpan<byte> PrefixBits => [7, 5, 4, 3];
    private static ReadOnlySpan<byte> Thresholds => [1, 8, 16, 32];

    private readonly ErisaRangeReader _range;
    private byte[] _output;
    private readonly int _maxOutput;
    private readonly CancellationToken _cancel;
    private readonly Model _root = new(), _distance = new(), _copy = new(), _repeat = new();
    private readonly ushort[] _occurrences = new ushort[256 * 256];
    private readonly byte[] _cursor = new byte[256];
    private int _models, _written;


    public static byte[] Expand(IBinarySource s, long offset, long stored, long length, OperationContext ctx)
    {
        Require(stored >= 8);
        int expected = Size(length, ctx.Limits.MaxExtractionBytes);
        // Each context stores up to 257 symbol pairs and 128 child/counter slots.
        long working = 160 * 1024L + Math.Min(length, MaxContexts) * 3072L;
        Size(checked(length + stored + working), ctx.Limits.MaxMemoryCacheBytes);
        var data = Bytes(s, offset, stored - 4, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
        return new ErisaNemesisDecoder(data, expected, ctx.CancellationToken).Read();
    }

    /// <summary>
    /// Decodes an ERISA-N stream whose uncompressed length is not known in advance
    /// (e.g. the IDR_COTOMI EXE resource) and stops at the end marker.
    /// </summary>
    public static byte[] ExpandToEnd(IBinarySource s, long offset, long stored, long maxLength, OperationContext ctx)
    {
        Require(stored >= 8);
        int max = Size(maxLength, ctx.Limits.MaxExtractionBytes);
        Size(checked(stored + max), ctx.Limits.MaxMemoryCacheBytes);
        var data = Bytes(s, offset, stored - 4, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
        return new ErisaNemesisDecoder(data, max, ctx.CancellationToken, untilEnd: true).Read(untilEnd: true);
    }

    private ErisaNemesisDecoder(byte[] data, int length, CancellationToken cancel, bool untilEnd = false)
    {
        _range = new(data, 0);
        _maxOutput = length;
        _output = new byte[untilEnd ? Math.Min(length, 4096) : length];
        _cancel = cancel;
    }

    private void Emit(byte value)
    {
        if (_written == _output.Length)
        {
            Require(_written < _maxOutput, "ERISA-N output exceeds the configured limit.");
            Array.Resize(ref _output, (int)Math.Min(_maxOutput, Math.Max(256L, _output.Length * 2L)));
        }
        _occurrences[(value << 8) + _cursor[value]++] = (ushort)_written;
        _output[_written++] = value;
    }

    private Model Select(int limit, out int depth, out int branch)
    {
        var model = _root;
        branch = 0;
        for (depth = 0; depth < limit; depth++)
        {
            byte recent = _written > depth ? _output[_written - 1 - depth] : (byte)0;
            branch = recent >> (8 - PrefixBits[depth]);
            if (model.Children[branch] is not { } next) break;
            model = next;
        }
        return model;
    }

    private byte[] Read(bool untilEnd = false)
    {
        while (untilEnd || _written < _maxOutput)
        {
            _cancel.ThrowIfCancellationRequested();
            var model = Select(4, out int depth, out _);
            ushort value = _range.Symbol(model);
            if (value == Escape && model != _root)
            {
                value = _range.Symbol(_root);
                if (value != Escape) model.Append(value);
            }
            if (value == Escape)
            {
                int rank = _range.Symbol(_distance);
                if (rank == Escape)
                {
                    if (untilEnd) return _output.AsSpan(0, _written).ToArray();
                    Require(false, "Premature ERISA-N end marker.");
                }
                int count = _range.Symbol(rank == 0 ? _repeat : _copy);
                Require(count is > 0 and < Escape &&
                    (untilEnd || count <= _maxOutput - _written),
                    "Invalid ERISA-N phrase length.");
                byte last = _written == 0 ? (byte)0 : _output[_written - 1];
                if (rank == 0)
                {
                    for (int i = 0; i < count; i++) Emit(last);
                }
                else
                {
                    int pos = _occurrences[(last << 8) + ((_cursor[last] - rank) & 255)];
                    int distance = (_written - 1 - pos) & 65535;
                    int match = _written - 1 - distance;
                    Require(distance > 0 && match >= 0 && _output[match] == last, "Invalid ERISA-N phrase reference.");
                    for (int i = 0; i < count; i++) Emit(_output[_written - distance]);
                }
                continue;
            }

            Emit((byte)value);
            if (depth == 4 || _models == MaxContexts) continue;
            int bucket = value >> (8 - PrefixBits[depth]);
            if (++model.Hits[bucket] < Thresholds[depth]) continue;
            var parent = Select(depth + 1, out int reached, out int branch);
            if (reached <= depth)
            {
                parent.Children[branch] = new Model(model);
                _models++;
            }
        }
        return untilEnd ? _output.AsSpan(0, _written).ToArray() : _output;
    }
}
