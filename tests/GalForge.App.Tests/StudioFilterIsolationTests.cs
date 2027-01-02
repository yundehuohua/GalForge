using GalForge.App.ViewModels;
using SkiaSharp;

namespace GalForge.App.Tests;

[Collection("ViewModels")]
public sealed class StudioFilterIsolationTests(ViewModelHost host)
{
    [Fact]
    public Task LoadingAnotherCharacterResetsStaleBatchSubsetFilter() => host.Run(async (vm, dir) =>
    {
        string input = Directory.CreateDirectory(Path.Combine(dir, "in")).FullName;
        string output = Directory.CreateDirectory(Path.Combine(dir, "out")).FullName;
        await WriteCharacterAsync(input, "a", SKColors.Blue, SKColors.Green, SKColors.Red, SKColors.Yellow, "u1", "u2", "f1", "f2");
        await WriteCharacterAsync(input, "b", SKColors.White, SKColors.Green, SKColors.Red, SKColors.Yellow, "u3", "u4", "f3", "f4");

        Assert.True(await vm.OpenPathAsync(input));
        vm.UpdateSelectedFileNodes([vm.VisibleEntries.Single(n => n.Name == "a.txt")]);
        await vm.SendSelectedToStudioAsync();
        Assert.True(vm.HasStudioVariantAxes);
        Assert.Equal(["dress", "face"], vm.StudioVariantAxes.Select(a => a.Id));

        var dressAxis = vm.StudioVariantAxes.Single(a => a.Id == "dress");
        dressAxis.SelectOnlyCurrentForBatchCommand.Execute(null);
        var faceAxis = vm.StudioVariantAxes.Single(a => a.Id == "face");
        faceAxis.FilteredBatchChoices.Single(c => c.Key == "f1").IsIncludedInBatch = false;
        Assert.True(vm.HasActiveBatchSubsetFilter);
        Assert.Contains("合成所选 (1)", vm.StudioBatchButtonText);

        // Replacing the project with another character must not inherit the old subset keys.
        vm.InteractionService = new TestConfirmation(true);
        vm.UpdateSelectedFileNodes([vm.VisibleEntries.Single(n => n.Name == "b.txt")]);
        await vm.SendSelectedToStudioAsync();
        Assert.Equal(["dress", "face"], vm.StudioVariantAxes.Select(a => a.Id));
        Assert.False(vm.HasActiveBatchSubsetFilter);
        Assert.All(vm.StudioVariantAxes, axis => Assert.All(axis.FilteredBatchChoices, c => Assert.True(c.IsIncludedInBatch)));
        Assert.Equal("合成全部 (4)", vm.StudioBatchButtonText);

        vm.BatchTemplate = "{dress}_{face}.png";
        await vm.BatchExportStudioAsync(output, webp: false);
        Assert.Equal(4, Directory.GetFiles(output, "*.png").Length);
    });

    private static async Task WriteCharacterAsync(string dir, string stem, SKColor c0, SKColor c1, SKColor c2, SKColor c3,
        string dressA, string dressB, string faceA, string faceB)
    {
        var names = new[] { "bodyA", "bodyB", "face1", "face2" };
        var colors = new[] { c0, c1, c2, c3 };
        for (int i = 0; i < names.Length; i++)
        {
            using var bitmap = new SKBitmap(4 + i, 4);
            bitmap.Erase(colors[i]);
            using var png = bitmap.Encode(SKEncodedImageFormat.Png, 100);
            await File.WriteAllBytesAsync(Path.Combine(dir, $"{stem}_{i}.png"), png.ToArray());
        }
        await File.WriteAllTextAsync(Path.Combine(dir, stem + ".txt"),
            "layer_type\tname\tleft\ttop\twidth\theight\tlayer_id\tvisible\n" +
            $"0\t{names[0]}\t0\t0\t4\t4\t0\t1\n" +
            $"0\t{names[1]}\t0\t0\t5\t4\t1\t0\n" +
            $"0\t{names[2]}\t0\t0\t6\t4\t2\t1\n" +
            $"0\t{names[3]}\t0\t0\t7\t4\t3\t0\n");
        await File.WriteAllTextAsync(Path.Combine(dir, stem + "_info.txt"),
            $"dress\t{dressA}\tdiff\tp1\t{names[0]}\n" +
            $"dress\t{dressB}\tdiff\tp1\t{names[1]}\n" +
            $"face\t{faceA}\tbase\t{names[2]}\n" +
            $"face\t{faceB}\tbase\t{names[3]}\n");
    }
}
