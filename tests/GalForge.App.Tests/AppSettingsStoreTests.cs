using GalForge.App.Services;

namespace GalForge.App.Tests;

[Collection("ViewModels")]
public sealed class AppSettingsStoreTests(ViewModelHost host)
{
    [Fact]
    public async Task AtomicRoundTripCorruptionAndCancellation()
    {
        var dir = Directory.CreateTempSubdirectory("GalForge-Settings-");
        try
        {
            var file = Path.Combine(dir.FullName, "settings.json");
            var store = new AppSettingsStore(file);
            Assert.Equal(new AppSettings(), await store.LoadAsync());
            var settings = new AppSettings(true, @"X:\tools\example.exe", "{input} -o {output_file}", false, true);
            await store.SaveAsync(settings);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => store.SaveAsync(new(), new(true)));
            Assert.Equal(settings, await new AppSettingsStore(file).LoadAsync());
            Assert.Empty(dir.GetFiles("*.tmp"));
            await File.WriteAllTextAsync(file, "{");
            Assert.Equal(new AppSettings(), store.Load());
            await File.WriteAllTextAsync(file, """{"vgmstreamPath":null,"vgmstreamEnabled":true}""");
            Assert.False(store.Load().VgmstreamEnabled);
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public Task ValidationOnlyInspectsPathAndTemplate() => host.Run(async (vm, dir) =>
    {
        vm.VgmstreamEnabled = true;
        vm.VgmstreamPath = Path.Combine(dir, "not-a-real-tool.exe");
        await vm.ValidateVgmstreamCommand.ExecuteAsync(null);
        Assert.False(vm.VgmstreamValidationOk);
        await File.WriteAllTextAsync(vm.VgmstreamPath, "deliberately invalid executable");
        await vm.ValidateVgmstreamCommand.ExecuteAsync(null);
        Assert.True(vm.VgmstreamValidationOk);
        vm.VgmstreamArgs = "{input} {output_file} {unrecognized}";
        Assert.Null(vm.VgmstreamValidationOk);
        await vm.ValidateVgmstreamCommand.ExecuteAsync(null);
        Assert.False(vm.VgmstreamValidationOk);
        Assert.False(vm.CanConvertSelectedAudio);
    });
}
