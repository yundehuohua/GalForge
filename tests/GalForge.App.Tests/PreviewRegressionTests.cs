using System.Buffers.Binary;
using System.Text;
using GalForge.App.Audio;
using GalForge.App.ViewModels;
using GalForge.Application;
using NAudio.Wave;

namespace GalForge.App.Tests;

[Collection("HeadlessUi")]
public sealed class PreviewRegressionTests(HeadlessAppFixture fixture)
{
    private sealed class BufferWaveProvider(WaveFormat format, byte[] data) : IWaveProvider
    {
        private int _offset;
        public WaveFormat WaveFormat { get; } = format;

        public int Read(byte[] buffer, int offset, int count)
        {
            int remaining = Math.Min(count, data.Length - _offset);
            if (remaining <= 0) return 0;
            Buffer.BlockCopy(data, _offset, buffer, offset, remaining);
            _offset += remaining;
            return remaining;
        }

        public int Read(Span<byte> buffer)
        {
            int remaining = Math.Min(buffer.Length, data.Length - _offset);
            if (remaining <= 0) return 0;
            data.AsSpan(_offset, remaining).CopyTo(buffer);
            _offset += remaining;
            return remaining;
        }
    }

    [Fact]
    public void Unsigned8BitPcmMuteOutputsSilenceMidpoint()
    {
        var fmt = new WaveFormat(8000, 8, 1);
        byte[] samples = [0, 128, 255, 64];
        byte[] buf = new byte[samples.Length];

        var muted = new AudioPreviewService.VolumeScalingWaveProvider(
            new BufferWaveProvider(fmt, (byte[])samples.Clone()), () => 0.0f);
        Assert.Equal(WaveFormatEncoding.Pcm, muted.WaveFormat.Encoding);
        Assert.Equal(8, muted.WaveFormat.BitsPerSample);
        Assert.Equal(samples.Length, muted.Read(buf, 0, buf.Length));
        Assert.All(buf, b => Assert.Equal(128, b));

        var half = new AudioPreviewService.VolumeScalingWaveProvider(
            new BufferWaveProvider(fmt, (byte[])samples.Clone()), () => 0.5f);
        Assert.Equal(samples.Length, half.Read(buf, 0, buf.Length));
        Assert.Equal(new byte[] { 64, 128, 192, 96 }, buf);
    }

    [Fact]
    public void SignedPcmMuteStillOutputsZero()
    {
        var fmt = new WaveFormat(44100, 16, 1);
        byte[] samples = new byte[4];
        BinaryPrimitives.WriteInt16LittleEndian(samples.AsSpan(0, 2), 1234);
        BinaryPrimitives.WriteInt16LittleEndian(samples.AsSpan(2, 2), -4321);
        var muted = new AudioPreviewService.VolumeScalingWaveProvider(
            new BufferWaveProvider(fmt, samples), () => 0.0f);
        byte[] buf = new byte[samples.Length];
        Assert.Equal(samples.Length, muted.Read(buf, 0, buf.Length));
        Assert.All(buf, b => Assert.Equal(0, b));
    }

    private static GlobalSearchHit MakeHit(string fileName, int lineNumber, string snippet) => new(
        ContainerSegments: [],
        TargetEntryPath: fileName,
        EntryName: fileName,
        DisplayLocation: fileName,
        Size: 0,
        KindLabel: "文本",
        LineNumber: lineNumber,
        MatchStartIndex: 0,
        MatchLength: snippet.Length,
        MatchSnippet: snippet,
        DecoderFormatName: "UTF-8");

    [Theory]
    [InlineData("\n")]
    [InlineData("\r\n")]
    [InlineData("\r")]
    public Task TextJumpPrefersMatchInsideTargetLine(string newline)
    {
        return fixture.RunAsync(async (_, vm, _, dir) =>
        {
            const string fileName = "scene.txt";
            string line1 = "prev needle";
            string line2 = "target ............................................................. needle tail";
            string content = line1 + newline + line2 + newline + "tail" + newline;
            await File.WriteAllTextAsync(Path.Combine(dir, fileName), content, new UTF8Encoding(false));

            Assert.True(await vm.OpenPathAsync(dir), vm.StatusText);
            var selections = new List<(int Start, int Length)>();
            vm.PreviewTextSelectionRequested += (_, range) => selections.Add(range);

            await vm.NavigateToGlobalSearchHitAsync(MakeHit(fileName, 2, "needle"), "needle", useRegex: false, caseSensitive: false);
            await ViewModelHost.WaitForPreview(vm);

            Assert.Equal(InspectorState.Text, vm.InspectorState);
            Assert.Equal("2 / 2", vm.PreviewTextMatchStatus);
            Assert.Equal(1, vm.PreviewTextMatchIndex);
            var selection = Assert.Single(selections);
            int line2Start = line1.Length + newline.Length;
            Assert.Equal(line2Start + line2.IndexOf("needle", StringComparison.Ordinal), selection.Start);
            Assert.Equal("needle".Length, selection.Length);
        });
    }

    [Fact]
    public Task TextJumpWithRegexQueryUsesLiteralTokenOnTargetLine()
    {
        return fixture.RunAsync(async (_, vm, _, dir) =>
        {
            const string fileName = "regex.txt";
            string line1 = "x needle";
            string line2 = "target ...................................................... needle end";
            string content = line1 + "\r\n" + line2 + "\r\n";
            await File.WriteAllTextAsync(Path.Combine(dir, fileName), content, new UTF8Encoding(false));

            Assert.True(await vm.OpenPathAsync(dir), vm.StatusText);
            var selections = new List<(int Start, int Length)>();
            vm.PreviewTextSelectionRequested += (_, range) => selections.Add(range);

            await vm.NavigateToGlobalSearchHitAsync(MakeHit(fileName, 2, "needle"), "n[e]+dle", useRegex: true, caseSensitive: false);
            await ViewModelHost.WaitForPreview(vm);

            Assert.Equal(InspectorState.Text, vm.InspectorState);
            Assert.Equal("needle", vm.PreviewTextSearchQuery);
            var selection = Assert.Single(selections);
            int line2Start = line1.Length + 2;
            Assert.Equal(line2Start + line2.IndexOf("needle", StringComparison.Ordinal), selection.Start);
            Assert.Equal("needle".Length, selection.Length);
        });
    }

    [Fact]
    public Task TextJumpFallbackSelectsWholeTargetLineWithCrLineBreaks()
    {
        return fixture.RunAsync(async (_, vm, _, dir) =>
        {
            const string fileName = "fallback.txt";
            string line1 = "first";
            string line2 = "second target line";
            string line3 = "third";
            string content = line1 + "\r" + line2 + "\r" + line3;
            await File.WriteAllTextAsync(Path.Combine(dir, fileName), content, new UTF8Encoding(false));

            Assert.True(await vm.OpenPathAsync(dir), vm.StatusText);
            var selections = new List<(int Start, int Length)>();
            vm.PreviewTextSelectionRequested += (_, range) => selections.Add(range);

            await vm.NavigateToGlobalSearchHitAsync(MakeHit(fileName, 2, "ZZZ"), "ZZZ", useRegex: false, caseSensitive: false);
            await ViewModelHost.WaitForPreview(vm);

            Assert.Equal(InspectorState.Text, vm.InspectorState);
            Assert.Equal(0, vm.PreviewTextMatchCount);
            var selection = Assert.Single(selections);
            int line2Start = line1.Length + 1;
            Assert.Equal((line2Start, line2.Length), selection);
        });
    }

    [Fact]
    public Task TextJumpTargetLineWithoutTokenDoesNotSelectMatchesOnOtherLines()
    {
        return fixture.RunAsync(async (_, vm, _, dir) =>
        {
            const string fileName = "other-lines.txt";
            string line1 = "needle before";
            string line2 = "target line without token";
            string line3 = "needle after";
            string content = line1 + "\n" + line2 + "\n" + line3 + "\n";
            await File.WriteAllTextAsync(Path.Combine(dir, fileName), content, new UTF8Encoding(false));

            Assert.True(await vm.OpenPathAsync(dir), vm.StatusText);
            var selections = new List<(int Start, int Length)>();
            vm.PreviewTextSelectionRequested += (_, range) => selections.Add(range);

            await vm.NavigateToGlobalSearchHitAsync(MakeHit(fileName, 2, line2), "needle", useRegex: false, caseSensitive: false);
            await ViewModelHost.WaitForPreview(vm);

            Assert.Equal(InspectorState.Text, vm.InspectorState);
            Assert.Equal(2, vm.PreviewTextMatchCount);
            Assert.Equal(-1, vm.PreviewTextMatchIndex);
            var selection = Assert.Single(selections);
            int line2Start = line1.Length + 1;
            Assert.Equal((line2Start, line2.Length), selection);
        });
    }

    [Fact]
    public Task TextJumpRegexTokenOnOtherLinesDoesNotLeaveTargetLine()
    {
        return fixture.RunAsync(async (_, vm, _, dir) =>
        {
            const string fileName = "regex-other-lines.txt";
            string line1 = "needle first";
            string line2 = "target regex line";
            string line3 = "needle last";
            string content = line1 + "\r\n" + line2 + "\r\n" + line3 + "\r\n";
            await File.WriteAllTextAsync(Path.Combine(dir, fileName), content, new UTF8Encoding(false));

            Assert.True(await vm.OpenPathAsync(dir), vm.StatusText);
            var selections = new List<(int Start, int Length)>();
            vm.PreviewTextSelectionRequested += (_, range) => selections.Add(range);

            await vm.NavigateToGlobalSearchHitAsync(MakeHit(fileName, 2, "needle"), "n[e]+dle", useRegex: true, caseSensitive: false);
            await ViewModelHost.WaitForPreview(vm);

            Assert.Equal(InspectorState.Text, vm.InspectorState);
            Assert.Equal("needle", vm.PreviewTextSearchQuery);
            Assert.Equal(2, vm.PreviewTextMatchCount);
            Assert.Equal(-1, vm.PreviewTextMatchIndex);
            var selection = Assert.Single(selections);
            int line2Start = line1.Length + 2;
            Assert.Equal((line2Start, line2.Length), selection);
        });
    }

    [Fact]
    public Task TextJumpBeyondMatchLimitSelectsTokenOnTargetLine()
    {
        return fixture.RunAsync(async (_, vm, _, dir) =>
        {
            const string fileName = "many-matches.txt";
            const int repeatedLines = 10_000;
            var sb = new StringBuilder();
            for (int i = 0; i < repeatedLines; i++)
                sb.Append("needle\n");
            string targetLine = "final needle line";
            sb.Append(targetLine).Append('\n');
            string content = sb.ToString();
            await File.WriteAllTextAsync(Path.Combine(dir, fileName), content, new UTF8Encoding(false));

            Assert.True(await vm.OpenPathAsync(dir), vm.StatusText);
            var selections = new List<(int Start, int Length)>();
            vm.PreviewTextSelectionRequested += (_, range) => selections.Add(range);

            await vm.NavigateToGlobalSearchHitAsync(MakeHit(fileName, repeatedLines + 1, targetLine), "needle", useRegex: false, caseSensitive: false);
            await ViewModelHost.WaitForPreview(vm);

            Assert.Equal(InspectorState.Text, vm.InspectorState);
            Assert.Equal(10_000, vm.PreviewTextMatchCount);
            Assert.Equal(-1, vm.PreviewTextMatchIndex);
            var selection = Assert.Single(selections);
            int targetLineStart = content.Length - targetLine.Length - 1;
            Assert.Equal(targetLineStart + targetLine.IndexOf("needle", StringComparison.Ordinal), selection.Start);
            Assert.Equal("needle".Length, selection.Length);
        });
    }

    [Fact]
    public Task TextJumpPastTruncatedPreviewDoesNotSelectEarlierMatch()
    {
        return fixture.RunAsync(async (_, vm, _, dir) =>
        {
            const string fileName = "large.txt";
            var sb = new StringBuilder();
            sb.Append("needle on first line\n");
            for (int i = 2; i <= 12_000; i++)
                sb.Append("padding padding padding padding padding\n");
            string content = sb.ToString();
            Assert.True(Encoding.UTF8.GetByteCount(content) > 256 * 1024);
            await File.WriteAllTextAsync(Path.Combine(dir, fileName), content, new UTF8Encoding(false));

            Assert.True(await vm.OpenPathAsync(dir), vm.StatusText);
            var selections = new List<(int Start, int Length)>();
            vm.PreviewTextSelectionRequested += (_, range) => selections.Add(range);

            await vm.NavigateToGlobalSearchHitAsync(MakeHit(fileName, 12_000, "needle"), "needle", useRegex: false, caseSensitive: false);
            await ViewModelHost.WaitForPreview(vm);

            Assert.Equal(InspectorState.Text, vm.InspectorState);
            Assert.Equal("needle", vm.PreviewTextSearchQuery);
            Assert.Equal(1, vm.PreviewTextMatchCount);
            Assert.Empty(selections);
            Assert.Equal(-1, vm.PreviewTextMatchIndex);
        });
    }
}
