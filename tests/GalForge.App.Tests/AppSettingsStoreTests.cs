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

            // Legacy v1.1.0 settings without update keys default cleanly.
            await File.WriteAllTextAsync(file, """{"vgmstreamEnabled":false,"vgmstreamPath":"","vgmstreamArgs":"-o {output_file} {input}","isDarkTheme":false,"isRailExpanded":true}""");
            var legacy = store.Load();
            Assert.True(legacy.AutoCheckUpdates);
            Assert.Equal("", legacy.SkippedUpdateVersion);
            Assert.False(legacy.IsDarkTheme);
            Assert.True(legacy.IsRailExpanded);

            // Null skippedUpdateVersion coalesces to empty string.
            await File.WriteAllTextAsync(file, """{"vgmstreamPath":"","vgmstreamArgs":"-o {output_file} {input}","skippedUpdateVersion":null,"autoCheckUpdates":false}""");
            var coalesced = store.Load();
            Assert.False(coalesced.AutoCheckUpdates);
            Assert.Equal("", coalesced.SkippedUpdateVersion);

            var withUpdate = new AppSettings(false, "", "-o {output_file} {input}", true, false, false, "v1.2.0");
            await store.SaveAsync(withUpdate);
            var reloaded = await new AppSettingsStore(file).LoadAsync();
            Assert.False(reloaded.AutoCheckUpdates);
            Assert.Equal("v1.2.0", reloaded.SkippedUpdateVersion);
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
