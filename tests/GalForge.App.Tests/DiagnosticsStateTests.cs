using GalForge.Core.Catalog;
using GalForge.Core.Operations;

namespace GalForge.App.Tests;

[Collection("ViewModels")]
public sealed class DiagnosticsStateTests(ViewModelHost host)
{
    [Fact]
    public Task BatchDedupSearchAndSeverityIntersectAndClearDetails() => host.Run((vm, _) =>
    {
        var warning = DiagnosticMessage.Warn(DiagnosticCode.IoError, "message", "src", "disk-limit");
        Assert.False(vm.ClearDiagnosticsCommand.CanExecute(null));
        vm.AddDiagnostics([warning, warning with { }, DiagnosticMessage.Error(DiagnosticCode.IoError, "other")]);
        Assert.Equal(2, vm.Diagnostics.Count);
        Assert.Equal(1, vm.WarningCount);
        Assert.Equal(1, vm.ErrorCount);
        vm.DiagnosticsSearchQuery = "DISK-limit";
        vm.SelectedDiagnostic = Assert.Single(vm.FilteredDiagnostics);
        Assert.Contains("disk-limit", vm.SelectedDiagnosticDetailText);
        Assert.Equal("1 / 2", vm.DiagnosticsResultCountText);
        vm.DiagnosticsFilterIndex = 1;
        Assert.Empty(vm.FilteredDiagnostics);
        Assert.Empty(vm.SelectedDiagnosticDetailText);
        vm.ClearDiagnosticsSearchCommand.Execute(null);
        Assert.Single(vm.FilteredDiagnostics);
        vm.ClearDiagnosticsCommand.Execute(null);
        Assert.Equal("暂无诊断日志", vm.DiagnosticsEmptyText);
        Assert.False(vm.HasDiagnostics);
        Assert.Equal(0, vm.TotalDiagnosticIssues);
        return Task.CompletedTask;
    });

    [Fact]
    public Task LogCapKeepsNewestMessagesAndRetiresExpiredSelection() => host.Run((vm, _) =>
    {
        vm.AddDiagnostics(Enumerable.Range(0, 501).Select(i => DiagnosticMessage.Info(i.ToString())).ToArray());
        Assert.Equal(500, vm.Diagnostics.Count);
        Assert.Equal("500", vm.Diagnostics[0].Message);
        vm.SelectedDiagnostic = vm.Diagnostics[^1];
        vm.ReportError("latest");
        Assert.Null(vm.SelectedDiagnostic);
        Assert.Equal(500, vm.FilteredDiagnostics.Count);
        Assert.Equal(1, vm.ErrorCount);
        return Task.CompletedTask;
    });

    [Fact]
    public Task ChangingSchemeClearsPreviousInputAndSearchKeepsCategory() => host.Run((vm, _) =>
    {
        var a = new SchemeCatalogEntry("1", "A", "variant", "First", EngineSupportStatus.Supported, [], []);
        var b = a with { SchemeId = "2", DisplayName = "Second", DefaultStatus = EngineSupportStatus.PartiallySupported };
        vm.BuiltInSchemes.ReplaceAll([a, b]);
        vm.SchemeFilterIndex = 3;
        vm.SchemeSearchQuery = "First";
        Assert.Empty(vm.FilteredBuiltInSchemes);
        vm.ClearSchemeSearchCommand.Execute(null);
        Assert.Equal(b, Assert.Single(vm.FilteredBuiltInSchemes));
        vm.SelectedTabIndex = 2;
        vm.SelectedKeyScheme = a;
        vm.NewOverrideFolderMatch = "previous";
        vm.NewOverrideKeyValue = "previous";
        vm.RevealKeyPassword = true;
        vm.SelectedKeyScheme = b;
        Assert.Empty(vm.NewOverrideFolderMatch);
        Assert.Empty(vm.NewOverrideKeyValue);
        vm.RevealKeyPassword = true;
        vm.SelectedTabIndex = 0;
        Assert.False(vm.RevealKeyPassword);
        return Task.CompletedTask;
    });
}
