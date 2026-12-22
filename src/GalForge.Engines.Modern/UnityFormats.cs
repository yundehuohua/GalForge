using System.Text;
using AssetsTools.NET;
using AssetsTools.NET.Extra;
using AssetsTools.NET.Texture;
using GalForge.Core.Archives;
using GalForge.Core.IO;
using GalForge.Core.Operations;

namespace GalForge.Engines.Modern;

/// <summary>
/// Read-only archive adapter for standard UnityFS AssetBundles (.bundle / .unity3d)
/// powered by AssetsTools.NET (MIT). Non-standard encrypted headers are surfaced explicitly.
/// </summary>
public sealed class UnityBundleArchiveFormat : IArchiveFormat
{
    public string FormatId => "archive.unity.bundle";
    public string DisplayName => "UnityFS AssetBundle";
    public string EngineFamily => "Unity";
    public IReadOnlyList<string> KnownExtensions => [".bundle", ".unity3d"];

    public FormatProbeResult Probe(string virtualName, IBinarySource source, ResourceLimits limits)
    {
        if (source.Length < 16) return FormatProbeResult.NoMatch(FormatId);
        string sig = source.ReadAsciiZ(0, 16);
        if (sig is "UnityFS" or "UnityWeb" or "UnityRaw")
        {
            return new FormatProbeResult(FormatId, 0.99, [$"Unity bundle magic '{sig}'"], VariantHint: sig);
        }

        // Check for common shifted/obfuscated UnityFS magic only as diagnostic hint (protected/unsupported).
        int scanLen = (int)Math.Min(source.Length, 256);
        if (scanLen > 16)
        {
            byte[] head = source.ReadBytesAt(0, scanLen);
            int idx = head.AsSpan().IndexOf("UnityFS\0"u8);
            if (idx > 0)
            {
                return new FormatProbeResult(
                    FormatId,
                    0.70,
                    [$"Shifted UnityFS signature detected at offset 0x{idx:X}"],
                    IsProtected: true,
                    VariantHint: $"shifted@{idx}");
            }
        }

        return FormatProbeResult.NoMatch(FormatId);
    }

    public async ValueTask<Result<IArchiveSession>> OpenAsync(string virtualName, IBinarySource source, OperationContext context)
    {
        context.CancellationToken.ThrowIfCancellationRequested();
        var probe = Probe(virtualName, source, context.Limits);
        if (probe.IsProtected)
        {
            return Result<IArchiveSession>.Fail(
                DiagnosticCode.ProtectedResource,
                $"Unity bundle '{virtualName}' appears to have a non-standard/obfuscated header ({probe.VariantHint}).",
                virtualName);
        }

        if (!probe.IsMatch)
        {
            return Result<IArchiveSession>.Fail(DiagnosticCode.MalformedData, "Invalid Unity bundle signature.", virtualName);
        }

        // Load into a bounded temp file or memory stream so AssetsTools.NET can read randomly without keeping giant bundles on managed heap.
        string? tempFile = null;
        try
        {
            var manager = new AssetsManager();
            BundleFileInstance bunInst;
            if (source.Length <= 64L * 1024 * 1024)
            {
                byte[] buf = await source.ReadAllBytesBoundedAsync(64L * 1024 * 1024, context.CancellationToken).ConfigureAwait(false);
                bunInst = manager.LoadBundleFile(new MemoryStream(buf, writable: false), virtualName, unpackIfPacked: true);
            }
            else
            {
                string baseTmp = context.TempDirectory ?? Path.GetTempPath();
                Directory.CreateDirectory(baseTmp);
                tempFile = Path.Combine(baseTmp, $"galforge-unity-{Guid.NewGuid():N}.bundle");
                await using (var srcStream = source.OpenRead())
                await using (var fs = File.Create(tempFile))
                {
                    await srcStream.CopyToAsync(fs, context.CancellationToken).ConfigureAwait(false);
                }

                bunInst = manager.LoadBundleFile(tempFile, unpackIfPacked: true);
            }

            var entries = new List<UnityEntry>();
            var dirInfos = bunInst.file.BlockAndDirInfo.DirectoryInfos;
            for (int i = 0; i < dirInfos.Count; i++)
            {
                context.CancellationToken.ThrowIfCancellationRequested();
                var dir = dirInfos[i];
                var caps = ArchiveEntryCapabilities.Extract | ArchiveEntryCapabilities.RandomAccess;
                if ((dir.Flags & 4) != 0) caps |= ArchiveEntryCapabilities.NestedArchive;
                entries.Add(new UnityEntry(
                    new ArchiveEntry(
                        new ArchiveEntryId(entries.Count + 1),
                        dir.Name,
                        dir.Name.Replace('\\', '/'),
                        dir.DecompressedSize,
                        dir.DecompressedSize,
                        caps,
                        Metadata: new Dictionary<string, string> { ["unity.dirIndex"] = i.ToString() }),
                    i,
                    dir.Offset,
                    dir.DecompressedSize));
            }

            return Result<IArchiveSession>.Ok(new UnityBundleSession(virtualName, source, manager, bunInst, entries, tempFile));
        }
        catch (OperationCanceledException)
        {
            CleanupTemp(tempFile);
            throw;
        }
        catch (Exception ex)
        {
            CleanupTemp(tempFile);
            return Result<IArchiveSession>.Fail(
                DiagnosticCode.UnsupportedVariant,
                $"Failed to open Unity bundle '{virtualName}': {ex.Message}",
                virtualName);
        }
    }

    private static void CleanupTemp(string? path)
    {
        if (!string.IsNullOrEmpty(path) && File.Exists(path))
        {
            try { File.Delete(path); } catch { }
        }
    }

    private sealed record UnityEntry(ArchiveEntry Entry, int DirIndex, long Offset, long Size);

    private sealed class UnityBundleSession(
        string sourceName,
        IBinarySource owner,
        AssetsManager manager,
        BundleFileInstance bunInst,
        List<UnityEntry> entries,
        string? tempFile) : IArchiveSession
    {
        public string FormatId => "archive.unity.bundle";
        public string EngineFamily => "Unity";
        public string SourceName => sourceName;
        public IReadOnlyDictionary<string, string> Metadata { get; } = new Dictionary<string, string>
        {
            ["unity.signature"] = bunInst.file.Header.Signature ?? "",
            ["unity.version"] = bunInst.file.Header.EngineVersion ?? "",
            ["entryCount"] = entries.Count.ToString()
        };

        public async IAsyncEnumerable<ArchiveEntry> EnumerateEntriesAsync(OperationContext context)
        {
            foreach (var e in entries)
            {
                context.CancellationToken.ThrowIfCancellationRequested();
                yield return e.Entry;
            }
            await Task.CompletedTask;
        }

        public ValueTask<Result<IBinarySource>> OpenEntrySourceAsync(ArchiveEntryId entryId, OperationContext context)
        {
            int idx = (int)entryId.Value - 1;
            if (idx < 0 || idx >= entries.Count)
                return ValueTask.FromResult(Result<IBinarySource>.Fail(DiagnosticCode.IoError, $"Entry {entryId} not found."));

            var item = entries[idx];
            if (item.Size > context.Limits.MaxExtractionBytes)
                return ValueTask.FromResult(Result<IBinarySource>.Fail(DiagnosticCode.ResourceLimitExceeded, "Unity bundle entry exceeds limit."));

            try
            {
                byte[] bytes = ContentExtractorHelper.ReadBundleEntryBytes(bunInst, item.DirIndex);
                return ValueTask.FromResult(Result<IBinarySource>.Ok(new InMemorySliceSource(bytes)));
            }
            catch (Exception ex)
            {
                return ValueTask.FromResult(Result<IBinarySource>.Fail(DiagnosticCode.MalformedData, ex.Message, item.Entry.NormalizedPath));
            }
        }

        public async ValueTask<Result<Stream>> OpenEntryStreamAsync(ArchiveEntryId entryId, OperationContext context)
        {
            var res = await OpenEntrySourceAsync(entryId, context).ConfigureAwait(false);
            return res.IsSuccess
                ? Result<Stream>.Ok(res.Value.OpenRead())
                : res.MapFailure<Stream>();
        }

        public async ValueTask DisposeAsync()
        {
            manager.UnloadAll();
            CleanupTemp(tempFile);
            await owner.DisposeAsync().ConfigureAwait(false);
        }
    }
}

/// <summary>
/// Read-only archive adapter for Unity serialized .assets files (exposes TextAsset, Texture2D raw metadata, AudioClip).
/// </summary>
public sealed class UnityAssetsArchiveFormat : IArchiveFormat
{
    public string FormatId => "archive.unity.assets";
    public string DisplayName => "Unity Serialized Assets";
    public string EngineFamily => "Unity";
    public IReadOnlyList<string> KnownExtensions => [".assets"];

    public FormatProbeResult Probe(string virtualName, IBinarySource source, ResourceLimits limits)
    {
        if (source.Length < 48) return FormatProbeResult.NoMatch(FormatId);

        string name = Path.GetFileName(virtualName);
        bool namedLikeAssets = name.EndsWith(".assets", StringComparison.OrdinalIgnoreCase) ||
                               name.Equals("globalgamemanagers", StringComparison.OrdinalIgnoreCase) ||
                               name.StartsWith("sharedassets", StringComparison.OrdinalIgnoreCase) ||
                               name.StartsWith("level", StringComparison.OrdinalIgnoreCase);
        if (!namedLikeAssets) return FormatProbeResult.NoMatch(FormatId);

        uint metadataSize = source.ReadUInt32BE(0);
        uint fileSize = source.ReadUInt32BE(4);
        uint formatVersion = source.ReadUInt32BE(8);
        uint dataOffset = source.ReadUInt32BE(12);

        if (formatVersion is >= 9 and <= 25)
        {
            bool sizesValid = formatVersion >= 22
                ? source.Length >= 48
                : fileSize == source.Length && metadataSize > 0 && metadataSize < source.Length && dataOffset <= source.Length;
            if (sizesValid)
            {
                return new FormatProbeResult(FormatId, 0.90, [$"Unity serialized assets v{formatVersion}"], VariantHint: $"v{formatVersion}");
            }
        }

        return FormatProbeResult.NoMatch(FormatId);
    }

    public async ValueTask<Result<IArchiveSession>> OpenAsync(string virtualName, IBinarySource source, OperationContext context)
    {
        context.CancellationToken.ThrowIfCancellationRequested();
        try
        {
            var manager = new AssetsManager();
            byte[] data = await source.ReadAllBytesBoundedAsync(context.Limits.MaxIndexBytes, context.CancellationToken).ConfigureAwait(false);
            var afileInst = manager.LoadAssetsFile(new MemoryStream(data, writable: false), virtualName, loadDeps: false);
            var entries = new List<UnityAssetItem>();
            long nextId = 1;

            foreach (var info in afileInst.file.AssetInfos)
            {
                context.CancellationToken.ThrowIfCancellationRequested();
                if (entries.Count >= context.Limits.MaxEntryCount) break;

                var classId = (AssetClassID)info.TypeId;
                if (classId is not (AssetClassID.TextAsset or AssetClassID.Texture2D or AssetClassID.AudioClip or AssetClassID.Sprite))
                {
                    continue;
                }

                string label = $"{classId}_{info.PathId}";
                string ext = classId switch
                {
                    AssetClassID.TextAsset => ".txt",
                    AssetClassID.Texture2D => ".png",
                    AssetClassID.Sprite => ".png",
                    AssetClassID.AudioClip => ".audio.bin",
                    _ => ".bin"
                };

                var caps = ArchiveEntryCapabilities.Extract;
                if (classId == AssetClassID.TextAsset) caps |= ArchiveEntryCapabilities.PreviewText;
                if (classId is AssetClassID.Texture2D or AssetClassID.Sprite) caps |= ArchiveEntryCapabilities.PreviewImage;
                if (classId == AssetClassID.AudioClip) caps |= ArchiveEntryCapabilities.PreviewAudio;

                string path = $"{classId}/{label}{ext}";
                entries.Add(new UnityAssetItem(
                    new ArchiveEntry(new ArchiveEntryId(nextId++), path, path, info.ByteSize, info.ByteSize, caps),
                    info));
            }

            return Result<IArchiveSession>.Ok(new UnityAssetsSession(virtualName, source, manager, afileInst, entries));
        }
        catch (Exception ex)
        {
            return Result<IArchiveSession>.Fail(
                DiagnosticCode.UnsupportedVariant,
                $"Failed to open Unity assets file '{virtualName}': {ex.Message}",
                virtualName);
        }
    }

    private sealed record UnityAssetItem(ArchiveEntry Entry, AssetFileInfo Info);

    private sealed class UnityAssetsSession(
        string sourceName,
        IBinarySource owner,
        AssetsManager manager,
        AssetsFileInstance afileInst,
        List<UnityAssetItem> entries) : IArchiveSession
    {
        public string FormatId => "archive.unity.assets";
        public string EngineFamily => "Unity";
        public string SourceName => sourceName;
        public IReadOnlyDictionary<string, string> Metadata { get; } = new Dictionary<string, string>
        {
            ["unity.version"] = afileInst.file.Metadata.UnityVersion ?? "",
            ["entryCount"] = entries.Count.ToString()
        };

        public async IAsyncEnumerable<ArchiveEntry> EnumerateEntriesAsync(OperationContext context)
        {
            foreach (var e in entries)
            {
                context.CancellationToken.ThrowIfCancellationRequested();
                yield return e.Entry;
            }
            await Task.CompletedTask;
        }

        public ValueTask<Result<IBinarySource>> OpenEntrySourceAsync(ArchiveEntryId entryId, OperationContext context)
        {
            int idx = (int)entryId.Value - 1;
            if (idx < 0 || idx >= entries.Count)
                return ValueTask.FromResult(Result<IBinarySource>.Fail(DiagnosticCode.IoError, $"Entry {entryId} not found."));

            var item = entries[idx];
            try
            {
                var baseField = manager.GetBaseField(afileInst, item.Info);
                var classId = (AssetClassID)item.Info.TypeId;
                byte[] payload;
                if (classId == AssetClassID.TextAsset && baseField is not null)
                {
                    var script = baseField["m_Script"];
                    payload = script.IsDummy ? [] : (script.AsByteArray ?? Encoding.UTF8.GetBytes(script.AsString ?? ""));
                }
                else if (classId == AssetClassID.Texture2D && baseField is not null)
                {
                    var texResult = TryDecodeTexture2DToPng(baseField, afileInst, context.Limits);
                    if (texResult.IsSuccess)
                    {
                        payload = texResult.Value;
                    }
                    else
                    {
                        return ValueTask.FromResult(texResult.MapFailure<IBinarySource>());
                    }
                }
                else if (classId == AssetClassID.Sprite && baseField is not null)
                {
                    var spriteRes = TryDecodeSpriteToPng(manager, afileInst, baseField, context.Limits);
                    if (spriteRes.IsSuccess)
                    {
                        payload = spriteRes.Value;
                    }
                    else
                    {
                        return ValueTask.FromResult(spriteRes.MapFailure<IBinarySource>());
                    }
                }
                else
                {
                    var reader = afileInst.file.Reader;
                    lock (reader)
                    {
                        reader.BaseStream.Position = item.Info.GetAbsoluteByteOffset(afileInst.file);
                        payload = reader.ReadBytes((int)item.Info.ByteSize);
                    }
                }

                return ValueTask.FromResult(Result<IBinarySource>.Ok(new InMemorySliceSource(payload)));
            }
            catch (Exception ex)
            {
                return ValueTask.FromResult(Result<IBinarySource>.Fail(
                    DiagnosticCode.UnsupportedVariant,
                    $"Could not extract Unity asset {item.Entry.NormalizedPath} (TypeTree may be missing): {ex.Message}",
                    item.Entry.NormalizedPath));
            }
        }

        public async ValueTask<Result<Stream>> OpenEntryStreamAsync(ArchiveEntryId entryId, OperationContext context)
        {
            var res = await OpenEntrySourceAsync(entryId, context).ConfigureAwait(false);
            return res.IsSuccess
                ? Result<Stream>.Ok(res.Value.OpenRead())
                : res.MapFailure<Stream>();
        }

        private static Result<byte[]> TryDecodeTexture2DToPng(
            AssetTypeValueField baseField,
            AssetsFileInstance afileInst,
            ResourceLimits limits)
        {
            var tex = TextureFile.ReadTextureFile(baseField);
            if (tex.m_Width <= 0 || tex.m_Height <= 0)
            {
                return Result<byte[]>.Fail(DiagnosticCode.MalformedData, "Unity Texture2D has invalid dimensions.");
            }

            if (tex.m_Width > limits.MaxImageDimension || tex.m_Height > limits.MaxImageDimension)
            {
                return Result<byte[]>.Fail(DiagnosticCode.ResourceLimitExceeded, "Unity Texture2D exceeds max image dimension.");
            }

            long rgbaBytes = checked((long)tex.m_Width * tex.m_Height * 4);
            if (rgbaBytes > limits.MaxDecodedImageBytes)
            {
                return Result<byte[]>.Fail(DiagnosticCode.ResourceLimitExceeded, "Unity Texture2D exceeds max decoded byte budget.");
            }

            byte[] pictureData = tex.FillPictureData(afileInst);
            if (pictureData is null || pictureData.Length == 0)
            {
                return Result<byte[]>.Fail(DiagnosticCode.MissingCompanion, "Unity Texture2D picture data is empty (external .resS file may be missing).");
            }

            byte[] rgba = tex.DecodeTextureRaw(pictureData, useBgra: false);
            if (rgba is null || rgba.Length < rgbaBytes)
            {
                return Result<byte[]>.Fail(DiagnosticCode.UnsupportedVariant, $"Unsupported Unity TextureFormat {(TextureFormat)tex.m_TextureFormat}.");
            }

            byte[] topDown = TextureOperations.FlipRGBA32Vertically(rgba, tex.m_Width, tex.m_Height);
            using var ms = new MemoryStream();
            if (!TextureOperations.WriteRawImage(topDown, tex.m_Width, tex.m_Height, ms, ImageExportType.Png, 100))
            {
                return Result<byte[]>.Fail(DiagnosticCode.IoError, "Failed to encode Unity Texture2D as PNG.");
            }

            return Result<byte[]>.Ok(ms.ToArray());
        }

        private static Result<byte[]> TryDecodeSpriteToPng(
            AssetsManager manager,
            AssetsFileInstance afileInst,
            AssetTypeValueField spriteField,
            ResourceLimits limits)
        {
            var rd = spriteField["m_RD"];
            if (rd.IsDummy) return Result<byte[]>.Fail(DiagnosticCode.UnsupportedVariant, "Unity Sprite missing m_RD field.");

            var texPtr = rd["texture"];
            long texPathId = texPtr["m_PathID"].AsLong;
            var texInfo = afileInst.file.GetAssetInfo(texPathId);
            if (texInfo is null) return Result<byte[]>.Fail(DiagnosticCode.MissingCompanion, $"Parent Texture2D PathID={texPathId} not found in same assets file.");

            var texBase = manager.GetBaseField(afileInst, texInfo);
            var tex = TextureFile.ReadTextureFile(texBase);
            if (tex.m_Width <= 0 || tex.m_Height <= 0 || tex.m_Width > limits.MaxImageDimension || tex.m_Height > limits.MaxImageDimension)
            {
                return Result<byte[]>.Fail(DiagnosticCode.ResourceLimitExceeded, "Parent Texture2D dimensions invalid or exceed limit.");
            }

            byte[] pictureData = tex.FillPictureData(afileInst);
            if (pictureData is null || pictureData.Length == 0)
            {
                return Result<byte[]>.Fail(DiagnosticCode.MissingCompanion, "Parent Texture2D missing picture data (.resS).");
            }

            byte[] rgba = tex.DecodeTextureRaw(pictureData, useBgra: false);
            if (rgba is null) return Result<byte[]>.Fail(DiagnosticCode.UnsupportedVariant, "Failed to decode parent Texture2D.");
            byte[] topDown = TextureOperations.FlipRGBA32Vertically(rgba, tex.m_Width, tex.m_Height);

            var rect = rd["textureRect"];
            int rx = Math.Clamp((int)Math.Floor(rect["x"].AsFloat), 0, tex.m_Width - 1);
            int ryBottom = Math.Clamp((int)Math.Floor(rect["y"].AsFloat), 0, tex.m_Height - 1);
            int rw = Math.Clamp((int)Math.Ceiling(rect["width"].AsFloat), 1, tex.m_Width - rx);
            int rh = Math.Clamp((int)Math.Ceiling(rect["height"].AsFloat), 1, tex.m_Height - ryBottom);
            int ryTop = Math.Clamp(tex.m_Height - ryBottom - rh, 0, tex.m_Height - rh);

            byte[] cropped = new byte[checked(rw * rh * 4)];
            int srcStride = tex.m_Width * 4;
            int dstStride = rw * 4;
            for (int y = 0; y < rh; y++)
            {
                Buffer.BlockCopy(topDown, (ryTop + y) * srcStride + rx * 4, cropped, y * dstStride, dstStride);
            }

            using var ms = new MemoryStream();
            if (!TextureOperations.WriteRawImage(cropped, rw, rh, ms, ImageExportType.Png, 100))
            {
                return Result<byte[]>.Fail(DiagnosticCode.IoError, "Failed to encode cropped Unity Sprite as PNG.");
            }

            return Result<byte[]>.Ok(ms.ToArray());
        }

        public async ValueTask DisposeAsync()
        {
            manager.UnloadAll();
            await owner.DisposeAsync().ConfigureAwait(false);
        }
    }
}

internal static class ContentExtractorHelper
{
    public static byte[] ReadBundleEntryBytes(BundleFileInstance bunInst, int index)
    {
        var dir = bunInst.file.BlockAndDirInfo.DirectoryInfos[index];
        var reader = bunInst.file.DataReader;
        lock (reader)
        {
            reader.BaseStream.Position = dir.Offset;
            return reader.ReadBytes((int)dir.DecompressedSize);
        }
    }
}
