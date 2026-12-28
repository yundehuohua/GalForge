using System.Collections.Concurrent;
using System.Text;
using GalForge.App.Services;
using GalForge.App.ViewModels;
using GalForge.Application;
using GalForge.Core.Archives;
using GalForge.Core.IO;
using GalForge.Core.Media;
using GalForge.Core.Operations;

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
