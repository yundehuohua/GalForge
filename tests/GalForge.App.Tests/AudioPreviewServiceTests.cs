using GalForge.Core.Catalog;
using GalForge.Core.Operations;
using GalForge.App.Audio;
using NAudio.Wave;

namespace GalForge.App.Tests;

[Collection("ViewModels")]
public sealed class AudioPreviewServiceTests(ViewModelHost host)
{
    private sealed class FakeTool : IExternalToolRunner
    {
        public int Calls { get; private set; }
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async ValueTask<Result<ExternalToolExecutionResult>> RunAsync(ExternalToolConfig config,
            string inputPath, string outputDirectory, OperationContext context)
        {
            Calls++;
            Assert.True(context.CancellationToken.CanBeCanceled);
            Assert.True(config.Enabled);
            Directory.CreateDirectory(outputDirectory);
            string file = Path.Combine(outputDirectory, "converted.wav");
            if (Calls == 2)
            {
                Started.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, context.CancellationToken);
            }
            await File.WriteAllBytesAsync(file, [1, 2, 3, 4], context.CancellationToken);
            return Result<ExternalToolExecutionResult>.Ok(new(0, "", "", [file]));
        }
    }

    [Fact]
    public Task ToolIsOptInCancellableAndNeverReplacesOriginalExport()
    {
        var tool = new FakeTool();
        return host.Run(async (vm, dir) =>
        {
            string file = Path.Combine(dir, "sound.wav");
            await File.WriteAllBytesAsync(file, SilentWave());
            Assert.True(await vm.OpenPathAsync(file));
            await ViewModelHost.WaitForPreview(vm);
            Assert.True(vm.HasAudioPreview);
            vm.SelectedTabIndex = 3; // no device playback in tests
            vm.VgmstreamPath = Path.Combine(dir, "dummy.exe");
            await File.WriteAllBytesAsync(vm.VgmstreamPath, []);
            await vm.ConvertSelectedAudioWithToolCommand.ExecuteAsync(null);
            Assert.Equal(0, tool.Calls);
            vm.VgmstreamEnabled = true;
            Assert.True(vm.CanConvertSelectedAudio);
            await vm.ConvertSelectedAudioWithToolCommand.ExecuteAsync(null);
            Assert.Equal(1, tool.Calls);
            string raw = Path.Combine(dir, "original.wav"), converted = Path.Combine(dir, "converted.wav");
            await vm.ExportCurrentAudioAsync(raw, false);
            await vm.ExportCurrentAudioAsync(converted, true);
            Assert.Equal(SilentWave(), await File.ReadAllBytesAsync(raw));
            Assert.Equal(new byte[] { 1, 2, 3, 4 }, await File.ReadAllBytesAsync(converted));
            var pending = vm.ConvertSelectedAudioWithToolCommand.ExecuteAsync(null);
            await tool.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(await vm.OpenPathAsync(dir));
            Assert.False(pending.IsCompleted);
            vm.CancelActiveOperationCommand.Execute(null);
            await pending.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(vm.IsBusy);
        }, tool);
    }

    [Fact]
    public void PauseResumeAndFailureUseTheCurrentPlaybackOnly()
    {
        var player = new TestPlayer();
        using var audio = new AudioPreviewService(() => player);
        var errors = new List<Exception>();
        audio.PlaybackFailed += (_, ex) => errors.Add(ex);
        var context = Start(audio);
        audio.Pause();
        audio.Pause();
        Assert.True(audio.IsPaused);
        Assert.False(audio.IsPlaying);
        audio.Resume();
        Assert.True(audio.IsPlaying);
        Assert.False(audio.IsPaused);
        var failure = new IOException("device unavailable");
        player.End(failure);
        player.End(failure);
        context.Drain();
        Assert.Same(failure, Assert.Single(errors));
        Assert.False(audio.IsPlaying);
        Assert.False(audio.IsPaused);
        Assert.True(player.Disposed);
    }

    [Fact]
    public void OnlyNaturalCompletionIsReportedOnce()
    {
        var player = new TestPlayer();
        using var audio = new AudioPreviewService(() => player);
        int count = 0;
        audio.PlaybackEnded += (_, _) => count++;
        var context = Start(audio);
        Assert.True(audio.IsPlaying);
        player.End();
        player.End();
        context.Drain();
        Assert.Equal(1, count);
        Assert.False(audio.IsPlaying);
        Assert.True(player.Disposed);
    }

    [Theory]
    [InlineData("stop")]
    [InlineData("dispose")]
    [InlineData("replace")]
    [InlineData("error")]
    public void OldOrFailedPlaybackCannotReportNaturalCompletion(string reason)
    {
        var players = new Queue<TestPlayer>([new(), new()]);
        var original = players.Peek();
        using var audio = new AudioPreviewService(players.Dequeue);
        int count = 0;
        audio.PlaybackEnded += (_, _) => count++;
        var context = Start(audio);
        original.End(reason == "error" ? new IOException() : null);
        switch (reason)
        {
            case "stop": audio.Stop(); break;
            case "dispose": audio.Dispose(); break;
            case "replace": Start(audio); break;
        }
        context.Drain();
        Assert.Equal(0, count);
        Assert.True(original.Disposed);
        Assert.Equal(reason == "replace", audio.IsPlaying);
    }

    [Fact]
    public async Task BackgroundPlaybackCompletesWithoutUiContext()
    {
        var player = new TestPlayer();
        using var audio = new AudioPreviewService(() => player);
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        audio.PlaybackEnded += (_, _) => finished.TrySetResult();
        await Task.Run(() =>
        {
            audio.PlayBytes(SilentWave(), ".wav");
            player.End();
        });
        await finished.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(audio.IsPlaying);
        Assert.True(player.Disposed);
    }

    [Fact]
    public void MalformedWavAndDisposalDoNotSignalEnd()
    {
        using var audio = new AudioPreviewService(() => throw new InvalidOperationException());
        int count = 0;
        audio.PlaybackEnded += (_, _) => count++;
        Assert.Throws<EndOfStreamException>(() => audio.PlayBytes([], ".wav"));
        audio.Dispose();
        Assert.Throws<ObjectDisposedException>(() => audio.PlayBytes([], ".wav"));
        Assert.Equal(0, count);
    }

    private static byte[] SilentWave()
    {
        using var wave = new MemoryStream();
        using (var writer = new WaveFileWriter(wave, new WaveFormat(8000, 16, 1)))
            writer.WriteSample(0);
        return wave.ToArray();
    }

    // Emulate a UI loop so a playback callback can be pending while the user switches files.
    private static QueuedContext Start(AudioPreviewService audio)
    {
        var prior = SynchronizationContext.Current;
        var context = new QueuedContext();
        SynchronizationContext.SetSynchronizationContext(context);
        try { audio.PlayBytes(SilentWave(), ".wav"); }
        finally { SynchronizationContext.SetSynchronizationContext(prior); }
        return context;
    }

    private sealed class QueuedContext : SynchronizationContext
    {
        private readonly Queue<Action> _posted = new();
        public override void Post(SendOrPostCallback d, object? state) => _posted.Enqueue(() => d(state));
        public void Drain()
        {
            while (_posted.TryDequeue(out var callback)) callback();
        }
    }

    private sealed class TestPlayer : IWavePlayer
    {
        public bool Disposed { get; private set; }
        public PlaybackState PlaybackState { get; private set; }
        public WaveFormat OutputWaveFormat { get; private set; } = new();
        public float Volume { get; set; }
        public event EventHandler<StoppedEventArgs>? PlaybackStopped;

        public void Init(IWaveProvider waveProvider) => OutputWaveFormat = waveProvider.WaveFormat;
        public void Play() => PlaybackState = PlaybackState.Playing;
        public void Pause() => PlaybackState = PlaybackState.Paused;
        public void Stop() => End();
        public void Dispose() => Disposed = true;
        public void End(Exception? error = null)
        {
            PlaybackState = PlaybackState.Stopped;
            PlaybackStopped?.Invoke(this, new StoppedEventArgs(error));
        }
    }
}
