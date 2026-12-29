using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.VisualTree;
using GalForge.App.Audio;
using NAudio.Wave;

namespace GalForge.App.Tests;

[Collection("HeadlessUi")]
public sealed class AudioTimelineTests(HeadlessAppFixture fixture)
{
    private sealed class Device : IWavePlayer, IWavePosition
    {
        public IWaveProvider Source { get; private set; } = null!;
        public WaveFormat OutputWaveFormat => Source.WaveFormat;
        public PlaybackState PlaybackState { get; private set; }
        public float Volume { get; set; }
        public long BytesPlayed { get; set; }
        public event EventHandler<StoppedEventArgs>? PlaybackStopped;

        public void Init(IWaveProvider source) => Source = source;
        public long GetPosition() => BytesPlayed;
        public void Play() => PlaybackState = PlaybackState.Playing;
        public void Pause() => PlaybackState = PlaybackState.Paused;
        public void Stop()
        {
            PlaybackState = PlaybackState.Stopped;
            PlaybackStopped?.Invoke(this, new StoppedEventArgs());
        }
        public void Dispose() { }
    }

    private static byte[] Silence(string extension)
    {
        using var data = new MemoryStream();
        if (extension == ".ogg")
        {
            using var input = typeof(AudioTimelineTests).Assembly.GetManifestResourceStream(
                "GalForge.App.Tests.Fixtures.Silence.ogg")!;
            input.CopyTo(data);
        }
        else
        {
            using var writer = new WaveFileWriter(data, new WaveFormat(8000, 16, 1));
            writer.Write(new byte[8 * 16000], 0, 8 * 16000);
        }
        return data.ToArray();
    }

    [Theory]
    [InlineData(".ogg", ".wav")]
    [InlineData(".wav", ".ogg")]
    public void MisnamedAudioPlaysAndExportsByContent(string actual, string claimed)
    {
        byte[] bytes = Silence(actual);
        using var audio = new AudioPreviewService(() => new Device());
        audio.PlayBytes(bytes, claimed);
        Assert.True(audio.IsPlaying);
        Assert.Equal(8, audio.Duration.TotalSeconds, 2);

        using var wav = new WaveFileReader(new MemoryStream(AudioPreviewService.ConvertToWavBytes(bytes, claimed)));
        Assert.Equal(8, wav.TotalTime.TotalSeconds, 2);
    }

    [Theory]
    [InlineData(".wav")]
    [InlineData(".ogg")]
    public void SeekingMovesTheDecoderAndPreservesPause(string extension)
    {
        var devices = new List<Device>();
        using var audio = new AudioPreviewService(() =>
        {
            var device = new Device();
            devices.Add(device);
            return device;
        });
        audio.PlayBytes(Silence(extension), extension);
        Assert.Equal(8, audio.Duration.TotalSeconds, 2);
        audio.Seek(TimeSpan.FromSeconds(5));
        Assert.True(audio.IsPlaying);
        Assert.Equal(5, audio.Position.TotalSeconds, 2);
        var source = devices[^1].Source;
        var buffer = new byte[4096];
        int bytes = 0;
        while (source.Read(buffer.AsSpan()) is > 0 and var read) bytes += read;
        Assert.Equal(3, (double)bytes / source.WaveFormat.AverageBytesPerSecond, 2);

        audio.Pause();
        audio.Seek(TimeSpan.FromSeconds(2));
        Assert.True(audio.IsPaused);
        Assert.Equal(2, audio.Position.TotalSeconds, 2);
        Assert.Equal(2, devices.Count);
        audio.Seek(TimeSpan.FromSeconds(-1));
        Assert.Equal(0, audio.Position.TotalSeconds, 2);
        audio.Seek(TimeSpan.FromSeconds(20));
        Assert.Equal(8, audio.Position.TotalSeconds, 2);
        audio.Seek(TimeSpan.FromSeconds(2));
        audio.Resume();
        Assert.True(audio.IsPlaying);
        Assert.Equal(3, devices.Count);
        Assert.True(devices[^1].Source.Read(buffer.AsSpan()) > 0);
        audio.Stop();
        Assert.Equal(TimeSpan.Zero, audio.Position);
        Assert.Equal(TimeSpan.Zero, audio.Duration);
    }

    [Fact]
    public Task SliderTracksTheDeviceAndCommitsOneSeekPerDrag()
    {
        var devices = new List<Device>();
        var audio = new AudioPreviewService(() =>
        {
            var device = new Device();
            devices.Add(device);
            return device;
        });
        return fixture.RunAsync(async (window, vm, _, dir) =>
        {
            string file = Path.Combine(dir, "preview.ogg");
            await File.WriteAllBytesAsync(file, Silence(".ogg"));
            Assert.True(await vm.OpenPathAsync(file), vm.StatusText);
            await ViewModelHost.WaitForPreview(vm);
            vm.ToggleAudioPlaybackCommand.Execute(null);
            HeadlessAppFixture.Layout(window);
            var slider = window.FindControl<Slider>("AudioSeekSlider")!;
            Assert.True(slider.IsEffectivelyVisible);
            Assert.True(slider.IsEnabled, vm.AudioStatus);
            Assert.Equal("00:08", vm.AudioDurationLabel);
            var device = Assert.Single(devices);
            device.BytesPlayed = device.OutputWaveFormat.AverageBytesPerSecond;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            while (slider.Value < 1) await Task.Delay(20, timeout.Token);
            Assert.Equal("00:01", vm.AudioPositionLabel);
            HeadlessAppFixture.Layout(window);
            var thumb = slider.GetVisualDescendants().OfType<Thumb>().Single();
            var start = HeadlessAppFixture.Center(thumb, window);
            var end = start + new Vector(slider.Bounds.Width * 0.45, 0);
            window.MouseMove(start);
            window.MouseDown(start, MouseButton.Left);
            window.MouseMove(end, RawInputModifiers.LeftMouseButton);
            await Task.Delay(250, timeout.Token);
            Assert.InRange(vm.AudioPositionSeconds, 4, 6);
            Assert.Single(devices);
            window.MouseUp(end, MouseButton.Left);
            HeadlessAppFixture.Layout(window);
            Assert.Equal(2, devices.Count);
            Assert.InRange(audio.Position.TotalSeconds, 4, 6);
            Assert.True(vm.IsAudioPlaying);

            slider.Focus();
            HeadlessAppFixture.PressKey(window, PhysicalKey.Space);
            Assert.True(vm.IsAudioPaused);
            var target = slider.TranslatePoint(new Point(slider.Bounds.Width * 0.25, slider.Bounds.Height / 2), window)!.Value;
            window.MouseMove(target);
            window.MouseDown(target, MouseButton.Left);
            window.MouseUp(target, MouseButton.Left);
            HeadlessAppFixture.Layout(window);
            Assert.True(vm.IsAudioPaused);
            Assert.InRange(audio.Position.TotalSeconds, 1.5, 2.5);
            Assert.Equal(2, devices.Count);

            var position = vm.AudioPositionSeconds;
            HeadlessAppFixture.PressKey(window, PhysicalKey.ArrowRight);
            Assert.Equal(position + 1, vm.AudioPositionSeconds, 2);
            Assert.True(vm.IsAudioPaused);

            vm.ToggleAudioPlaybackCommand.Execute(null);
            devices[^1].Stop();
            while (vm.IsAudioPlaying) await Task.Delay(20, timeout.Token);
            Assert.Equal("00:08", vm.AudioPositionLabel);
            Assert.False(vm.CanSeekAudio);
            vm.PlayAudioPreviewCommand.Execute(null);
            Assert.Equal(0, vm.AudioPositionSeconds);
            vm.StopAudioPreviewCommand.Execute(null);
            Assert.Equal("00:00", vm.AudioPositionLabel);
            vm.PlayAudioPreviewCommand.Execute(null);
            vm.BeginAudioScrub();
            vm.AudioPositionSeconds = 6;
            vm.SelectedFileNode = null;
            vm.EndAudioScrub();
            Assert.Equal("--:--", vm.AudioDurationLabel);
            Assert.False(vm.CanSeekAudio);
            Assert.Equal(0, vm.AudioPositionSeconds);
            Assert.False(audio.IsPlaying);
        }, audio: audio);
    }
}
