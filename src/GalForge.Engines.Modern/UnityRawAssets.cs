using System.Buffers.Binary;
using System.Text;
using GalForge.Core.Archives;
using GalForge.Core.IO;
using GalForge.Core.Media;
using GalForge.Core.Operations;

namespace GalForge.Engines.Modern;

internal readonly record struct UnityStreamReference(string Path, ulong Offset, ulong Size);

internal sealed class UnityRawAssetMeta
{
    public string Name { get; init; } = "";
    public int Width { get; init; }
    public int Height { get; init; }
    public int TextureFormat { get; init; }
    public int MipCount { get; init; }
    public int CompleteImageSize { get; init; }
    public UnityStreamReference? Stream { get; init; }
    public long EmbeddedDataOffset { get; init; } = -1;
    public int EmbeddedDataSize { get; init; }
    public long SpriteTexturePathId { get; init; }
    public string? VideoExtension { get; init; }
}

internal readonly record struct UnityTextureHeader(
    string Name,
    int AfterName,
    int Width,
    int Height,
    int TextureFormat,
    int MipCount,
    int CompleteImageSize)
{
    public bool IsEmptyPlaceholder => Width == 0 && Height == 0 && CompleteImageSize == 0;
}

internal readonly record struct UnitySpriteRect(int X, int Y, int Width, int Height);

internal interface IUnityAssetStreamLookup
{
    bool EntryReferencesStream(ArchiveEntryId entryId, string normalizedStreamFileName);
}

/// <summary>
/// Best-effort parsers for Unity serialized objects that were saved without TypeTree metadata.
/// Unity layout has been stable across 2018-6000 releases for the fields used here, with a few
/// version-specific offsets (Texture2D header and streaming offset width).
/// </summary>
internal static class UnityRawObjectParser
{
    private const int MaxStringBytes = 1024;

    private readonly record struct TextureLayout(int WidthOffset, int FormatOffset, int MipOffset);

    private static readonly TextureLayout[] TextureLayouts =
    [
        new(4, 20, 24), // Unity 6000+
        new(8, 24, 28), // Unity 2020-2022
        new(8, 20, 24), // Unity 2018-2019
    ];

    public static int ParseUnityMajor(string? unityVersion)
    {
        if (string.IsNullOrWhiteSpace(unityVersion)) return 0;
        int dot = unityVersion.IndexOf('.');
        ReadOnlySpan<char> head = dot > 0 ? unityVersion.AsSpan(0, dot) : unityVersion.AsSpan();
        return int.TryParse(head, out int major) ? major : 0;
    }

    public static bool TryReadName(ReadOnlySpan<byte> data, out string name, out int afterName)
    {
        name = "";
        afterName = 0;
        if (data.Length < 4) return false;
        int len = BinaryPrimitives.ReadInt32LittleEndian(data);
        if (len < 0 || len > MaxStringBytes || 4 + len > data.Length) return false;
        name = Encoding.UTF8.GetString(data.Slice(4, len));
        afterName = Align4(4 + len);
        return afterName <= data.Length;
    }

    public static bool TryParseTextureHeader(ReadOnlySpan<byte> head, int unityMajor, out UnityTextureHeader header)
    {
        header = default;
        if (!TryReadName(head, out string name, out int afterName)) return false;

        int[] order = unityMajor >= 6000 ? [0, 1, 2]
            : unityMajor >= 2020 ? [1, 2, 0]
            : [2, 1, 0];

        foreach (int index in order)
        {
            if (TryReadTextureLayout(head, afterName, name, TextureLayouts[index], requirePositiveDimensions: true, out header))
                return true;
        }
        foreach (int index in order)
        {
            if (TryReadTextureLayout(head, afterName, name, TextureLayouts[index], requirePositiveDimensions: false, out header))
                return true;
        }
        return false;
    }

    private static bool TryReadTextureLayout(
        ReadOnlySpan<byte> head,
        int afterName,
        string name,
        TextureLayout layout,
        bool requirePositiveDimensions,
        out UnityTextureHeader header)
    {
        header = default;
        int need = Math.Max(layout.WidthOffset + 12, Math.Max(layout.FormatOffset + 4, layout.MipOffset + 4));
        if (afterName + need > head.Length) return false;

        int width = BinaryPrimitives.ReadInt32LittleEndian(head.Slice(afterName + layout.WidthOffset, 4));
        int height = BinaryPrimitives.ReadInt32LittleEndian(head.Slice(afterName + layout.WidthOffset + 4, 4));
        int completeSize = BinaryPrimitives.ReadInt32LittleEndian(head.Slice(afterName + layout.WidthOffset + 8, 4));
        int format = BinaryPrimitives.ReadInt32LittleEndian(head.Slice(afterName + layout.FormatOffset, 4));
        int mipCount = BinaryPrimitives.ReadInt32LittleEndian(head.Slice(afterName + layout.MipOffset, 4));

        if (width < 0 || height < 0 || width > 32768 || height > 32768) return false;
        if (requirePositiveDimensions && (width == 0 || height == 0)) return false;
        int minFormat = !requirePositiveDimensions && width == 0 && height == 0 && completeSize == 0 ? 0 : 1;
        if (format < minFormat || format > 64) return false;
        if (mipCount < 0 || mipCount > 32) return false;
        if (completeSize < 0) return false;

        header = new UnityTextureHeader(name, afterName, width, height, format, mipCount, completeSize);
        return true;
    }

    public static bool TryParseTextureStreamReference(
        ReadOnlySpan<byte> tail,
        long tailStartInObject,
        long objectSize,
        int unityMajor,
        out UnityStreamReference stream)
    {
        stream = default;
        if (tail.Length < 16) return false;
        int minQ = Math.Max(0, tail.Length - 400);
        for (int q = tail.Length - 4; q >= minQ; q--)
        {
            int len = BinaryPrimitives.ReadInt32LittleEndian(tail.Slice(q, 4));
            if (len <= 0 || len > 300 || q + 4 + len > tail.Length) continue;

            long absoluteStart = tailStartInObject + q;
            long alignedEnd = Align4(absoluteStart + 4 + len);
            if (alignedEnd > objectSize || objectSize - alignedEnd > 64) continue;

            string path = Encoding.UTF8.GetString(tail.Slice(q + 4, len));
            if (!IsPlausiblePath(path)) continue;
            if (!path.EndsWith(".resS", StringComparison.OrdinalIgnoreCase) &&
                !path.EndsWith(".resource", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            if (UnityAssetsArchiveFormat.NormalizeUnityStreamCompanionPath(path) is null) continue;

            long followingBytes = objectSize - alignedEnd;
            if (followingBytes > 64) continue;

            if (TryReadTextureStreamOffsetAndSize(tail, q, unityMajor, out ulong offset, out uint size))
            {
                stream = new UnityStreamReference(path, offset, size);
                return true;
            }
        }
        return false;
    }

    private static bool TryReadTextureStreamOffsetAndSize(
        ReadOnlySpan<byte> tail,
        int stringStart,
        int unityMajor,
        out ulong offset,
        out uint size)
    {
        offset = 0;
        size = 0;

        bool tryNewLayout = unityMajor >= 2020 || unityMajor == 0;
        bool tryOldLayout = unityMajor is > 0 and < 2020 || unityMajor == 0;

        if (tryNewLayout && stringStart >= 12)
        {
            ulong candidateOffset = BinaryPrimitives.ReadUInt64LittleEndian(tail.Slice(stringStart - 12, 8));
            uint candidateSize = BinaryPrimitives.ReadUInt32LittleEndian(tail.Slice(stringStart - 4, 4));
            if (candidateSize > 0 &&
                candidateOffset < (1UL << 42) &&
                candidateOffset + candidateSize < (1UL << 43))
            {
                offset = candidateOffset;
                size = candidateSize;
                return true;
            }
        }

        if (tryOldLayout && stringStart >= 8)
        {
            uint candidateOffset = BinaryPrimitives.ReadUInt32LittleEndian(tail.Slice(stringStart - 8, 4));
            uint candidateSize = BinaryPrimitives.ReadUInt32LittleEndian(tail.Slice(stringStart - 4, 4));
            if (candidateSize > 0)
            {
                offset = candidateOffset;
                size = candidateSize;
                return true;
            }
        }

        return false;
    }

    public static bool TryLocateEmbeddedTextureData(
        ReadOnlySpan<byte> head,
        int scanStartInObject,
        long objectSize,
        int completeImageSize,
        out long relativeOffset)
    {
        relativeOffset = -1;
        if (completeImageSize <= 0 || head.Length < 4) return false;

        int start = Math.Clamp(scanStartInObject, 0, head.Length - 4);
        start = (start + 3) & ~3;
        for (int q = head.Length - 4; q >= start; q -= 4)
        {
            if (q + 4 > head.Length) continue;
            if (BinaryPrimitives.ReadInt32LittleEndian(head.Slice(q, 4)) != completeImageSize) continue;
            long end = (long)q + 4 + completeImageSize;
            if (end > objectSize) continue;
            // Prefer a length field whose payload ends close to the object tail (the remaining
            // fields are the stream reference: offset, size and an empty path).
            if (objectSize - end > 128) continue;
            relativeOffset = q + 4;
            return true;
        }
        return false;
    }

    public static bool TryParseStreamedResource(
        ReadOnlySpan<byte> data,
        long dataStartInObject,
        long objectSize,
        out UnityStreamReference stream,
        out string? videoExtension)
    {
        stream = default;
        videoExtension = null;
        if (data.Length < 20) return false;

        UnityStreamReference? best = null;
        int bestScore = -1;

        for (int i = 0; i + 4 <= data.Length; i++)
        {
            int len = BinaryPrimitives.ReadInt32LittleEndian(data.Slice(i, 4));
            if (len <= 0 || len > 300 || i + 4 + len > data.Length) continue;
            string s = Encoding.UTF8.GetString(data.Slice(i + 4, len));
            if (!IsPlausiblePath(s)) continue;

            if (videoExtension is null)
            {
                string ext = Path.GetExtension(s);
                if (ext.Length > 1 && VideoFormatSniffer.HasVideoExtension("x" + ext))
                    videoExtension = ext.ToLowerInvariant();
            }

            if (NormalizeResourcePath(s) is null) continue;

            long absoluteStart = dataStartInObject + i;
            long alignedEnd = Align4(absoluteStart + 4 + len);
            int endIndex = checked((int)(alignedEnd - dataStartInObject));
            if (endIndex < 0 || endIndex + 16 > data.Length) continue;

            ulong offset = BinaryPrimitives.ReadUInt64LittleEndian(data.Slice(endIndex, 8));
            ulong size = BinaryPrimitives.ReadUInt64LittleEndian(data.Slice(endIndex + 8, 8));
            if (size == 0 || size > (1UL << 44) || offset > (1UL << 44)) continue;

            int score = s.EndsWith(".resource", StringComparison.OrdinalIgnoreCase) ? 5
                : s.EndsWith(".resS", StringComparison.OrdinalIgnoreCase) ? 4
                : s.EndsWith(".assets", StringComparison.OrdinalIgnoreCase) ? 2
                : 0;
            if (score <= 0) continue;
            if (score >= bestScore)
            {
                best = new UnityStreamReference(s, offset, size);
                bestScore = score;
            }
        }

        if (best is null) return false;
        stream = best.Value;
        return true;
    }

    private static string? NormalizeResourcePath(string path)
    {
        if (path.EndsWith(".resource", StringComparison.OrdinalIgnoreCase) ||
            path.EndsWith(".resS", StringComparison.OrdinalIgnoreCase) ||
            path.EndsWith(".assets", StringComparison.OrdinalIgnoreCase))
        {
            return UnityAssetsArchiveFormat.NormalizeUnityStreamCompanionPath(path);
        }
        return null;
    }

    public static bool TryParseSprite(
        ReadOnlySpan<byte> data,
        IReadOnlySet<long>? knownTextureIds,
        out string name,
        out int afterName,
        out long texturePathId)
    {
        name = "";
        afterName = 0;
        texturePathId = 0;
        if (!TryReadName(data, out name, out afterName)) return false;
        if (afterName + 16 > data.Length) return false;

        if (TryParseSpriteTextureSlot(data, afterName + 60 + 24, knownTextureIds, out texturePathId)) return true;
        if (TryParseSpriteTextureSlot(data, afterName + 60, knownTextureIds, out texturePathId)) return true;
        return false;
    }

    private static bool TryParseSpriteTextureSlot(
        ReadOnlySpan<byte> data,
        int offset,
        IReadOnlySet<long>? knownTextureIds,
        out long texturePathId)
    {
        texturePathId = 0;
        if (offset < 0 || offset + 4 > data.Length) return false;

        int tagCount = BinaryPrimitives.ReadInt32LittleEndian(data.Slice(offset, 4));
        offset += 4;
        if (tagCount < 0 || tagCount > 1000) return false;
        for (int i = 0; i < tagCount; i++)
        {
            if (offset + 4 > data.Length) return false;
            int len = BinaryPrimitives.ReadInt32LittleEndian(data.Slice(offset, 4));
            if (len < 0 || len > 4096) return false;
            offset = Align4(offset + 4 + len);
            if (offset > data.Length) return false;
        }

        offset += 12; // m_SpriteAtlas PPtr
        if (offset + 12 > data.Length) return false;

        int fileId = BinaryPrimitives.ReadInt32LittleEndian(data.Slice(offset, 4));
        long pathId = BinaryPrimitives.ReadInt64LittleEndian(data.Slice(offset + 4, 8));
        if (fileId != 0 || pathId <= 0) return false;
        if (knownTextureIds is not null && !knownTextureIds.Contains(pathId)) return false;

        texturePathId = pathId;
        return true;
    }

    public static bool TryFindSpriteTextureRect(
        ReadOnlySpan<byte> raw,
        int afterName,
        int textureWidth,
        int textureHeight,
        out UnitySpriteRect rect)
    {
        rect = default;
        if (afterName < 0 || afterName + 16 > raw.Length) return false;
        float rectWidth = BinaryPrimitives.ReadSingleLittleEndian(raw.Slice(afterName + 8, 4));
        float rectHeight = BinaryPrimitives.ReadSingleLittleEndian(raw.Slice(afterName + 12, 4));
        if (!(rectWidth > 0) || !(rectHeight > 0)) return false;
        if (rectWidth > textureWidth + 0.5f || rectHeight > textureHeight + 0.5f) return false;

        for (int q = afterName + 16; q + 8 <= raw.Length; q += 4)
        {
            float w = BinaryPrimitives.ReadSingleLittleEndian(raw.Slice(q, 4));
            float h = BinaryPrimitives.ReadSingleLittleEndian(raw.Slice(q + 4, 4));
            if (w != rectWidth || h != rectHeight || q < 8) continue;

            float x = BinaryPrimitives.ReadSingleLittleEndian(raw.Slice(q - 8, 4));
            float y = BinaryPrimitives.ReadSingleLittleEndian(raw.Slice(q - 4, 4));
            if (!float.IsFinite(x) || !float.IsFinite(y)) continue;
            if (x < -0.01f || y < -0.01f) continue;
            if (x + rectWidth > textureWidth + 0.5f || y + rectHeight > textureHeight + 0.5f) continue;

            int ix = Math.Max(0, (int)MathF.Round(x));
            int iy = Math.Max(0, (int)MathF.Round(y));
            int iw = (int)MathF.Round(rectWidth);
            int ih = (int)MathF.Round(rectHeight);
            if (ix >= textureWidth || iy >= textureHeight) continue;
            iw = Math.Min(iw, textureWidth - ix);
            ih = Math.Min(ih, textureHeight - iy);
            if (iw <= 0 || ih <= 0) continue;

            rect = new UnitySpriteRect(ix, iy, iw, ih);
            return true;
        }
        return false;
    }

    public static bool TryParseFsb5Header(
        ReadOnlySpan<byte> header,
        long availableBytes,
        out long bankLength,
        out int sampleCount)
    {
        bankLength = 0;
        sampleCount = 0;
        if (header.Length < 60) return false;
        if (header[0] != (byte)'F' || header[1] != (byte)'S' || header[2] != (byte)'B' || header[3] != (byte)'5')
            return false;

        uint version = BinaryPrimitives.ReadUInt32LittleEndian(header.Slice(4, 4));
        uint samples = BinaryPrimitives.ReadUInt32LittleEndian(header.Slice(8, 4));
        uint sampleHeaderSize = BinaryPrimitives.ReadUInt32LittleEndian(header.Slice(12, 4));
        uint nameSize = BinaryPrimitives.ReadUInt32LittleEndian(header.Slice(16, 4));
        uint dataSize = BinaryPrimitives.ReadUInt32LittleEndian(header.Slice(20, 4));

        if (version == 0 || version > 4) return false;
        if (samples == 0 || samples > 1_000_000) return false;
        if (sampleHeaderSize == 0 || sampleHeaderSize > 16 * 1024 * 1024) return false;
        if (nameSize > 16 * 1024 * 1024) return false;

        // FSB5 stores the combined size of all subsong sample headers, not a per-subsong size.
        int baseHeaderSize = version == 0 ? 0x40 : 0x3C;
        long total;
        try
        {
            total = baseHeaderSize + (long)sampleHeaderSize + nameSize + dataSize;
        }
        catch (OverflowException)
        {
            return false;
        }
        if (total <= baseHeaderSize || total > availableBytes) return false;
        bankLength = total;
        sampleCount = (int)samples;
        return true;
    }

    public static bool TrySliceEmbeddedFsb5(byte[] raw, out int start, out int length)
    {
        start = 0;
        length = 0;
        for (int i = 0; i + 60 <= raw.Length; i++)
        {
            if (raw[i] != (byte)'F' || raw[i + 1] != (byte)'S' || raw[i + 2] != (byte)'B' || raw[i + 3] != (byte)'5')
                continue;
            if (TryParseFsb5Header(raw.AsSpan(i, 60), raw.Length - i, out long bankLength, out _))
            {
                start = i;
                length = (int)Math.Min(bankLength, int.MaxValue);
                return true;
            }
        }
        return false;
    }

    public static bool IsPlausiblePath(string s)
    {
        if (s.Length == 0 || s.Length > 300) return false;
        foreach (char c in s)
        {
            if (c < 0x20 || c == 0x7f) return false;
        }
        return s.Contains('.');
    }

    public static int Align4(int value) => (value + 3) & ~3;
    public static long Align4(long value) => (value + 3) & ~3L;
}

/// <summary>
/// Unity raw streaming resource blobs (resources.resource / sharedassetsN.resource).
/// These files are concatenations of FSB5 audio banks and ISO-BMFF (MP4) video clips without
/// an internal index; they are referenced by offsets from companion .assets files.
/// </summary>
public sealed class UnityResourceArchiveFormat : IArchiveFormat, IFormatProbeHints
{
    private static readonly FormatProbeResult NoMatch = FormatProbeResult.NoMatch("archive.unity.resource");
    private const int MaxResyncScanBytes = 8 * 1024 * 1024;

    public string FormatId => NoMatch.FormatId;
    public string DisplayName => "Unity Streaming Resources";
    public string EngineFamily => "Unity";
    public FormatProbeHints ProbeHints => new(RequiresKnownExtension: true, MinLength: 60);
    public IReadOnlyList<string> KnownExtensions => [".resource"];

    public FormatProbeResult Probe(string virtualName, IBinarySource source, ResourceLimits limits)
    {
        if (source.Length < 60) return NoMatch;
        string name = Path.GetFileName(virtualName);
        if (!name.EndsWith(".resource", StringComparison.OrdinalIgnoreCase)) return NoMatch;

        Span<byte> head = stackalloc byte[64];
        int read = source.ReadAt(0, head);
        if (read >= 60 && UnityRawObjectParser.TryParseFsb5Header(head[..60], source.Length, out _, out int samples))
        {
            return new FormatProbeResult(
                FormatId,
                0.9,
                [$"Unity streaming resource (FSB5, {samples} sample(s) in first bank)"],
                VariantHint: "fsb5");
        }

        if (read >= 16 && IsFtypBox(head[..read], 0))
        {
            return new FormatProbeResult(
                FormatId,
                0.85,
                ["Unity streaming resource (ISO-BMFF / MP4)"],
                VariantHint: "isobmff");
        }

        return NoMatch;
    }

    public ValueTask<Result<IArchiveSession>> OpenAsync(string virtualName, IBinarySource source, OperationContext context)
    {
        try
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            var items = ScanResourceFile(source, context);
            return ValueTask.FromResult(Result<IArchiveSession>.Ok(
                new UnityResourceSession(virtualName, source, items)));
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return ValueTask.FromResult(Result<IArchiveSession>.Fail(
                DiagnosticCode.UnsupportedVariant,
                $"Failed to read Unity streaming resource file '{virtualName}': {ex.Message}",
                virtualName));
        }
    }

    private static List<UnityResourceItem> ScanResourceFile(IBinarySource source, OperationContext context)
    {
        var items = new List<UnityResourceItem>();
        long total = source.Length;
        long pos = 0;
        int audioIndex = 0;
        int videoIndex = 0;
        long resyncScanned = 0;
        long nextId = 1;

        while (pos >= 0 && pos + 8 <= total && items.Count < context.Limits.MaxEntryCount)
        {
            context.CancellationToken.ThrowIfCancellationRequested();

            if (TryReadFsb5BankAt(source, pos, total, out long bankLength))
            {
                string path = $"FSB5/FSB5_{audioIndex:D6}.fsb";
                var entry = new ArchiveEntry(
                    new ArchiveEntryId(nextId++),
                    path,
                    path,
                    bankLength,
                    bankLength,
                    ArchiveEntryCapabilities.Extract | ArchiveEntryCapabilities.PreviewAudio);
                items.Add(new UnityResourceItem(entry, pos, bankLength));
                audioIndex++;
                pos += bankLength;
                continue;
            }

            if (TryReadMp4VideoLength(source, pos, total, context, out long videoLength))
            {
                string path = $"Video/Video_{videoIndex:D4}.mp4";
                var entry = new ArchiveEntry(
                    new ArchiveEntryId(nextId++),
                    path,
                    path,
                    videoLength,
                    videoLength,
                    ArchiveEntryCapabilities.Extract | ArchiveEntryCapabilities.PreviewVideo);
                items.Add(new UnityResourceItem(entry, pos, videoLength));
                videoIndex++;
                pos += videoLength;
                continue;
            }

            if (!TryResync(source, pos, total, context, ref resyncScanned, out long nextPos))
                break;
            pos = nextPos;
        }

        return items;
    }

    private static bool TryReadFsb5BankAt(IBinarySource source, long offset, long totalLength, out long bankLength)
    {
        bankLength = 0;
        if (offset < 0 || offset + 60 > totalLength) return false;
        Span<byte> header = stackalloc byte[60];
        if (source.ReadAt(offset, header) != 60) return false;
        return UnityRawObjectParser.TryParseFsb5Header(header, totalLength - offset, out bankLength, out _);
    }

    private static bool TryReadMp4VideoLength(
        IBinarySource source,
        long offset,
        long totalLength,
        OperationContext context,
        out long length)
    {
        length = 0;
        if (offset < 0 || offset + 16 > totalLength) return false;

        Span<byte> header = stackalloc byte[16];
        long cur = offset;
        bool sawFtyp = false;
        int boxCount = 0;

        while (cur + 8 <= totalLength && boxCount < 4096)
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            int want = (int)Math.Min(16, totalLength - cur);
            if (source.ReadAt(cur, header[..want]) < 8) break;

            uint size32 = BinaryPrimitives.ReadUInt32BigEndian(header[..4]);
            if (!IsPrintableBoxType(header.Slice(4, 4))) break;
            string boxType = Encoding.ASCII.GetString(header.Slice(4, 4));

            long boxSize;
            if (size32 == 1)
            {
                if (want < 16) break;
                ulong size64 = BinaryPrimitives.ReadUInt64BigEndian(header.Slice(8, 8));
                if (size64 < 16 || size64 > (ulong)(totalLength - cur)) break;
                boxSize = (long)size64;
            }
            else if (size32 == 0)
            {
                boxSize = totalLength - cur;
            }
            else
            {
                if (size32 < 8 || size32 > (ulong)(totalLength - cur)) break;
                boxSize = size32;
            }

            if (boxType == "ftyp")
            {
                if (sawFtyp) break;
                if (boxCount > 2) break;
                sawFtyp = true;
            }

            cur += boxSize;
            boxCount++;
            if (boxSize == 0) break;
        }

        if (!sawFtyp || boxCount == 0 || cur <= offset + 16) return false;
        length = cur - offset;
        return true;
    }

    private static bool IsFtypBox(ReadOnlySpan<byte> data, int offset)
    {
        if (offset + 8 > data.Length) return false;
        uint size = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(offset, 4));
        if (size < 16 || size > 4096) return false;
        return data[offset + 4] == (byte)'f' &&
               data[offset + 5] == (byte)'t' &&
               data[offset + 6] == (byte)'y' &&
               data[offset + 7] == (byte)'p';
    }

    private static bool IsPrintableBoxType(ReadOnlySpan<byte> type)
    {
        if (type.Length < 4) return false;
        for (int i = 0; i < 4; i++)
        {
            if (type[i] < 0x20 || type[i] > 0x7e) return false;
        }
        return true;
    }

    private static bool TryResync(
        IBinarySource source,
        long start,
        long totalLength,
        OperationContext context,
        ref long scanned,
        out long found)
    {
        found = 0;
        const int Chunk = 64 * 1024;
        const int Overlap = 8;
        if (scanned >= MaxResyncScanBytes) return false;

        long remaining = MaxResyncScanBytes - scanned;
        long limit = Math.Min(totalLength, start + remaining);
        byte[] buffer = new byte[Chunk + Overlap];
        long pos = start;
        ReadOnlySpan<byte> fsbMagic = "FSB5"u8;
        ReadOnlySpan<byte> ftypMagic = "ftyp"u8;

        while (pos < limit)
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            int want = (int)Math.Min(buffer.Length, totalLength - pos);
            int read = source.ReadAt(pos, buffer.AsSpan(0, want));
            if (read < 8) break;

            int scanLen = Math.Min(read, Chunk);
            scanned += scanLen;
            ReadOnlySpan<byte> span = buffer.AsSpan(0, read);
            int index = 0;

            while (index < scanLen)
            {
                int fsbAt = span[index..].IndexOf(fsbMagic);
                int ftypAt = span[index..].IndexOf(ftypMagic);
                int fsbCandidate = fsbAt >= 0 ? index + fsbAt : -1;
                int ftypCandidate = ftypAt >= 4 ? index + ftypAt - 4 : -1;

                int next;
                bool isFsb;
                if (fsbCandidate >= 0 && (ftypCandidate < 0 || fsbCandidate <= ftypCandidate))
                {
                    next = fsbCandidate;
                    isFsb = true;
                }
                else if (ftypCandidate >= 0)
                {
                    next = ftypCandidate;
                    isFsb = false;
                }
                else
                {
                    break;
                }

                long candidate = pos + next;
                if (isFsb)
                {
                    if (TryReadFsb5BankAt(source, candidate, totalLength, out _))
                    {
                        found = candidate;
                        return true;
                    }
                }
                else if (TryReadMp4VideoLength(source, candidate, totalLength, context, out _))
                {
                    found = candidate;
                    return true;
                }

                index = next + 1;
            }

            if (read <= Overlap) break;
            pos += Math.Max(1, read - Overlap);
        }

        return false;
    }

    private sealed record UnityResourceItem(ArchiveEntry Entry, long Offset, long Length);

    private sealed class UnityResourceSession(
        string sourceName,
        IBinarySource owner,
        List<UnityResourceItem> items) : IArchiveSession
    {
        public string FormatId => "archive.unity.resource";
        public string EngineFamily => "Unity";
        public string SourceName => sourceName;

        public IReadOnlyDictionary<string, string> Metadata { get; } = new Dictionary<string, string>
        {
            ["variant"] = "unity-streaming-resource",
            ["entryCount"] = items.Count.ToString(),
            ["audioCount"] = items.Count(static i => (i.Entry.Capabilities & ArchiveEntryCapabilities.PreviewAudio) != 0).ToString(),
            ["videoCount"] = items.Count(static i => (i.Entry.Capabilities & ArchiveEntryCapabilities.PreviewVideo) != 0).ToString()
        };

        public async IAsyncEnumerable<ArchiveEntry> EnumerateEntriesAsync(OperationContext context)
        {
            foreach (var item in items)
            {
                context.CancellationToken.ThrowIfCancellationRequested();
                yield return item.Entry;
            }
            await Task.CompletedTask;
        }

        public ValueTask<Result<IBinarySource>> OpenEntrySourceAsync(ArchiveEntryId entryId, OperationContext context)
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            int index = (int)entryId.Value - 1;
            if (index < 0 || index >= items.Count)
                return ValueTask.FromResult(Result<IBinarySource>.Fail(DiagnosticCode.IoError, $"Entry {entryId} not found."));

            var item = items[index];
            return ValueTask.FromResult(Result<IBinarySource>.Ok(owner.SliceChecked(item.Offset, item.Length)));
        }

        public async ValueTask<Result<Stream>> OpenEntryStreamAsync(ArchiveEntryId entryId, OperationContext context)
        {
            var res = await OpenEntrySourceAsync(entryId, context).ConfigureAwait(false);
            if (!res.IsSuccess) return res.MapFailure<Stream>();
            using var entry = res.Value;
            return Result<Stream>.Ok(entry.OpenRead());
        }

        public async ValueTask DisposeAsync()
        {
            await owner.DisposeAsync().ConfigureAwait(false);
        }
    }
}

/// <summary>
/// Presentational view over a Unity .resS streaming texture blob. The blob has no internal index;
/// texture names, offsets and formats are resolved through the sibling .assets serialized file.
/// </summary>
public sealed class UnityStreamingTexturesFormat : IArchiveFormat, IFormatProbeHints
{
    private static readonly FormatProbeResult NoMatch = FormatProbeResult.NoMatch("archive.unity.streaming-textures");

    public string FormatId => NoMatch.FormatId;
    public string DisplayName => "Unity Streaming Textures";
    public string EngineFamily => "Unity";
    public FormatProbeHints ProbeHints => new(RequiresKnownExtension: true, MinLength: 16);
    public IReadOnlyList<string> KnownExtensions => [".resS"];

    public FormatProbeResult Probe(string virtualName, IBinarySource source, ResourceLimits limits)
    {
        if (source.Length < 16) return NoMatch;
        string name = Path.GetFileName(virtualName);
        if (!name.EndsWith(".resS", StringComparison.OrdinalIgnoreCase)) return NoMatch;
        return new FormatProbeResult(
            FormatId,
            0.55,
            ["Unity streaming texture data (indexed by sibling .assets)"],
            VariantHint: "unity-resS");
    }

    public async ValueTask<Result<IArchiveSession>> OpenAsync(string virtualName, IBinarySource source, OperationContext context)
    {
        try
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            string fileName = Path.GetFileName(virtualName);
            if (!fileName.EndsWith(".resS", StringComparison.OrdinalIgnoreCase))
                return Result<IArchiveSession>.Fail(DiagnosticCode.UnsupportedVariant, "Not a Unity .resS streaming data file.", virtualName);
            if (context.CompanionResolver is null)
                return Result<IArchiveSession>.Fail(DiagnosticCode.MissingCompanion, "Companion resolver unavailable for Unity .resS file.", virtualName);

            string siblingAssets = virtualName[..^5];
            if (string.IsNullOrWhiteSpace(siblingAssets)) siblingAssets = fileName[..^5];

            var assetsOpen = await context.CompanionResolver.TryOpenCompanionAsync(siblingAssets, context).ConfigureAwait(false);
            if (!assetsOpen.IsSuccess)
            {
                return Result<IArchiveSession>.Fail(
                    DiagnosticCode.MissingCompanion,
                    $"Could not open sibling Unity assets file '{siblingAssets}': {assetsOpen.Error?.Message}",
                    siblingAssets);
            }

            IBinarySource assetsSource = assetsOpen.Value;
            var nestedResult = await new UnityAssetsArchiveFormat()
                .OpenAsync(siblingAssets, assetsSource, context).ConfigureAwait(false);
            if (!nestedResult.IsSuccess)
            {
                await assetsSource.DisposeAsync().ConfigureAwait(false);
                return nestedResult.MapFailure<IArchiveSession>();
            }

            IArchiveSession nested = nestedResult.Value;
            if (nested is not IUnityAssetStreamLookup lookup)
            {
                await nested.DisposeAsync().ConfigureAwait(false);
                return Result<IArchiveSession>.Fail(
                    DiagnosticCode.UnsupportedVariant,
                    $"Sibling Unity assets file '{siblingAssets}' does not expose streaming texture references.",
                    virtualName);
            }

            var mapped = new List<UnityStreamingTextureItem>();
            long nextId = 1;
            await foreach (var entry in nested.EnumerateEntriesAsync(context).ConfigureAwait(false))
            {
                context.CancellationToken.ThrowIfCancellationRequested();
                if (!lookup.EntryReferencesStream(entry.Id, fileName)) continue;
                mapped.Add(new UnityStreamingTextureItem(entry.Id, new ArchiveEntry(
                    new ArchiveEntryId(nextId++),
                    entry.OriginalName,
                    entry.NormalizedPath,
                    entry.PackedSize,
                    entry.UnpackedSize,
                    entry.Capabilities,
                    entry.MediaTypeHint,
                    entry.Metadata)));
            }

            if (mapped.Count == 0)
            {
                await nested.DisposeAsync().ConfigureAwait(false);
                return Result<IArchiveSession>.Fail(
                    DiagnosticCode.MissingCompanion,
                    $"No texture entries in '{siblingAssets}' reference '{fileName}'.",
                    virtualName);
            }

            return Result<IArchiveSession>.Ok(new UnityStreamingTexturesSession(virtualName, source, nested, mapped));
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return Result<IArchiveSession>.Fail(
                DiagnosticCode.UnsupportedVariant,
                $"Failed to open Unity streaming texture data '{virtualName}': {ex.Message}",
                virtualName);
        }
    }

    private sealed record UnityStreamingTextureItem(ArchiveEntryId NestedId, ArchiveEntry Entry);

    private sealed class UnityStreamingTexturesSession(
        string sourceName,
        IBinarySource resSource,
        IArchiveSession nested,
        List<UnityStreamingTextureItem> items) : IArchiveSession
    {
        public string FormatId => "archive.unity.streaming-textures";
        public string EngineFamily => "Unity";
        public string SourceName => sourceName;
        public IReadOnlyDictionary<string, string> Metadata => new Dictionary<string, string>
        {
            ["variant"] = "unity-resS",
            ["entryCount"] = items.Count.ToString()
        };

        public async IAsyncEnumerable<ArchiveEntry> EnumerateEntriesAsync(OperationContext context)
        {
            foreach (var item in items)
            {
                context.CancellationToken.ThrowIfCancellationRequested();
                yield return item.Entry;
            }
            await Task.CompletedTask;
        }

        public async ValueTask<Result<IBinarySource>> OpenEntrySourceAsync(ArchiveEntryId entryId, OperationContext context)
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            int index = (int)entryId.Value - 1;
            if (index < 0 || index >= items.Count)
                return Result<IBinarySource>.Fail(DiagnosticCode.IoError, $"Entry {entryId} not found.");
            return await nested.OpenEntrySourceAsync(items[index].NestedId, context).ConfigureAwait(false);
        }

        public async ValueTask<Result<Stream>> OpenEntryStreamAsync(ArchiveEntryId entryId, OperationContext context)
        {
            var res = await OpenEntrySourceAsync(entryId, context).ConfigureAwait(false);
            if (!res.IsSuccess) return res.MapFailure<Stream>();
            using var entry = res.Value;
            return Result<Stream>.Ok(entry.OpenRead());
        }

        public async ValueTask DisposeAsync()
        {
            await nested.DisposeAsync().ConfigureAwait(false);
            await resSource.DisposeAsync().ConfigureAwait(false);
        }
    }
}
