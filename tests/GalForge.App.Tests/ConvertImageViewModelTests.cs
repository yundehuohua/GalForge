using Avalonia.Controls;
using Avalonia.VisualTree;
using GalForge.App.Dialogs;
using GalForge.Core.Media;
using GalForge.Core.Operations;
using SkiaSharp;

namespace GalForge.App.Tests;

[Collection("ViewModels")]
public sealed class ConvertImageViewModelTests(ViewModelHost host)
{
    private static byte[] CreatePng(int width, int height, SKColor color)
    {
        using var bmp = new SKBitmap(new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Unpremul));
        bmp.Erase(color);
        using var data = bmp.PeekPixels().Encode(SKEncodedImageFormat.Png, 100);
        return data!.ToArray();
    }

    [Fact]
    public Task ChangingOutputKindDoesNotReuseTheWrongPathOrOverwriteConsent() => host.Run((vm, dir) =>
    {
        vm.SelectedImageEncoder = vm.ImageEncoders.Single(e => e.FormatId == "image.advhd.pna");
        vm.ConvertImageInputPath = dir;
        vm.ConvertImageOutputPath = Path.Combine(dir, "batch");
        vm.ConvertImageOverwrite = true;

        vm.ConvertImageMultiFrame = true;
        Assert.True(vm.ConvertImageOutputIsFile);
        Assert.Empty(vm.ConvertImageOutputPath);
        Assert.False(vm.ConvertImageOverwrite);
        vm.ConvertImageOutputPath = Path.Combine(dir, "combined.pna");
        vm.ConvertImageOverwrite = true;

        vm.ConvertImageMultiFrame = false;
        Assert.Equal(Path.Combine(dir, "batch"), vm.ConvertImageOutputPath);
        Assert.False(vm.ConvertImageOverwrite);
        vm.ConvertImageIsDirectoryMode = false;
        Assert.Equal(Path.Combine(dir, "combined.pna"), vm.ConvertImageOutputPath);
        Assert.False(vm.ConvertImageOverwrite);
        return Task.CompletedTask;
    });

    [Fact]
    public Task CommandConvertsPngAndProtectsExistingOutput() => host.Run(async (vm, dir) =>
    {
        Assert.Equal(6, vm.ImageEncoders.Count);
        Assert.False(vm.ConvertImageCommand.CanExecute(null));
        vm.SelectedImageEncoder = Assert.Single(vm.ImageEncoders, e => e.FormatId == "image.tlg");
        Assert.True(vm.ConvertImageCompress);
        Assert.True(vm.HasConvertImageVariant);

        string input = Path.Combine(dir, "sample.png");
        File.WriteAllBytes(input, CreatePng(8, 6, new SKColor(12, 34, 56, 200)));
        vm.ConvertImageInputPath = input;
        vm.ConvertImageOutputPath = Path.Combine(dir, "sample.tlg");
        vm.ConvertImageOffsetX = "-4";
        vm.ConvertImageOffsetY = "7";
        Assert.True(vm.ConvertImageCommand.CanExecute(null));

        await vm.ConvertImageCommand.ExecuteAsync(null);
        Assert.False(vm.IsBusy);
        Assert.Equal(100, vm.ProgressValue);
        Assert.Contains("转换完成", vm.ConvertImageMessage);
        Assert.True(File.Exists(vm.ConvertImageOutputPath));

        await vm.ConvertImageCommand.ExecuteAsync(null);
        Assert.Contains(vm.Diagnostics, d => d.Code == DiagnosticCode.CollisionDetected);
        Assert.Contains("转换失败", vm.ConvertImageMessage);

        vm.ConvertImageOverwrite = true;
        await vm.ConvertImageCommand.ExecuteAsync(null);
        Assert.Contains("转换完成", vm.ConvertImageMessage);
        Assert.False(vm.ConvertImageOverwrite);
    });

    [Fact]
    public Task FormatSwitchUpdatesOptionsAndReportsInvalidVariantOrOffset() => host.Run(async (vm, dir) =>
    {
        string input = Path.Combine(dir, "a.png");
        File.WriteAllBytes(input, CreatePng(4, 4, SKColors.Red));
        vm.ConvertImageInputPath = input;
        vm.ConvertImageOutputPath = Path.Combine(dir, "a.tlg");

        vm.SelectedImageEncoder = Assert.Single(vm.ImageEncoders, e => e.FormatId == "image.advhd.pna");
        Assert.False(vm.ConvertImageCompress);
        Assert.False(vm.HasConvertImageVariant);
        Assert.EndsWith(".pna", vm.ConvertImageOutputPath);

        vm.SelectedImageEncoder = Assert.Single(vm.ImageEncoders, e => e.FormatId == "image.catsystem2.hg3");
        Assert.True(vm.ConvertImageCompress);
        Assert.True(vm.HasConvertImageVariant);
        Assert.EndsWith(".hg3", vm.ConvertImageOutputPath);

        vm.ConvertImageOffsetX = "abc";
        await vm.ConvertImageCommand.ExecuteAsync(null);
        Assert.Contains("整数", vm.ConvertImageMessage);
        Assert.False(File.Exists(vm.ConvertImageOutputPath));

        vm.ConvertImageOffsetX = string.Empty;
        vm.ConvertImageVariant = "unsupported";
        await vm.ConvertImageCommand.ExecuteAsync(null);
        Assert.Contains(vm.Diagnostics, d => d.Code == DiagnosticCode.UnsupportedVariant);
        Assert.False(File.Exists(vm.ConvertImageOutputPath));
        Assert.False(vm.IsBusy);
    });

    [Fact]
    public Task DirectoryBatchAndMultiFrameConvertViaViewModel() => host.Run(async (vm, dir) =>
    {
        string inputDir = Directory.CreateDirectory(Path.Combine(dir, "frames")).FullName;
        File.WriteAllBytes(Path.Combine(inputDir, "01.png"), CreatePng(4, 4, SKColors.Blue));
        File.WriteAllBytes(Path.Combine(inputDir, "02.png"), CreatePng(4, 4, SKColors.Green));

        vm.ConvertImageInputPath = inputDir;
        Assert.True(vm.ConvertImageIsDirectoryMode);

        string outDir = Path.Combine(dir, "batch");
        vm.SelectedImageEncoder = Assert.Single(vm.ImageEncoders, e => e.FormatId == "image.tlg");
        vm.ConvertImageOutputPath = outDir;
        await vm.ConvertImageCommand.ExecuteAsync(null);
        Assert.Contains("批量转换完成", vm.ConvertImageMessage);
        Assert.True(File.Exists(Path.Combine(outDir, "01.tlg")));
        Assert.True(File.Exists(Path.Combine(outDir, "02.tlg")));

        vm.SelectedImageEncoder = Assert.Single(vm.ImageEncoders, e => e.FormatId == "image.advhd.pna");
        Assert.True(vm.CanConvertImageMultiFrame);
        vm.ConvertImageMultiFrame = true;
        string merged = Path.Combine(dir, "merged.pna");
        vm.ConvertImageOutputPath = merged;
        await vm.ConvertImageCommand.ExecuteAsync(null);
        Assert.Contains("转换完成", vm.ConvertImageMessage);
        Assert.Contains("2 帧", vm.ConvertImageMessage);
        Assert.True(File.Exists(merged));
    });

    [Fact]
    public Task CancelStopsWorkerAndRestoresCommandAvailability()
    {
        var encoder = new PausedEncoder();
        return host.Run(async (vm, dir) =>
        {
            vm.SelectedImageEncoder = encoder;
            string input = Path.Combine(dir, "a.png");
            File.WriteAllBytes(input, CreatePng(2, 2, SKColors.White));
            vm.ConvertImageInputPath = input;
            vm.ConvertImageOutputPath = Path.Combine(dir, "out.testimg");

            var operation = vm.ConvertImageCommand.ExecuteAsync(null);
            await encoder.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(vm.IsBusy);
            Assert.False(vm.ConvertImageCommand.CanExecute(null));
            vm.CancelActiveOperationCommand.Execute(null);
            await operation.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Contains("图像转换已取消", vm.ConvertImageMessage);
            Assert.False(vm.IsBusy);
            Assert.True(vm.ConvertImageCommand.CanExecute(null));
            Assert.False(File.Exists(vm.ConvertImageOutputPath));
            Assert.Empty(Directory.GetFiles(dir, "*.tmp"));
        }, configure: registry => registry.AddImageEncoder(encoder));
    }

    private sealed class PausedEncoder : IImageEncoder
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string FormatId => "test.image";
        public string DisplayName => "Test Image";
        public string EngineFamily => "Test";
        public string DefaultExtension => ".testimg";
        public IReadOnlyList<string> SupportedExtensions { get; } = [".testimg"];
        public bool SupportsCompression => false;
        public bool SupportsMultiFrame => false;
        public IReadOnlyList<string> SupportedVariants { get; } = [];

        public async ValueTask<Result<byte[]>> EncodeAsync(
            IReadOnlyList<DecodedImage> frames,
            ImageEncodeOptions options,
            OperationContext context)
        {
            Started.SetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, context.CancellationToken);
            return Result<byte[]>.Ok([]);
        }
    }
}

[Collection("HeadlessUi")]
public sealed class ConvertImageDialogTests(HeadlessAppFixture host)
{
    [Fact]
    public Task DialogBindsEncodersAndMainWindowShowsButtonNextToRepack() => host.RunAsync(async (window, vm, _, dir) =>
    {
        var toolbox = window.FindControl<DropDownButton>("ToolboxButton")!;
        var menu = Assert.IsType<MenuFlyout>(toolbox.Flyout);
        var headers = menu.Items.OfType<MenuItem>().Select(m => m.Header?.ToString()).ToArray();
        int repackIndex = Array.IndexOf(headers, "打包封包…");
        int convertIndex = Array.IndexOf(headers, "转为游戏图像…");
        Assert.True(repackIndex >= 0);
        Assert.Equal(repackIndex + 1, convertIndex);

        var dialog = new ConvertImageDialog { DataContext = vm };
        var closed = dialog.ShowDialog(window);
        try
        {
            HeadlessAppFixture.Layout(dialog);
            var formats = Assert.Single(dialog.GetVisualDescendants().OfType<ComboBox>());
            Assert.Equal(6, formats.ItemCount);
            Assert.Same(vm.SelectedImageEncoder, formats.SelectedItem);
            var run = Assert.Single(dialog.GetVisualDescendants().OfType<Button>(), b => b.Command == vm.ConvertImageCommand);
            Assert.False(run.IsEffectivelyEnabled);

            vm.ConvertImageInputPath = Path.Combine(dir, "in.png");
            vm.ConvertImageOutputPath = Path.Combine(dir, "out.tlg");
            HeadlessAppFixture.Layout(dialog);
            Assert.True(run.IsEffectivelyEnabled);
        }
        finally { dialog.Close(); }
        await closed;
    });
}
