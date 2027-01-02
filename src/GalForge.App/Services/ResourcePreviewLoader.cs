using System.Text;
using Avalonia.Media.Imaging;
using GalForge.App.Presentation;
using GalForge.Application;
using GalForge.Core.Archives;
using GalForge.Core.IO;
using GalForge.Core.Media;
using GalForge.Core.Operations;
using GalForge.Core.Studio;
using GalForge.Core.Vfs;
using SkiaSharp;

namespace GalForge.App.Services;

internal readonly record struct PreviewFrame(BitmapInterop.PremulBgraFrame Pixels, string Label);

internal enum TextPreviewEncoding
{
    Auto = 0,
    Utf8 = 1,
    ShiftJis = 2,
    Gbk = 3,
    Utf16Le = 4,
    Utf16Be = 5
}

// A successful bitmap or animation transfers ownership to the inspector. Discard stale
// results before publishing them so native resources never wait for garbage collection.
internal abstract record ResourcePreview
{
    public sealed record Frames(PreviewFrame[] Items, string? Note = null,
        ISkeletonAnimationSession? Animation = null) : ResourcePreview;
    public sealed record Image(Bitmap Bitmap, string Info, string? Note) : ResourcePreview;
    public sealed record Audio(byte[] Bytes, string Extension, string Status) : ResourcePreview;
    public sealed record Video(VideoFormatInfo Format) : ResourcePreview;
    public sealed record Text(string Content, string Info, bool Truncated, string? Note,
        byte[]? RawBytes = null, string? DetectedEncoding = null, bool CanSwitchEncoding = false) : ResourcePreview;
    public sealed record Binary(string Hex, string? Note, DiagnosticMessage? Diagnostic = null) : ResourcePreview;
    public sealed record Error(string Message, DiagnosticMessage? Diagnostic = null) : ResourcePreview;

    public void Discard()
    {
        if (this is Image image) image.Bitmap.Dispose();
        if (this is Frames frames) frames.Animation?.Dispose();
    }
}

internal sealed class ResourcePreviewLoader(FormatRegistry registry)
{
    private const int MaxFrames = 32;
    private const long MaxFrameBytes = 96L * 1024 * 1024;
    private const int MaxDimension = 16384;
    private const int ScaledDimension = 2048;
    private const long MaxEncodedBytes = 64L * 1024 * 1024;
    private const int TextLimit = 256 * 1024;

    public async Task<ResourcePreview> LoadAsync(IVirtualFileSystem vfs, VfsNode node, OperationContext context)
    {
        var ct = context.CancellationToken;
        var opened = await vfs.OpenSourceAsync(node.Id, context).ConfigureAwait(false);
        if (!opened.IsSuccess)
        {
            ct.ThrowIfCancellationRequested();
            return new ResourcePreview.Error(UiFormat.LocalizeDiagnostic(opened.Error!, node.Name), opened.Error);
        }

        await using var source = opened.Value;
        ct.ThrowIfCancellationRequested();
        var prefix = new byte[(int)Math.Clamp(source.Length, 0, 4096)];
        int read = prefix.Length == 0 ? 0 : await source.ReadAtAsync(0, prefix, ct).ConfigureAwait(false);
        var video = read > 0 ? VideoFormatSniffer.Detect(node.Name, prefix.AsSpan(0, read)) : null;
        if (video is { SignatureMatched: true })
            return new ResourcePreview.Video(video);

        var ctx = context.WithCompanionResolver(vfs.CreateCompanionResolver(node.Id));
        if (registry.MatchAnimation(node.Name, source, ctx.Limits) is { } animation)
        {
            var result = await LoadAnimationAsync(animation.Provider, node, source, ctx).ConfigureAwait(false);
            if (result is not null) return result;
        }

        // Keep the first decoder error for the hex fallback, but allow a later decoder to succeed.
        DiagnosticMessage? diagnostic = null;
        string? note = null;
        if (registry.MatchImage(node.Name, source, ctx.Limits) is { } image)
        {
            var decoded = await image.Decoder.DecodeAsync(node.Name, source, ctx).ConfigureAwait(false);
            if (decoded.IsSuccess)
            {
                using var set = decoded.Value;
                return PrepareFrames(node.Name, set.Images, ct);
            }
            ct.ThrowIfCancellationRequested();
            diagnostic = decoded.Error!;
            note = $"图像解码失败：{diagnostic.Message}";
        }

        string ext = Path.GetExtension(node.Name).ToLowerInvariant();
        if (source.Length <= MaxEncodedBytes && node.Capabilities.HasFlag(ArchiveEntryCapabilities.PreviewImage) &&
            ext is ".png" or ".jpg" or ".jpeg" or ".bmp" or ".webp" or ".gif")
            return await LoadBitmapAsync(node, source, diagnostic, ct).ConfigureAwait(false);

        if (registry.MatchAudio(node.Name, source, ctx.Limits) is { } audio)
        {
            var decoded = await audio.Decoder.DecodeAsync(node.Name, source, ctx).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            bool recoveredKey = false;
            if (!decoded.IsSuccess &&
                audio.Decoder.FormatId == "audio.cri.hca" &&
                decoded.Error is { Code: DiagnosticCode.KeyRequired } &&
                vfs is VirtualFileSystem hostVfs)
            {
                var recovered = await AutomaticOfflineArchiveKeyRecovery.TryRecoverHcaKeyAsync(
                    hostVfs.TryGetHostAnchorPath(node.Id), hostVfs.HostRootPath, source, ctx).ConfigureAwait(false);
                if (recovered is { } key)
                {
                    OperationContext retryContext = AutomaticOfflineArchiveKeyRecovery.WithRecoveredKey(ctx, key);
                    var retried = await audio.Decoder.DecodeAsync(node.Name, source, retryContext).ConfigureAwait(false);
                    ct.ThrowIfCancellationRequested();
                    if (retried.IsSuccess)
                    {
                        decoded = retried;
                        recoveredKey = true;
                        ctx.Diagnostics.Report(DiagnosticMessage.Info(
                            "已自动离线恢复 CRIWARE HCA 密钥（仅当前会话有效）。", node.DisplayPath));
                    }
                }
            }
            if (decoded.IsSuccess)
            {
                var data = decoded.Value;
                string suffix = recoveredKey ? " · 已自动恢复密钥" : string.Empty;
                return new ResourcePreview.Audio(data.Data, data.SuggestedExtension ?? "." + data.ContainerFormat,
                    $"已解码音频 ({data.ContainerFormat}) · {UiFormat.Size(data.Data.Length)}{suffix}");
            }
            // The native player cannot decode HCA. Preserve the actual decoder
            // diagnostic, especially the per-title key requirement.
            if (audio.Decoder.FormatId == "audio.cri.hca")
                return new ResourcePreview.Error(UiFormat.LocalizeDiagnostic(decoded.Error!, node.Name), decoded.Error);
            diagnostic ??= decoded.Error!;
            note ??= $"音频解码提示：{decoded.Error!.Message}";
        }

        if (source.Length <= MaxEncodedBytes && node.Capabilities.HasFlag(ArchiveEntryCapabilities.PreviewAudio) &&
            ext is ".wav" or ".mp3" or ".m4a" or ".aac" or ".wma" or ".ogg" or ".adx" or ".wem")
        {
            var raw = await source.ReadAllBytesBoundedAsync(MaxEncodedBytes, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            return new ResourcePreview.Audio(raw, ext, $"音频 ({ext}) · {UiFormat.Size(raw.Length)}");
        }

        if (registry.MatchText(node.Name, source, ctx.Limits) is { } text)
        {
            var decoded = await text.Decoder.DecodeAsync(node.Name, source, ctx).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (decoded.IsSuccess) return PrepareScript(node, decoded.Value);
            diagnostic ??= decoded.Error!;
            note ??= $"脚本解码提示：{decoded.Error!.Message}";
        }

        if ((node.Capabilities & ArchiveEntryCapabilities.PreviewText) != 0 ||
            ext is ".txt" or ".json" or ".ks" or ".xml" or ".ini" or ".ast" or ".ipt" or ".sinfo" or ".rpy" or ".csv")
        {
            int length = (int)Math.Min(source.Length, TextLimit);
            bool truncated = source.Length > length;
            var bytes = await ReadPrefixAsync(source, prefix, read, length, ct).ConfigureAwait(false);
            string content = DecodeText(bytes, truncated, out string encoding);
            return new ResourcePreview.Text(content, $"{node.Name} · 编码={encoding} · {UiFormat.Size(node.Size)}",
                truncated, truncated ? UiFormat.TextPreviewLimit(length) : null,
                RawBytes: bytes.ToArray(), DetectedEncoding: encoding, CanSwitchEncoding: true);
        }

        if (video is not null)
            return new ResourcePreview.Video(video);

        if (registry.MatchSpriteMetadata(node.Name, source, ctx.Limits) is { } metadata)
        {
            var parsed = await metadata.Reader.ReadAsync(node.Name, source, ctx).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (parsed.IsSuccess && parsed.Value.Count > 0)
                return PrepareSpriteMetadata(node, metadata.Reader, parsed.Value[0]);
            diagnostic ??= parsed.Error!;
            note ??= $"立绘元数据解析提示：{parsed.Error!.Message}";
        }

        int peek = (int)Math.Min(source.Length, 512);
        var head = await ReadPrefixAsync(source, prefix, read, peek, ct).ConfigureAwait(false);
        return new ResourcePreview.Binary(UiFormat.HexDump(head.Span), note, diagnostic);
    }

    private static async ValueTask<ReadOnlyMemory<byte>> ReadPrefixAsync(
        IBinarySource source, byte[] prefix, int read, int length, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (read >= length) return prefix.AsMemory(0, length);

        byte[] bytes = new byte[length];
        prefix.AsSpan(0, read).CopyTo(bytes);
        await source.ReadExactlyAtAsync(read, bytes.AsMemory(read), ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        return bytes;
    }

    private static async Task<ResourcePreview?> LoadAnimationAsync(ISkeletonAnimationProvider provider,
        VfsNode node, IBinarySource source, OperationContext ctx)
    {
        var opened = await provider.OpenAnimationAsync(node.Name, source, ctx).ConfigureAwait(false);
        if (!opened.IsSuccess)
            return node.IsCompanionGroup ? new ResourcePreview.Binary(string.Empty,
                $"此资源组暂不支持骨骼渲染（{opened.Error?.Message}）；双击可进入查看原始资源。") : null;

        var session = opened.Value;
        var ct = ctx.CancellationToken;
        try
        {
            ct.ThrowIfCancellationRequested();
            var frame = session.RenderFrame(session.Animations.FirstOrDefault()?.Name,
                session.SkinsOrExpressions.FirstOrDefault(), 0f, 0, 0, ct);
            if (frame.IsSuccess)
            {
                using var image = frame.Value;
                var pixels = BitmapInterop.PreparePremulBgra(image, ct);
                string info = $"{node.Name} · {session.EngineFamily} 骨骼动画 · {image.Width}×{image.Height} · {session.Animations.Count} 动作";
                string? note = node.IsCompanionGroup ? "提示：双击该模型可进入资源组目录查看/提取原始贴图与动作文件。" : null;
                return new ResourcePreview.Frames([new(pixels, info)], note, session);
            }
        }
        catch
        {
            session.Dispose();
            throw;
        }
        session.Dispose();
        return null;
    }

    private static ResourcePreview PrepareFrames(string name, IReadOnlyList<DecodedImage> images, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (images.Count == 0) return new ResourcePreview.Error("图像不包含可预览的帧。");
        var frames = new List<PreviewFrame>(Math.Min(images.Count, MaxFrames));
        long remaining = MaxFrameBytes;
        for (int i = 0; i < images.Count && i < MaxFrames; i++)
        {
            ct.ThrowIfCancellationRequested();
            var image = images[i];
            long bytes = (long)image.Width * image.Height * 4;
            string size = $"{image.Width}×{image.Height}";
            if (image.Width > MaxDimension || image.Height > MaxDimension)
            {
                if (i > 0) break;
                return new ResourcePreview.Error($"图像尺寸 {size} 超出预览上限（{MaxDimension}px），请直接解包查看。");
            }
            if (bytes > remaining)
            {
                if (i > 0) break;
                return new ResourcePreview.Error($"图像尺寸 {size}（{UiFormat.Size(bytes)}）超出预览内存预算（{UiFormat.Size(MaxFrameBytes)}），请直接解包查看。");
            }

            string label = images.Count > 1 ? $"{name} [{i + 1}/{images.Count}]" : name;
            frames.Add(new(BitmapInterop.PreparePremulBgra(image, ct),
                $"{label} · {size} · 偏移({image.OffsetX},{image.OffsetY})"));
            remaining -= bytes;
        }

        string? note = frames.Count < images.Count
            ? $"此图像包含 {images.Count} 个子图，预览仅载入前 {frames.Count} 个；解包或送入立绘合成可查看全部。"
            : null;
        return new ResourcePreview.Frames(frames.ToArray(), note);
    }

    private static async Task<ResourcePreview> LoadBitmapAsync(
        VfsNode node, IBinarySource source, DiagnosticMessage? diagnostic, CancellationToken ct)
    {
        try
        {
            var bytes = await source.ReadAllBytesBoundedAsync(MaxEncodedBytes, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();

            // SKCodec closes its stream. Decode from a separate view of the same byte array.
            SKImageInfo info;
            using (var probe = new MemoryStream(bytes, writable: false))
            using (var codec = SKCodec.Create(probe))
                info = codec?.Info ?? default;

            using var stream = new MemoryStream(bytes, writable: false);
            bool known = info.Width > 0 && info.Height > 0;
            bool scale = known && (info.Width > MaxDimension || info.Height > MaxDimension ||
                (long)info.Width * info.Height * 4 > MaxFrameBytes);
            Bitmap bitmap = !scale ? new Bitmap(stream)
                : info.Width >= info.Height ? Bitmap.DecodeToWidth(stream, ScaledDimension)
                : Bitmap.DecodeToHeight(stream, ScaledDimension);
            if (ct.IsCancellationRequested)
            {
                bitmap.Dispose();
                ct.ThrowIfCancellationRequested();
            }

            string actual = $"{bitmap.PixelSize.Width}×{bitmap.PixelSize.Height}";
            string original = known ? $"{info.Width}×{info.Height}" : actual;
            string offsetSuffix = string.Empty;
            string? note = scale ? $"原图尺寸 {original} 较大，预览已自动缩放至 {actual} 以节省内存；解包将保留原图。" : null;
            if (PngCoordinateMetadata.TryRead(bytes, out var coord))
            {
                offsetSuffix = $" · 偏移({coord.OffsetX},{coord.OffsetY})";
                if (coord.IsArtemisPos && node.Capabilities.HasFlag(ArchiveEntryCapabilities.SpriteMetadata))
                {
                    string artemisNote = "已识别为 Artemis 坐标立绘，点击右下角「送入立绘合成」可自动关联同目录表情并拼合。";
                    note = note is null ? artemisNote : $"{artemisNote} {note}";
                }
            }
            return new ResourcePreview.Image(bitmap, $"{node.Name} · {original}{offsetSuffix} ({UiFormat.Size(node.Size)})", note);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            return new ResourcePreview.Error($"标准图像预览失败：{ex.Message}", diagnostic);
        }
    }

    private static ResourcePreview.Text PrepareScript(VfsNode node, DecodedText decoded)
    {
        bool truncated = decoded.Text.Length > TextLimit;
        int end = truncated && char.IsHighSurrogate(decoded.Text[TextLimit - 1]) ? TextLimit - 1 : TextLimit;
        string text = truncated ? decoded.Text[..end] : decoded.Text;
        string size = decoded.DecodedBytes is { Length: > 0 } bytes
            ? $"{UiFormat.Size(bytes.Length)} 解码后" : UiFormat.Size(node.Size);
        return new(text, $"{node.Name} · {decoded.DisplayFormat} · {size}", truncated,
            truncated ? $"仅预览解码后前 {end:N0} 个字符，请解包获取完整文本" : null);
    }

    private static ResourcePreview.Text PrepareSpriteMetadata(
        VfsNode node, ISpriteMetadataReader reader, SpriteCompositionDefinition def)
    {
        const int MaxPreviewLayers = 500;
        var ordered = def.Layers.OrderBy(l => l.ZIndex).ToArray();
        bool truncated = ordered.Length > MaxPreviewLayers;
        int shown = Math.Min(ordered.Length, MaxPreviewLayers);

        var sb = new StringBuilder();
        sb.AppendLine($"立绘元数据 · {reader.DisplayName} ({reader.FormatId})");
        sb.AppendLine($"画布尺寸：{def.CanvasWidth} × {def.CanvasHeight}");
        sb.AppendLine($"图层数量：{def.Layers.Count} · 分组数量：{def.Groups.Count}");
        if (def.VariantAxes is { Count: > 0 } axes)
            sb.AppendLine("组合表：" + string.Join(" · ", axes.Select(a => $"{a.DisplayName} × {a.Choices.Count}")));
        sb.AppendLine("提示：点击右下角「送入立绘合成」可按此元数据坐标自动拼合立绘。");
        sb.AppendLine();
        sb.AppendLine("#\tID\t名称\t偏移(X,Y)\t尺寸\t可见\t不透明度\t分组\t引用资源");
        for (int i = 0; i < shown; i++)
        {
            var layer = ordered[i];
            string dims = layer.Metadata is not null &&
                          layer.Metadata.TryGetValue("width", out string? lw) &&
                          layer.Metadata.TryGetValue("height", out string? lh)
                ? $"{lw}×{lh}"
                : "—";
            string vis = layer.Visible ? "是" : "否";
            string opacity = $"{Math.Clamp(layer.Opacity, 0f, 1f) * 100f:0}%";
            string group = layer.GroupId ?? "—";
            sb.Append(i + 1).Append('\t')
                .Append(layer.LayerId).Append('\t')
                .Append(layer.DisplayName).Append('\t')
                .Append('(').Append(layer.OffsetX).Append(',').Append(layer.OffsetY).Append(')').Append('\t')
                .Append(dims).Append('\t')
                .Append(vis).Append('\t')
                .Append(opacity).Append('\t')
                .Append(group).Append('\t')
                .AppendLine(layer.SourceRef);
        }

        string info = $"{node.Name} · 立绘元数据 ({reader.DisplayName}) · {def.CanvasWidth}×{def.CanvasHeight} · {def.Layers.Count} 层";
        string? note = truncated ? $"仅预览前 {MaxPreviewLayers} 层（共 {def.Layers.Count} 层），点击「送入立绘合成」可加载全部图层。" : null;
        return new(sb.ToString(), info, truncated, note);
    }

    internal static string DecodeText(ReadOnlyMemory<byte> bytes, bool truncated, out string encodingName)
    {
        // Leave an incomplete trailing character buffered when the preview stops before EOF.
        string Decode(Encoding encoding, int skip = 0)
        {
            var data = bytes.Span[skip..];
            if (!truncated) return encoding.GetString(data);
            int count = encoding.GetDecoder().GetCharCount(data, flush: false);
            return string.Create(count, (encoding, bytes, skip), static (destination, state) =>
                state.encoding.GetDecoder().GetChars(state.bytes.Span[state.skip..], destination, flush: false));
        }

        if (bytes.Span.StartsWith(Encoding.UTF8.Preamble))
        {
            encodingName = "UTF-8 BOM";
            return Decode(Encoding.UTF8, 3);
        }
        if (bytes.Span.StartsWith(Encoding.Unicode.Preamble))
        {
            encodingName = "UTF-16 LE";
            return Decode(Encoding.Unicode, 2);
        }
        if (bytes.Span.StartsWith(Encoding.BigEndianUnicode.Preamble))
        {
            encodingName = "UTF-16 BE";
            return Decode(Encoding.BigEndianUnicode, 2);
        }

        try
        {
            encodingName = "UTF-8";
            return Decode(new UTF8Encoding(false, true));
        }
        catch (DecoderFallbackException)
        {
            GalForgeServices.EnsureCodePagesRegistered();
            encodingName = "Shift-JIS (CP932)";
            return Decode(Encoding.GetEncoding(932));
        }
    }

    internal static string DecodeTextWithEncoding(
        ReadOnlyMemory<byte> bytes, bool truncated, TextPreviewEncoding choice, out string encodingName)
    {
        if (choice == TextPreviewEncoding.Auto)
            return DecodeText(bytes, truncated, out encodingName);

        GalForgeServices.EnsureCodePagesRegistered();
        string Decode(Encoding encoding, int skip = 0)
        {
            var data = bytes.Span[skip..];
            if (!truncated) return encoding.GetString(data);
            int count = encoding.GetDecoder().GetCharCount(data, flush: false);
            return string.Create(count, (encoding, bytes, skip), static (destination, state) =>
                state.encoding.GetDecoder().GetChars(state.bytes.Span[state.skip..], destination, flush: false));
        }

        switch (choice)
        {
            case TextPreviewEncoding.Utf8:
                encodingName = bytes.Span.StartsWith(Encoding.UTF8.Preamble) ? "UTF-8 BOM" : "UTF-8";
                return Decode(new UTF8Encoding(false, false), bytes.Span.StartsWith(Encoding.UTF8.Preamble) ? 3 : 0);
            case TextPreviewEncoding.ShiftJis:
                encodingName = "Shift-JIS (CP932)";
                return Decode(Encoding.GetEncoding(932));
            case TextPreviewEncoding.Gbk:
                encodingName = "GBK (CP936)";
                return Decode(Encoding.GetEncoding(936));
            case TextPreviewEncoding.Utf16Le:
                encodingName = "UTF-16 LE";
                return Decode(Encoding.Unicode, bytes.Span.StartsWith(Encoding.Unicode.Preamble) ? 2 : 0);
            case TextPreviewEncoding.Utf16Be:
                encodingName = "UTF-16 BE";
                return Decode(Encoding.BigEndianUnicode, bytes.Span.StartsWith(Encoding.BigEndianUnicode.Preamble) ? 2 : 0);
            default:
                return DecodeText(bytes, truncated, out encodingName);
        }
    }
}
