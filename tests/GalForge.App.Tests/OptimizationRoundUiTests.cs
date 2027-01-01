using Avalonia;
using Avalonia.Controls;
using Avalonia.VisualTree;
using GalForge.App.Services;
using GalForge.App.ViewModels;
using GalForge.Core.Catalog;
using GalForge.Engines.Classic;
using GalForge.Infrastructure.Catalog;
using Microsoft.Extensions.DependencyInjection;

namespace GalForge.App.Tests;

[Collection("HeadlessUi")]
public sealed class OptimizationRoundUiTests(HeadlessAppFixture fixture)
{
    private sealed class FixedConfirmService(bool answer) : IUserInteractionService
    {
        public List<(string Title, string Message)> Calls { get; } = [];

        public Task<bool> ConfirmAsync(string title, string message, string confirmText, CancellationToken cancellationToken = default)
        {
            Calls.Add((title, message));
            return Task.FromResult(answer);
        }
    }

    [Fact]
    public Task Narrow960TopCommandBarKeepsButtonsVisibleWithLongPathAndUpdateBadge() =>
        fixture.RunAsync((window, vm, _, _) =>
        {
            vm.HasOpenedRoot = true;
            vm.OpenedRootPath = @"C:\Games\Very\Long\Nested\Directory\Structure\VisualNovelCollection\SampleTitle";
            vm.RootLabel = "VeryLongVisualNovelCollectionFolderNameSampleTitleEdition2027";
            vm.AvailableUpdateVersionText = "v9.9.9";
            vm.HasUpdateCandidate = true;
            HeadlessAppFixture.Layout(window);

            Assert.True(vm.ShowTopBarUpdateBadge);
            var updateBadge = window.FindControl<Button>("UpdateBadgeButton")!;
            var userData = window.FindControl<Button>("UserDataButton")!;
            var bar = window.GetVisualDescendants().OfType<Border>().First(b => b.Classes.Contains("command-bar"));

            Assert.True(updateBadge.IsEffectivelyVisible);
            Assert.True(userData.IsEffectivelyVisible);
            Assert.True(bar.Bounds.Width <= 960.5, $"Command bar exceeded window width: {bar.Bounds.Width}");

            var toolbox = window.FindControl<DropDownButton>("ToolboxButton")!;
            Assert.True(toolbox.IsEffectivelyVisible);
            Assert.True(toolbox.Bounds.Width > 0 && toolbox.Bounds.Height > 0);
            var menu = Assert.IsType<MenuFlyout>(toolbox.Flyout);
            var headers = menu.Items.OfType<MenuItem>().Select(m => m.Header?.ToString()).ToArray();
            Assert.Contains("打包封包…", headers);
            Assert.Contains("转为游戏图像…", headers);
            Assert.Contains("脚本回写…", headers);

            foreach (var btn in new Control[] { toolbox, updateBadge, userData })
            {
                var rightEdge = btn.TranslatePoint(new Avalonia.Point(btn.Bounds.Width, 0), window)!.Value.X;
                Assert.True(rightEdge <= window.Bounds.Width + 1.0,
                    $"Button '{btn.Name ?? "ToolboxButton"}' clipped past right edge: {rightEdge} > {window.Bounds.Width}");
            }
            return Task.CompletedTask;
        }, width: 960, height: 620);

    [Fact]
    public Task EncodeScriptSwitchesFormatsValidatesKindsAndInfersBgiJsonExtension() =>
        fixture.RunAsync((window, vm, _, dir) =>
        {
            Assert.Equal(5, vm.ScriptEncoders.Count);

            var siglus = vm.ScriptEncoders.Single(e => e.FormatId == "text.siglus.ss");
            var catScene = vm.ScriptEncoders.Single(e => e.FormatId == "text.catsystem2.cst");
            var escude = vm.ScriptEncoders.Single(e => e.FormatId == "text.escude.mess");
            var bgi = vm.ScriptEncoders.Single(e => e.FormatId == "text.bgi");
            var nexas = vm.ScriptEncoders.Single(e => e.FormatId == "text.nexas.bin");

            string txtFile = Path.Combine(dir, "sample.txt");
            string bsiJson = Path.Combine(dir, "sc._bsi.json");
            string plainBsiJson = Path.Combine(dir, "sc.json");
            string outDir = Path.Combine(dir, "out_dir");
            string outFile = Path.Combine(dir, "out.bin");
            File.WriteAllText(txtFile, "0000\tHello\n");
            File.WriteAllText(bsiJson, "[]");
            File.WriteAllText(plainBsiJson, "[]");
            Directory.CreateDirectory(outDir);
            File.WriteAllBytes(outFile, [1, 2, 3]);

            // Siglus requires template.
            vm.SelectedScriptEncoder = siglus;
            vm.EncodeScriptInputPath = txtFile;
            vm.EncodeScriptOutputPath = Path.Combine(dir, "scene.ss");
            Assert.False(vm.EncodeScriptCommand.CanExecute(null));
            vm.EncodeScriptOriginalPath = outFile;
            Assert.True(vm.EncodeScriptCommand.CanExecute(null));

            // Changing format clears overwrite and re-evaluates template requirement.
            vm.EncodeScriptOverwrite = true;
            vm.SelectedScriptEncoder = catScene;
            Assert.False(vm.EncodeScriptOverwrite);
            Assert.True(vm.EncodeScriptCommand.CanExecute(null));

            vm.SelectedScriptEncoder = escude;
            Assert.True(vm.EncodeScriptCommand.CanExecute(null));

            vm.SelectedScriptEncoder = nexas;
            Assert.False(vm.EncodeScriptCommand.CanExecute(null));
            vm.EncodeScriptOriginalPath = outFile;
            Assert.True(vm.EncodeScriptCommand.CanExecute(null));

            // BGI auto mode infers ._bsi for ._bsi.json and .bsi for plain .json, while v1 requires template.
            vm.SelectedScriptEncoder = bgi;
            vm.EncodeScriptVariant = "auto";
            vm.EncodeScriptInputPath = bsiJson;
            Assert.Equal("._bsi", vm.ScriptOutputExtension);
            vm.EncodeScriptInputPath = plainBsiJson;
            Assert.Equal(".bsi", vm.ScriptOutputExtension);
            vm.EncodeScriptVariant = "v1";
            Assert.False(vm.EncodeScriptCommand.CanExecute(null));

            // File input paired with existing directory output is rejected.
            vm.EncodeScriptVariant = "auto";
            vm.EncodeScriptInputPath = txtFile;
            vm.EncodeScriptOutputPath = outDir;
            Assert.False(vm.EncodeScriptCommand.CanExecute(null));
            Assert.NotEmpty(vm.EncodeScriptMessage);

            // Directory input paired with existing file output is rejected.
            vm.EncodeScriptInputPath = dir;
            vm.EncodeScriptOutputPath = outFile;
            Assert.False(vm.EncodeScriptCommand.CanExecute(null));
            Assert.NotEmpty(vm.EncodeScriptMessage);

            Assert.NotNull(window);
        });

    [Fact]
    public async Task SchemePacksSeparateOverridesConfirmOverwriteAndIsolateProviders() =>
        await fixture.RunAsync(async (window, original, services, dir) =>
        {
            string overridesPath = Path.Combine(dir, "schemes.user.json");
            string packsDir = Path.Combine(dir, "scheme-packs");
            using var catalog = new JsonSchemeCatalog(userOverridesPath: overridesPath, schemePacksDirectory: packsDir);
            catalog.EngineSchemesChanged += ExternalSchemeOverlay.ApplyPacks;
            await catalog.ReloadAsync();

            var confirm = new FixedConfirmService(answer: true);
            await using var vm = ActivatorUtilities.CreateInstance<MainWindowViewModel>(
                services,
                catalog,
                new RecentPathsStore(Path.Combine(dir, "recent.json")),
                new AppSettingsStore(Path.Combine(dir, "settings.json")));
            vm.InteractionService = confirm;
            window.DataContext = vm;
            try
            {
                await catalog.SaveUserOverrideAsync(new UserKeyOverride(
                    "personal-1", "Personal Key", "archive.xp3", null,
                    new Dictionary<string, string> { ["xp3_xor_key"] = "0x11" }));
                await vm.InitializeAsync();

                string packV1 = Path.Combine(dir, "demo-v1.json");
                string packV2 = Path.Combine(dir, "demo-v2.json");
                await File.WriteAllTextAsync(packV1, BuildPackJson("1.0.0"));
                await File.WriteAllTextAsync(packV2, BuildPackJson("2.0.0"));

                await vm.ImportSchemePackAsync(packV1);
                Assert.Single(vm.InstalledSchemePacks);
                Assert.Single(vm.PersonalUserOverrides);
                Assert.Single(vm.PackProvidedOverrides);
                Assert.Equal("personal-1", vm.PersonalUserOverrides[0].Id);
                Assert.Equal("pack-ov-1", vm.PackProvidedOverrides[0].Id);
                Assert.Equal(1, ExternalSchemeOverlay.ActiveTagCount);
                Assert.Equal("1.0.0", Assert.Single(catalog.GetInstalledPacks()).Version);

                // Re-import triggers version-aware overwrite confirmation.
                await vm.ImportSchemePackAsync(packV2);
                Assert.Single(confirm.Calls);
                Assert.Contains("1.0.0", confirm.Calls[0].Message, StringComparison.Ordinal);
                Assert.Contains("2.0.0", confirm.Calls[0].Message, StringComparison.Ordinal);
                Assert.Equal("2.0.0", Assert.Single(vm.InstalledSchemePacks).Version);
                Assert.Equal(1, ExternalSchemeOverlay.ActiveTagCount);
                Assert.Equal("2.0.0", Assert.Single(catalog.GetInstalledPacks()).Version);

                // Creating and disposing an unrelated second catalog must not wipe the first owner's overlay.
                string otherDir = Path.Combine(dir, "other");
                using (var other = new JsonSchemeCatalog(
                           userOverridesPath: Path.Combine(otherDir, "schemes.user.json"),
                           schemePacksDirectory: Path.Combine(otherDir, "scheme-packs")))
                {
                    other.EngineSchemesChanged += ExternalSchemeOverlay.ApplyPacks;
                    await other.ReloadAsync();
                    Assert.Equal(1, ExternalSchemeOverlay.ActiveTagCount);
                }
                Assert.Equal(1, ExternalSchemeOverlay.ActiveTagCount);

                // Uninstall removes pack and restores empty pack override state.
                await vm.RemoveSchemePackCommand.ExecuteAsync(vm.InstalledSchemePacks[0]);
                Assert.Empty(vm.InstalledSchemePacks);
                Assert.Empty(vm.PackProvidedOverrides);
                Assert.Single(vm.PersonalUserOverrides);
                Assert.Equal(0, ExternalSchemeOverlay.ActiveTagCount);
            }
            finally
            {
                window.DataContext = original;
                ExternalSchemeOverlay.DetachOwner(catalog);
            }
        });

    private static string BuildPackJson(string version) => $$"""
        {
          "schemaVersion": 1,
          "packId": "opt-ui-pack",
          "name": "Opt UI Pack",
          "version": "{{version}}",
          "overrides": [
            {
              "id": "pack-ov-1",
              "label": "Pack Override",
              "engineId": "archive.xp3",
              "parameters": { "xp3_xor_key": "0x22" }
            }
          ],
          "engineSchemes": {
            "OPT_TEST_TAG": {
              "VersionTag": "{{version}}"
            }
          }
        }
        """;
}
