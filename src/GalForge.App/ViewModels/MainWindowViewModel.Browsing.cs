using System.Diagnostics;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using GalForge.Application;
using GalForge.Core.Catalog;
using GalForge.Core.Operations;
using GalForge.Core.Vfs;

namespace GalForge.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private readonly List<BrowseActivity> _reads = [];
    private CancellationTokenSource? _navigationRead;
    private CancellationTokenSource? _sampling;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(ShowCancelButton), nameof(FooterText), nameof(ShowIndeterminateProgress))]
    private string? _browseStatus;
    public string FooterText => BrowseStatus ?? StatusText;
    public bool ShowIndeterminateProgress => IsProgressIndeterminate || BrowseStatus != null;

    private static string DescribeReadFailure(string detail) =>
        $"无法读取，请检查路径、访问权限或磁盘连接后重试。{detail}";

    internal void CancelReads()
    {
        foreach (var read in _reads.ToArray()) read.Cancel();
        _sampling?.Cancel();
    }

    // File open/enumeration can remain inside the Windows storage driver after cancellation.
    // Poll the latest worker progress on the UI thread, never enqueue a UI callback per file.
    private sealed class BrowseActivity : IProgress<OperationProgress>, IDisposable
    {
        private readonly MainWindowViewModel _owner;
        private readonly CancellationTokenSource _cancel;
        private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(250) };
        private readonly long _started = Stopwatch.GetTimestamp();
        private long _lastProgress;
        private OperationProgress _progress;

        public BrowseActivity(MainWindowViewModel owner, CancellationToken token, string name)
        {
            _owner = owner;
            owner._sampling?.Cancel();
            _cancel = CancellationTokenSource.CreateLinkedTokenSource(token);
            _progress = new("browse.open", 0, CurrentItem: name);
            _lastProgress = _started;
            owner._reads.Add(this);
            _timer.Tick += Tick;
            _timer.Start();
        }

        public CancellationToken Token => _cancel.Token;
        public void Cancel() => _cancel.Cancel();
        public void Report(OperationProgress value)
        {
            Volatile.Write(ref _progress, value);
            Interlocked.Exchange(ref _lastProgress, Stopwatch.GetTimestamp());
        }

        private void Tick(object? sender, EventArgs e)
        {
            if (_owner._reads.LastOrDefault() != this || Token.IsCancellationRequested) return;
            var p = Volatile.Read(ref _progress);
            string label = p.Stage switch
            {
                "browse.directory" => "正在读取目录",
                "browse.index" => "正在打开封包索引",
                "browse.entries" => "正在列出封包条目",
                "browse.inspect" => "正在识别引擎",
                _ => "正在打开"
            };
            string count = p.Completed > 0 ? $" · {p.Completed:N0} 项" : "";
            string wait = Stopwatch.GetElapsedTime(Interlocked.Read(ref _lastProgress)).TotalSeconds >= 5
                ? " · 等待存储设备或索引处理，可取消" : "";
            _owner.BrowseStatus = $"{label}{count} · {Stopwatch.GetElapsedTime(_started).TotalSeconds:0.0} 秒{wait} · {p.CurrentItem}";
        }

        public void Dispose()
        {
            _timer.Stop();
            _timer.Tick -= Tick;
            if (_owner._reads[^1] == this) _owner.BrowseStatus = null;
            _owner._reads.Remove(this);
            _cancel.Dispose();
        }
    }

    // Abandon only the wait. The worker is responsible for releasing its resources even
    // if the drive returns minutes later. Never publish a late result to a different root.
    private static async Task<T> WaitForReadAsync<T>(Task<T> task, CancellationToken ct,
        Func<T, Task>? release = null)
    {
        try { return await task.WaitAsync(ct); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            _ = DrainAsync();
            throw;
        }

        async Task DrainAsync()
        {
            try
            {
                var result = await task.ConfigureAwait(false);
                if (release != null) await release(result).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { Trace.TraceWarning("Cancelled read: {0}", ex.Message); }
        }
    }

    private Task<Result<IReadOnlyList<VfsNode>>> ListForBrowseAsync(
        VirtualFileSystem vfs, VfsNodeId id, BrowseActivity read)
    {
        var path = _lastOpenedRoot;
        var ct = read.Token;
        return WaitForReadAsync(Task.Run(async () =>
        {
            var ctx = BuildContext(path, ct, read);
            return await vfs.ListChildrenAsync(id, ctx).ConfigureAwait(false);
        }, ct), ct);
    }

    private void ApplyInspection(Result<GameInspectionReport> result, bool quick)
    {
        if (!result.IsSuccess)
        {
            AddDiagnostic(result.Error!);
            InspectionSummary = "识别未完成，可重新扫描";
            return;
        }
        var report = result.Value;
        DetectedEngines.ReplaceAll(report.DetectedEngines);
        AddDiagnostics(report.Diagnostics);
        InspectionSummary = quick
            ? $"快速识别 · {report.DetectedEngines.Count:N0} 类特征"
            : $"已扫描 {report.FilesScanned:N0} 个文件 · {report.DetectedEngines.Count:N0} 类特征 · 立绘元数据候选 {report.SpriteMetadataPaths.Count:N0} 项";
        if (_committedTreeNode is { } target && CurrentFolderSummary is { } summary)
            UpdateSuggestedJumpHint(target, summary);
    }

    private async Task SampleAfterOpenAsync(string path, VirtualFileSystem vfs, CancellationToken token)
    {
        using var sampling = CancellationTokenSource.CreateLinkedTokenSource(token);
        sampling.CancelAfter(TimeSpan.FromSeconds(3));
        _sampling = sampling;
        try
        {
            var ct = sampling.Token;
            var result = await WaitForReadAsync(_detector.SampleAsync(path, new OperationContext { CancellationToken = ct }), ct);
            if (ReferenceEquals(vfs, _vfs) && !ct.IsCancellationRequested) ApplyInspection(result, quick: true);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (ReferenceEquals(vfs, _vfs) && !sampling.IsCancellationRequested)
            {
                InspectionSummary = "快速识别未完成，请检查磁盘连接";
                AddDiagnostic(DiagnosticMessage.Warn(DiagnosticCode.IoError, ex.Message, path));
            }
        }
        finally
        {
            if (ReferenceEquals(_sampling, sampling))
            {
                _sampling = null;
                if (sampling.IsCancellationRequested && ReferenceEquals(vfs, _vfs))
                    InspectionSummary = "快速浏览 · 已停止识别";
            }
        }
    }

    [RelayCommand]
    private Task InspectFullyAsync() => HasOpenedRoot && CanOpenRoot
        ? OpenRootCoreAsync(OpenedRootPath, switchToExplorer: true, quick: false)
        : Task.CompletedTask;
}
