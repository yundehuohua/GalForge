namespace GalForge.Engines.Classic;

public sealed class PacVerArchiveFormat() : ClassicArchive(
    "archive.pac.ver1", "PAC VER-1.00", "Unity / PAC VER-1.00", ".pac")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("PAC VER-1.00\0\0\0\0"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits) =>
        limits.MaxProbeBytes >= 16 && s.Length >= 65 && Magic(s, "PAC VER-1.00\0\0\0\0"u8);

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        long used = 16;
        int width = 0;
        for (long p = 16; p < s.Length;)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            var h = Bytes(s, p, Math.Min(73, s.Length - p), 73, c.CancellationToken);
            Require(h.Length >= 48 && BinaryPrimitives.ReadInt64LittleEndian(h.AsSpan(32)) == p + 32,
                "Invalid PAC record position.");
            bool repeated = h.Length >= 52 && U16(h, 32) == U16(h, 40) && U16(h, 42) == U16(h, 50);
            bool padded = h.Length >= 52 && U16(h, 40) == 0 && U16(h, 50) == 0;
            if (width == 0)
            {
                // A short record's size can also be a plausible padded size. Check
                // the next record position (or EOF) before committing to a layout.
                bool narrow = Fits(s, p, 48, BinaryPrimitives.ReadInt64LittleEndian(h.AsSpan(40)));
                bool wide = (repeated || padded) && Fits(s, p, 52, BinaryPrimitives.ReadInt64LittleEndian(h.AsSpan(42)));
                Require(narrow || wide, "Invalid PAC record layout.");
                width = wide && (!narrow || repeated) ? 52 : 48;
            }
            if (width == 52) Require(repeated || padded, "Invalid PAC duplicate fields.");
            Size(used += width, c.Limits.MaxIndexBytes);
            int end = Array.IndexOf(h, (byte)0, 0, 32);
            var bytes = h.AsSpan(0, end < 0 ? 32 : end);
            string stem;
            try { stem = Utf8.GetString(bytes); }
            catch (DecoderFallbackException) { stem = Sjis.GetString(bytes); }
            Require(stem.Length > 0 && stem.IndexOfAny(['/', '\\', ':']) < 0 && stem is not "." and not "..");
            long pos = p + width;
            long size = BinaryPrimitives.ReadInt64LittleEndian(h.AsSpan(width == 48 ? 40 : 42));
            Bounds(pos, size, s.Length);
            Require(size > 0);
            bool spm = size >= 8 && h.AsSpan(width).StartsWith("SPM VER-"u8);
            bool unity = size >= 8 && h.AsSpan(width).StartsWith("UnityFS\0"u8);
            bool compressed = size >= 13 && h[width] == 0x5f && U32(h, width + 1) == size;
            bool bundle = unity || (compressed && size >= 21 && h.AsSpan(width + 13).StartsWith("UnityFS\0"u8));
            string suffix = spm ? ".spm" : bundle ? ".bundle" : string.Empty;
            string path = stem.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) ? stem : stem + suffix;
            if (compressed)
            {
                uint unpacked = U32(h, width + 5);
                Require(unpacked > 0 && (!bundle || unpacked >= 8));
                yield return new(path, pos, size, unpacked, ctx => Expand(s, pos, size, unpacked, bundle, ctx));
            }
            else
            {
                if (!spm && !unity && (h[width] == 0x5f && size >= 21 && h.AsSpan(width + 13).StartsWith("UnityFS\0"u8)
                    || Path.GetFileNameWithoutExtension(name).EndsWith("_c", StringComparison.OrdinalIgnoreCase)))
                    throw new FormatFailure(DiagnosticCode.UnsupportedVariant, "Unsupported compressed PAC record.");
                yield return new(path, pos, size);
            }
            p = pos + size;
        }
    }

    private static bool Fits(IBinarySource s, long record, int header, long size)
    {
        if (size <= 0 || size > s.Length - record - header) return false;
        long end = record + header + size;
        return end == s.Length || (s.Length - end > header && s.ReadInt64LE(end + 32) == end + 32);
    }

    // QuickLZ level 3 has 31 commands per control word and five distance/length encodings.
    private static byte[] Expand(IBinarySource s, long pos, long size, uint unpacked, bool bundle, OperationContext c)
    {
        Size(size + unpacked, c.Limits.MaxMemoryCacheBytes);
        var src = Bytes(s, pos + 9, size - 9, c.Limits.MaxMemoryCacheBytes, c.CancellationToken);
        var dst = new byte[unpacked];
        int input = 0, output = 0;
        uint bits = 1;
        while (output < dst.Length)
        {
            if (bits == 1)
            {
                c.CancellationToken.ThrowIfCancellationRequested();
                bits = U32(src, input);
                Require((bits & 0x80000000) != 0, "Invalid QuickLZ control word.");
                input += 4;
            }
            bool literal = (bits & 1) == 0;
            bits >>= 1;
            if (literal)
            {
                dst[output++] = src[input++];
                continue;
            }

            byte tag = src[input];
            (int width, int shift, int length) = (tag & 3) switch
            {
                0 => (1, 2, 3),
                1 => (2, 2, 3),
                2 => (2, 6, 3 + ((tag >> 2) & 15)),
                _ when (tag & 127) == 3 => (4, 15, 3 + ((U16(src, input) >> 7) & 255)),
                _ => (3, 7, 2 + ((tag >> 2) & 31))
            };
            uint code = 0;
            for (int i = 0; i < width; i++) code |= (uint)src[input++] << (8 * i);
            int distance = (int)(code >> shift);
            Require(distance > 0 && distance <= output && length <= dst.Length - output,
                "Invalid QuickLZ back-reference.");
            for (int i = 0; i < length; i++, output++) dst[output] = dst[output - distance];
        }
        Require(input == src.Length && (!bundle || dst.AsSpan().StartsWith("UnityFS\0"u8)), "Invalid PAC bundle.");
        return dst;
    }
}
