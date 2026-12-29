using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Text;
using VGAudio.Codecs.CriHca;
using VGAudio.Containers.Hca;
using VGAudio.Formats.Pcm16;
using GalForge.App.Services;
using GalForge.App.ViewModels;
using GalForge.Application;
using GalForge.Core.Archives;
using GalForge.Core.IO;
using GalForge.Core.Media;
using GalForge.Core.Operations;
using GalForge.Engines.Classic;

namespace GalForge.App.Tests;

[Collection("ViewModels")]
public sealed class PreviewPipelineTests(ViewModelHost host)
{
    [Theory]
    [InlineData(1200, "UTF-16 LE")]
    [InlineData(1201, "UTF-16 BE")]
    [InlineData(932, "Shift-JIS (CP932)")]
    public void TruncatedTextDoesNotEndInAPartialCharacter(int codePage, string expected)
    {
        GalForgeServices.EnsureCodePagesRegistered();
        var encoding = Encoding.GetEncoding(codePage);
        string suffix = codePage == 932 ? "語" : "🌙";
        byte[] data = [.. encoding.GetPreamble(), .. encoding.GetBytes("日本" + suffix)];
        var cut = data.AsMemory(0, data.Length - (codePage == 932 ? 1 : 2));

        Assert.Equal("日本", ResourcePreviewLoader.DecodeText(cut, true, out var name));
        Assert.Equal(expected, name);
        Assert.Equal("日本" + suffix, ResourcePreviewLoader.DecodeText(data, false, out _));
    }

    [Fact]
    public Task HcaMissingKeyShowsConfigurationHintInsteadOfPlayingEncodedBytes() =>
        host.Run(async (vm, dir) =>
        {
            byte[] data = [.. "HCA\0"u8,2,0,0,48, .. "fmt\0"u8,1,0,0xAC,0x44,0,0,0,1,0,0,0,0,
                .. "comp"u8,0,16,1,15,1,0,1,1,0,0,0,0, .. "ciph"u8,0,56,0,0, .. new byte[16]];
            string file = Path.Combine(dir, "sample.hca");
            await File.WriteAllBytesAsync(file, data);
            Assert.True(await vm.OpenPathAsync(file));
            await ViewModelHost.WaitForPreview(vm);
            Assert.Equal(InspectorState.Error, vm.InspectorState);
            Assert.Contains("hca_key", vm.PreviewErrorText);
        });

    [Fact]
    public Task HcaKnownPublicKeyAutoRecoversPreviewWithoutManualConfig() =>
        host.Run(async (vm, dir) =>
        {
            byte[] data = EncodeHca(1, 1500, 0x4C8UL);
            string file = Path.Combine(dir, "sample.hca");
            await File.WriteAllBytesAsync(file, data);
            Assert.True(await vm.OpenPathAsync(file));
            await ViewModelHost.WaitForPreview(vm);
            Assert.Equal(InspectorState.Audio, vm.InspectorState);
            Assert.True(vm.HasAudioPreview);
            Assert.Contains("已自动恢复密钥", vm.AudioStatus);
        });

    private static byte[] EncodeHca(int channels, int sampleCount, ulong key)
    {
        var rng = new Random(77);
        short[][] input = new short[channels][];
        for (int ch = 0; ch < channels; ch++)
        {
            input[ch] = new short[sampleCount];
            for (int i = 0; i < sampleCount; i++)
                input[ch][i] = (short)rng.Next(-18000, 18000);
        }
        byte[] data = new HcaWriter().GetFile(new Pcm16Format(input, 44100), new HcaConfiguration());
        int headerSize = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(6));
        int frameSize = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(28));
        int ciph = data.AsSpan(0, headerSize).IndexOf("ciph"u8);
        Assert.True(ciph > 0);
        data[ciph + 5] = 56;
        SetCrc(data.AsSpan(0, headerSize));
        byte[] table = new CriHcaKey(key).EncryptionTable;
        for (int p = headerSize; p < data.Length; p += frameSize)
        {
            var frame = data.AsSpan(p, frameSize);
            for (int i = 0; i < frame.Length - 2; i++) frame[i] = table[frame[i]];
            SetCrc(frame);
        }
        return data;

        static void SetCrc(Span<byte> bytes) =>
            BinaryPrimitives.WriteUInt16BigEndian(bytes[^2..], CriHcaAudioDecoder.ComputeChecksum(bytes[..^2]));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task SlowAnimationCoalescesRequestsAndRetiresAfterTheWorkerStops(bool switchFile)
    {
        var animation = new SlowAnimation();
        return host.Run(async (vm, dir) =>
        {
            var model = Path.Combine(dir, "preview.testanim");
            await File.WriteAllTextAsync(model, "synthetic");
            Assert.True(await vm.OpenPathAsync(model));
            await ViewModelHost.WaitForPreview(vm);
            Assert.True(vm.HasAnimationPreview, vm.PreviewErrorText);
            vm.AnimationTimeSeconds = 1;
            try
            {
                await animation.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
                vm.AnimationTimeSeconds = 2;
                vm.AnimationTimeSeconds = 3;
                if (switchFile)
                {
                    vm.SelectedFileNode = null;
                    Assert.Null(vm.PreviewBitmap);
                    Assert.False(vm.HasAnimationPreview);
                    Assert.False(animation.Disposed.Task.IsCompleted);
                }
            }
            finally
            {
                animation.Release.TrySetResult();
            }

            if (!switchFile)
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                while (vm.PreviewBitmap?.PixelSize.Width != 4) await Task.Delay(5, timeout.Token);
                vm.SelectedFileNode = null;
            }
            await animation.Disposed.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Null(vm.PreviewBitmap);
            Assert.Equal(switchFile ? new[] { 0, 1 } : new[] { 0, 1, 3 }, animation.Frames.ToArray());
        }, configure: registry => registry.AddAnimationProvider(animation));
    }

    private sealed class SlowAnimation : ISkeletonAnimationProvider, ISkeletonAnimationSession
    {
        public readonly ConcurrentQueue<int> Frames = new();
        public readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Disposed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string FormatId => "test.animation";
        public string EngineFamily => "Test";
        public string DisplayName => "Synthetic animation";
        public IReadOnlyList<string> KnownExtensions => [".testanim"];
        public int DefaultWidth => 1;
        public int DefaultHeight => 1;
        public IReadOnlyList<AnimationClipInfo> Animations => [new("move", 4)];
        public IReadOnlyList<string> SkinsOrExpressions => [];
        public IReadOnlyDictionary<string, string> Metadata { get; } = new Dictionary<string, string>();

        public FormatProbeResult Probe(string virtualName, IBinarySource source, ResourceLimits limits) =>
            new(FormatId, 1, ["Synthetic animation"]);

        public ValueTask<Result<ISkeletonAnimationSession>> OpenAnimationAsync(
            string virtualName, IBinarySource source, OperationContext context) =>
            ValueTask.FromResult(Result<ISkeletonAnimationSession>.Ok(this));

        public Result<DecodedImage> RenderFrame(string? animationName, string? skinOrExpression,
            float timeSeconds, int targetWidth, int targetHeight, CancellationToken cancellationToken)
        {
            int tick = (int)timeSeconds;
            Frames.Enqueue(tick);
            if (tick == 1)
            {
                Started.TrySetResult();
                // Simulate a codec that cannot interrupt an in-flight frame.
                Release.Task.WaitAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult();
            }
            return Result<DecodedImage>.Ok(new(tick + 1, 1, new byte[(tick + 1) * 4]));
        }

        public void Dispose() => Disposed.TrySetResult();
    }
}
