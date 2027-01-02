using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;
using GalForge.App.Audio;
using GalForge.App.Services;
using GalForge.App.ViewModels;
using GalForge.Application;
using GalForge.Core.Archives;
using GalForge.Core.IO;
using GalForge.Core.Media;
using GalForge.Core.Operations;
using GalForge.Core.Vfs;
using Microsoft.Extensions.DependencyInjection;
using NAudio.Wave;
using SkiaSharp;

namespace GalForge.App.Tests;

[Collection("HeadlessUi")]
public sealed class ExplorerEnhancementsTests(HeadlessAppFixture fixture)
{
    private sealed class FakeWavePlayer : IWavePlayer, IWavePosition
    {
        public IWaveProvider Source { get; private set; } = null!;
        public WaveFormat OutputWaveFormat => Source.WaveFormat;
        public PlaybackState PlaybackState { get; private set; }
        public float Volume { get; set; }
        public int PlayCalls { get; private set; }
        public event EventHandler<StoppedEventArgs>? PlaybackStopped;

        public void Init(IWaveProvider source) => Source = source;
        public long GetPosition() => 0;
        public void Play() { PlayCalls++; PlaybackState = PlaybackState.Playing; }
        public void Pause() => PlaybackState = PlaybackState.Paused;
        public void Stop()
        {
            PlaybackState = PlaybackState.Stopped;
            PlaybackStopped?.Invoke(this, new StoppedEventArgs());
        }
        public void SimulateNaturalEnd()
        {
            PlaybackState = PlaybackState.Stopped;
            PlaybackStopped?.Invoke(this, new StoppedEventArgs());
        }
        public void Dispose() { }
    }

    private sealed class ArrayWaveProvider(WaveFormat format, byte[] data) : IWaveProvider
    {
        private int _pos;
        public WaveFormat WaveFormat { get; } = format;

        public int Read(byte[] buffer, int offset, int count)
        {
            int copy = Math.Min(count, data.Length - _pos);
            if (copy <= 0) return 0;
            Buffer.BlockCopy(data, _pos, buffer, offset, copy);
            _pos += copy;
            return copy;
        }

        public int Read(Span<byte> buffer)
        {
            int copy = Math.Min(buffer.Length, data.Length - _pos);
            if (copy <= 0) return 0;
            data.AsSpan(_pos, copy).CopyTo(buffer);
            _pos += copy;
            return copy;
        }
    }

    private static byte[] BuildPcm16Wav(short sampleValue, int sampleCount = 8000)
    {
        using var ms = new MemoryStream();
        using var writer = new WaveFileWriter(ms, new WaveFormat(8000, 16, 1));
        byte[] frame = new byte[2];
        BinaryPrimitives.WriteInt16LittleEndian(frame, sampleValue);
        for (int i = 0; i < sampleCount; i++) writer.Write(frame, 0, 2);
        writer.Flush();
        return ms.ToArray();
    }

    private static byte[] BuildSolidPng(int width, int height, byte r, byte g, byte b)
    {
        using var bmp = new SKBitmap(width, height, SKColorType.Rgba8888, SKAlphaType.Unpremul);
        bmp.Erase(new SKColor(r, g, b, 255));
        using var enc = bmp.Encode(SKEncodedImageFormat.Png, 100);
        return enc.ToArray();
    }

    [Fact]
    public void VolumeScalingWaveProviderScalesPcm16AndFloatAndPreservesFormat()
    {
        // PCM16
        byte[] pcmData = new byte[4];
        BinaryPrimitives.WriteInt16LittleEndian(pcmData.AsSpan(0, 2), 10000);
        BinaryPrimitives.WriteInt16LittleEndian(pcmData.AsSpan(2, 2), -20000);
        var pcmFmt = new WaveFormat(44100, 16, 1);
        float vol = 0.5f;
        var scaledPcm = new AudioPreviewService.VolumeScalingWaveProvider(
            new ArrayWaveProvider(pcmFmt, pcmData), () => vol);
        Assert.Equal(WaveFormatEncoding.Pcm, scaledPcm.WaveFormat.Encoding);
        Assert.Equal(16, scaledPcm.WaveFormat.BitsPerSample);

        byte[] buf = new byte[4];
        Assert.Equal(4, scaledPcm.Read(buf, 0, 4));
        Assert.Equal(5000, BinaryPrimitives.ReadInt16LittleEndian(buf.AsSpan(0, 2)));
        Assert.Equal(-10000, BinaryPrimitives.ReadInt16LittleEndian(buf.AsSpan(2, 2)));

        // Unity passthrough
        vol = 1.0f;
        scaledPcm = new AudioPreviewService.VolumeScalingWaveProvider(
            new ArrayWaveProvider(pcmFmt, pcmData), () => vol);
        Assert.Equal(4, scaledPcm.Read(buf, 0, 4));
        Assert.Equal(10000, BinaryPrimitives.ReadInt16LittleEndian(buf.AsSpan(0, 2)));

        // Mute clears buffer
        vol = 0.0f;
        scaledPcm = new AudioPreviewService.VolumeScalingWaveProvider(
            new ArrayWaveProvider(pcmFmt, pcmData), () => vol);
        Assert.Equal(4, scaledPcm.Read(buf, 0, 4));
        Assert.All(buf, b => Assert.Equal(0, b));

        // IEEE Float
        byte[] floatData = new byte[8];
        BinaryPrimitives.WriteSingleLittleEndian(floatData.AsSpan(0, 4), 0.8f);
        BinaryPrimitives.WriteSingleLittleEndian(floatData.AsSpan(4, 4), -0.4f);
        var floatFmt = WaveFormat.CreateIeeeFloatWaveFormat(48000, 2);
        var scaledFloat = new AudioPreviewService.VolumeScalingWaveProvider(
            new ArrayWaveProvider(floatFmt, floatData), () => 0.25f);
        Assert.Equal(WaveFormatEncoding.IeeeFloat, scaledFloat.WaveFormat.Encoding);
        byte[] fbuf = new byte[8];
        Assert.Equal(8, scaledFloat.Read(fbuf, 0, 8));
        Assert.Equal(0.2f, BinaryPrimitives.ReadSingleLittleEndian(fbuf.AsSpan(0, 4)), 4);
        Assert.Equal(-0.1f, BinaryPrimitives.ReadSingleLittleEndian(fbuf.AsSpan(4, 4)), 4);
    }

    [Fact]
    public Task AudioLoopAndAutoAdvanceAndVolumePersistAcrossSeek()
    {
        var players = new List<FakeWavePlayer>();
        var audio = new AudioPreviewService(() =>
        {
            var p = new FakeWavePlayer();
            players.Add(p);
            return p;
        });

        return fixture.RunAsync(async (window, vm, _, dir) =>
        {
            byte[] wav = BuildPcm16Wav(12000, sampleCount: 8000);
            await File.WriteAllBytesAsync(Path.Combine(dir, "01_a.wav"), wav);
            await File.WriteAllTextAsync(Path.Combine(dir, "02_note.txt"), "skip me");
            await File.WriteAllBytesAsync(Path.Combine(dir, "03_b.wav"), wav);

            Assert.True(await vm.OpenPathAsync(dir), vm.StatusText);
            Assert.Equal(3, vm.VisibleEntries.Count);
            vm.SelectedFileNode = vm.VisibleEntries[0];
            await ViewModelHost.WaitForPreview(vm);

            // Volume scaling + mute + seek persistence
            vm.AudioVolumePercent = 50;
            Assert.Equal(0.5, vm.EffectiveAudioVolume, 3);
            Assert.Equal("50%", vm.AudioVolumeLabel);
            vm.ToggleAudioMuteCommand.Execute(null);
            Assert.True(vm.IsAudioMuted);
            Assert.Equal(0.0, vm.EffectiveAudioVolume, 3);
            vm.ToggleAudioMuteCommand.Execute(null);
            Assert.False(vm.IsAudioMuted);

            vm.ToggleAudioPlaybackCommand.Execute(null);
            Assert.Single(players);
            audio.Seek(TimeSpan.FromSeconds(0.25));
            Assert.Equal(2, players.Count);
            Assert.Equal(0.5f, audio.Volume, 3);

            // Mutually exclusive loop / auto-advance
            vm.AudioLoopSingle = true;
            Assert.False(vm.AudioAutoAdvance);
            players[^1].SimulateNaturalEnd();
            using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5)))
            {
                while (players.Count < 3) await Task.Delay(20, timeout.Token);
            }
            Assert.Equal("01_a.wav", vm.SelectedFileNode?.Name);

            // Auto-advance skips non-audio item and plays 03_b.wav
            vm.AudioAutoAdvance = true;
            Assert.False(vm.AudioLoopSingle);
            players[^1].SimulateNaturalEnd();
            using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5)))
            {
                while (vm.SelectedFileNode?.Name != "03_b.wav" || players.Count < 4)
                    await Task.Delay(20, timeout.Token);
            }
            Assert.Equal("03_b.wav", vm.SelectedFileNode?.Name);

            // End of list stops cleanly
            players[^1].SimulateNaturalEnd();
            using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5)))
            {
                while (!vm.AudioStatus.Contains("列表播放完毕")) await Task.Delay(20, timeout.Token);
            }
        }, audio: audio);
    }

    [Fact]
    public Task TextPreviewEncodingSwitchAndInPaneSearchAndCtrlFRoutingWork()
    {
        GalForgeServices.EnsureCodePagesRegistered();
        return fixture.RunAsync(async (window, vm, _, dir) =>
        {
            const string sampleGbk = "中文测试内容 alpha Alpha ALPHA";
            byte[] gbkBytes = Encoding.GetEncoding(936).GetBytes(sampleGbk);
            string gbkPath = Path.Combine(dir, "gbk_note.txt");
            await File.WriteAllBytesAsync(gbkPath, gbkBytes);

            Assert.True(await vm.OpenPathAsync(dir), vm.StatusText);
            vm.SelectedFileNode = vm.VisibleEntries.Single();
            await ViewModelHost.WaitForPreview(vm);
            Assert.Equal(InspectorState.Text, vm.InspectorState);
            Assert.True(vm.CanSwitchPreviewTextEncoding);

            // Manual switch to GBK (index 3)
            vm.PreviewTextEncodingIndex = 3;
            Assert.Equal(sampleGbk, vm.PreviewText);
            Assert.Contains("GBK", vm.PreviewInfo);

            // Also verify Shift-JIS, UTF-16 LE, UTF-16 BE decode helpers
            string sjisText = "日本語テスト";
            Assert.Equal(sjisText, ResourcePreviewLoader.DecodeTextWithEncoding(
                Encoding.GetEncoding(932).GetBytes(sjisText), false, TextPreviewEncoding.ShiftJis, out string enc1));
            Assert.Equal(sjisText, ResourcePreviewLoader.DecodeTextWithEncoding(
                Encoding.Unicode.GetBytes(sjisText), false, TextPreviewEncoding.Utf16Le, out string enc2));
            Assert.Equal(sjisText, ResourcePreviewLoader.DecodeTextWithEncoding(
                Encoding.BigEndianUnicode.GetBytes(sjisText), false, TextPreviewEncoding.Utf16Be, out string enc3));
            Assert.NotEmpty(enc1);
            Assert.NotEmpty(enc2);
            Assert.NotEmpty(enc3);

            // Search case-insensitive wrap-around + selection event
            var selections = new List<(int Start, int Length)>();
            vm.PreviewTextSelectionRequested += (_, range) => selections.Add(range);
            vm.OpenPreviewTextSearchCommand.Execute(null);
            vm.PreviewTextSearchQuery = "alpha";
            Assert.Equal("1 / 3", vm.PreviewTextMatchStatus);
            vm.NextPreviewTextMatchCommand.Execute(null);
            Assert.Equal("2 / 3", vm.PreviewTextMatchStatus);
            vm.NextPreviewTextMatchCommand.Execute(null);
            vm.NextPreviewTextMatchCommand.Execute(null);
            Assert.Equal("1 / 3", vm.PreviewTextMatchStatus);
            vm.PrevPreviewTextMatchCommand.Execute(null);
            Assert.Equal("3 / 3", vm.PreviewTextMatchStatus);
            Assert.NotEmpty(selections);

            // Case-sensitive narrows to 1 match
            vm.PreviewTextSearchCaseSensitive = true;
            Assert.Equal("1 / 1", vm.PreviewTextMatchStatus);

            // Ctrl+F inside PreviewTextBox routes to in-pane search box, not Explorer filter box
            HeadlessAppFixture.Layout(window);
            var textBox = window.FindControl<TextBox>("PreviewTextBox")!;
            var findBox = window.FindControl<TextBox>("PreviewTextSearchBox")!;
            textBox.Focus();
            HeadlessAppFixture.PressKey(window, PhysicalKey.F, RawInputModifiers.Control);
            Assert.True(vm.IsPreviewTextSearchOpen);
            Assert.True(findBox.IsEffectivelyVisible);
        });
    }

    [Fact]
    public Task GalleryViewToggleMultiSelectAndFolderCancellationWork()
    {
        return fixture.RunAsync(async (window, vm, _, dir) =>
        {
            string sub = Path.Combine(dir, "sub");
            Directory.CreateDirectory(sub);
            for (int i = 0; i < 6; i++)
            {
                await File.WriteAllBytesAsync(
                    Path.Combine(dir, $"img_{i:D2}.png"),
                    BuildSolidPng(320, 240, (byte)(i * 30), 120, 200));
            }
            await File.WriteAllBytesAsync(Path.Combine(sub, "sub_00.png"), BuildSolidPng(200, 200, 10, 20, 30));

            Assert.True(await vm.OpenPathAsync(dir), vm.StatusText);
            Assert.True(vm.IsExplorerListView);

            vm.SetExplorerGalleryViewCommand.Execute(null);
            Assert.True(vm.IsExplorerGalleryView);
            Assert.NotEmpty(vm.GalleryRows);
            var allTiles = vm.GalleryRows.SelectMany(r => r.Tiles).ToList();
            Assert.Equal(vm.VisibleEntries.Count, allTiles.Count);

            // First tile is folder `sub`, images follow
            var imgTiles = allTiles.Where(t => t.IsImageCandidate).ToList();
            Assert.Equal(6, imgTiles.Count);

            // Single select, Ctrl toggle, Shift range select
            vm.SelectGalleryTile(imgTiles[0], ctrl: false, shift: false, rightClick: false);
            Assert.Equal(1, vm.SelectedEntryCount);
            Assert.True(imgTiles[0].IsSelected);

            vm.SelectGalleryTile(imgTiles[2], ctrl: true, shift: false, rightClick: false);
            Assert.Equal(2, vm.SelectedEntryCount);
            Assert.True(imgTiles[0].IsSelected);
            Assert.True(imgTiles[2].IsSelected);
            Assert.True(vm.CanSendSelectedToStudio);
            Assert.True(vm.CanExtractSelected);

            vm.SelectGalleryTile(imgTiles[4], ctrl: false, shift: true, rightClick: false);
            Assert.Equal(3, vm.SelectedEntryCount); // indices 2, 3, 4

            // Request thumbnails and verify switching folders cancels & releases live bitmaps cleanly
            vm.RequestGalleryRowThumbnails(vm.GalleryRows[0]);
            vm.CancelGalleryThumbnails(clearCache: false, clearRows: false);
            Assert.All(allTiles, t => Assert.Null(t.Thumbnail));

            vm.SetExplorerListViewCommand.Execute(null);
            Assert.True(vm.IsExplorerListView);
            Assert.Empty(vm.GalleryRows);
        });
    }

    private sealed class GatedImageDecoder(Func<int, ValueTask<Result<DecodedImageSet>>> decode) : IImageDecoder
    {
        private int _calls;
        public string FormatId => "image.gated";
        public string DisplayName => "Gated";
        public string EngineFamily => "Test";
        public IReadOnlyList<string> KnownExtensions => [".png"];
        public FormatProbeResult Probe(string virtualName, IBinarySource source, ResourceLimits limits) =>
            new(FormatId, 1.0, []);
        public ValueTask<Result<DecodedImageSet>> DecodeAsync(
            string virtualName, IBinarySource source, OperationContext context) =>
            decode(Interlocked.Increment(ref _calls));
    }

    [Fact]
    public Task StaleGalleryThumbnailFailureDoesNotPoisonReenteredTile()
    {
        return fixture.RunAsync(async (window, vm, services, dir) =>
        {
            await File.WriteAllBytesAsync(Path.Combine(dir, "tile.png"), BuildSolidPng(8, 8, 1, 2, 3));
            Assert.True(await vm.OpenPathAsync(dir), vm.StatusText);
            var firstInvoked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var secondStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var secondGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            async ValueTask<Result<DecodedImageSet>> DecodeCall(int call)
            {
                if (call == 1)
                {
                    firstInvoked.TrySetResult();
                    throw new FormatException("stale failure");
                }
                secondStarted.TrySetResult();
                await secondGate.Task.ConfigureAwait(false);
                throw new FormatException("new failure");
            }
            services.GetRequiredService<FormatRegistry>().AddImageDecoder(new GatedImageDecoder(DecodeCall));

            vm.SetExplorerGalleryViewCommand.Execute(null);
            var row = Assert.Single(vm.GalleryRows);
            var tile = Assert.Single(row.Tiles);
            Assert.True(tile.IsImageCandidate);

            vm.RequestGalleryRowThumbnails(row);
            Assert.True(firstInvoked.Task.Wait(TimeSpan.FromSeconds(5)));
            Thread.Sleep(150); // UI thread blocked: the stale failure callback is queued, not run yet.

            vm.ReleaseGalleryRowThumbnails(row);
            vm.RequestGalleryRowThumbnails(row);
            Assert.True(secondStarted.Task.Wait(TimeSpan.FromSeconds(5)));
            Dispatcher.UIThread.RunJobs();

            Assert.True(tile.IsThumbnailLoading);
            Assert.False(tile.ThumbnailFailed);

            vm.CancelGalleryThumbnails(clearCache: false, clearRows: false);
            secondGate.TrySetResult();
        });
    }

    [Fact]
    public Task GlobalSearchHitNavigatesIntoArchiveAndHighlightsMatchedLine()
    {
        return fixture.RunAsync(async (window, vm, _, dir) =>
        {
            string zipPath = Path.Combine(dir, "pack.zip");
            using (var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create))
            {
                var entry = zip.CreateEntry("script/scene01.txt");
                using var writer = new StreamWriter(entry.Open(), Encoding.UTF8);
                writer.Write("line one\nsecret needle here\nline three\n");
            }

            Assert.True(await vm.OpenPathAsync(dir), vm.StatusText);

            var hit = new GlobalSearchHit(
                ContainerSegments: ["pack.zip"],
                TargetEntryPath: "script/scene01.txt",
                EntryName: "scene01.txt",
                DisplayLocation: "pack.zip / script/scene01.txt",
                Size: 40,
                KindLabel: "文本",
                LineNumber: 2,
                MatchStartIndex: 9,
                MatchLength: 6,
                MatchSnippet: "secret needle here",
                DecoderFormatName: "UTF-8");

            await vm.NavigateToGlobalSearchHitAsync(hit, "needle", useRegex: false, caseSensitive: false);
            await ViewModelHost.WaitForPreview(vm);

            Assert.Equal("scene01.txt", vm.SelectedFileNode?.Name);
            Assert.Equal(InspectorState.Text, vm.InspectorState);
            Assert.True(vm.IsPreviewTextSearchOpen);
            Assert.Equal("needle", vm.PreviewTextSearchQuery);
            Assert.Equal("1 / 1", vm.PreviewTextMatchStatus);
        });
    }
}
