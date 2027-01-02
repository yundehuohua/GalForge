namespace GalForge.Engines.Classic;

/// <summary>Entis lossless and lossy (DCT/LOT) raster blocks with gamma, ERINA Huffman or adaptive arithmetic coding.</summary>
public sealed class EntisEriImageDecoder() : ClassicImage("image.entis.eri", "Entis ERI", "Entis GLS", ".eri", ".emi")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("Entis"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits) =>
        limits.MaxProbeBytes >= 72 && s.Length >= 96 && Magic(s, "Entis\x1a"u8) &&
        (Magic(s, "Entis Rasterized Image"u8, 16) || Magic(s, "Moving Entis Image"u8, 16) || Magic(s, "EMSAC-Image"u8, 16)) &&
        Magic(s, "Header  "u8, 64);

    private readonly record struct Section(long Data, long Length);

    private sealed class FrameEntry(
        IBinarySource source,
        bool ownsSource,
        int kind,
        int channels,
        int width,
        int signedHeight,
        int degree,
        int coding,
        int transform,
        int sampling,
        int outputLength,
        Section palette,
        Section frame,
        string? referencePath,
        int offsetX,
        int offsetY)
    {
        public IBinarySource Source { get; } = source;
        public bool OwnsSource { get; set; } = ownsSource;
        public int Kind { get; } = kind;
        public int Channels { get; } = channels;
        public bool HasAlpha => Channels == 4;
        public int Width { get; } = width;
        public int SignedHeight { get; } = signedHeight;
        public int Height => Math.Abs(SignedHeight);
        public int Degree { get; } = degree;
        public int Coding { get; } = coding;
        public int Transform { get; } = transform;
        public int Sampling { get; } = sampling;
        public bool IsLossy => EntisEriLossy.IsLossyTransform(Transform);
        public int OutputLength { get; } = outputLength;
        public Section Palette { get; } = palette;
        public Section Frame { get; } = frame;
        public string? ReferencePath { get; } = referencePath;
        public int OffsetX { get; } = offsetX;
        public int OffsetY { get; } = offsetY;
    }

    private static Section Find(
        IBinarySource s,
        long start,
        long end,
        ReadOnlySpan<byte> tag,
        EntisEriReference.DecodeBudget budget,
        CancellationToken cancellationToken,
        bool optional = false)
    {
        while (start < end)
        {
            cancellationToken.ThrowIfCancellationRequested();
            budget.ChargeSection();
            Bounds(start, 16, end);
            long length = s.ReadInt64LE(start + 8);
            Bounds(start + 16, length, end);
            if (Magic(s, tag, start)) return new(start + 16, length);
            start += 16 + length;
        }
        if (optional) return default;
        throw new InvalidDataException("Missing ERI section.");
    }

    private static FrameEntry ParseFrameHeader(
        string virtualName,
        IBinarySource s,
        bool ownsSource,
        EntisEriReference.DecodeBudget budget,
        OperationContext c)
    {
        var limits = c.Limits;
        var ct = c.CancellationToken;
        var head = Find(s, 64, s.Length, "Header  "u8, budget, ct);
        budget.ChargeMetadata(head.Length);
        long headEnd = head.Data + head.Length;

        Section info = default;
        Section desc = default;
        bool hasInfo = false;
        bool hasDesc = false;
        long pos = head.Data;
        while (pos < headEnd)
        {
            ct.ThrowIfCancellationRequested();
            budget.ChargeSection();
            Bounds(pos, 16, headEnd);
            long length = s.ReadInt64LE(pos + 8);
            Bounds(pos + 16, length, headEnd);
            if (Magic(s, "ImageInf"u8, pos))
            {
                Require(!hasInfo, "Duplicate ERI ImageInf section.");
                info = new(pos + 16, length);
                hasInfo = true;
            }
            else if (Magic(s, "descript"u8, pos))
            {
                Require(!hasDesc, "Duplicate ERI descript section.");
                desc = new(pos + 16, length);
                hasDesc = true;
            }
            pos += 16 + length;
        }

        Require(hasInfo, "Missing ERI ImageInf section.");
        Require(info.Length >= 56);
        var h = s.ReadBytesAt(info.Data, 56);
        int kind = I32(h, 12), depth = I32(h, 24), degree = I32(h, 52);
        int transform = I32(h, 4);
        int sampling = I32(h, 32);
        int channels = (kind, depth) switch
        {
            (1, 24 or 32) => 3,
            (0x04000001, 32) => 4,
            (0x01000001 or 2, 8) => 1,
            _ => 0
        };
        int coding = I32(h, 8);
        bool isLossless = transform == 0x03020000;
        bool isLossy = EntisEriLossy.IsLossyTransform(transform);
        if (I32(h, 0) is not (0x20100 or 0x20200) || (!isLossless && !isLossy) ||
            coding is not (-1 or -4 or -16) || channels == 0 ||
            (isLossless && degree is < 1 or > 8) ||
            (isLossy && (degree != 3 || kind == 0x01000001 || !EntisEriLossy.IsSupportedSampling(sampling))))
            throw new FormatFailure(DiagnosticCode.UnsupportedVariant, "Unsupported ERI transform or pixel format.");

        int width = I32(h, 16), signedHeight = I32(h, 20), height = Math.Abs(signedHeight);
        string? referencePath = null;
        int offsetX = 0, offsetY = 0;
        if (hasDesc && desc.Length > 0)
        {
            var raw = Bytes(s, desc.Data, desc.Length, limits.MaxMetadataBytes, ct);
            if (EntisEriReference.TryExtractReferenceFile(raw, ct, out string? parsedReference))
                referencePath = parsedReference;
            if (EntisEriReference.TryExtractHotSpot(raw, ct, out int hotX, out int hotY))
            {
                offsetX = unchecked(-hotX);
                offsetY = unchecked(-hotY);
            }
        }

        if (referencePath is not null && (channels < 3 || isLossy))
        {
            throw new FormatFailure(
                DiagnosticCode.UnsupportedVariant,
                isLossy
                    ? $"ERI '{virtualName}' combines lossy transform with #reference-file delta frames, which is not yet supported."
                    : $"ERI '{virtualName}' uses #reference-file, which requires 24-bit or 32-bit true-color frames.");
        }

        int tile = 1 << degree;
        Require(width > 0 && height > 0);
        int columns = (width - 1) / tile + 1, rows = (height - 1) / tile + 1;
        int blocks = checked(columns * rows);
        int area = tile * tile;
        long blockBytes = checked((long)blocks * area * channels);
        int outputLength = budget.ChargeDecodedFrame(width, height, blockBytes);

        var stream = Find(s, headEnd, s.Length, "Stream  "u8, budget, ct);
        long end = stream.Data + stream.Length;
        Section palette = default;
        long scratch = isLossy
            ? EntisEriLossy.EstimateWorkingMemoryBytes(width, height, channels, transform, coding, sampling)
            : (long)area * channels + (long)(columns + 1) * tile * channels;
        if (!isLossy && coding == -16) scratch += 258L * 3072;
        if (!isLossy && coding == -4) scratch += 258L * 5376;
        if (kind == 0x01000001)
        {
            palette = Find(s, stream.Data, end, "Palette "u8, budget, ct);
            Require(palette.Length is > 0 and <= 1024 && palette.Length % 4 == 0);
            scratch += palette.Length;
        }

        var frame = Find(s, stream.Data, end, "ImageFrm"u8, budget, ct);
        Require(frame.Length >= 5);
        if (coding == -4 && channels >= 3 && s.ReadUInt8(frame.Data + 2) == 1)
            scratch += blocks;
        budget.ChargeMemory(frame.Length, scratch);

        return new FrameEntry(
            s, ownsSource, kind, channels, width, signedHeight, degree, coding, transform, sampling, outputLength,
            palette, frame, referencePath, offsetX, offsetY);
    }

    internal static bool TryReadHeaderGeometry(
        IBinarySource s, ResourceLimits limits, CancellationToken ct,
        out int width, out int height, out int offsetX, out int offsetY)
    {
        width = 0;
        height = 0;
        offsetX = 0;
        offsetY = 0;
        try
        {
            if (s.Length < 96 || !Magic(s, "Entis\x1a"u8) || !Magic(s, "Header  "u8, 64))
                return false;
            var budget = new EntisEriReference.DecodeBudget(limits);
            var head = Find(s, 64, s.Length, "Header  "u8, budget, ct);
            long headEnd = head.Data + head.Length;
            long pos = head.Data;
            Section info = default, desc = default;
            bool hasInfo = false, hasDesc = false;
            while (pos < headEnd)
            {
                ct.ThrowIfCancellationRequested();
                budget.ChargeSection();
                Bounds(pos, 16, headEnd);
                long length = s.ReadInt64LE(pos + 8);
                Bounds(pos + 16, length, headEnd);
                if (Magic(s, "ImageInf"u8, pos)) { info = new(pos + 16, length); hasInfo = true; }
                else if (Magic(s, "descript"u8, pos)) { desc = new(pos + 16, length); hasDesc = true; }
                pos += 16 + length;
            }
            if (!hasInfo || info.Length < 56) return false;
            var h = s.ReadBytesAt(info.Data, 56);
            width = I32(h, 16);
            height = Math.Abs(I32(h, 20));
            if (width <= 0 || height <= 0 || width > limits.MaxImageDimension || height > limits.MaxImageDimension)
                return false;
            if (hasDesc && desc.Length > 0 && desc.Length <= limits.MaxMetadataBytes)
            {
                var raw = Bytes(s, desc.Data, desc.Length, limits.MaxMetadataBytes, ct);
                if (EntisEriReference.TryExtractHotSpot(raw, ct, out int hotX, out int hotY))
                {
                    offsetX = unchecked(-hotX);
                    offsetY = unchecked(-hotY);
                }
            }
            return true;
        }
        catch (OperationCanceledException) { throw; }
        catch { return false; }
    }

    private static void DisposeFrameSource(FrameEntry entry)
    {
        if (!entry.OwnsSource) return;
        entry.OwnsSource = false;
        entry.Source.Dispose();
    }

    protected override async ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        var limits = c.Limits;
        var budget = new EntisEriReference.DecodeBudget(limits);
        var chain = new List<FrameEntry>();
        try
        {
            var visited = EntisEriReference.SeedVisited(name);
            string currentDir = string.Empty;
            FrameEntry current = ParseFrameHeader(name, s, ownsSource: false, budget, c);
            chain.Add(current);
            int expectedWidth = current.Width;
            int expectedHeight = current.Height;
            int depth = 0;

            while (current.ReferencePath is { } rawReference)
            {
                c.CancellationToken.ThrowIfCancellationRequested();
                string resolvedPath = EntisEriReference.ResolveRelativeReferencePath(currentDir, rawReference);
                depth++;
                budget.CheckReferenceDepth(depth);

                if (!visited.Add(resolvedPath))
                {
                    throw new InvalidDataException(
                        $"Cyclic ERI #reference-file reference detected: '{resolvedPath}'.");
                }

                if (c.CompanionResolver is null)
                {
                    throw new FormatFailure(
                        DiagnosticCode.MissingCompanion,
                        $"ERI requires reference frame '{resolvedPath}', but no CompanionResolver was provided.");
                }

                Result<IBinarySource> opened = await c.CompanionResolver
                    .TryOpenCompanionAsync(resolvedPath, c)
                    .ConfigureAwait(false);
                if (!opened.IsSuccess)
                {
                    c.CancellationToken.ThrowIfCancellationRequested();
                    DiagnosticMessage error = opened.Error ?? DiagnosticMessage.Error(
                        DiagnosticCode.MissingCompanion,
                        $"Referenced ERI not found: {resolvedPath}",
                        resolvedPath);
                    throw new FormatFailure(error.Code, error.Message);
                }

                IBinarySource refSource = opened.Value;
                FrameEntry next;
                bool adopted = false;
                try
                {
                    c.CancellationToken.ThrowIfCancellationRequested();
                    Require(Matches(resolvedPath, refSource, limits),
                        $"Referenced ERI '{resolvedPath}' has an invalid header.");
                    next = ParseFrameHeader(resolvedPath, refSource, ownsSource: true, budget, c);
                    if (next.Channels < 3)
                    {
                        throw new FormatFailure(
                            DiagnosticCode.UnsupportedVariant,
                            $"ERI #reference-file target '{resolvedPath}' must be a 24-bit or 32-bit true-color frame.");
                    }
                    Require(next.Width == expectedWidth && next.Height == expectedHeight,
                        $"ERI reference '{resolvedPath}' dimensions ({next.Width}x{next.Height}) do not match ({expectedWidth}x{expectedHeight}).");

                    chain.Add(next);
                    adopted = true;
                }
                finally
                {
                    if (!adopted) refSource.Dispose();
                }

                currentDir = EntisEriReference.GetParentDirectory(resolvedPath);
                current = next;
            }

            int last = chain.Count - 1;
            FrameEntry baseEntry = chain[last];
            byte[] output = DecodeFramePixels(baseEntry, c);
            bool baseHasAlpha = baseEntry.HasAlpha;
            DisposeFrameSource(baseEntry);

            for (int i = last - 1; i >= 0; i--)
            {
                c.CancellationToken.ThrowIfCancellationRequested();
                FrameEntry deltaEntry = chain[i];
                byte[] delta = DecodeFramePixels(deltaEntry, c);
                DisposeFrameSource(deltaEntry);
                EntisEriReference.CompositeAdditive(
                    output, baseHasAlpha, delta, deltaEntry.HasAlpha, c.CancellationToken);
                baseHasAlpha = deltaEntry.HasAlpha;
            }

            IReadOnlyDictionary<string, string>? metadata = chain.Count > 1
                ? EntisEriReference.BuildReferenceMetadata(chain.Count - 1)
                : null;
            return new DecodedImageSet([new(expectedWidth, expectedHeight, output)
            {
                OffsetX = chain[0].OffsetX,
                OffsetY = chain[0].OffsetY
            }], metadata);
        }
        finally
        {
            for (int i = 0; i < chain.Count; i++)
                DisposeFrameSource(chain[i]);
        }
    }

    private static byte[] DecodeFramePixels(FrameEntry entry, OperationContext c)
    {
        var limits = c.Limits;
        var ct = c.CancellationToken;
        int width = entry.Width;
        int height = entry.Height;
        int signedHeight = entry.SignedHeight;
        int channels = entry.Channels;
        int kind = entry.Kind;
        int tile = 1 << entry.Degree;
        int columns = (width - 1) / tile + 1, rows = (height - 1) / tile + 1;
        int blocks = checked(columns * rows);
        int area = tile * tile;

        byte[]? palette = kind == 0x01000001
            ? Bytes(entry.Source, entry.Palette.Data, entry.Palette.Length, limits.MaxMemoryCacheBytes, ct)
            : null;
        var encoded = Bytes(entry.Source, entry.Frame.Data, entry.Frame.Length, limits.MaxMemoryCacheBytes, ct);
        if (entry.IsLossy)
        {
            return EntisEriLossy.DecodeFrame(
                encoded,
                width,
                signedHeight,
                channels,
                entry.Transform,
                entry.Coding,
                entry.Sampling,
                entry.OutputLength,
                limits,
                ct);
        }
        if (entry.Coding switch
        {
            -16 => U32(encoded, 0) != 0x08000010,
            -4 => U32(encoded, 0) is not (0x08000008 or 0x08010008),
            _ => encoded[0] != 1 || encoded[1] != 0 || encoded[2] > 1 || encoded[3] != 0
        })
            throw new FormatFailure(DiagnosticCode.UnsupportedVariant, "Unsupported ERI frame encoding.");

        bool shared = encoded[2] == 1;
        var bits = new GammaRuns(encoded, 32L + (shared && channels >= 3 && entry.Coding == -1 ? 4L * blocks : 0));
        AdaptiveRuns? adaptive = entry.Coding switch
        {
            -16 => new ArithmeticRuns(encoded),
            -4 => new HuffmanRuns(bits),
            _ => null
        };
        byte[]? operations = null;
        if (shared && channels >= 3 && adaptive is HuffmanRuns huffman)
        {
            operations = new byte[blocks];
            for (int i = 0; i < blocks; i++)
            {
                if ((i & 1023) == 0) ct.ThrowIfCancellationRequested();
                operations[i] = (byte)huffman.Operation();
            }
        }
        Require(bits.Bit() == 0, "Invalid ERI frame marker.");
        if (shared && adaptive == null) bits.Start();
        var output = new byte[entry.OutputLength];
        var block = new byte[area * channels];
        var above = new byte[columns * tile * channels];
        var left = new byte[tile * channels];
        for (int by = 0; by < rows; by++)
        {
            Array.Clear(left);
            for (int bx = 0; bx < columns; bx++)
            {
                ct.ThrowIfCancellationRequested();
                int index = by * columns + bx;
                int op = kind == 0x01000001 ? 0 : 0xc0;
                if (adaptive != null)
                {
                    if (channels > 1) op = operations == null ? adaptive.Operation() : operations[index];
                    adaptive.Fill(block, op, tile, channels);
                    if (index == blocks - 1) Require(adaptive.Finished, "Excess ERI zero run.");
                }
                else
                {
                    if (channels > 1)
                        op |= shared ? (encoded[4 + index / 2] >> (index % 2 == 0 ? 4 : 0)) & 15
                            : (bits.Bit() << 3) | (bits.Bit() << 2) | (bits.Bit() << 1) | bits.Bit();
                    if (!shared) bits.Start();
                    bits.Fill(block);
                    if (!shared || index == blocks - 1) Require(bits.Finished, "Excess ERI run length.");
                }
                if (op != 0)
                {
                    RestoreColors(block, area, op & 15);
                    // The horizontal carry is a row difference, the vertical carry a reconstructed sample.
                    for (int channel = 0; channel < channels; channel++)
                    for (int y = 0; y < tile; y++)
                    {
                        int p = channel * area + y * tile;
                        int top = (bx * channels + channel) * tile;
                        ref byte delta = ref left[channel * tile + y];
                        for (int x = 0; x < tile; x++)
                        {
                            delta = (op & 64) != 0 ? (byte)(delta + block[p + x]) : block[p + x];
                            above[top + x] += delta;
                            block[p + x] = above[top + x];
                        }
                    }
                }

                for (int y = 0; y < tile && by * tile + y < height; y++)
                {
                    int row = by * tile + y;
                    if (signedHeight > 0) row = height - 1 - row;
                    int dst = (row * width + bx * tile) * 4;
                    for (int x = 0; x < tile && bx * tile + x < width; x++, dst += 4)
                    {
                        int p = y * tile + x;
                        if (palette != null)
                        {
                            Require(block[p] * 4 < palette.Length);
                            Bgra(palette.AsSpan(block[p] * 4), output.AsSpan(dst, 4), 3);
                        }
                        else
                        {
                            output[dst] = channels == 1 ? block[p] : block[p + 2 * area];
                            output[dst + 1] = channels == 1 ? block[p] : block[p + area];
                            output[dst + 2] = block[p];
                            output[dst + 3] = channels == 4 ? block[p + 3 * area] : (byte)255;
                        }
                    }
                }
            }
        }
        return output;
    }

    private static void RestoreColors(byte[] tile, int area, int op)
    {
        int source = (op >> 2) - 1;
        if (source < 0) return;
        int mask = op & 3;
        for (int channel = 0; channel < 3; channel++)
        {
            if (channel == source) continue;
            if ((mask & 1) != 0)
                for (int i = 0; i < area; i++) tile[channel * area + i] += tile[source * area + i];
            mask >>= 1;
        }
    }

    private sealed class HuffmanRuns(GammaRuns bits) : AdaptiveRuns
    {
        private readonly ErinaTree _ops = new(), _runs = new();
        private readonly ErinaTree?[] _models = new ErinaTree?[256];
        public override int Operation() => _ops.Read(bits);
        protected override int Sample(int previous) => (_models[previous] ??= new()).Read(bits);
        protected override int Zeros() => _runs.Read(bits, length: true) - 1;
    }

    private sealed class ArithmeticRuns(byte[] data) : AdaptiveRuns
    {
        private readonly ErisaRangeReader _reader = new(data, 33);
        private readonly ErisaRangeReader.Model _ops = new(), _runs = new();
        private readonly ErisaRangeReader.Model?[] _samples = new ErisaRangeReader.Model?[256];
        protected override int Sample(int previous) => _reader.Symbol(_samples[previous] ??= new());
        protected override int Zeros()
        {
            int run = _reader.Symbol(_runs);
            Require(run < 256);
            return run;
        }
        public override int Operation()
        {
            int op = _reader.Symbol(_ops);
            Require(op < 256);
            return op;
        }

    }

    private abstract class AdaptiveRuns
    {
        private int _last, _zeros;
        public bool Finished => _zeros == 0;
        public abstract int Operation();
        protected abstract int Sample(int previous);
        protected abstract int Zeros();

        public void Fill(byte[] block, int op, int edge, int channels)
        {
            int area = edge * edge;
            for (int i = 0; i < block.Length; i++)
            {
                int channel = (op & 32) != 0 ? i % channels : i / area;
                int pixel = (op & 32) != 0 ? i / channels : i % area;
                if ((op & 16) != 0) pixel = (pixel % edge) * edge + pixel / edge;
                if (_zeros > 0) _zeros--;
                else
                {
                    _last = Sample(_last);
                    Require(_last < 256);
                    if (_last == 0) _zeros = Zeros();
                }
                block[channel * area + pixel] = (byte)_last;
            }
        }
    }

    internal sealed class GammaRuns(byte[] bytes, long position)
    {
        private int _remaining;
        private bool _literal;
        public long BitPosition => position;
        public bool Finished => _remaining == 0;

        public int Bit()
        {
            if (position >= bytes.LongLength * 8) throw new EndOfStreamException("Truncated ERI bitstream.");
            long bit = position++;
            return (bytes[bit >> 3] >> (7 - (int)(bit & 7))) & 1;
        }

        public int Octet()
        {
            int value = 0;
            for (int i = 0; i < 8; i++) value = value * 2 + Bit();
            return value;
        }

        public int Number()
        {
            int n = 1;
            while (Bit() != 0) n = checked(n * 2 + Bit());
            return n;
        }

        public void Start() => _literal = Bit() != 0;
        public void Fill(Span<byte> destination)
        {
            while (!destination.IsEmpty)
            {
                if (_remaining == 0) _remaining = Number();
                int take = Math.Min(_remaining, destination.Length);
                if (!_literal) destination[..take].Clear();
                else for (int i = 0; i < take; i++)
                {
                    int sign = Bit(), n = Number();
                    Require(n <= 255, "Invalid ERI sample.");
                    destination[i] = unchecked((byte)(sign == 0 ? n : -n));
                }
                _remaining -= take;
                if (_remaining == 0) _literal = !_literal;
                destination = destination[take..];
            }
        }
    }
}
