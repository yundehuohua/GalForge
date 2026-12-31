namespace GalForge.Engines.Classic;

public sealed class Hg3ImageDecoder() : ClassicImage("image.catsystem2.hg3", "HG-3", "CatSystem2", ".hg3")
{
    public override FormatProbeHints ProbeHints => FormatProbeHints.FromMagic("HG-3"u8);

    protected override bool Matches(string name, IBinarySource s, ResourceLimits limits) =>
        limits.MaxProbeBytes >= 8 && s.Length >= 12 && Magic(s, "HG-3"u8) && s.ReadUInt32LE(4) == 12;

    protected override ValueTask<DecodedImageSet> Decode(string name, IBinarySource s, OperationContext c)
    {
        var images = new List<DecodedImage>();
        long used = 0;
        int tags = 0;
        Span<byte> sig = stackalloc byte[8];
        for (long frame = 12; ; )
        {
            c.CancellationToken.ThrowIfCancellationRequested();
            Size(images.Count + 1L, c.Limits.MaxEntryCount);
            Bounds(frame, 8, s.Length);
            uint next = s.ReadUInt32LE(frame), id = s.ReadUInt32LE(frame + 4);
            long end = next == 0 ? s.Length : checked(frame + next);
            Bounds(frame, 8, end);
            Require(end <= s.Length);

            long tag = frame + 8;
            Size(++tags, c.Limits.MaxEntryCount);
            Bounds(tag, 16, end);
            uint stdStep = s.ReadUInt32LE(tag + 8), stdSize = s.ReadUInt32LE(tag + 12);
            Require(Magic(s, "stdinfo\0"u8, tag) && stdSize >= 28);
            Bounds(tag, 16L + stdSize, end);

            long info = tag + 16;
            int w = s.ReadInt32LE(info), h = s.ReadInt32LE(info + 4), depth = s.ReadInt32LE(info + 8);
            int offsetX = s.ReadInt32LE(info + 12), offsetY = s.ReadInt32LE(info + 16);
            int cw = s.ReadInt32LE(info + 20), ch = s.ReadInt32LE(info + 24);
            Require(depth is 24 or 32);
            Pixels(cw, ch, c.Limits);
            int frameBytes = Pixels(w, h, c.Limits, used);

            byte[]? slicePixels = null;
            int lines = 0;
            Hg3EmbeddedKind? embeddedKind = null;
            byte[]? embeddedPayload = null;
            byte[]? alphaPayload = null;
            bool swapJpegChannels = false;

            if (stdStep != 0)
            {
                Require(stdStep >= 16L + stdSize && checked(tag + stdStep) <= end,
                    "HG-3 stdinfo tag step exceeds frame bounds.");
                tag = checked(tag + stdStep);
                while (true)
                {
                    c.CancellationToken.ThrowIfCancellationRequested();
                    Size(++tags, c.Limits.MaxEntryCount);
                    Bounds(tag, 16, end);
                    s.ReadExactlyAt(tag, sig);
                    uint step = s.ReadUInt32LE(tag + 8), size = s.ReadUInt32LE(tag + 12);
                    Bounds(tag, 16L + size, end);

                    if (sig.SequenceEqual("stdinfo\0"u8))
                    {
                        throw new InvalidDataException("Duplicate stdinfo tag in HG-3 frame.");
                    }
                    else if (Hg3Embedded.IsStandardSliceTag(sig))
                    {
                        Require(embeddedKind is null && alphaPayload is null,
                            "HG-3 frame mixes standard slices and embedded image data.");
                        Require(size >= 24, "Truncated HG-3 image slice header.");
                        slicePixels ??= new byte[frameBytes];
                        using var payload = s.Slice(tag + 16, size);
                        int start = payload.ReadInt32LE(0), count = payload.ReadInt32LE(4);
                        Require(start == lines && count > 0 && count <= h - lines);
                        Slice(payload, slicePixels, w, h, depth / 8, lines, count, c.Limits, c.CancellationToken);
                        lines += count;
                    }
                    else if (Hg3Embedded.GetEmbeddedKind(sig) is Hg3EmbeddedKind kind)
                    {
                        Require(lines == 0, "HG-3 frame mixes standard slices and embedded image data.");
                        Require(embeddedKind is null, "Duplicate embedded image tag in HG-3 frame.");
                        Require(size > 0, "HG-3 embedded image payload is empty.");
                        embeddedKind = kind;
                        embeddedPayload = Bytes(s, tag + 16, size, c.Limits.MaxMemoryCacheBytes - (alphaPayload?.Length ?? 0), c.CancellationToken);
                    }
                    else if (Hg3Embedded.IsAlphaTag(sig))
                    {
                        Require(lines == 0, "HG-3 frame mixes standard slices and alpha tag.");
                        Require(alphaPayload is null, "Duplicate HG-3 alpha tag.");
                        alphaPayload = Bytes(s, tag + 16, size, c.Limits.MaxMemoryCacheBytes - (embeddedPayload?.Length ?? 0), c.CancellationToken);
                    }
                    else if (sig.SequenceEqual("imgmode\0"u8)) swapJpegChannels = true;

                    if (step == 0) break;
                    Require(step >= 16L + size && checked(tag + step) <= end,
                        "HG-3 tag step exceeds frame bounds.");
                    tag = checked(tag + step);
                }
            }

            byte[] pixels;
            Dictionary<string, string>? metadata = null;
            if (embeddedKind is Hg3EmbeddedKind resolvedKind)
            {
                long remaining = checked(c.Limits.MaxDecodedImageBytes - used);
                pixels = Hg3Embedded.DecodeImage(
                    resolvedKind, embeddedPayload!, w, h, frameBytes, remaining, c.Limits, c.CancellationToken);
                if (swapJpegChannels && resolvedKind == Hg3EmbeddedKind.Jpeg)
                {
                    for (int i = 0; i < pixels.Length; i += 4)
                    {
                        if ((i & 65535) == 0) c.CancellationToken.ThrowIfCancellationRequested();
                        (pixels[i], pixels[i + 2]) = (pixels[i + 2], pixels[i]);
                    }
                }
                if (alphaPayload is not null)
                    Hg3Embedded.ApplyAlpha(pixels, alphaPayload, w, h, c.Limits.MaxMemoryCacheBytes - embeddedPayload!.Length, c.CancellationToken);
                metadata = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["hg3.encoding"] = Hg3Embedded.EncodingName(resolvedKind, alphaPayload is not null)
                };
            }
            else
            {
                Require(alphaPayload is null, "HG-3 frame has an alpha tag without an embedded image.");
                if (lines == 0)
                    throw new FormatFailure(DiagnosticCode.UnsupportedVariant, "HG-3 frame has no supported image data.");
                Require(lines == h);
                pixels = slicePixels!;
            }

            used = checked(used + pixels.Length);
            images.Add(new(w, h, pixels, metadata: metadata)
            {
                Name = id.ToString(),
                OffsetX = offsetX,
                OffsetY = offsetY,
                CanvasWidth = cw,
                CanvasHeight = ch
            });
            if (next == 0) break;
            frame = end;
        }
        c.CancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(new DecodedImageSet(images)
        {
            CanvasWidth = images.Max(i => i.CanvasWidth),
            CanvasHeight = images.Max(i => i.CanvasHeight)
        });
    }

    private static void Slice(
        IBinarySource s,
        byte[] pixels,
        int w,
        int h,
        int channels,
        int start,
        int rows,
        ResourceLimits limits,
        CancellationToken ct)
    {
        int stride = checked((w * channels + 3) & ~3), size = checked(stride * rows);
        long packed = s.ReadUInt32LE(8), commands = s.ReadUInt32LE(16);
        long unpacked = s.ReadUInt32LE(12), flags = s.ReadUInt32LE(20);
        Size(Math.Max(packed + unpacked, unpacked + flags + commands), limits.MaxMemoryCacheBytes);
        int maxPlanes = Math.Max(size, 1024);
        var literals = Inflate(Bytes(s, 24, packed, limits.MaxMemoryCacheBytes, ct), unpacked, maxPlanes);
        var control = Inflate(Bytes(s, 24 + packed, commands, limits.MaxMemoryCacheBytes, ct), s.ReadUInt32LE(20),
            Math.Min(limits.MaxMemoryCacheBytes, maxPlanes + 16L));
        var bits = new BitInput(control, control.Length * 8L);
        bool copy = bits.Take(1) != 0;
        int planeBytes = bits.Gamma(true);
        Require(planeBytes == size || planeBytes == maxPlanes);
        Size(unpacked + flags + planeBytes + stride, limits.MaxMemoryCacheBytes);
        var planes = new byte[planeBytes];
        int p = 0, q = 0, runs = 0;
        while (q < planeBytes)
        {
            if ((runs++ & 0xFFF) == 0) ct.ThrowIfCancellationRequested();
            int run = bits.Gamma(true);
            Bounds(q, run, planeBytes);
            if (copy)
            {
                literals.AsSpan(p, run).CopyTo(planes.AsSpan(q));
                p += run;
            }
            q += run;
            copy = !copy;
        }
        Require(p == literals.Length);
        // Some encoders pad very small frames after all four planes, not after each plane.
        Require(!planes.AsSpan(size).ContainsAnyExcept((byte)0), "Non-zero HG-3 plane padding.");
        var raw = new byte[stride];
        for (int i = 0; i < size; i++)
        {
            if ((i & 0xFFF) == 0) ct.ThrowIfCancellationRequested();
            int v = 0;
            for (int k = 0; k < 4; k++)
                v = (v << 2) | ((planes[k * (size / 4) + i / 4] >> (2 * (i % 4))) & 3);
            int delta = (v >> 1) ^ -(v & 1);
            int column = i % stride;
            int previous = i >= stride ? raw[column] : i >= channels ? raw[column - channels] : 0;
            raw[column] = (byte)(delta + previous);
            if (column + 1 != stride) continue;
            int y = i / stride;
            for (int x = 0; x < w; x++)
                Bgra(raw.AsSpan(x * channels), pixels.AsSpan(((h - start - y - 1) * w + x) * 4), channels);
        }
    }
}
