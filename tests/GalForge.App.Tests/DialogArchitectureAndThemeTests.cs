using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Data;
using Avalonia.Styling;
using Avalonia.VisualTree;
using CommunityToolkit.Mvvm.Input;
using GalForge.App.Converters;
using GalForge.App.Dialogs;
using GalForge.App.ViewModels;

namespace GalForge.App.Tests;

[Collection("HeadlessUi")]
public sealed class DialogArchitectureAndThemeTests(HeadlessAppFixture fixture)
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task DialogsFitBothThemesAndKeepActionsVisible(bool light) =>
        fixture.RunAsync(async (owner, vm, _, _) =>
        {
            var variant = light ? ThemeVariant.Light : ThemeVariant.Dark;
            vm.HasUpdateCandidate = true;
            vm.SelectedRepackWriter = vm.ArchiveWriters.Single(w => w.FormatId == "archive.xp3");
            vm.SelectedScriptEncoder = vm.ScriptEncoders.Single(e => e.FormatId == "text.bgi");
            vm.EncodeScriptVariant = "v1";
            for (int i = 0; i < 60; i++) vm.AvailableUpdateNotes.Add($"更新说明 {i}");

            Window[] dialogs =
            [
                new ConfirmDialog("删除", new string('文', 1500), "删除", destructive: true),
                new RepackDialog { DataContext = vm.RepackDialogVm },
                new ConvertImageDialog { DataContext = vm.ConvertImageDialogVm },
                new EncodeScriptDialog { DataContext = vm.EncodeScriptDialogVm },
                new UpdateDialog { DataContext = vm }
            ];
            foreach (var dialog in dialogs)
            {
                dialog.RequestedThemeVariant = variant;
                var closed = dialog.ShowDialog(owner);
                try
                {
                    HeadlessAppFixture.Layout(dialog);
                    Assert.Equal(variant, dialog.ActualThemeVariant);
                    Assert.Equal(dialog is ConfirmDialog ? 440 : 600, dialog.Bounds.Width);
                    Assert.InRange(dialog.Bounds.Height, 100, 680);
                    var borders = dialog.GetVisualDescendants().OfType<Border>().ToArray();
                    Assert.Single(borders, b => b.Classes.Contains("dialog-header"));
                    var footer = Assert.Single(borders, b => b.Classes.Contains("dialog-footer"));
                    Assert.True(footer.Bounds.Height >= 54);
                    Assert.InRange(RightBottom(footer, dialog).Y, dialog.Bounds.Height - 1, dialog.Bounds.Height + 1);
                    if (dialog.DataContext is DialogOperationViewModel operation)
                    {
                        Assert.Equal(3, borders.Count(b => b.Classes.Contains("card")));
                        var banner = Assert.Single(borders, b => b.Classes.Contains("result-banner"));
                        Assert.False(banner.IsVisible);
                        operation.SetStatus("已完成", DialogStatusKind.Success);
                        HeadlessAppFixture.Layout(dialog);
                        Assert.True(banner.IsEffectivelyVisible);
                        Assert.Contains("success", banner.Classes);
                    }
                    switch (dialog)
                    {
                        case ConfirmDialog:
                            var confirm = dialog.FindControl<Button>("ConfirmButton")!;
                            var cancel = dialog.FindControl<Button>("CancelButton")!;
                            Assert.Contains("danger-solid", confirm.Classes);
                            Assert.False(confirm.IsDefault);
                            Assert.True(cancel.IsDefault);
                            Assert.True(cancel.IsFocused);
                            break;
                        case RepackDialog:
                            var key = dialog.FindControl<TextBox>("RepackKeyTextBox")!;
                            Assert.Equal('•', key.PasswordChar);
                            Assert.False(key.RevealPassword);
                            var reveal = Assert.Single(dialog.GetVisualDescendants().OfType<ToggleButton>(),
                                t => t.Classes.Contains("visibility"));
                            reveal.IsChecked = true;
                            Assert.True(key.RevealPassword);
                            break;
                        case ConvertImageDialog:
                            Assert.False(Assert.Single(dialog.GetVisualDescendants().OfType<Expander>()).IsExpanded);
                            break;
                        case EncodeScriptDialog:
                            Assert.Contains(dialog.GetVisualDescendants().OfType<TextBlock>(),
                                t => t.Text == "必填" && t.IsEffectivelyVisible);
                            break;
                        case UpdateDialog:
                            CheckPrimary(dialog, "DownloadUpdateButton");
                            vm.IsUpdateReadyToInstall = true;
                            vm.CanApplyUpdateInPlace = false;
                            CheckPrimary(dialog, "OpenPreparedFolderButton");
                            vm.CanApplyUpdateInPlace = true;
                            CheckPrimary(dialog, "ApplyUpdateButton");
                            break;
                    }
                }
                finally { dialog.Close(); }
                await closed;
            }
        });

    private static Point RightBottom(Control control, Window window) =>
        control.TranslatePoint(new Point(control.Bounds.Width, control.Bounds.Height), window)!.Value;

    private static void CheckPrimary(Window dialog, string name)
    {
        HeadlessAppFixture.Layout(dialog);
        var buttons = dialog.GetVisualDescendants().OfType<Button>().Where(b => b.IsEffectivelyVisible).ToArray();
        var close = Assert.Single(buttons, b => b.Content as string == "关闭");
        var primary = Assert.Single(buttons, b => b.Classes.Contains("primary"));
        Assert.Equal(name, primary.Name);
        Assert.True(RightBottom(close, dialog).X < primary.TranslatePoint(default, dialog)!.Value.X);
        Assert.Equal(dialog.Bounds.Width - 24, RightBottom(primary, dialog).X, 1);
    }

    [Fact]
    public Task StandaloneCommandsHaveIndependentBusyAndCancellationState() =>
        fixture.RunAsync(async (_, vm, _, dir) =>
        {
            var pack = vm.RepackDialogVm;
            var image = vm.ConvertImageDialogVm;
            var script = vm.EncodeScriptDialogVm;
            string source = Directory.CreateDirectory(Path.Combine(dir, "source")).FullName;
            string input = Path.Combine(source, "sample.txt");
            File.WriteAllText(input, "0000\tHello\n");
            pack.SelectedRepackWriter = pack.ArchiveWriters.Single(w => w.FormatId == "archive.zip");
            pack.RepackInputDirectory = source;
            pack.RepackOutputPath = Path.Combine(dir, "output.zip");
            image.ConvertImageInputPath = input;
            image.ConvertImageOutputPath = Path.Combine(dir, "output.tlg");
            script.SelectedScriptEncoder = script.ScriptEncoders.Single(e => e.FormatId == "text.bgi");
            script.EncodeScriptInputPath = input;
            script.EncodeScriptVariant = "auto";
            script.EncodeScriptOutputPath = Path.Combine(dir, "output.bin");
            vm.ProgressValue = 42;
            (DialogOperationViewModel Vm, IAsyncRelayCommand Command)[] operations =
            [
                (pack, pack.RepackCommand),
                (image, image.ConvertImageCommand),
                (script, script.EncodeScriptCommand)
            ];
            foreach (var (dialog, command) in operations)
            {
                bool started = false;
                bool isolated = false;
                dialog.PropertyChanged += (_, e) =>
                {
                    if (e.PropertyName != nameof(dialog.IsBusy) || !dialog.IsBusy) return;
                    started = true;
                    isolated = !vm.IsBusy && dialog.CancelCommand.CanExecute(null) &&
                        operations.All(other => (other.Vm == dialog) == other.Vm.IsBusy);
                    dialog.CancelCommand.Execute(null);
                };

                Assert.True(command.CanExecute(null));
                await command.ExecuteAsync(null);
                Assert.True(started);
                Assert.True(isolated);
                Assert.False(dialog.IsBusy);
                Assert.False(dialog.CancelCommand.CanExecute(null));
                Assert.Equal(DialogStatusKind.Warning, dialog.StatusKind);
                Assert.Contains("已取消", dialog.StatusMessage);
                Assert.False(vm.IsBusy);
                Assert.Equal(42, vm.ProgressValue);
            }
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task DialogRunButtonKeepsMainWindowIdleWithEitherDataContext(bool legacy) =>
        fixture.RunAsync(async (owner, vm, _, dir) =>
        {
            var pack = vm.RepackDialogVm;
            var changes = new List<string?>();
            vm.PropertyChanged += (_, e) => changes.Add(e.PropertyName);
            int commandChanges = 0;
            vm.RepackCommand.CanExecuteChanged += (_, _) => commandChanges++;
            pack.SelectedRepackWriter = pack.ArchiveWriters.Single(w => w.FormatId == "archive.zip");
            pack.RepackInputDirectory = Directory.CreateDirectory(Path.Combine(dir, "source")).FullName;
            File.WriteAllText(Path.Combine(pack.RepackInputDirectory, "entry.txt"), "contents");
            vm.RepackOutputPath = Path.Combine(dir, "output.zip");
            Assert.Contains(nameof(vm.RepackInputDirectory), changes);
            Assert.True(commandChanges > 0);
            var dialog = new RepackDialog { DataContext = legacy ? vm : pack };
            var closed = dialog.ShowDialog(owner);
            try
            {
                HeadlessAppFixture.Layout(dialog);
                Assert.Same(pack, dialog.DataContext);
                var button = dialog.FindControl<Button>("RunButton")!;
                var command = Assert.IsAssignableFrom<IAsyncRelayCommand>(button.Command);
                Assert.True(button.IsEffectivelyEnabled);
                await command.ExecuteAsync(button.CommandParameter);
                Assert.Equal(DialogStatusKind.Success, pack.StatusKind);
                Assert.Equal(100, pack.ProgressValue);
                Assert.Equal(pack.StatusMessage, vm.RepackMessage);
                Assert.Contains(nameof(vm.RepackMessage), changes);
                Assert.DoesNotContain(nameof(vm.IsBusy), changes);
                Assert.DoesNotContain(nameof(vm.ProgressValue), changes);
            }
            finally { dialog.Close(); }
            await closed;
        });

    [Fact]
    public void OpacityPercentRoundTripsClampsAndRejectsInvalidInputs()
    {
        var converter = GfConverters.OpacityPercent;
        object? Forward(object? value) => converter.Convert(value, typeof(decimal), null, CultureInfo.InvariantCulture);
        object? Back(object? value) => converter.ConvertBack(value, typeof(double), null, CultureInfo.InvariantCulture);
        Assert.Equal(37.5m, Forward(0.375));
        Assert.Equal(0.375, Back(Forward(0.375)));
        Assert.Equal(100m, Forward(1f));
        Assert.Equal(0.5f, Assert.IsType<float>(converter.ConvertBack(50m, typeof(float), null, CultureInfo.InvariantCulture)));
        Assert.Equal(0m, Forward(-1d));
        Assert.Equal(100m, Forward(double.MaxValue));
        Assert.Equal(0d, Back(-2m));
        Assert.Equal(1d, Back(150m));
        Assert.Same(BindingOperations.DoNothing, Forward(double.NaN));
        Assert.Same(BindingOperations.DoNothing, Forward(float.NaN));
        Assert.Same(BindingOperations.DoNothing, Forward(double.PositiveInfinity));
        Assert.Same(BindingOperations.DoNothing, Back("invalid"));
        Assert.Same(BindingOperations.DoNothing, Back(null));
    }

    [Fact]
    public async Task StudioOpacityNumericUpDownDisplaysFloatOpacityPercent()
    {
        await fixture.RunAsync((window, vm, _, _) =>
        {
            vm.SelectedTabIndex = 1;
            var layer = new StudioLayerViewModel(new GalForge.Core.Studio.SpriteLayerDefinition(
                "L1", "body", "mem://body", 0, 0, 0, true, 0.75f, GalForge.Core.Studio.SpriteBlendMode.Normal));
            vm.StudioLayers.Add(layer);
            vm.SelectedStudioLayer = layer;
            HeadlessAppFixture.Layout(window);

            var numeric = window.GetVisualDescendants().OfType<NumericUpDown>()
                .Single(n => global::Avalonia.Automation.AutomationProperties.GetName(n) == "图层不透明度百分比");
            Assert.Equal(75m, numeric.Value);
            return Task.CompletedTask;
        });
    }
}
