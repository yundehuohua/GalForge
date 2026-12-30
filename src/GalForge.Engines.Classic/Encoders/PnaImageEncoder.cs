namespace GalForge.Engines.Classic;

public sealed class PnaImageEncoder() : ImageEncoderBase(
    "image.advhd.pna",
    "PNAP",
    "AdvHD / WillPlus",
    ".pna",
    [".pna"],
    supportsCompression: false,
    supportsMultiFrame: true,
    [])
{
    protected override byte[] EncodeCore(
        IReadOnlyList<DecodedImage> frames,
        ImageEncodeOptions options,
        string? variant,
        OperationContext context)
    {
        var ct = context.CancellationToken;
        var (canvasW, canvasH) = ResolveCanvasSize(frames, options, context.Limits);
        var payloads = new byte[frames.Count][];
        long payloadBytes = 0;

        for (int i = 0; i < frames.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            // PnaImageDecoder.ReadPng unpremultiplies layer PNGs.
            payloads[i] = EncodePng(frames[i], premultiply: true, ct);
            payloadBytes = checked(payloadBytes + payloads[i].LongLength);
        }

        long totalSize = checked(20L + 40L * frames.Count + payloadBytes);
        byte[] output = new byte[checked((int)totalSize)];
        "PNAP"u8.CopyTo(output);
        BinaryPrimitives.WriteInt32LittleEndian(output.AsSpan(4), 0);
        BinaryPrimitives.WriteInt32LittleEndian(output.AsSpan(8), canvasW);
        BinaryPrimitives.WriteInt32LittleEndian(output.AsSpan(12), canvasH);
        BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(16), (uint)frames.Count);

        int dataOffset = checked(20 + 40 * frames.Count);
        for (int i = 0; i < frames.Count; i++)
        {
            var frame = frames[i];
            int entry = 20 + i * 40;
            BinaryPrimitives.WriteInt32LittleEndian(output.AsSpan(entry), 0);
            BinaryPrimitives.WriteInt32LittleEndian(output.AsSpan(entry + 4), i);
            BinaryPrimitives.WriteInt32LittleEndian(output.AsSpan(entry + 8), ResolveOffsetX(frame, options));
            BinaryPrimitives.WriteInt32LittleEndian(output.AsSpan(entry + 12), ResolveOffsetY(frame, options));
            BinaryPrimitives.WriteInt32LittleEndian(output.AsSpan(entry + 16), frame.Width);
            BinaryPrimitives.WriteInt32LittleEndian(output.AsSpan(entry + 20), frame.Height);
            BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(entry + 36), (uint)payloads[i].Length);

            payloads[i].CopyTo(output.AsSpan(dataOffset));
            dataOffset += payloads[i].Length;
        }

        return output;
    }
}
