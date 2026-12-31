// Format reference (MIT): GARbro-Mod ArcFormats/Groover/ArcPCG.cs (morkt).
using System.Text.RegularExpressions;

namespace GalForge.Engines.Classic;

internal sealed partial class GrooverPcgArchive()
    : ClassicFormat("archive.groover.pcg", "Groover PCG/SPF Archive", "Groover", ".dat"), IArchiveFormat
{
    [GeneratedRegex(@"^((.+)0\d)\.dat$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex IndexNameRegex();

    protected override bool Matches(string name, IBinarySource s, ResourceLimits l)
    {
        string fileName = Wave7Batch1Helper.BaseFileName(name);
        if (!IndexNameRegex().IsMatch(fileName)) return false;
        return LongTailProbe.Possible(s, l, 0x18);
    }

    public async ValueTask<Result<IArchiveSession>> OpenAsync(
        string virtualName, IBinarySource source, OperationContext context)
    {
        try
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            string fileName = Wave7Batch1Helper.BaseFileName(virtualName);
            var match = IndexNameRegex().Match(fileName);
            Require(match.Success && Matches(virtualName, source, context.Limits), "Invalid Groover PCG data archive name.");
            if (context.CompanionResolver is null)
                throw new FormatFailure(DiagnosticCode.MissingCompanion, "Groover archive requires companion .pcg or .spf index file.");

            string arcStem = match.Groups[1].Value;
            string baseStem = match.Groups[2].Value;
            IBinarySource? index =
                await Wave7Batch1Helper.TryOpenCompanionCaseAsync(context.CompanionResolver, baseStem + ".pcg", context)
                    .ConfigureAwait(false)
                ?? await Wave7Batch1Helper.TryOpenCompanionCaseAsync(context.CompanionResolver, baseStem + ".spf", context)
                    .ConfigureAwait(false);
            if (index is null)
                throw new FormatFailure(DiagnosticCode.MissingCompanion, $"Missing companion index '{baseStem}.pcg' or '{baseStem}.spf'.");

            using (index)
            {
                Require(index.Length > 0x198, "Groover index file is truncated.");
                int partsCount = index.ReadInt32LE(0);
                int count = Size(index.ReadInt32LE(4), context.Limits.MaxEntryCount);
                Require(partsCount is > 0 and <= 10 && count > 0, "Invalid Groover index counts.");
                int entrySize = (int)((index.Length - 0x198) / count);
                Require(entrySize >= 0x30, "Invalid Groover index entry size.");

                int firstIndex = -1, lastIndex = -1;
                byte[] partNameBuf = new byte[0x20];
                for (int i = 0; i < partsCount; i++)
                {
                    index.ReadExactlyAt(8L + i * 0x20L, partNameBuf);
                    string partName = Name(partNameBuf);
                    if (string.Equals(partName, arcStem, StringComparison.OrdinalIgnoreCase))
                    {
                        firstIndex = index.ReadInt32LE(0x148L + i * 4L);
                        lastIndex = index.ReadInt32LE(0x170L + i * 4L);
                        break;
                    }
                }
                Require(firstIndex >= 0 && firstIndex < lastIndex && lastIndex <= count, "Groover archive part not found in index.");

                int nameSize = entrySize >= 0x48 ? 0x40 : 0x20;
                long tableBytes = checked((long)(lastIndex - firstIndex) * entrySize);
                Size(tableBytes, context.Limits.MaxIndexBytes);
                long pos = 0x198L + (long)firstIndex * entrySize;
                Bounds(pos, tableBytes, index.Length);
                byte[] table = Bytes(index, pos, tableBytes, context.Limits.MaxIndexBytes, context.CancellationToken);

                var entries = new List<Wave6Batch4Helper.SessionEntry>(lastIndex - firstIndex);
                for (int i = 0; i < lastIndex - firstIndex; i++)
                {
                    context.CancellationToken.ThrowIfCancellationRequested();
                    int recPos = i * entrySize;
                    string rawName = Name(table.AsSpan(recPos, nameSize));
                    Require(Wave6Batch4Helper.TryNormalizeRelativePath(rawName, out string path), "Invalid Groover entry name.");
                    long size = U32(table, recPos + nameSize);
                    long offset = U32(table, recPos + nameSize + 4);
                    Bounds(offset, size, source.Length);

                    if (size >= 0x18 && IsPcgImage(source, offset, size, context.Limits, out bool isRcb))
                    {
                        string pngPath = Path.ChangeExtension(path, ".png");
                        entries.Add(new Wave6Batch4Helper.SessionEntry(pngPath, offset, size, size,
                            ctx => DecodePcgImageToPng(source, offset, size, isRcb, ctx)));
                    }
                    else
                    {
                        entries.Add(new Wave6Batch4Helper.SessionEntry(path, offset, size, size));
                    }
                }

                return Result<IArchiveSession>.Ok(
                    new Wave6Batch4Helper.Batch4Session(this, virtualName, source, entries));
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (BadInput(ex) || ex is FormatFailure or IOException)
        {
            return Failure<IArchiveSession>(ex, virtualName);
        }
    }

    private static bool IsPcgImage(IBinarySource s, long offset, long size, ResourceLimits l, out bool isRcb)
    {
        isRcb = false;
        if (size < 0x18) return false;
        uint sig = s.ReadUInt32LE(offset);
        if (sig == 0x504D434Eu) isRcb = false; // "NCMP"
        else if ((sig & 0x00FFFFFFu) == 0x00424352u) isRcb = true; // "RCB"
        else return false;
        uint w = s.ReadUInt32LE(offset + 8);
        uint h = s.ReadUInt32LE(offset + 12);
        long unpacked = s.ReadInt32LE(offset + 16);
        return w > 0 && h > 0 && w <= l.MaxImageDimension && h <= l.MaxImageDimension &&
               (long)w * h * 4 <= l.MaxDecodedImageBytes && unpacked == (long)w * h * 3;
    }

    private static byte[] DecodePcgImageToPng(
        IBinarySource source, long offset, long size, bool isRcb, OperationContext ctx)
    {
        byte[] hdr = Bytes(source, offset, 0x18, 0x18);
        int w = Size(U32(hdr, 8), ctx.Limits.MaxImageDimension);
        int h = Size(U32(hdr, 12), ctx.Limits.MaxImageDimension);
        int unpackedSize = Size(I32(hdr, 16), ctx.Limits.MaxMemoryCacheBytes);
        int packedSize = I32(hdr, 20);
        Pixels(w, h, ctx.Limits);
        Require(unpackedSize == checked(w * h * 3), "Invalid Groover image dimensions.");

        byte[] bgr;
        if (!isRcb)
        {
            bgr = Bytes(source, offset + 0x18, unpackedSize, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
        }
        else
        {
            byte[] payload = Bytes(source, offset + 0x18, size - 0x18, ctx.Limits.MaxMemoryCacheBytes, ctx.CancellationToken);
            bgr = new byte[unpackedSize];
            int src = 0, dst = 0;
            for (int r = 0; r < packedSize && dst < unpackedSize; r++)
            {
                if ((r & 0x3FFF) == 0) ctx.CancellationToken.ThrowIfCancellationRequested();
                Require(src + 4 <= payload.Length, "Truncated Groover RCB run.");
                byte b = payload[src], g = payload[src + 1], red = payload[src + 2];
                int count = payload[src + 3];
                src += 4;
                Require(count >= 0 && dst + count * 3 <= unpackedSize, "Groover RCB output overflow.");
                for (int k = 0; k < count; k++)
                {
                    bgr[dst++] = b;
                    bgr[dst++] = g;
                    bgr[dst++] = red;
                }
            }
        }
        byte[] rgba = Wave6Batch4Helper.Bgr24ToRgba(bgr, w, h);
        return Wave6Batch4Helper.EncodeRgbaPng(rgba, w, h, ctx.CancellationToken);
    }
}
