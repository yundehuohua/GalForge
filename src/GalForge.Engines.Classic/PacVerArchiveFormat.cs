namespace GalForge.Engines.Classic;

public sealed class PacVerArchiveFormat() : ClassicArchive(
    "archive.pac.ver1", "PAC VER-1.00", "Unity / PAC VER-1.00", ".pac")
{
    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits) =>
        limits.MaxProbeBytes >= 16 && s.Length >= 72 && Magic(s, "PAC VER-1.00\0\0\0\0"u8);

    protected override IEnumerable<Item> Index(string name, IBinarySource s, OperationContext c)
    {
        long used = 16;
        int width = 0;
        for (long p = 16; p < s.Length;)
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            // SPM records use two Int64 fields. Bundle records repeat each field's low word.
            var h = Bytes(s, p, Math.Min(73, s.Length - p), 73, c.CancellationToken);
            Require(h.Length >= 56 && BinaryPrimitives.ReadInt64LittleEndian(h.AsSpan(32)) == p + 32,
                "Invalid PAC record position.");
            if (width == 0) width = h.AsSpan(48).StartsWith("SPM VER-"u8) ? 48 : 52;
            Size(used += width, c.Limits.MaxIndexBytes);
            string stem = Name(h.AsSpan(0, 32));
            Require(stem.Length > 0 && stem.IndexOfAny(['/', '\\', ':']) < 0 && stem is not "." and not "..");
            long pos = p + width;
            if (width == 48)
            {
                long len = BinaryPrimitives.ReadInt64LittleEndian(h.AsSpan(40));
                Bounds(pos, len, s.Length);
                Require(len >= 8 && h.AsSpan(48).StartsWith("SPM VER-"u8));
                yield return new(stem + ".spm", pos, len);
                p = pos + len;
                continue;
            }

            Require(U16(h, 32) == U16(h, 40) && U16(h, 42) == U16(h, 50), "Invalid PAC duplicate fields.");
            long size = BinaryPrimitives.ReadInt64LittleEndian(h.AsSpan(42));
            Bounds(pos, size, s.Length);
            string path = stem + ".bundle";
            if (size >= 8 && h.AsSpan(52).StartsWith("UnityFS\0"u8))
                yield return new(path, pos, size);
            else
            {
                if (size < 21 || h[52] != 0x5f || !h.AsSpan(65).StartsWith("UnityFS\0"u8))
                    throw new FormatFailure(DiagnosticCode.UnsupportedVariant, "Unknown PAC payload type.");
                Require(U32(h, 53) == size);
                uint unpacked = U32(h, 57);
                Require(unpacked >= 8);
                yield return new(path, pos, size, unpacked, ctx => ExpandBundle(s, pos, size, unpacked, ctx));
            }
            p = pos + size;
        }
    }

    // QuickLZ level 3 has 31 commands per control word and five distance/length encodings.
    private static byte[] ExpandBundle(IBinarySource s, long pos, long size, uint unpacked, OperationContext c)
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
        Require(input == src.Length && dst.AsSpan().StartsWith("UnityFS\0"u8), "Invalid PAC bundle.");
        return dst;
    }
}
