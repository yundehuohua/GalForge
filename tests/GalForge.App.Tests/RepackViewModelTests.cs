using Avalonia.Controls;
using Avalonia.VisualTree;
using GalForge.App.Dialogs;
using GalForge.Core.Archives;
using GalForge.Core.Operations;
using GalForge.Infrastructure.IO;

namespace GalForge.App.Tests;

[Collection("ViewModels")]
public sealed class RepackViewModelTests(ViewModelHost host)
{
    [Fact]
    public Task CommandCreatesArchiveAndProtectsExistingOutput() => host.Run(async (vm, dir) =>
    {
        Assert.Equal(20, vm.ArchiveWriters.Count);
        Assert.False(vm.RepackCommand.CanExecute(null));
        vm.SelectedRepackWriter = Assert.Single(vm.ArchiveWriters, w => w.FormatId == "archive.zip");
        Assert.True(vm.RepackCompress);
        vm.RepackInputDirectory = Directory.CreateDirectory(Path.Combine(dir, "input")).FullName;
        File.WriteAllText(Path.Combine(vm.RepackInputDirectory, "test.txt"), "data");
        vm.RepackOutputPath = Path.Combine(dir, "data.zip");
        Assert.True(vm.RepackCommand.CanExecute(null));
        await vm.RepackCommand.ExecuteAsync(null);
        Assert.False(vm.IsBusy);
        Assert.Equal(100, vm.ProgressValue);
        Assert.Contains("打包完成", vm.RepackMessage);
        Assert.True(File.Exists(vm.RepackOutputPath));
        await vm.RepackCommand.ExecuteAsync(null);
        Assert.Contains(vm.Diagnostics, d => d.Code == DiagnosticCode.CollisionDetected);
        Assert.Contains("打包失败", vm.RepackMessage);
        vm.RepackOverwrite = true;
        await vm.RepackCommand.ExecuteAsync(null);
        Assert.Contains("打包完成", vm.RepackMessage);
        Assert.False(vm.RepackOverwrite);
    });

    [Fact]
    public Task FormatSwitchUpdatesOptionsAndReportsInvalidVariant() => host.Run(async (vm, dir) =>
    {
        vm.RepackInputDirectory = Directory.CreateDirectory(Path.Combine(dir, "input")).FullName;
        File.WriteAllText(Path.Combine(vm.RepackInputDirectory, "test"), "data");
        vm.RepackOutputPath = Path.Combine(dir, "data.zip");
        vm.SelectedRepackWriter = Assert.Single(vm.ArchiveWriters, w => w.FormatId == "archive.artemis.pfs");
        Assert.False(vm.RepackCompress);
        Assert.True(vm.HasRepackVariant);
        Assert.EndsWith(".pfs", vm.RepackOutputPath);
        vm.RepackVariant = "unsupported";
        await vm.RepackCommand.ExecuteAsync(null);
        Assert.Contains(vm.Diagnostics, d => d.Code == DiagnosticCode.UnsupportedVariant);
        Assert.False(File.Exists(vm.RepackOutputPath));
        Assert.False(vm.IsBusy);
        vm.SelectedRepackWriter = Assert.Single(vm.ArchiveWriters, w => w.FormatId == "archive.xp3");
        Assert.Empty(vm.RepackVariant);
        Assert.False(vm.HasRepackVariant);
        Assert.True(vm.HasRepackEncryption);
        Assert.True(vm.HasMultipleRepackKeys);
    });

    [Fact]
    public Task EncryptionUiVisibilityAndSavedSchemePrefill() => host.Run(async (vm, dir) =>
    {
        string overridesPath = Path.Combine(dir, "overrides.json");
        File.WriteAllText(overridesPath, """
            [
              {
                "id": "ov-xp3-1",
                "label": "My XP3 Key",
                "engineId": "archive.xp3",
                "matchGameFolder": "MyGame",
                "parameters": {
                  "xp3_xor_key": "0x5A"
                },
                "exactFolderMatch": false
              }
            ]
            """);
        await vm.InitializeAsync();

        vm.SelectedRepackWriter = Assert.Single(vm.ArchiveWriters, w => w.FormatId == "archive.majiro.arc");
        Assert.False(vm.HasRepackEncryption);
        Assert.True(vm.HasRepackVariant);
        Assert.Contains("v2", vm.RepackVariantHint);
        Assert.Contains("v3", vm.RepackVariantHint);

        vm.SelectedRepackWriter = Assert.Single(vm.ArchiveWriters, w => w.FormatId == "archive.xp3");
        Assert.True(vm.HasRepackEncryption);
        Assert.True(vm.HasMultipleRepackKeys);
        var saved = Assert.Single(vm.RepackSchemeOptions, o => o.Override?.Id == "ov-xp3-1");
        vm.SelectedRepackScheme = saved;
        Assert.Equal("xp3_xor_key", vm.SelectedRepackKeyName);
        Assert.Equal("0x5A", vm.RepackKeyValue);

        vm.RepackInputDirectory = Directory.CreateDirectory(Path.Combine(dir, "input")).FullName;
        File.WriteAllText(Path.Combine(vm.RepackInputDirectory, "secret.txt"), "top-secret-payload");
        vm.RepackOutputPath = Path.Combine(dir, "packed.xp3");
        vm.RepackCompress = false;
        await vm.RepackCommand.ExecuteAsync(null);
        Assert.Contains("打包完成", vm.RepackMessage);
        byte[] raw = File.ReadAllBytes(vm.RepackOutputPath);
        Assert.Equal(-1, raw.AsSpan().IndexOf("top-secret-payload"u8));

        vm.SelectedRepackWriter = Assert.Single(vm.ArchiveWriters, w => w.FormatId == "archive.zip");
        Assert.True(vm.HasRepackEncryption);
        Assert.False(vm.HasMultipleRepackKeys);
        Assert.Equal("zip_password", vm.SelectedRepackKeyName);
    });

    [Fact]
    public Task CancelStopsWorkerAndRestoresCommandAvailability()
    {
        var writer = new PausedWriter();
        return host.Run(async (vm, dir) =>
        {
            vm.SelectedRepackWriter = writer;
            vm.RepackInputDirectory = Directory.CreateDirectory(Path.Combine(dir, "input")).FullName;
            File.WriteAllText(Path.Combine(vm.RepackInputDirectory, "a"), "data");
            vm.RepackOutputPath = Path.Combine(dir, "out.test");
            var operation = vm.RepackCommand.ExecuteAsync(null);
            await writer.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(vm.IsBusy);
            Assert.False(vm.RepackCommand.CanExecute(null));
            vm.CancelActiveOperationCommand.Execute(null);
            await operation.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Contains("打包已取消", vm.RepackMessage);
            Assert.False(vm.IsBusy);
            Assert.True(vm.RepackCommand.CanExecute(null));
            Assert.False(File.Exists(vm.RepackOutputPath));
            Assert.Empty(Directory.GetFiles(dir, "*.tmp"));
        }, configure: registry => registry.AddArchiveWriter(writer));
    }

    private sealed class PausedWriter() : ArchiveWriterBase("test", "Test", "Test", ".test")
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async ValueTask WriteArchiveAsync(IReadOnlyList<ArchiveWriteEntry> entries,
            Stream output, ArchiveWriteOptions options, WriteSession session)
        {
            output.WriteByte(1);
            Started.SetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, session.Token);
        }
    }
}

[Collection("HeadlessUi")]
public sealed class RepackDialogTests(HeadlessAppFixture host)
{
    [Fact]
    public Task DialogBindsRegisteredFormatsAndRunCommand() => host.RunAsync(async (window, vm, _, dir) =>
    {
        var dialog = new RepackDialog { DataContext = vm };
        var closed = dialog.ShowDialog(window);
        try
        {
            HeadlessAppFixture.Layout(dialog);
            var formats = Assert.Single(dialog.GetVisualDescendants().OfType<ComboBox>(), c => c.Name == "FormatComboBox");
            Assert.Equal(20, formats.ItemCount);
            Assert.Same(vm.SelectedRepackWriter, formats.SelectedItem);
            var run = Assert.Single(dialog.GetVisualDescendants().OfType<Button>(), b => b.Command == vm.RepackCommand);
            Assert.False(run.IsEffectivelyEnabled);
            vm.RepackInputDirectory = dir;
            vm.RepackOutputPath = Path.Combine(dir, "data.xp3");
            HeadlessAppFixture.Layout(dialog);
            Assert.True(run.IsEffectivelyEnabled);
        }
        finally { dialog.Close(); }
        await closed;
    });
}
