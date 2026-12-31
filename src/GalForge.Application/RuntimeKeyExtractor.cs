using System.Buffers;
using System.Buffers.Binary;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using GalForge.Core.Archives;
using GalForge.Core.Catalog;
using GalForge.Core.IO;
using GalForge.Core.Operations;
using GalForge.Engines.Classic;
using GalForge.Engines.Modern;
using GalForge.Infrastructure.IO;
using Microsoft.Win32.SafeHandles;

namespace GalForge.Application;

/// <summary>
/// Launches or attaches to a user-selected game process, optionally injects the bundled
/// read-call probe, and scans captured contexts plus committed readable memory for candidates.
/// </summary>
public sealed class RuntimeKeyExtractor : IRuntimeKeyExtractor
{
    private const int ChunkSize = 1024 * 1024;
    private const int Overlap = 8192;
    private const int MaxTokenLength = 64;
    private const int MaxHexTokenCandidates = 50_000;
    private const int MaxStringCandidates = 120_000;
    private const int MaxJsonCandidates = 2_000;
    private const int MaxCandidatesReturned = 12;
    private const int MaxContextDwordCandidates = 80_000;
    private const int MaxBroadDwordCandidates = 160_000;
    private const int MaxStaticScanBytes = 128 * 1024 * 1024;
    private static readonly byte[][] SeedContextMarkers =
    [
        "xp3"u8.ToArray(),
        "cxdec"u8.ToArray(),
        "encrypt"u8.ToArray(),
        "akabei"u8.ToArray(),
        "mado"u8.ToArray(),
        "yuzu"u8.ToArray(),
        "archive"u8.ToArray()
    ];
    private const uint ProcessVmRead = 0x0010;
    private const uint ProcessQueryInformation = 0x0400;
    private const uint ProcessQueryLimitedInformation = 0x1000;
    private const uint MemCommit = 0x1000;
    private const uint MemImage = 0x01000000;
    private const uint MemPrivate = 0x00020000;
    private const uint MemMapped = 0x00040000;
    private const uint PageNoAccess = 0x01;
    private const uint PageReadOnly = 0x02;
    private const uint PageReadWrite = 0x04;
    private const uint PageWriteCopy = 0x08;
    private const uint PageExecuteRead = 0x20;
    private const uint PageExecuteReadWrite = 0x40;
    private const uint PageExecuteWriteCopy = 0x80;
    private const uint PageGuard = 0x100;

    private enum KeyKind
    {
        HexKey,
        Passphrase,
        JsonScheme,
        Generic,
        HcaKeyCode
    }

    private readonly record struct TokenStat(
        int Count,
        string Source,
        bool HighConfidence = false,
        int LocationPriority = int.MaxValue);

    private sealed class PreparedValidation : IDisposable
    {
        public string? ArchivePath { get; set; }
        public SiglusSceneKeyValidator.Sample? SiglusSample { get; set; }
        public FileBinarySource? CatSystem2Source { get; set; }
        public FileBinarySource? EntisNoaSource { get; set; }
        public byte[]? RpgMakerSample { get; set; }
        public CriHcaKeyValidator.Sample? HcaSample { get; set; }
        public Xp3ValidationPlan? Xp3Plan { get; set; }
        public List<string> Notes { get; } = [];

        public void Dispose()
        {
            CatSystem2Source?.Dispose();
            EntisNoaSource?.Dispose();
        }
    }

    private sealed class ScanAccumulator
    {
        public Dictionary<string, TokenStat> HexTokens { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, TokenStat> StringTokens { get; } = new(StringComparer.Ordinal);
        public HashSet<string> JsonTokens { get; } = new(StringComparer.Ordinal);
        public HashSet<string> SeenRawKeys { get; } = new(StringComparer.OrdinalIgnoreCase);
        public List<RuntimeKeyCandidate> RawHits { get; } = [];
        public Dictionary<uint, TokenStat> DwordTokens { get; } = [];
        public Dictionary<uint, TokenStat> BroadDwordTokens { get; } = [];
        public int HcaCandidatesChecked;
        public bool HcaBudgetExhausted;

        public void AddHex(string hex, string source, int locationPriority)
        {
            if (HexTokens.Count >= MaxHexTokenCandidates && !HexTokens.ContainsKey(hex)) return;
            if (HexTokens.TryGetValue(hex, out var stat))
            {
                HexTokens[hex] = stat with
                {
                    Count = stat.Count + 1,
                    LocationPriority = Math.Min(stat.LocationPriority, locationPriority)
                };
            }
            else
            {
                HexTokens[hex] = new TokenStat(1, source, LocationPriority: locationPriority);
            }
        }

        public void AddString(string value, string source, bool highConfidence, int locationPriority)
        {
            if (StringTokens.Count >= MaxStringCandidates && !StringTokens.ContainsKey(value)) return;
            if (StringTokens.TryGetValue(value, out var stat))
            {
                StringTokens[value] = stat with
                {
                    Count = stat.Count + 1,
                    HighConfidence = stat.HighConfidence || highConfidence,
                    LocationPriority = Math.Min(stat.LocationPriority, locationPriority)
                };
            }
            else
            {
                StringTokens[value] = new TokenStat(1, source, highConfidence, locationPriority);
            }
        }

        public void AddJson(string json)
        {
            if (JsonTokens.Count < MaxJsonCandidates) JsonTokens.Add(json);
        }

        public void AddDword(uint value, string source, int locationPriority, bool broad = false)
        {
            Dictionary<uint, TokenStat> target = broad ? BroadDwordTokens : DwordTokens;
            int limit = broad ? MaxBroadDwordCandidates : MaxContextDwordCandidates;
            if (target.Count >= limit && !target.ContainsKey(value)) return;
            if (target.TryGetValue(value, out TokenStat stat))
            {
                target[value] = stat with
                {
                    Count = stat.Count + 1,
                    LocationPriority = Math.Min(stat.LocationPriority, locationPriority)
                };
            }
            else
            {
                target[value] = new TokenStat(1, source, LocationPriority: locationPriority);
            }
        }
    }

    public async ValueTask<Result<RuntimeKeyExtractionReport>> ExtractAsync(
        RuntimeKeyExtractionRequest request,
        OperationContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        context.CancellationToken.ThrowIfCancellationRequested();

        // Static offline recovery below is pure managed code; only the process-launching
        // and memory-scanning modes further down require Win32 APIs.
        if (request.FormatId.Equals("archive.xp3", StringComparison.OrdinalIgnoreCase))
        {
            Result<RuntimeKeyExtractionReport>? lastOffline = null;
            foreach (string archivePath in EnumerateOfflineArchives(request, "*.xp3"))
            {
                var offline = await TryXp3OfflineAsync(
                    request with { ArchivePath = archivePath }, context).ConfigureAwait(false);
                lastOffline = offline;
                if (offline.IsSuccess && offline.Value.Candidates.Count > 0)
                {
                    return offline;
                }
            }
            if (request.Mode == RuntimeKeyExtractionMode.Offline && lastOffline is not null)
            {
                return lastOffline.Value;
            }
        }

        if (request.FormatId.Equals("archive.siglus.pck", StringComparison.OrdinalIgnoreCase))
        {
            string? archivePath = EnumerateOfflineArchives(request, "*.pck").FirstOrDefault();
            if (archivePath is not null)
            {
                var offline = await TrySiglusOfflineAsync(
                    request with { ArchivePath = archivePath }, context).ConfigureAwait(false);
                if (request.Mode == RuntimeKeyExtractionMode.Offline ||
                    (offline.IsSuccess && offline.Value.Candidates.Count > 0))
                {
                    return offline;
                }
            }
        }

        if (request.FormatId.Equals("audio.cri.hca", StringComparison.OrdinalIgnoreCase))
        {
            var offline = await TryHcaOfflineAsync(request, context).ConfigureAwait(false);
            if (request.Mode == RuntimeKeyExtractionMode.Offline ||
                (offline.IsSuccess && offline.Value.Candidates.Count > 0))
            {
                return offline;
            }
        }

        if (request.Mode == RuntimeKeyExtractionMode.Offline)
        {
            string note = request.FormatId.Equals("archive.xp3", StringComparison.OrdinalIgnoreCase)
                ? "离线模式需要 --archive 指向存在的 XP3 归档，才能分析索引保护并验证候选方案。"
                : "离线模式支持 archive.xp3、archive.siglus.pck 与 audio.cri.hca；其它格式请使用 auto/memory/inject 模式，或通过 --key 显式提供已获授权的密钥。";
            return Result<RuntimeKeyExtractionReport>.Ok(new RuntimeKeyExtractionReport(
                0,
                request.ExecutablePath,
                false,
                0,
                false,
                [],
                [note],
                "offline"));
        }

        if (!OperatingSystem.IsWindows())
        {
            return Result<RuntimeKeyExtractionReport>.Fail(
                DiagnosticCode.UnsupportedVariant,
                "运行期密钥提取（启动/附加进程、DLL 注入、内存扫描）依赖 Win32 API，需要 Windows。");
        }

        if (string.IsNullOrWhiteSpace(request.ExecutablePath) || !File.Exists(request.ExecutablePath))
        {
            return Result<RuntimeKeyExtractionReport>.Fail(
                DiagnosticCode.IoError,
                $"找不到要启动的游戏程序：{request.ExecutablePath}");
        }

        string executable;
        try
        {
            executable = Path.GetFullPath(request.ExecutablePath);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException
                                       or PathTooLongException or System.Security.SecurityException)
        {
            return Result<RuntimeKeyExtractionReport>.Fail(
                DiagnosticCode.PathValidationFailed,
                $"游戏程序路径无效：{request.ExecutablePath}");
        }
        string? gameFolder = ResolveGameFolder(request.GameFolder, executable);
        if (gameFolder is null)
        {
            return Result<RuntimeKeyExtractionReport>.Fail(
                DiagnosticCode.IoError,
                $"找不到游戏目录：{request.GameFolder}");
        }

        Process? process = null;
        bool attached = false;
        RuntimeProbeSession? probeSession = null;
        ProxyDllStaging? proxyStaging = null;
        bool proxyLaunched = false;
        int instrumentedPid = 0;
        int attemptedPid = 0;
        string strategy = "memory-scan";
        var preDiagnostics = new List<string>();
        try
        {
            process = FindRunningProcess(executable);
            if (process is not null)
            {
                attached = true;
                if (request.Mode == RuntimeKeyExtractionMode.ProxyDll)
                {
                    return Result<RuntimeKeyExtractionReport>.Fail(
                        DiagnosticCode.IoError,
                        "代理 DLL 模式必须在启动游戏前放置代理，无法附加到已运行的进程。请先退出该游戏后重试，或改用 inject/memory 模式。");
                }
            }
            else
            {
                var startInfo = new ProcessStartInfo
                {
                    FileName = executable,
                    WorkingDirectory = gameFolder,
                    UseShellExecute = false
                };
                if (!string.IsNullOrWhiteSpace(request.Arguments)) startInfo.Arguments = request.Arguments;

                int delay = Math.Clamp(request.StartupDelayMilliseconds, 0, 60_000);
                if (request.Mode is RuntimeKeyExtractionMode.Auto or RuntimeKeyExtractionMode.ProxyDll)
                {
                    if (!ProxyDllStaging.TryResolveTarget(
                            executable,
                            request.Arguments,
                            gameFolder,
                            out ProxyTargetSelection? proxyTarget,
                            out string? peError))
                    {
                        if (request.Mode == RuntimeKeyExtractionMode.ProxyDll)
                        {
                            return Result<RuntimeKeyExtractionReport>.Fail(
                                DiagnosticCode.IoError,
                                $"代理 DLL 启动失败：{peError}");
                        }
                        preDiagnostics.Add($"代理 DLL 启动不可用，已回退运行期注入：{peError}");
                    }
                    else
                    {
                        var probe = await TryCreateProbeSessionAsync(
                            request,
                            proxyTarget!.Info.Is32Bit,
                            requireInjector32: false,
                            context.CancellationToken).ConfigureAwait(false);
                        if (probe.Session is null || string.IsNullOrWhiteSpace(probe.PayloadPath))
                        {
                            if (request.Mode == RuntimeKeyExtractionMode.ProxyDll)
                            {
                                return Result<RuntimeKeyExtractionReport>.Fail(
                                    DiagnosticCode.IoError,
                                    $"代理 DLL 启动失败：{probe.Error ?? "无法创建探针会话"}");
                            }
                            preDiagnostics.Add(
                                $"代理 DLL 启动不可用，已回退运行期注入：{probe.Error ?? "无法创建探针会话"}");
                        }
                        else
                        {
                            var staged = await ProxyDllStaging.TryCreateAsync(
                                proxyTarget!,
                                gameFolder,
                                probe.PayloadPath,
                                context.CancellationToken).ConfigureAwait(false);
                            if (staged.Staging is null)
                            {
                                await probe.Session.DisposeAsync().ConfigureAwait(false);
                                if (request.Mode == RuntimeKeyExtractionMode.ProxyDll)
                                {
                                    return Result<RuntimeKeyExtractionReport>.Fail(
                                        DiagnosticCode.IoError,
                                        $"代理 DLL 启动失败：{staged.Error ?? "没有可用的代理目标"}");
                                }
                                preDiagnostics.Add(
                                    $"代理 DLL 启动不可用，已回退运行期注入：{staged.Error ?? "没有可用的代理目标"}");
                            }
                            else
                            {
                                proxyStaging = staged.Staging;
                                probeSession = probe.Session;
                                proxyStaging.ApplyEnvironment(startInfo.Environment);
                                process = Process.Start(startInfo);
                                if (process is null)
                                {
                                    return Result<RuntimeKeyExtractionReport>.Fail(
                                        DiagnosticCode.IoError,
                                        "无法启动游戏进程。");
                                }
                                proxyStaging.AttachProcess(process.Id);
                                proxyLaunched = true;
                                instrumentedPid = process.Id;
                                attemptedPid = process.Id;
                                strategy = "proxy-dll";
                                preDiagnostics.Add(
                                    proxyTarget!.ViaLauncher
                                        ? $"已从启动器参数/同目录识别实际游戏 {Path.GetFileName(proxyTarget.ExecutablePath)}，并通过其静态导入的 {proxyStaging.DllName} 代理在入口点前加载原生探针。"
                                        : $"已通过游戏静态导入的 {proxyStaging.DllName} 代理，在进程入口点前加载原生探针。");
                            }
                        }
                    }
                }

                if (process is null)
                {
                    process = Process.Start(startInfo);
                    if (process is null)
                    {
                        return Result<RuntimeKeyExtractionReport>.Fail(
                            DiagnosticCode.IoError,
                            "无法启动游戏进程。");
                    }
                }

                var sw = Stopwatch.StartNew();
                if (!proxyLaunched && request.Mode != RuntimeKeyExtractionMode.MemoryScan && delay > 0)
                    await Task.Delay(Math.Min(150, delay), context.CancellationToken).ConfigureAwait(false);
                if (!proxyLaunched &&
                    request.Mode != RuntimeKeyExtractionMode.MemoryScan &&
                    !process.HasExited)
                {
                    var attempt = await TryInstrumentProcessAsync(
                        process.Id,
                        request,
                        context.CancellationToken).ConfigureAwait(false);
                    attemptedPid = process.Id;
                    if (attempt.Success)
                    {
                        strategy = attempt.Strategy;
                        probeSession = attempt.Session;
                        instrumentedPid = process.Id;
                    }
                    else if (request.Mode == RuntimeKeyExtractionMode.DllInjection)
                    {
                        return Result<RuntimeKeyExtractionReport>.Fail(
                            DiagnosticCode.IoError,
                            $"DLL 注入失败：{attempt.Error ?? "未知错误"}");
                    }
                    else
                    {
                        preDiagnostics.Add(
                            $"DLL 注入不可用，已回退只读内存扫描：{attempt.Error ?? "未知错误"}");
                    }
                }
                while (sw.ElapsedMilliseconds < delay)
                {
                    context.CancellationToken.ThrowIfCancellationRequested();
                    if (process.HasExited)
                    {
                        var childCandidate = FindRunningProcessInFolder(gameFolder, executable);
                        if (childCandidate is not null)
                        {
                            process.Dispose();
                            process = childCandidate;
                            attached = true;
                            if (proxyLaunched)
                            {
                                instrumentedPid = process.Id;
                                attemptedPid = process.Id;
                            }
                            else
                            {
                                if (probeSession is not null)
                                {
                                    await probeSession.DisposeAsync().ConfigureAwait(false);
                                    probeSession = null;
                                }
                                instrumentedPid = 0;
                                attemptedPid = 0;
                                strategy = "memory-scan";
                            }
                        }
                        if (childCandidate is null)
                        {
                            await Task.Delay(100, context.CancellationToken).ConfigureAwait(false);
                        }
                    }
                    await Task.Delay(100, context.CancellationToken).ConfigureAwait(false);
                }
            }

            if (process.HasExited)
            {
                return Result<RuntimeKeyExtractionReport>.Fail(
                    DiagnosticCode.IoError,
                    "游戏进程已退出，无法扫描运行期密钥。可尝试增大「等待游戏加载」秒数后重试。");
            }

            if (request.Mode != RuntimeKeyExtractionMode.MemoryScan &&
                attemptedPid != process.Id &&
                instrumentedPid != process.Id)
            {
                var attempt = await TryInstrumentProcessAsync(
                    process.Id,
                    request,
                    context.CancellationToken).ConfigureAwait(false);
                if (attempt.Success)
                {
                    strategy = attempt.Strategy;
                    probeSession = attempt.Session;
                    instrumentedPid = process.Id;
                }
                else if (request.Mode == RuntimeKeyExtractionMode.DllInjection)
                {
                    return Result<RuntimeKeyExtractionReport>.Fail(
                        DiagnosticCode.IoError,
                        $"DLL 注入失败：{attempt.Error ?? "未知错误"}");
                }
                else
                {
                    preDiagnostics.Add(
                        $"DLL 注入不可用，已回退只读内存扫描：{attempt.Error ?? "未知错误"}");
                }
            }

            if (attached &&
                strategy == "dll-injection" &&
                request.StartupDelayMilliseconds > 0)
            {
                await Task.Delay(
                    Math.Clamp(request.StartupDelayMilliseconds, 0, 60_000),
                    context.CancellationToken).ConfigureAwait(false);
            }

            var resolved = request with { GameFolder = gameFolder, ExecutablePath = executable };
            IReadOnlyList<RuntimeProbeStackSnapshot> snapshots = [];
            if (probeSession is not null)
            {
                snapshots = await probeSession.ReadSnapshotsAsync(context.CancellationToken)
                    .ConfigureAwait(false);
                if (snapshots.Count == 0)
                {
                    preDiagnostics.Add(
                        "原生探针已注入，但在扫描前尚未捕获到目标归档的 ReadFile 调用；将同时执行内存扫描。");
                }
                else
                {
                    string capturedNames = string.Join(
                        "、",
                        snapshots
                            .Select(snapshot => Path.GetFileName(snapshot.ArchivePath))
                            .Where(name => !string.IsNullOrWhiteSpace(name))
                            .Distinct(StringComparer.OrdinalIgnoreCase)
                            .Take(8));
                    preDiagnostics.Add(
                        capturedNames.Length > 0
                            ? $"原生探针捕获 {snapshots.Count} 次目标归档读取并保存了调用线程栈快照（{capturedNames}）。"
                            : $"原生探针捕获 {snapshots.Count} 次目标归档读取并保存了调用线程栈快照。");
                }
            }
            var scan = await Task.Run(
                () => ScanProcessCore(
                    process.Id,
                    resolved,
                    context,
                    snapshots,
                    strategy,
                    snapshots.Count,
                    preDiagnostics),
                context.CancellationToken).ConfigureAwait(false);
            if (!scan.IsSuccess) return scan;
            return Result<RuntimeKeyExtractionReport>.Ok(scan.Value with { AttachedToExistingProcess = attached });
        }
        catch (Win32Exception ex)
        {
            return Result<RuntimeKeyExtractionReport>.Fail(
                DiagnosticCode.IoError,
                $"启动或扫描游戏进程失败：{ex.Message}。若游戏以管理员身份运行，请同样以管理员身份运行 GalForge。");
        }
        catch (InvalidOperationException ex)
        {
            return Result<RuntimeKeyExtractionReport>.Fail(DiagnosticCode.IoError, ex.Message);
        }
        finally
        {
            if (probeSession is not null)
                await probeSession.DisposeAsync().ConfigureAwait(false);
            if (proxyStaging is not null)
                await proxyStaging.DisposeAsync().ConfigureAwait(false);
            process?.Dispose();
        }
    }

    /// <summary>
    /// Attempts static offline recovery for one specific archive without enumerating sibling
    /// archives, launching a process, or injecting into a process. Used by the VFS when a
    /// protected archive is opened without an explicit key.
    /// </summary>
    internal async ValueTask<Result<RuntimeKeyExtractionReport>> ExtractOfflineForArchiveAsync(
        RuntimeKeyExtractionRequest request,
        OperationContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        context.CancellationToken.ThrowIfCancellationRequested();

        // Offline recovery reads archives and executables with pure managed code and
        // works on every platform; only live-process modes are Windows-only.
        if (string.IsNullOrWhiteSpace(request.ArchivePath) || !File.Exists(request.ArchivePath))
        {
            return Result<RuntimeKeyExtractionReport>.Fail(
                DiagnosticCode.IoError,
                $"用于离线密钥恢复的归档不存在：{request.ArchivePath}");
        }

        RuntimeKeyExtractionRequest offline = request with
        {
            ArchivePath = Path.GetFullPath(request.ArchivePath),
            Mode = RuntimeKeyExtractionMode.Offline
        };
        if (offline.FormatId.Equals("archive.xp3", StringComparison.OrdinalIgnoreCase))
            return await TryXp3OfflineAsync(offline, context).ConfigureAwait(false);
        if (offline.FormatId.Equals("archive.siglus.pck", StringComparison.OrdinalIgnoreCase))
            return await TrySiglusOfflineAsync(offline, context).ConfigureAwait(false);
        if (offline.FormatId.Equals("audio.cri.hca", StringComparison.OrdinalIgnoreCase))
            return await TryHcaOfflineAsync(offline, context).ConfigureAwait(false);

        return Result<RuntimeKeyExtractionReport>.Ok(new RuntimeKeyExtractionReport(
            0,
            offline.ExecutablePath,
            false,
            0,
            false,
            [],
            ["该格式没有可用的离线恢复器。"],
            "offline-unsupported"));
    }

    private static async ValueTask<(
        bool Success,
        string? Error,
        RuntimeProbeSession? Session,
        string Strategy)> TryInstrumentProcessAsync(
        int processId,
        RuntimeKeyExtractionRequest request,
        CancellationToken cancellationToken)
    {
        RuntimeProbeSession? session = null;
        if (!ProcessDllInjector.TryDetectTargetBitness(processId, out bool is32BitTarget, out string? bitnessError))
            return (false, bitnessError, null, "memory-scan");
        var probe = await TryCreateProbeSessionAsync(
            request,
            is32BitTarget,
            requireInjector32: true,
            cancellationToken).ConfigureAwait(false);
        if (probe.Session is null || string.IsNullOrWhiteSpace(probe.PayloadPath))
            return (false, probe.Error, null, "memory-scan");
        session = probe.Session;
        string payloadPath = probe.PayloadPath;

        DllInjectionResult? lastResult = null;
        for (int attempt = 0; attempt < 3; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lastResult = await ProcessDllInjector.InjectAsync(
                processId,
                payloadPath,
                session?.Injector32Path,
                cancellationToken).ConfigureAwait(false);
            if (lastResult.Success)
                return (true, null, session, "dll-injection");
            if (attempt < 2)
                await Task.Delay(200, cancellationToken).ConfigureAwait(false);
        }

        if (session is not null)
            await session.DisposeAsync().ConfigureAwait(false);
        return (false, lastResult?.Error ?? "注入失败。", null, "memory-scan");
    }

    private static async ValueTask<(
        RuntimeProbeSession? Session,
        string? PayloadPath,
        string? Error)> TryCreateProbeSessionAsync(
        RuntimeKeyExtractionRequest request,
        bool is32BitTarget,
        bool requireInjector32,
        CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(request.ProbeDllPath))
        {
            if (is32BitTarget)
            {
                return (null, null,
                    "自定义 --probe-dll 仅支持 64 位目标；32 位目标请使用内置 32 位探针。");
            }
            string candidate = Path.GetFullPath(request.ProbeDllPath);
            if (!File.Exists(candidate))
                return (null, null, $"找不到指定的探针 DLL：{candidate}");
            var customSession = await RuntimeProbeSession.CreateAsync(
                request,
                customProbeDllPath: candidate,
                is32BitTarget,
                cancellationToken).ConfigureAwait(false);
            return (customSession, customSession.PayloadPath, null);
        }

        bool hasPayload = is32BitTarget
            ? NativeProbeAssets.HasEmbeddedX86Payload &&
              (!requireInjector32 || NativeProbeAssets.HasEmbeddedInjector32)
            : NativeProbeAssets.HasEmbeddedPayload;
        if (!hasPayload)
        {
            return (null, null, is32BitTarget
                ? "当前构建未嵌入 32 位原生探针 DLL 或 32 位注入辅助程序。"
                : "当前构建未嵌入内置原生探针 DLL。");
        }

        var session = await RuntimeProbeSession.CreateAsync(
            request,
            customProbeDllPath: null,
            is32BitTarget,
            cancellationToken,
            includeInjector32: requireInjector32).ConfigureAwait(false);
        return (session, session.PayloadPath, null);
    }

    private static async ValueTask<Result<RuntimeKeyExtractionReport>> TryXp3OfflineAsync(
        RuntimeKeyExtractionRequest request,
        OperationContext context)
    {
        var candidates = new List<RuntimeKeyCandidate>();
        var limits = context.Limits;
        await using var source = new FileBinarySource(request.ArchivePath!);
        var planResult = await Xp3SchemeValidator.LoadPlanAsync(
            Path.GetFileName(request.ArchivePath!),
            source,
            limits,
            context.CancellationToken).ConfigureAwait(false);
        if (!planResult.IsSuccess || planResult.Value.Files.Count == 0)
        {
            string note = !planResult.IsSuccess
                ? $"无法解析 XP3 索引以建立校验样本：{planResult.Error!.Message}"
                : "该 XP3 没有可供校验的受保护条目（可能未加密，或缺少可用 Adler-32）；可直接尝试列目录/提取，或改用运行期模式收集密钥。";
            return Result<RuntimeKeyExtractionReport>.Ok(new RuntimeKeyExtractionReport(
                0,
                request.ExecutablePath,
                false,
                0,
                false,
                candidates,
                [note],
                "offline-xp3"));
        }

        Xp3ValidationPlan plan = planResult.Value;
        if (plan.Hxv4 is not null)
        {
            string diagnostic =
                "该 XP3 使用 HXV4 索引保护，离线 XOR/种子识别不适用；只有匹配的 HXV4 方案 JSON 才能通过校验。";
            foreach (string exePath in EnumerateExecutableCandidates(request, max: 12))
            {
                context.CancellationToken.ThrowIfCancellationRequested();
                var recovered = await Xp3Hxv4ExecutableRecovery.RecoverAsync(
                    exePath,
                    plan,
                    limits,
                    context.CancellationToken).ConfigureAwait(false);
                if (recovered.IsSuccess)
                {
                    candidates.Add(new RuntimeKeyCandidate(
                        recovered.Value.SchemeJson,
                        $"XP3 HXV4 可执行文件静态分析（{Path.GetFileName(exePath)}）",
                        recovered.Value.Evidence,
                        0.99,
                        true));
                    diagnostic = recovered.Value.Evidence;
                    break;
                }
                diagnostic = recovered.Error?.Message ?? diagnostic;
            }
            return Result<RuntimeKeyExtractionReport>.Ok(new RuntimeKeyExtractionReport(
                0,
                request.ExecutablePath,
                false,
                0,
                false,
                candidates,
                [diagnostic],
                "offline-xp3"));
        }

        foreach (string scheme in Xp3SchemeValidator.FindKeylessSchemes(plan))
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            candidates.Add(new RuntimeKeyCandidate(
                scheme,
                "XP3 离线方案识别",
                "无需密钥的内置 XP3 变换通过 Adler-32 校验",
                0.99,
                true));
        }

        if (candidates.Count == 0)
        {
            var stripe = Xp3SchemeValidator.FindStripeScheme(plan, out byte stripeKey);
            if (stripe.IsValid)
            {
                string scheme = Xp3SchemeValidator.SerializeStripeScheme(stripeKey);
                candidates.Add(new RuntimeKeyCandidate(
                    scheme,
                    "XP3 离线方案识别",
                    stripe.Evidence,
                    stripe.Confidence,
                    true));
            }
        }

        if (candidates.Count == 0)
        {
            var xor = Xp3SchemeValidator.FindSingleByteXor(plan, out byte key);
            if (xor.IsValid)
            {
                candidates.Add(new RuntimeKeyCandidate(
                    key.ToString("X2"),
                    "XP3 离线单字节穷举",
                    xor.Evidence,
                    xor.Confidence,
                    true));
            }
        }

        return Result<RuntimeKeyExtractionReport>.Ok(new RuntimeKeyExtractionReport(
            0,
            request.ExecutablePath,
            false,
            0,
            false,
            candidates,
            [candidates.Count > 0
                ? "已通过 XP3 受保护条目 Adler-32 校验完成离线方案识别。"
                : "未找到可离线识别的 XP3 内置方案；如为 CXDEC 等变体，请使用运行期模式或提供完整方案 JSON。"],
            "offline-xp3"));
    }

    private static IEnumerable<string> EnumerateOfflineArchives(
        RuntimeKeyExtractionRequest request,
        string pattern)
    {
        var paths = new List<string>();
        try
        {
            if (!string.IsNullOrWhiteSpace(request.ArchivePath) && File.Exists(request.ArchivePath))
            {
                paths.Add(Path.GetFullPath(request.ArchivePath));
            }

            string? folder = null;
            if (!string.IsNullOrWhiteSpace(request.GameFolder) && Directory.Exists(request.GameFolder))
                folder = request.GameFolder;
            else if (!string.IsNullOrWhiteSpace(request.ArchivePath))
                folder = Path.GetDirectoryName(request.ArchivePath);
            if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder)) return paths;

            var found = Directory.EnumerateFiles(folder, pattern, SearchOption.TopDirectoryOnly)
                .Select(Path.GetFullPath).ToList();
            string[] preferred = pattern.Equals("*.xp3", StringComparison.OrdinalIgnoreCase)
                ? ["bgimage.xp3", "data.xp3", "archive.xp3", "evimage.xp3", "patch.xp3"]
                : ["Scene.pck", "scene.pck"];
            foreach (string name in preferred)
            {
                string? candidate = found.FirstOrDefault(p =>
                    string.Equals(Path.GetFileName(p), name, StringComparison.OrdinalIgnoreCase));
                if (candidate is not null) paths.Add(candidate);
            }
            foreach (string candidate in found.OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
                paths.Add(candidate);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
        }

        return paths
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(16)
            .ToList();
    }

    private static async ValueTask<Result<RuntimeKeyExtractionReport>> TrySiglusOfflineAsync(
        RuntimeKeyExtractionRequest request,
        OperationContext context)
    {
        var candidates = new List<RuntimeKeyCandidate>();
        var notes = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var limits = context.Limits;
        context.CancellationToken.ThrowIfCancellationRequested();

        await using var source = new FileBinarySource(request.ArchivePath!);
        if (source.Length >= 92 && source.ReadUInt32LE(84) == 0)
        {
            return Result<RuntimeKeyExtractionReport>.Ok(new RuntimeKeyExtractionReport(
                0,
                request.ExecutablePath,
                false,
                0,
                false,
                candidates,
                ["该 Siglus Scene.pck 未启用 EXE 层加密（scn_data_exe_angou_mod = 0），无需 siglus_key，可直接列出/提取。"],
                "offline-siglus"));
        }
        var sampleResult = SiglusSceneKeyValidator.TryReadSample(source, limits);
        if (!sampleResult.IsSuccess)
        {
            return Result<RuntimeKeyExtractionReport>.Ok(new RuntimeKeyExtractionReport(
                0,
                request.ExecutablePath,
                false,
                0,
                false,
                candidates,
                [$"无法读取 Siglus Scene.pck 校验样本：{sampleResult.Error?.Message}"],
                "offline-siglus"));
        }

        var sample = sampleResult.Value;
        int tried = 0;
        bool AddCandidate(byte[] key, string sourceLabel, string evidence)
        {
            tried++;
            if (key.Length != SiglusCrypto.ExeKeyLength) return false;
            var validation = SiglusSceneKeyValidator.Validate(sample, key);
            if (!validation.IsValid) return false;
            string hex = Convert.ToHexString(key);
            if (!seen.Add(hex)) return false;
            double confidence = validation.IsStronglyVerified
                ? Math.Max(0.99, validation.Confidence)
                : validation.Confidence;
            candidates.Add(new RuntimeKeyCandidate(
                hex,
                sourceLabel,
                $"{evidence}；{validation.Evidence}",
                confidence,
                validation.IsStronglyVerified));
            return true;
        }

        string gameFolder = request.GameFolder;
        if (string.IsNullOrWhiteSpace(gameFolder) && !string.IsNullOrWhiteSpace(request.ArchivePath))
            gameFolder = Path.GetDirectoryName(request.ArchivePath) ?? string.Empty;

        // 1. Static recovery from SiglusEngine*.exe / the user-selected executable.
        foreach (string exePath in EnumerateExecutableCandidates(request, max: 12))
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            try
            {
                var info = new FileInfo(exePath);
                if (!info.Exists || info.Length > 64L * 1024 * 1024) continue;
                byte[] bytes = await File.ReadAllBytesAsync(exePath, context.CancellationToken)
                    .ConfigureAwait(false);
                if (SiglusExecutableKeyRecovery.TryRecover(bytes, out byte[] key, out string evidence))
                {
                    AddCandidate(key, $"Siglus 可执行文件静态恢复（{Path.GetFileName(exePath)}）", evidence);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }

        // 2. 暗号.dat / key.txt text key material next to the game or in key folders.
        foreach (string file in EnumerateSiglusKeyFiles(gameFolder).Take(32))
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            try
            {
                var info = new FileInfo(file);
                if (!info.Exists || info.Length == 0 || info.Length > 1024 * 1024) continue;
                byte[] raw = await File.ReadAllBytesAsync(file, context.CancellationToken)
                    .ConfigureAwait(false);
                string name = Path.GetFileName(file);
                if (name.Equals("暗号.dat", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals("angou.dat", StringComparison.OrdinalIgnoreCase))
                {
                    if (SiglusKeyText.TryDecodeAngouFile(raw, out byte[] key))
                    {
                        AddCandidate(key, $"Siglus 暗号.dat 推导（{name}）", "首行文本按 CP932 循环异或固定模板");
                    }
                }
                else if (SiglusKeyText.TryDecodeKeyFile(raw, out byte[] key))
                {
                    AddCandidate(key, $"Siglus 密钥文本（{name}）", "key.txt 16 字节十六进制密钥");
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }

        if (candidates.Count == 0 && Directory.Exists(gameFolder))
        {
            string gameexe = Path.Combine(gameFolder, "Gameexe.dat");
            if (File.Exists(gameexe))
            {
                try
                {
                    await using var gameexeSource = new FileBinarySource(gameexe);
                    if (SiglusResourceKeyRecovery.TryRecover(source, gameexeSource, out byte[] key, out string evidence))
                    {
                        AddCandidate(key, "Siglus 资源级约束求解（Gameexe.dat + Scene.pck）", evidence);
                    }
                }
                catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
                {
                }
            }
        }

        notes.Add(candidates.Count > 0
            ? $"Siglus 离线密钥恢复通过：尝试 {tried} 个候选，命中 {candidates.Count} 个。"
            : $"Siglus 离线密钥恢复未命中（尝试 {tried} 个候选）；需要 SiglusEngine 静态代码模式、暗号.dat 或 key.txt 之一。");

        return Result<RuntimeKeyExtractionReport>.Ok(new RuntimeKeyExtractionReport(
            0,
            request.ExecutablePath,
            false,
            0,
            false,
            candidates,
            notes,
            "offline-siglus"));
    }

    private static async ValueTask<Result<RuntimeKeyExtractionReport>> TryHcaOfflineAsync(
        RuntimeKeyExtractionRequest request,
        OperationContext context)
    {
        var diagnostics = new List<string>();
        var candidates = new List<RuntimeKeyCandidate>();
        context.CancellationToken.ThrowIfCancellationRequested();

        var sampleResult = await TryLoadHcaSampleAsync(request, context.Limits, context.CancellationToken)
            .ConfigureAwait(false);
        if (!sampleResult.IsSuccess)
        {
            diagnostics.Add(sampleResult.Error?.Message ?? "未找到可用于校验的 CRI HCA 类型 56 样本。");
            return Result<RuntimeKeyExtractionReport>.Ok(new RuntimeKeyExtractionReport(
                0,
                request.ExecutablePath,
                false,
                0,
                false,
                candidates,
                diagnostics,
                "offline-hca"));
        }

        CriHcaKeyValidator.Sample sample = sampleResult.Value;
        if (CriHcaKeyValidator.TryKnownKey(sample, out ulong knownCode, out string knownEvidence))
        {
            candidates.Add(new RuntimeKeyCandidate(
                CriHcaKeyValidator.FormatKeyCode(knownCode),
                "HCA 公开已知密钥表",
                knownEvidence,
                0.99,
                true));
            diagnostics.Add("已通过内置公开已知密钥表匹配 CRI HCA 类型 56 样本。");
            return Result<RuntimeKeyExtractionReport>.Ok(new RuntimeKeyExtractionReport(
                0,
                request.ExecutablePath,
                false,
                0,
                false,
                candidates,
                diagnostics,
                "offline-hca"));
        }

        string folder = !string.IsNullOrWhiteSpace(request.GameFolder) && Directory.Exists(request.GameFolder)
            ? request.GameFolder
            : !string.IsNullOrWhiteSpace(request.ArchivePath)
                ? Path.GetDirectoryName(request.ArchivePath) ?? string.Empty
                : string.Empty;
        if (Directory.Exists(folder))
        {
            var recovered = await Task.Run(
                () => RecoverHcaCandidatesFromFolder(
                    folder,
                    request.ExecutablePath,
                    sample,
                    context.Limits,
                    context.CancellationToken,
                    diagnostics),
                context.CancellationToken).ConfigureAwait(false);
            candidates.AddRange(recovered);
        }

        diagnostics.Add(candidates.Count > 0
            ? "已通过 CRI HCA 音频块校验确认 hca_key 候选。"
            : "未在程序/配置中找到能通过 CRI HCA 音频块校验的 hca_key 候选。");
        return Result<RuntimeKeyExtractionReport>.Ok(new RuntimeKeyExtractionReport(
            0,
            request.ExecutablePath,
            false,
            0,
            false,
            candidates,
            diagnostics,
            "offline-hca"));
    }

    internal static IReadOnlyList<RuntimeKeyCandidate> RecoverHcaCandidatesFromFolder(
        string gameFolder,
        string? executablePath,
        CriHcaKeyValidator.Sample sample,
        ResourceLimits limits,
        CancellationToken cancellationToken,
        List<string> diagnostics)
    {
        var result = new List<RuntimeKeyCandidate>();
        if (CriHcaKeyValidator.TryKnownKey(sample, out ulong knownCode, out string knownEvidence))
        {
            result.Add(new RuntimeKeyCandidate(
                CriHcaKeyValidator.FormatKeyCode(knownCode),
                "HCA 公开已知密钥表",
                knownEvidence,
                0.99,
                true));
            return result;
        }

        var accumulator = new ScanAccumulator();
        using var prepared = new PreparedValidation { HcaSample = sample };
        var request = new RuntimeKeyExtractionRequest(
            gameFolder,
            executablePath ?? string.Empty,
            ArchivePath: null,
            "audio.cri.hca",
            "hca_key",
            "CRIWARE");
        var context = new OperationContext
        {
            CancellationToken = cancellationToken,
            Limits = limits
        };
        ScanStaticSources(request, prepared, KeyKind.HcaKeyCode, accumulator, context, diagnostics);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (RuntimeKeyCandidate hit in accumulator.RawHits)
        {
            if (!hit.Verified || !seen.Add(hit.Value)) continue;
            result.Add(hit);
        }
        return result;
    }

    private readonly record struct HcaScanRange(long Offset, long Length, bool FullBinary, int Step);

    private static long ScanHcaFile(
        string path,
        long fileLength,
        long perFileLimit,
        CriHcaKeyValidator.Sample sample,
        ScanAccumulator accumulator,
        CancellationToken ct)
    {
        var ranges = GetHcaScanRanges(path, fileLength);
        if (ranges.Count == 0) return 0;
        long scanned = 0;
        const int hcaOverlap = 64;
        byte[] buffer = ArrayPool<byte>.Shared.Rent(ChunkSize + hcaOverlap);
        try
        {
            using var stream = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                64 * 1024,
                FileOptions.SequentialScan);
            foreach (HcaScanRange range in ranges)
            {
                long rangeEnd = Math.Min(fileLength, range.Offset + range.Length);
                long position = range.Offset;
                while (position < rangeEnd && scanned < perFileLimit && !accumulator.HcaBudgetExhausted)
                {
                    ct.ThrowIfCancellationRequested();
                    if (accumulator.RawHits.Any(candidate => candidate.Verified)) break;
                    int want = (int)Math.Min(ChunkSize + hcaOverlap, Math.Min(rangeEnd - position, perFileLimit - scanned));
                    if (want <= 0) break;
                    stream.Position = position;
                    int read = stream.Read(buffer, 0, want);
                    if (read <= 0) break;
                    ScanHcaChunk(
                        buffer.AsSpan(0, read),
                        (ulong)position,
                        sample,
                        KeyKind.HcaKeyCode,
                        accumulator,
                        1,
                        ct,
                        range.FullBinary,
                        range.Step);
                    long advance = Math.Min(read, ChunkSize);
                    position += advance;
                    scanned += advance;
                }
                if (scanned >= perFileLimit || accumulator.HcaBudgetExhausted) break;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
        }
        return scanned;
    }

    private static List<HcaScanRange> GetHcaScanRanges(string path, long fileLength)
    {
        var ranges = new List<HcaScanRange>();
        int defaultStep = fileLength > 1024 * 1024 ? 8 : 4;
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.RandomAccess);
            if (fileLength >= 64)
            {
                byte[] dos = new byte[64];
                if (stream.Read(dos, 0, dos.Length) == dos.Length &&
                    dos[0] == (byte)'M' && dos[1] == (byte)'Z')
                {
                    int peOffset = BinaryPrimitives.ReadInt32LittleEndian(dos.AsSpan(0x3C));
                    if (peOffset > 0 && peOffset + 24 <= fileLength)
                    {
                        byte[] pe = new byte[24];
                        stream.Position = peOffset;
                        if (stream.Read(pe, 0, pe.Length) == pe.Length &&
                            pe[0] == (byte)'P' && pe[1] == (byte)'E' && pe[2] == 0 && pe[3] == 0)
                        {
                            int sectionCount = BinaryPrimitives.ReadUInt16LittleEndian(pe.AsSpan(6));
                            int optionalSize = BinaryPrimitives.ReadUInt16LittleEndian(pe.AsSpan(20));
                            long tableOffset = (long)peOffset + 24 + optionalSize;
                            if (sectionCount is > 0 and <= 256 &&
                                tableOffset + sectionCount * 40L <= fileLength)
                            {
                                byte[] table = new byte[sectionCount * 40];
                                stream.Position = tableOffset;
                                int got = stream.Read(table, 0, table.Length);
                                for (int i = 0; i < sectionCount && (i + 1) * 40 <= got; i++)
                                {
                                    int off = i * 40;
                                    uint rawSize = BinaryPrimitives.ReadUInt32LittleEndian(table.AsSpan(off + 16));
                                    uint rawPtr = BinaryPrimitives.ReadUInt32LittleEndian(table.AsSpan(off + 20));
                                    uint chars = BinaryPrimitives.ReadUInt32LittleEndian(table.AsSpan(off + 36));
                                    if (rawSize == 0 || rawPtr == 0 || rawPtr >= fileLength) continue;
                                    long length = Math.Min(rawSize, fileLength - rawPtr);
                                    if (length <= 0) continue;
                                    bool executable = (chars & 0x20000000u) != 0;
                                    ranges.Add(new HcaScanRange(rawPtr, length, !executable, 4));
                                }
                            }
                        }
                    }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
        }
        if (ranges.Count > 0) return ranges;
        return [new HcaScanRange(0, fileLength, true, defaultStep)];
    }

    private static bool TryAddKnownHcaKey(CriHcaKeyValidator.Sample? sample, ScanAccumulator accumulator)
    {
        if (sample is null) return false;
        if (!CriHcaKeyValidator.TryKnownKey(sample, out ulong code, out string evidence)) return false;
        accumulator.RawHits.Add(new RuntimeKeyCandidate(
            CriHcaKeyValidator.FormatKeyCode(code),
            "HCA 公开已知密钥表",
            evidence,
            0.99,
            true));
        return true;
    }

    private static async ValueTask<Result<CriHcaKeyValidator.Sample>> TryLoadHcaSampleAsync(
        RuntimeKeyExtractionRequest request,
        ResourceLimits limits,
        CancellationToken cancellationToken)
    {
        string? archivePath = null;
        if (!string.IsNullOrWhiteSpace(request.ArchivePath))
        {
            try
            {
                string full = Path.GetFullPath(request.ArchivePath);
                if (File.Exists(full)) archivePath = full;
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException
                                           or PathTooLongException or System.Security.SecurityException)
            {
            }
        }

        if (archivePath is not null)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                await using var source = new FileBinarySource(archivePath);
                var direct = CriHcaKeyValidator.TryReadSample(source, limits);
                if (direct.IsSuccess) return direct;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                                           or InvalidDataException or ArgumentException)
            {
            }
        }

        string? searchFolder = null;
        if (!string.IsNullOrWhiteSpace(request.GameFolder) && Directory.Exists(request.GameFolder))
            searchFolder = request.GameFolder;
        else if (archivePath is not null)
            searchFolder = Path.GetDirectoryName(archivePath);

        if (!string.IsNullOrWhiteSpace(searchFolder) && Directory.Exists(searchFolder))
        {
            try
            {
                var options = new EnumerationOptions
                {
                    RecurseSubdirectories = true,
                    MaxRecursionDepth = 2,
                    IgnoreInaccessible = true,
                    AttributesToSkip = FileAttributes.ReparsePoint
                };
                int inspected = 0;
                foreach (string path in Directory.EnumerateFiles(searchFolder, "*.hca", options))
                {
                    if (++inspected > 200) break;
                    cancellationToken.ThrowIfCancellationRequested();
                    try
                    {
                        await using var source = new FileBinarySource(path);
                        var sample = CriHcaKeyValidator.TryReadSample(source, limits);
                        if (sample.IsSuccess) return sample;
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                                                   or InvalidDataException or ArgumentException)
                    {
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }

            if (archivePath is not null)
            {
                var fromArchive = await TryReadHcaSampleFromArchiveAsync(archivePath, limits, cancellationToken)
                    .ConfigureAwait(false);
                if (fromArchive.IsSuccess) return fromArchive;
            }

            try
            {
                var cpkOptions = new EnumerationOptions
                {
                    RecurseSubdirectories = true,
                    MaxRecursionDepth = 2,
                    IgnoreInaccessible = true,
                    AttributesToSkip = FileAttributes.ReparsePoint
                };
                int archiveCount = 0;
                foreach (string path in Directory.EnumerateFiles(searchFolder, "*.cpk", cpkOptions))
                {
                    if (++archiveCount > 8) break;
                    cancellationToken.ThrowIfCancellationRequested();
                    var fromArchive = await TryReadHcaSampleFromArchiveAsync(path, limits, cancellationToken)
                        .ConfigureAwait(false);
                    if (fromArchive.IsSuccess) return fromArchive;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }

        return Result<CriHcaKeyValidator.Sample>.Fail(
            DiagnosticCode.MissingCompanion,
            "未找到可校验的 CRI HCA 类型 56 样本；请用 --archive 指向 HCA 文件或其归档，或把 HCA 文件放在游戏目录中。");
    }

    private static FormatRegistry? _hcaSampleRegistry;

    private static async ValueTask<Result<CriHcaKeyValidator.Sample>> TryReadHcaSampleFromArchiveAsync(
        string archivePath,
        ResourceLimits limits,
        CancellationToken cancellationToken)
    {
        try
        {
            var registry = _hcaSampleRegistry ??= CreateSampleRegistry();
            var source = new FileBinarySource(archivePath);
            var match = registry.MatchArchive(Path.GetFileName(archivePath), source, limits);
            if (match is null)
            {
                await source.DisposeAsync();
                return Result<CriHcaKeyValidator.Sample>.Fail(DiagnosticCode.MalformedData, "不是可读取的归档。");
            }
            var context = new OperationContext { CancellationToken = cancellationToken, Limits = limits };
            var opened = await match.Value.Format.OpenAsync(Path.GetFileName(archivePath), source, context)
                .ConfigureAwait(false);
            if (!opened.IsSuccess)
            {
                await source.DisposeAsync();
                return Result<CriHcaKeyValidator.Sample>.Fail(
                    opened.Error?.Code ?? DiagnosticCode.MalformedData,
                    opened.Error?.Message ?? "无法打开归档。");
            }
            await using var session = opened.Value;
            var entries = new List<ArchiveEntry>();
            await foreach (var entry in session.EnumerateEntriesAsync(context).WithCancellation(cancellationToken)
                               .ConfigureAwait(false))
            {
                entries.Add(entry);
                if (entries.Count >= 4096) break;
            }

            IEnumerable<ArchiveEntry> candidates = entries
                .Where(entry => entry.NormalizedPath.EndsWith(".hca", StringComparison.OrdinalIgnoreCase));
            if (!candidates.Any())
            {
                candidates = entries.Where(entry => entry.UnpackedSize is > 12 and <= 64L * 1024 * 1024).Take(16);
            }

            int tried = 0;
            foreach (ArchiveEntry entry in candidates)
            {
                if (++tried > 32) break;
                cancellationToken.ThrowIfCancellationRequested();
                var entrySource = await session.OpenEntrySourceAsync(entry.Id, context).ConfigureAwait(false);
                if (!entrySource.IsSuccess) continue;
                await using (entrySource.Value)
                {
                    var sample = CriHcaKeyValidator.TryReadSample(entrySource.Value, limits);
                    if (sample.IsSuccess) return sample;
                }
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                                       or InvalidDataException or ArgumentException or NotSupportedException)
        {
        }
        return Result<CriHcaKeyValidator.Sample>.Fail(DiagnosticCode.MissingCompanion, "归档中未找到可校验的 HCA 样本。");
    }

    private static FormatRegistry CreateSampleRegistry()
    {
        var registry = new FormatRegistry();
        ClassicEngineRegistration.Register(
            format => registry.AddArchiveFormat(format),
            decoder => registry.AddImageDecoder(decoder),
            reader => registry.AddSpriteMetadataReader(reader),
            decoder => registry.AddAudioDecoder(decoder),
            decoder => registry.AddTextDecoder(decoder),
            provider => registry.AddAnimationProvider(provider));
        ModernEngineRegistration.Register(
            format => registry.AddArchiveFormat(format),
            decoder => registry.AddImageDecoder(decoder),
            decoder => registry.AddAudioDecoder(decoder));
        return registry;
    }

    private static IReadOnlyList<string> EnumerateExecutableCandidates(
        RuntimeKeyExtractionRequest request,
        int max)
    {
        var paths = new List<string>();
        if (!string.IsNullOrWhiteSpace(request.ExecutablePath) &&
            File.Exists(request.ExecutablePath))
        {
            paths.Add(Path.GetFullPath(request.ExecutablePath));
        }

        string gameFolder = request.GameFolder;
        if (string.IsNullOrWhiteSpace(gameFolder) && !string.IsNullOrWhiteSpace(request.ArchivePath))
            gameFolder = Path.GetDirectoryName(request.ArchivePath) ?? string.Empty;

        if (Directory.Exists(gameFolder))
        {
            try
            {
                paths.AddRange(Directory.EnumerateFiles(gameFolder, "*.exe", SearchOption.TopDirectoryOnly)
                    .Where(path => !IsHelperExecutable(Path.GetFileName(path)))
                    .OrderByDescending(path =>
                    {
                        try { return new FileInfo(path).Length; }
                        catch { return 0L; }
                    })
                    .ThenBy(path => path, StringComparer.OrdinalIgnoreCase));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }

        return paths
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(Math.Max(1, max))
            .ToArray();
    }

    private static bool IsHelperExecutable(string name) =>
        name.StartsWith("unins", StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith("vcredist", StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith("dxsetup", StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith("setup", StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith("crash", StringComparison.OrdinalIgnoreCase);

    private static IEnumerable<string> EnumerateSiglusKeyFiles(string gameFolder)
    {
        if (string.IsNullOrWhiteSpace(gameFolder) || !Directory.Exists(gameFolder)) yield break;
        string[] names = ["暗号.dat", "angou.dat", "key.txt", "siglus_key.txt"];

        List<string> files;
        try
        {
            files = Directory.EnumerateFiles(gameFolder, "*", SearchOption.AllDirectories)
                .Where(path => names.Any(n =>
                    string.Equals(Path.GetFileName(path), n, StringComparison.OrdinalIgnoreCase)))
                .OrderBy(path =>
                {
                    string dir = Path.GetDirectoryName(path) ?? string.Empty;
                    int depth = dir.Count(ch => ch == Path.DirectorySeparatorChar);
                    int rootDepth = Path.GetFullPath(gameFolder)
                        .Count(ch => ch == Path.DirectorySeparatorChar);
                    return depth - rootDepth;
                })
                .ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            yield break;
        }
        foreach (string file in files) yield return file;
    }

    public async ValueTask<Result<RuntimeKeyExtractionReport>> ScanProcessAsync(
        int processId,
        RuntimeKeyExtractionRequest request,
        OperationContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!OperatingSystem.IsWindows())
        {
            return Result<RuntimeKeyExtractionReport>.Fail(
                DiagnosticCode.UnsupportedFormat,
                "运行时密钥提取目前仅支持 Windows。");
        }

        return await Task.Run(() => ScanProcessCore(processId, request, context), context.CancellationToken)
            .ConfigureAwait(false);
    }

    private static Result<RuntimeKeyExtractionReport> ScanProcessCore(
        int processId,
        RuntimeKeyExtractionRequest request,
        OperationContext context,
        IReadOnlyList<RuntimeProbeStackSnapshot>? snapshots = null,
        string strategy = "memory-scan",
        int instrumentationEvents = 0,
        IReadOnlyList<string>? inheritedDiagnostics = null)
    {
        var ct = context.CancellationToken;
        if (!OperatingSystem.IsWindows())
        {
            return Result<RuntimeKeyExtractionReport>.Fail(
                DiagnosticCode.UnsupportedVariant,
                "进程内存扫描依赖 Win32 API，需要 Windows。");
        }
        using var prepared = PrepareValidation(request, context.Limits);
        var diagnostics = new List<string>();
        if (inheritedDiagnostics is not null) diagnostics.AddRange(inheritedDiagnostics);
        diagnostics.AddRange(prepared.Notes);
        var kind = ClassifyKeyKind(request);

        using SafeProcessHandle handle = OpenProcessHandle(processId);
        if (handle.IsInvalid)
        {
            int error = Marshal.GetLastWin32Error();
            string hint = error is 5
                ? "访问被拒绝。若游戏以管理员身份运行，请同样以管理员身份运行 GalForge；或先手动启动游戏后再点击提取。"
                : new Win32Exception(error).Message;
            return Result<RuntimeKeyExtractionReport>.Fail(
                DiagnosticCode.IoError,
                $"无法以只读方式打开游戏进程（PID {processId}）：{hint}");
        }

        var regions = EnumerateReadableRegions(handle, processId);
        var accumulator = new ScanAccumulator();
        bool hcaResolved = kind == KeyKind.HcaKeyCode && TryAddKnownHcaKey(prepared.HcaSample, accumulator);
        if (hcaResolved)
            diagnostics.Add("已通过 CRI HCA 内置公开已知密钥表匹配音频块样本。");
        else
            ScanStaticSources(request, prepared, kind, accumulator, context, diagnostics);
        if (!hcaResolved && kind == KeyKind.HcaKeyCode && accumulator.RawHits.Any(candidate => candidate.Verified))
        {
            hcaResolved = true;
            diagnostics.Add("已在静态程序/配置扫描中验证 HCA 密钥，跳过进程内存扫描。");
        }
        if (!hcaResolved && snapshots is { Count: > 0 })
            ScanTraceSnapshots(snapshots, prepared, kind, accumulator, ct);
        bool collectSeeds = request.FormatId.Equals("archive.xp3", StringComparison.OrdinalIgnoreCase) &&
                            prepared.Xp3Plan is not null;
        long budget = Math.Clamp(request.MaxScanBytes, 16L * 1024 * 1024, 4L * 1024 * 1024 * 1024);
        long scanned = 0;
        bool budgetReached = false;
        byte[] buffer = ArrayPool<byte>.Shared.Rent(ChunkSize + Overlap);

        try
        {
            foreach (var region in hcaResolved ? regions.GetRange(0, 0) : regions)
            {
                ct.ThrowIfCancellationRequested();
                if (kind == KeyKind.HcaKeyCode &&
                    (accumulator.HcaBudgetExhausted || accumulator.RawHits.Any(candidate => candidate.Verified)))
                {
                    break;
                }
                if (scanned >= budget)
                {
                    budgetReached = true;
                    break;
                }

                ulong regionPos = 0;
                while (regionPos < region.Size)
                {
                    ct.ThrowIfCancellationRequested();
                    if (kind == KeyKind.HcaKeyCode &&
                        (accumulator.HcaBudgetExhausted || accumulator.RawHits.Any(candidate => candidate.Verified)))
                    {
                        break;
                    }
                    long remainingBudget = budget - scanned;
                    if (remainingBudget <= 0)
                    {
                        budgetReached = true;
                        break;
                    }

                    ulong remainingRegion = region.Size - regionPos;
                    int countedOverlap = regionPos == 0 ? 0 : Overlap;
                    int want = (int)Math.Min((ulong)(ChunkSize + Overlap), remainingRegion);
                    want = (int)Math.Min(want, remainingBudget + Overlap);
                    if (want <= 0) break;

                    ulong address = region.BaseAddress + regionPos;
                    if (!ReadProcessMemory(handle, (nuint)address, buffer, (nuint)want, out nuint read) || read == 0)
                    {
                        break;
                    }

                    int got = (int)Math.Min(read, (nuint)want);
                    ScanChunk(buffer.AsSpan(0, got), address, 0, kind, prepared.SiglusSample,
                        accumulator, region.Priority, ct, collectSeeds, region.Priority == 0, false,
                        prepared.HcaSample);
                    long newlyScanned = Math.Max(0, got - countedOverlap);
                    scanned += newlyScanned;
                    context.Progress?.Report(new OperationProgress(
                        "扫描游戏进程内存",
                        scanned,
                        budget,
                        $"已扫描 {FormatBytes(scanned)}"));

                    if (got < ChunkSize + Overlap) break;
                    regionPos += ChunkSize;
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
        }
        diagnostics.Add($"已只读扫描 {FormatBytes(scanned)}（{regions.Count} 个可读内存区域）。");
        if (budgetReached)
        {
            diagnostics.Add($"达到扫描上限 {FormatBytes(budget)}；可提高上限或直接重试。");
        }
        var candidates = ValidateCollectedCandidates(
            request, prepared, kind, accumulator, context.Limits, ct, diagnostics);

        if (candidates.Count == 0)
        {
            if (HasRuntimeCandidateValidator(request.FormatId))
            {
                diagnostics.Add($"未找到能通过 {request.FormatId} 校验的 {request.KeyName} 候选密钥。");
            }
            else
            {
                diagnostics.Add(
                    $"GalForge 尚无 {request.FormatId} 的内置密钥校验器；本次只读扫描未能确认 {request.KeyName} 候选是否正确。");
            }
        }

        bool processExited;
        try
        {
            using var process = Process.GetProcessById(processId);
            processExited = process.HasExited;
        }
        catch
        {
            processExited = true;
        }
        if (processExited)
        {
            diagnostics.Add("扫描期间或扫描后检测到游戏进程已退出；候选结果可能不完整。");
            if (candidates.Count == 0)
            {
                return Result<RuntimeKeyExtractionReport>.Fail(
                    DiagnosticCode.IoError,
                    "游戏进程在密钥扫描完成前退出，未能得到可验证候选。请保持游戏运行或增大启动等待时间后重试。",
                    detail: string.Join(" ", diagnostics));
            }
        }

        return Result<RuntimeKeyExtractionReport>.Ok(new RuntimeKeyExtractionReport(
            processId,
            request.ExecutablePath,
            false,
            scanned,
            budgetReached,
            candidates,
            diagnostics,
            strategy,
            instrumentationEvents));
    }

    internal static bool HasRuntimeCandidateValidator(string formatId) =>
        formatId.ToLowerInvariant() is
            "archive.siglus.pck" or
            "archive.catsystem2.int" or
            "archive.entis.noa" or
            "media.rpgmaker" or
            "archive.xp3" or
            "archive.lucifen.lpk" or
            "audio.cri.hca";

    private static bool HasXp3PrefixExtension(string name) =>
        Path.GetExtension(name).ToLowerInvariant() is
            ".png" or ".jpg" or ".jpeg" or ".ogg" or ".wav" or ".tlg" or ".psd" or
            ".tjs" or ".ks" or ".txt" or ".csv" or ".json" or ".xml" or ".ini" or
            ".bmp" or ".webp" or ".zip" or ".xp3";

    private static List<RuntimeKeyCandidate> ValidateCollectedCandidates(
        RuntimeKeyExtractionRequest request,
        PreparedValidation prepared,
        KeyKind kind,
        ScanAccumulator accumulator,
        ResourceLimits limits,
        CancellationToken ct,
        List<string> diagnostics)
    {
        var verified = new List<RuntimeKeyCandidate>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AddVerified(RuntimeKeyCandidate candidate)
        {
            if (seen.Add(candidate.Value)) verified.Add(candidate);
        }

        foreach (var raw in accumulator.RawHits) AddVerified(raw);

        string formatId = request.FormatId.ToLowerInvariant();
        string keyName = request.KeyName.ToLowerInvariant();

        if (kind == KeyKind.HexKey || keyName is "xp3_xor_key" or "siglus_key" or "encryptionkey")
        {
            var hexList = accumulator.HexTokens
                .Select(kv => (Value: NormalizeHex(kv.Key), kv.Value.Source, kv.Value.Count, kv.Value.LocationPriority))
                .Where(x => x.Value.Length is >= 2 and <= 8192 && x.Value.All(Uri.IsHexDigit))
                .GroupBy(x => x.Value, StringComparer.OrdinalIgnoreCase)
                .Select(g => g.OrderBy(x => x.LocationPriority).ThenByDescending(x => x.Count).First())
                .OrderByDescending(x => x.Value.Length)
                .ThenBy(x => x.LocationPriority)
                .ThenByDescending(x => x.Count)
                .Take(formatId == "archive.xp3" ? 200 : 20_000)
                .ToList();

            int hexValidated = 0;
            foreach (var candidate in hexList)
            {
                ct.ThrowIfCancellationRequested();
                if (verified.Any(item => item.IsStronglyVerified)) break;
                if (++hexValidated > 10_000) break;
                var validation = ValidateCandidate(
                    candidate.Value, formatId, keyName, prepared, limits, ct);
                if (validation.IsValid)
                {
                    AddVerified(new RuntimeKeyCandidate(
                        candidate.Value,
                        candidate.Source,
                        validation.Evidence,
                        validation.Confidence,
                        true,
                        candidate.Count));
                    if (validation.IsStronglyVerified) break;
                }
            }

            if (formatId == "archive.xp3" && keyName == "xp3_xor_key" &&
                prepared.ArchivePath is not null && verified.Count == 0)
            {
                for (int b = 0; b <= 255; b++)
                {
                    ct.ThrowIfCancellationRequested();
                    string value = b.ToString("X2");
                    if (seen.Contains(value)) continue;
                    var validation = ValidateCandidate(value, formatId, keyName, prepared, limits, ct);
                    if (validation.IsValid)
                    {
                        AddVerified(new RuntimeKeyCandidate(
                            value,
                            "XOR 穷举",
                            validation.Evidence,
                            validation.Confidence,
                            true));
                        break;
                    }
                }
            }

            if (verified.Count == 0 && hexList.Count > 0)
            {
                string unverifiedEvidence = prepared.Xp3Plan?.Hxv4 is not null
                    ? "未通过封包结构校验：该 XP3 使用 HXV4 索引保护，普通 XOR/种子方案不适用"
                    : prepared.ArchivePath is null
                        ? "未验证：未提供可校验封包，仅为内存中发现的十六进制候选"
                        : "未通过封包结构校验，仅供参考";
                foreach (var candidate in hexList.Take(8))
                {
                    AddVerified(new RuntimeKeyCandidate(
                        candidate.Value,
                        candidate.Source,
                        unverifiedEvidence,
                        0.4,
                        false,
                        candidate.Count));
                }
                diagnostics.Add("没有候选密钥通过封包校验；已返回少量未验证候选，请谨慎使用。");
            }
        }

        if (kind is KeyKind.Passphrase or KeyKind.Generic)
        {
            var strings = accumulator.StringTokens
                .Where(kv => kv.Key.Length is >= 2 and <= MaxTokenLength && HasAlphaNumeric(kv.Key))
                .OrderBy(kv => kv.Value.LocationPriority)
                .ThenBy(kv => kv.Value.HighConfidence ? 0 : 1)
                .ThenBy(kv => PassphrasePriority(kv.Key))
                .ThenByDescending(kv => kv.Value.Count)
                .ThenBy(kv => kv.Key.Length)
                .Take(MaxStringCandidates)
                .ToList();

            int validated = 0;
            foreach (var (value, stat) in strings)
            {
                ct.ThrowIfCancellationRequested();
                if (++validated > 80_000) break;
                var validation = ValidateCandidate(value, formatId, keyName, prepared, limits, ct);
                if (validation.IsValid)
                {
                    AddVerified(new RuntimeKeyCandidate(
                        value,
                        stat.Source,
                        validation.Evidence,
                        validation.Confidence,
                        true,
                        stat.Count));
                    if (validation.IsStronglyVerified || verified.Count >= 3) break;
                }
            }

            if (verified.Count == 0 && prepared.ArchivePath is null && strings.Count > 0)
            {
                foreach (var (value, stat) in strings.Take(8))
                {
                    AddVerified(new RuntimeKeyCandidate(
                        value,
                        stat.Source,
                        "未验证：未提供可校验封包，仅为内存中发现的字符串候选",
                        0.35,
                        false,
                        stat.Count));
                }
                diagnostics.Add("未提供可校验封包，返回的字符串候选尚未验证。");
            }
        }

        if (kind == KeyKind.JsonScheme)
        {
            foreach (string json in accumulator.JsonTokens)
            {
                ct.ThrowIfCancellationRequested();
                var validation = ValidateCandidate(json, formatId, keyName, prepared, limits, ct);
                if (validation.IsValid)
                {
                    AddVerified(new RuntimeKeyCandidate(
                        json,
                        "ASCII/UTF-16 JSON 字符串",
                        validation.Evidence,
                        validation.Confidence,
                        true));
                    if (verified.Count >= 4) break;
                }
            }
        }

        if (formatId == "archive.xp3" &&
            prepared.Xp3Plan is { Files.Count: > 0, Hxv4: null } xp3Plan &&
            !verified.Any(candidate => candidate.IsStronglyVerified))
        {
            bool supportsPrefixProbe = xp3Plan.Files.Any(file => HasXp3PrefixExtension(file.Name));
            ulong minimumSeed = 1;
            var seedCandidates = accumulator.DwordTokens
                .Where(pair => pair.Key >= minimumSeed)
                .OrderBy(pair => pair.Value.LocationPriority)
                .ThenByDescending(pair => pair.Value.Count)
                .Concat(
                    accumulator.BroadDwordTokens
                        .Where(pair => pair.Key >= minimumSeed &&
                                       !accumulator.DwordTokens.ContainsKey(pair.Key))
                        .OrderBy(pair => pair.Value.LocationPriority)
                        .ThenByDescending(pair => pair.Value.Count))
                .Take(80_000)
                .ToList();
            int checkedForUnknownPrefix = 0;
            foreach (string profile in new[] { "akabei", "mado" })
            {
                foreach (var (seed, stat) in seedCandidates)
                {
                    ct.ThrowIfCancellationRequested();
                    if (verified.Any(candidate => candidate.IsStronglyVerified)) break;
                    if (!supportsPrefixProbe)
                    {
                        if (++checkedForUnknownPrefix > 512) break;
                    }
                    else
                    {
                        var prefix = Xp3SchemeValidator.ValidateSeed(
                            xp3Plan,
                            profile,
                            seed,
                            quickOnly: true);
                        if (!prefix.IsValid) continue;
                    }

                    var validation = Xp3SchemeValidator.ValidateSeed(xp3Plan, profile, seed);
                    if (!validation.IsValid) continue;
                    string scheme = Xp3SchemeValidator.SerializeSeedScheme(profile, seed);
                    AddVerified(new RuntimeKeyCandidate(
                        scheme,
                        $"{stat.Source} · 32 位种子",
                        $"{profile} 种子 0x{seed:X8}：{validation.Evidence}",
                        validation.Confidence,
                        true,
                        stat.Count));
                    break;
                }
            }

            if (seedCandidates.Count > 0 && !verified.Any(candidate => candidate.IsStronglyVerified))
            {
                diagnostics.Add(
                    $"已对 {seedCandidates.Count} 个 32 位内存候选执行 Akabei/Mado 种子校验，未通过 Adler-32。");
            }
        }

        if (kind == KeyKind.HcaKeyCode && prepared.HcaSample is null)
        {
            diagnostics.Add("未找到可用于校验的 CRI HCA 类型 56 样本；请通过 --archive 指向 HCA 文件或其归档，或把 HCA 文件放在游戏目录中。");
        }
        if (kind == KeyKind.HcaKeyCode && accumulator.HcaBudgetExhausted)
        {
            diagnostics.Add("CRI HCA 候选密钥扫描达到本次上限；可对更小的程序/配置文件重试，或改用手动密钥。");
        }

        return verified
            .OrderByDescending(c => c.Verified)
            .ThenByDescending(c => c.Confidence)
            .ThenByDescending(c => c.Occurrences)
            .Take(MaxCandidatesReturned)
            .ToList();
    }

    private static RuntimeKeyValidation ValidateCandidate(
        string value,
        string formatId,
        string keyName,
        PreparedValidation prepared,
        ResourceLimits limits,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        switch (formatId)
        {
            case "archive.siglus.pck":
                return prepared.SiglusSample is { } sample
                    ? SiglusSceneKeyValidator.ValidateHex(sample, value)
                    : RuntimeKeyValidation.Invalid;
            case "archive.catsystem2.int":
                return prepared.CatSystem2Source is { } source
                    ? CatSystem2KeyValidator.Validate(source, value, limits)
                    : RuntimeKeyValidation.Invalid;
            case "archive.entis.noa":
                if (prepared.EntisNoaSource is null)
                    return RuntimeKeyValidation.Invalid;
                return EntisNoaKeyValidator.Validate(
                    prepared.EntisNoaSource,
                    value,
                    new OperationContext { CancellationToken = ct, Limits = limits });
            case "media.rpgmaker":
                return prepared.RpgMakerSample is { } rpgSample
                    ? RpgMakerKeyValidator.ValidateMediaHeader(rpgSample, value)
                    : RuntimeKeyValidation.Invalid;
            case "archive.xp3":
                if (prepared.Xp3Plan is { Files.Count: > 0 } plan)
                {
                    if (value.TrimStart().StartsWith('{'))
                        return Xp3SchemeValidator.ValidateScheme(plan, value);
                    if (keyName.Contains("xor", StringComparison.OrdinalIgnoreCase))
                        return Xp3SchemeValidator.ValidateXor(plan, value);
                }
                if (prepared.ArchivePath is null) return RuntimeKeyValidation.Invalid;
                return ValidateWithArchiveFormatAsync(
                    new Xp3ArchiveFormat(),
                    keyName.Contains("cxdec", StringComparison.Ordinal) ? "xp3_cxdec_scheme" : "xp3_xor_key",
                    value,
                    prepared.ArchivePath,
                    limits,
                    ct).GetAwaiter().GetResult();
            case "archive.lucifen.lpk":
                if (prepared.ArchivePath is null) return RuntimeKeyValidation.Invalid;
                return ValidateWithArchiveFormatAsync(
                    new LucifenLpkArchiveFormat(),
                    "lpk_scheme",
                    value,
                    prepared.ArchivePath,
                    limits,
                    ct).GetAwaiter().GetResult();
            case "audio.cri.hca":
                return prepared.HcaSample is { } hcaSample
                    ? CriHcaKeyValidator.ValidateHex(hcaSample, value)
                    : RuntimeKeyValidation.Invalid;
            default:
                return RuntimeKeyValidation.Invalid;
        }
    }

    private static async ValueTask<RuntimeKeyValidation> ValidateWithArchiveFormatAsync(
        IArchiveFormat format,
        string keyName,
        string keyValue,
        string archivePath,
        ResourceLimits limits,
        CancellationToken ct)
    {
        try
        {
            var keys = new DictionaryKeyMaterialProvider();
            keys.SetForEngine(format.FormatId, keyName, keyValue);
            var ctx = new OperationContext
            {
                CancellationToken = ct,
                Limits = limits,
                Keys = keys
            };

            var source = new FileBinarySource(archivePath);
            var open = await format.OpenAsync(Path.GetFileName(archivePath), source, ctx).ConfigureAwait(false);
            if (!open.IsSuccess)
            {
                await source.DisposeAsync().ConfigureAwait(false);
                return RuntimeKeyValidation.Invalid;
            }

            await using var session = open.Value;
            bool xp3ProtectedEntryValidated = false;
            await foreach (var entry in session.EnumerateEntriesAsync(ctx).WithCancellation(ct).ConfigureAwait(false))
            {
                bool isXp3ProtectedEntry = format.FormatId == "archive.xp3" &&
                    entry.Metadata?.TryGetValue("xp3.protected", out var protectedMarker) == true &&
                    string.Equals(protectedMarker, "true", StringComparison.OrdinalIgnoreCase);
                if (format.FormatId == "archive.xp3" && !isXp3ProtectedEntry)
                {
                    continue;
                }
                if (format.FormatId == "archive.xp3" &&
                    (entry.Metadata?.TryGetValue("xp3.integrityHash", out var integrityHash) != true ||
                     !string.Equals(integrityHash, "adlr", StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }
                if ((entry.Capabilities & ArchiveEntryCapabilities.Extract) == 0)
                {
                    continue;
                }
                var entrySource = await session.OpenEntrySourceAsync(entry.Id, ctx).ConfigureAwait(false);
                if (!entrySource.IsSuccess)
                {
                    await source.DisposeAsync().ConfigureAwait(false);
                    return RuntimeKeyValidation.Invalid;
                }
                await using (entrySource.Value)
                {
                    // Reading first extractable entry forces protected-entry transforms
                    // (including XP3/Xor and control blocks) to execute and verify.
                    await entrySource.Value.ReadAllBytesBoundedAsync(
                        limits.MaxExtractionBytes,
                        ct).ConfigureAwait(false);
                }
                xp3ProtectedEntryValidated = isXp3ProtectedEntry;
                return new RuntimeKeyValidation(true, true, $"{format.DisplayName} 封包索引与受保护条目解密校验通过", 0.99);
            }
            if (format.FormatId == "archive.xp3" && !xp3ProtectedEntryValidated)
            {
                await source.DisposeAsync().ConfigureAwait(false);
                return RuntimeKeyValidation.Invalid;
            }
            return RuntimeKeyValidation.Invalid;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return RuntimeKeyValidation.Invalid;
        }
    }

    private static void ScanChunk(
        ReadOnlySpan<byte> data,
        ulong absoluteAddress,
        int scanStart,
        KeyKind kind,
        SiglusSceneKeyValidator.Sample? siglusSample,
        ScanAccumulator accumulator,
        int locationPriority,
        CancellationToken ct,
        bool collectSeeds = false,
        bool collectAllDwords = false,
        bool broadSeeds = false,
        CriHcaKeyValidator.Sample? hcaSample = null)
    {
        if (data.Length < 8) return;
        if (hcaSample is not null)
        {
            ScanHcaChunk(data, absoluteAddress, hcaSample, kind, accumulator, locationPriority, ct, true, 4);
            if (kind == KeyKind.HcaKeyCode) return;
        }

        // Raw 16-byte Siglus key scan, checking every 4-byte aligned window.
        if (siglusSample is { Data.Length: >= 8 } sample)
        {
            uint k0 = BinaryPrimitives.ReadUInt32LittleEndian(sample.Data.AsSpan(0, 4));
            uint k1 = BinaryPrimitives.ReadUInt32LittleEndian(sample.Data.AsSpan(4, 4));
            uint e0 = BinaryPrimitives.ReadUInt32LittleEndian(SiglusCrypto.EasyTable.AsSpan(0, 4));
            uint e1 = BinaryPrimitives.ReadUInt32LittleEndian(SiglusCrypto.EasyTable.AsSpan(4, 4));
            int start = scanStart + AlignmentPadding(absoluteAddress + (ulong)scanStart, 4);
            int maxArc = (int)Math.Min(sample.Data.Length, sample.EntryLength);
            for (int i = start; i + 16 <= data.Length; i += 4)
            {
                if ((i & 0xFFFF) == 0) ct.ThrowIfCancellationRequested();
                uint arc0 = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(i, 4)) ^ k0;
                uint arc1 = arc0 ^ e0;
                if (!(arc0 >= 9 && arc0 <= (uint)maxArc) &&
                    !(arc1 >= 9 && arc1 <= (uint)maxArc)) continue;
                uint org0 = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(i + 4, 4)) ^ k1;
                uint org1 = org0 ^ e1;
                if (!(org0 >= 32 && org0 <= 64u * 1024 * 1024) &&
                    !(org1 >= 32 && org1 <= 64u * 1024 * 1024)) continue;

                string keyHex = Convert.ToHexString(data.Slice(i, 16));
                if (!accumulator.SeenRawKeys.Add(keyHex)) continue;
                var validation = SiglusSceneKeyValidator.Validate(sample, data.Slice(i, 16));
                if (!validation.IsValid) continue;
                accumulator.RawHits.Add(new RuntimeKeyCandidate(
                    keyHex,
                    "16 字节内存块",
                    validation.Evidence,
                    validation.Confidence,
                    true));
                if (accumulator.RawHits.Count >= 8) break;
            }
        }

        if (collectSeeds)
            ScanSeedValues(
                data,
                absoluteAddress,
                accumulator,
                locationPriority,
                collectAllDwords,
                broadSeeds,
                ct);
        ScanAsciiRuns(data, kind, accumulator, locationPriority, ct);
        ScanUtf16Runs(data, kind, accumulator, locationPriority, ct);
    }

    private static void ScanStaticSources(
        RuntimeKeyExtractionRequest request,
        PreparedValidation prepared,
        KeyKind kind,
        ScanAccumulator accumulator,
        OperationContext context,
        List<string> diagnostics)
    {
        var paths = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AddPath(string path)
        {
            try
            {
                string full = Path.GetFullPath(path);
                if (File.Exists(full) && seen.Add(full)) paths.Add(full);
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException
                                           or PathTooLongException or System.Security.SecurityException)
            {
            }
        }

        if (!string.IsNullOrWhiteSpace(request.ExecutablePath))
            AddPath(request.ExecutablePath);

        if (Directory.Exists(request.GameFolder))
        {
            try
            {
                var options = new EnumerationOptions
                {
                    RecurseSubdirectories = true,
                    MaxRecursionDepth = 2,
                    IgnoreInaccessible = true,
                    AttributesToSkip = FileAttributes.ReparsePoint
                };
                var binaryPaths = new List<string>();
                var textPaths = new List<string>();
                int inspected = 0;
                foreach (string file in Directory.EnumerateFiles(request.GameFolder, "*", options))
                {
                    if (++inspected > 20_000 || (binaryPaths.Count >= 48 && textPaths.Count >= 48)) break;
                    string extension = Path.GetExtension(file).ToLowerInvariant();
                    if (extension is ".exe" or ".dll" or ".tpm")
                    {
                        if (binaryPaths.Count < 48) binaryPaths.Add(file);
                    }
                    else if (extension is ".tjs" or ".ks" or ".txt" or ".ini" or ".cfg" or ".json" or ".xml" or ".sig")
                    {
                        if (textPaths.Count < 48) textPaths.Add(file);
                    }
                }
                string rootFull = Path.GetFullPath(request.GameFolder);
                int DepthOf(string filePath)
                {
                    string rel = Path.GetRelativePath(rootFull, filePath);
                    int depth = 0;
                    foreach (char ch in rel)
                        if (ch == Path.DirectorySeparatorChar || ch == Path.AltDirectorySeparatorChar) depth++;
                    return depth;
                }
                binaryPaths.Sort((a, b) =>
                {
                    int byDepth = DepthOf(a).CompareTo(DepthOf(b));
                    return byDepth != 0 ? byDepth : StringComparer.OrdinalIgnoreCase.Compare(a, b);
                });
                foreach (string file in binaryPaths)
                {
                    if (paths.Count >= 48) break;
                    AddPath(file);
                }
                foreach (string file in textPaths)
                {
                    if (paths.Count >= 48) break;
                    AddPath(file);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }

        if (paths.Count == 0) return;
        int filesScanned = 0;
        long totalScanned = 0;
        long totalLimit = MaxStaticScanBytes;
        byte[] buffer = ArrayPool<byte>.Shared.Rent(ChunkSize + Overlap);
        bool collectSeeds = request.FormatId.Equals("archive.xp3", StringComparison.OrdinalIgnoreCase);
        try
        {
            foreach (string path in paths)
            {
                context.CancellationToken.ThrowIfCancellationRequested();
                if (totalScanned >= totalLimit) break;
                if (kind == KeyKind.HcaKeyCode &&
                    (accumulator.HcaBudgetExhausted || accumulator.RawHits.Any(c => c.Verified)))
                {
                    break;
                }
                try
                {
                    var info = new FileInfo(path);
                    if (info.Length <= 0 || info.Length > 64L * 1024 * 1024) continue;
                    string extension = info.Extension.ToLowerInvariant();
                    bool isExecutable = path.Equals(request.ExecutablePath, StringComparison.OrdinalIgnoreCase);
                    bool isBinary = isExecutable || extension is ".dll" or ".tpm";
                    bool isTpm = extension == ".tpm";
                    long perFileLimit = isExecutable ? 64L * 1024 * 1024 :
                        isBinary ? 32L * 1024 * 1024 :
                        extension == ".sig" ? 2L * 1024 * 1024 :
                        8L * 1024 * 1024;
                    if (kind == KeyKind.HcaKeyCode && prepared.HcaSample is { } hcaSample &&
                        extension is ".exe" or ".dll" or ".tpm" or ".tjs" or ".ks" or ".txt"
                            or ".ini" or ".cfg" or ".json" or ".xml" or ".sig")
                    {
                        long scanned = ScanHcaFile(
                            path,
                            info.Length,
                            perFileLimit,
                            hcaSample,
                            accumulator,
                            context.CancellationToken);
                        totalScanned += Math.Min(scanned, perFileLimit);
                        filesScanned++;
                        continue;
                    }
                    if (extension is ".exe" or ".dll" or ".tpm" or ".tjs" or ".ks" or ".txt"
                        or ".ini" or ".cfg" or ".json" or ".xml" or ".sig")
                    {
                        using var stream = new FileStream(
                            path,
                            FileMode.Open,
                            FileAccess.Read,
                            FileShare.ReadWrite | FileShare.Delete,
                            64 * 1024,
                            FileOptions.SequentialScan);
                        long fileScanned = 0;
                        while (fileScanned < info.Length &&
                               fileScanned < perFileLimit &&
                               totalScanned < totalLimit)
                        {
                            context.CancellationToken.ThrowIfCancellationRequested();
                            int want = (int)Math.Min(
                                ChunkSize + Overlap,
                                Math.Min(info.Length - fileScanned, perFileLimit - fileScanned));
                            if (want <= 0) break;
                            stream.Position = fileScanned;
                            int read = stream.Read(buffer, 0, want);
                            if (read <= 0) break;
                            ScanChunk(
                                buffer.AsSpan(0, read),
                                (ulong)fileScanned,
                                0,
                                kind,
                                prepared.SiglusSample,
                                accumulator,
                                isBinary ? 1 : 3,
                                context.CancellationToken,
                                collectSeeds,
                                collectAllDwords: isExecutable || isTpm,
                                broadSeeds: true,
                                hcaSample: prepared.HcaSample);
                            fileScanned += Math.Min(read, ChunkSize);
                            totalScanned += read;
                        }
                        filesScanned++;
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                                               or ArgumentException or NotSupportedException)
                {
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
        }
        diagnostics.Add(
            $"已静态扫描 {filesScanned} 个程序/配置/TPM 文件（{FormatBytes(totalScanned)}）。");
    }

    private static void ScanTraceSnapshots(
        IReadOnlyList<RuntimeProbeStackSnapshot> snapshots,
        PreparedValidation prepared,
        KeyKind kind,
        ScanAccumulator accumulator,
        CancellationToken ct)
    {
        bool collectSeeds = prepared.Xp3Plan is not null;
        foreach (RuntimeProbeStackSnapshot snapshot in snapshots)
        {
            ct.ThrowIfCancellationRequested();
            ScanChunk(
                snapshot.Data,
                snapshot.StackAddress,
                0,
                kind,
                prepared.SiglusSample,
                accumulator,
                0,
                ct,
                collectSeeds,
                collectAllDwords: true,
                hcaSample: prepared.HcaSample);
        }
    }

    private static void ScanSeedValues(
        ReadOnlySpan<byte> data,
        ulong absoluteAddress,
        ScanAccumulator accumulator,
        int locationPriority,
        bool collectAllDwords,
        bool broadSeeds,
        CancellationToken ct)
    {
        if (collectAllDwords)
        {
            int aligned = AlignmentPadding(absoluteAddress, 4);
            for (int i = aligned; i + 4 <= data.Length; i += 4)
            {
                uint value = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(i, 4));
                accumulator.AddDword(
                    value,
                    "32 位二进制候选",
                    Math.Min(8, locationPriority + 2),
                    broad: true);
            }
        }

        ScanNumericSeedStrings(data, accumulator, locationPriority, broadSeeds, ct);

        foreach (byte[] marker in SeedContextMarkers)
        {
            int searchFrom = 0;
            while (searchFrom + marker.Length <= data.Length)
            {
                int found = data[searchFrom..].IndexOf(marker);
                if (found < 0) break;
                int position = searchFrom + found;
                int from = Math.Max(0, position - 256);
                int to = Math.Min(data.Length, position + 768);
                int aligned = from + AlignmentPadding(absoluteAddress + (ulong)from, 4);
                for (int i = aligned; i + 4 <= to; i += 4)
                {
                    uint value = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(i, 4));
                    accumulator.AddDword(
                        value,
                        "密钥上下文 32 位候选",
                        Math.Max(0, locationPriority - 1),
                        broad: broadSeeds);
                    uint low = value & 0xFFFF;
                    if (low != 0)
                        accumulator.AddDword(
                            low,
                            "密钥上下文 16 位候选",
                            locationPriority + 8,
                            broad: broadSeeds);
                    uint high = value >> 16;
                    if (high != 0)
                        accumulator.AddDword(
                            high,
                            "密钥上下文 16 位候选",
                            locationPriority + 8,
                            broad: broadSeeds);
                }
                searchFrom = position + Math.Max(1, marker.Length);
                ct.ThrowIfCancellationRequested();
            }
        }
    }

    private static void ScanNumericSeedStrings(
        ReadOnlySpan<byte> data,
        ScanAccumulator accumulator,
        int locationPriority,
        bool broadSeeds,
        CancellationToken ct)
    {
        Span<char> token = stackalloc char[16];
        for (int i = 0; i < data.Length; i++)
        {
            if ((i & 0xFFFF) == 0) ct.ThrowIfCancellationRequested();
            bool wide = i + 1 < data.Length && data[i + 1] == 0;
            int step = wide ? 2 : 1;
            int position = i;
            char first = ReadNumericChar(data, ref position, wide);
            if (!char.IsAsciiDigit(first)) continue;
            position = i;
            int length = 0;
            char second = position + step < data.Length
                ? (char)data[position + step]
                : '\0';
            bool hexadecimal = first == '0' && second is 'x' or 'X';
            if (hexadecimal)
            {
                token[length++] = first;
                position += step;
                token[length++] = ReadNumericChar(data, ref position, wide);
            }

            while (position < data.Length && length < token.Length)
            {
                int next = position;
                char value = ReadNumericChar(data, ref next, wide);
                bool valid = hexadecimal
                    ? Uri.IsHexDigit(value)
                    : char.IsAsciiDigit(value);
                if (!valid) break;
                token[length++] = value;
                position = next;
            }
            i = Math.Max(i, position - 1);
            int digits = hexadecimal ? length - 2 : length;
            if (digits < 3) continue;

            ReadOnlySpan<char> text = token[..length];
            bool parsed;
            uint number = 0;
            if (text.Length > 2 && text[0] == '0' && (text[1] is 'x' or 'X'))
                parsed = uint.TryParse(text[2..], NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out number);
            else
                parsed = uint.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out number);
            if (!parsed || number == 0) continue;

            accumulator.AddDword(
                number,
                wide ? "UTF-16LE 数值种子" : "ASCII 数值种子",
                Math.Min(12, locationPriority + 4),
                broad: broadSeeds);
            uint low = number & 0xFFFF;
            if (low != 0)
                accumulator.AddDword(low, "数值种子低 16 位", locationPriority + 9, broadSeeds);
        }
    }

    private static char ReadNumericChar(ReadOnlySpan<byte> data, ref int position, bool wide)
    {
        if (!wide)
        {
            if (position >= data.Length) return '\0';
            return (char)data[position++];
        }
        if (position + 1 >= data.Length || data[position + 1] != 0)
            return '\0';
        char value = (char)data[position];
        position += 2;
        return value;
    }

    internal static IReadOnlyList<RuntimeKeyCandidate> ScanBufferForSiglusRawKeys(
        ReadOnlySpan<byte> buffer,
        SiglusSceneKeyValidator.Sample sample)
    {
        var accumulator = new ScanAccumulator();
        ScanChunk(buffer, 0, 0, KeyKind.HexKey, sample, accumulator, 0, CancellationToken.None);
        return accumulator.RawHits;
    }

    private readonly record struct HcaCandidate(ulong Code, byte SourceKind);
    private const int MaxHcaCandidateChecks = 16_000_000;

    private static readonly byte[][] HcaMarkers =
    [
        "HCA"u8.ToArray(),
        ".hca"u8.ToArray(),
        "ciph"u8.ToArray(),
        "CRIWARE"u8.ToArray(),
        "HcaDecoder"u8.ToArray(),
        "hca_key"u8.ToArray()
    ];

    private static void ScanHcaChunk(
        ReadOnlySpan<byte> data,
        ulong absoluteAddress,
        CriHcaKeyValidator.Sample sample,
        KeyKind kind,
        ScanAccumulator accumulator,
        int locationPriority,
        CancellationToken ct,
        bool fullBinary = true,
        int binaryStep = 8)
    {
        if (kind != KeyKind.HcaKeyCode || accumulator.HcaBudgetExhausted) return;
        if (accumulator.RawHits.Any(candidate => candidate.Verified)) return;
        int remainingBudget = MaxHcaCandidateChecks - accumulator.HcaCandidatesChecked;
        if (remainingBudget <= 0)
        {
            accumulator.HcaBudgetExhausted = true;
            return;
        }

        var candidates = new List<HcaCandidate>(Math.Min(300_000, data.Length + 64));
        var seenCodes = new HashSet<ulong>();
        AddHcaTextCandidates(data, candidates, seenCodes, ct);

        if (fullBinary)
        {
            int start = AlignmentPadding(absoluteAddress, Math.Max(4, binaryStep));
            if (start < 0) start = 0;
            for (int i = start; i + 8 <= data.Length; i += Math.Max(4, binaryStep))
            {
                if ((i & 0xFFFF) == 0) ct.ThrowIfCancellationRequested();
                uint low = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(i, 4));
                uint high = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(i + 4, 4));
                if (low == 0 && high == 0) continue;
                ulong code0 = low | ((ulong)high << 32);
                if (seenCodes.Add(code0))
                    candidates.Add(new HcaCandidate(code0, 0));
                if (low != high)
                {
                    ulong code1 = high | ((ulong)low << 32);
                    if (seenCodes.Add(code1))
                        candidates.Add(new HcaCandidate(code1, 1));
                }
            }
        }
        else
        {
            // Executable code pages: only probe qwords near HCA/CRI markers.
            foreach (byte[] marker in HcaMarkers)
            {
                int searchFrom = 0;
                while (searchFrom + marker.Length <= data.Length)
                {
                    int markerFound = data[searchFrom..].IndexOf(marker);
                    if (markerFound < 0) break;
                    int position = searchFrom + markerFound;
                    int from = Math.Max(0, position - 1024);
                    int to = Math.Min(data.Length, position + marker.Length + 1024);
                    int start = from + (int)AlignmentPadding(absoluteAddress + (ulong)from, 8);
                    for (int i = start; i + 8 <= to; i += 8)
                    {
                        uint low = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(i, 4));
                        uint high = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(i + 4, 4));
                        if (low == 0 && high == 0) continue;
                        ulong code0 = low | ((ulong)high << 32);
                        if (seenCodes.Add(code0))
                            candidates.Add(new HcaCandidate(code0, 0));
                        if (low != high)
                        {
                            ulong code1 = high | ((ulong)low << 32);
                            if (seenCodes.Add(code1))
                                candidates.Add(new HcaCandidate(code1, 1));
                        }
                    }
                    searchFrom = position + Math.Max(1, marker.Length);
                    ct.ThrowIfCancellationRequested();
                }
            }
        }

        if (candidates.Count == 0) return;
        int toCheck = Math.Min(candidates.Count, remainingBudget);
        accumulator.HcaCandidatesChecked += toCheck;
        if (accumulator.HcaCandidatesChecked >= MaxHcaCandidateChecks)
            accumulator.HcaBudgetExhausted = true;

        var hits = new List<RuntimeKeyCandidate>();
        object gate = new();
        int found = 0;

        void TryOne(HcaCandidate candidate, ParallelLoopState? state)
        {
            if (Volatile.Read(ref found) != 0)
            {
                state?.Stop();
                return;
            }
            if (candidate.Code == 0) return;
            RuntimeKeyValidation validation = CriHcaKeyValidator.ValidateCode(sample, candidate.Code);
            if (!validation.IsValid) return;
            string source = candidate.SourceKind switch
            {
                0 => "HCA 二进制 64 位候选",
                1 => "HCA 二进制双 32 位候选",
                2 => "HCA ASCII 数值文本",
                _ => "HCA UTF-16LE 数值文本"
            };
            var hit = new RuntimeKeyCandidate(
                CriHcaKeyValidator.FormatKeyCode(candidate.Code),
                source,
                validation.Evidence,
                validation.Confidence,
                true);
            lock (gate)
            {
                if (!hits.Any(item => string.Equals(item.Value, hit.Value, StringComparison.OrdinalIgnoreCase)))
                    hits.Add(hit);
                Interlocked.Exchange(ref found, 1);
            }
            state?.Stop();
        }

        if (toCheck < 4096 || Environment.ProcessorCount <= 1)
        {
            for (int i = 0; i < toCheck && Volatile.Read(ref found) == 0; i++)
            {
                if ((i & 0x3F) == 0) ct.ThrowIfCancellationRequested();
                TryOne(candidates[i], null);
            }
        }
        else
        {
            var options = new ParallelOptions
            {
                CancellationToken = ct,
                MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount, 2, 16)
            };
            Parallel.For(0, toCheck, options, (i, state) =>
            {
                if ((i & 0x3FFF) == 0) ct.ThrowIfCancellationRequested();
                TryOne(candidates[i], state);
            });
        }

        foreach (RuntimeKeyCandidate hit in hits)
        {
            if (!accumulator.RawHits.Any(item =>
                    string.Equals(item.Value, hit.Value, StringComparison.OrdinalIgnoreCase)))
            {
                accumulator.RawHits.Add(hit);
            }
        }
    }

    private static void AddHcaTextCandidates(
        ReadOnlySpan<byte> data,
        List<HcaCandidate> candidates,
        HashSet<ulong> seenCodes,
        CancellationToken ct)
    {
        Span<char> buffer = stackalloc char[4096];
        int pos = 0;
        while (pos < data.Length)
        {
            if ((pos & 0xFFFF) == 0) ct.ThrowIfCancellationRequested();
            if (!IsPrintableAscii(data[pos]))
            {
                pos++;
                continue;
            }
            int start = pos;
            while (pos < data.Length && IsPrintableAscii(data[pos]) && pos - start <= 4096) pos++;
            int length = pos - start;
            if (length > 4096)
            {
                while (pos < data.Length && IsPrintableAscii(data[pos])) pos++;
                continue;
            }
            if (length < 3) continue;
            for (int i = 0; i < length; i++) buffer[i] = (char)data[start + i];
            ProcessHcaNumericText(buffer[..length], 2, candidates, seenCodes);
        }

        pos = 0;
        while (pos + 1 < data.Length)
        {
            if ((pos & 0xFFFF) == 0) ct.ThrowIfCancellationRequested();
            if (data[pos + 1] != 0 || !IsPrintableAscii(data[pos]))
            {
                pos++;
                continue;
            }
            int start = pos;
            int count = 0;
            while (pos + 1 < data.Length && data[pos + 1] == 0 && IsPrintableAscii(data[pos]))
            {
                count++;
                pos += 2;
                if (count > 4096) break;
            }
            if (count < 3 || count > 4096) continue;
            for (int i = 0; i < count; i++)
                buffer[i] = (char)data[start + i * 2];
            ProcessHcaNumericText(buffer[..count], 3, candidates, seenCodes);
        }
    }

    private static void ProcessHcaNumericText(
        ReadOnlySpan<char> text,
        byte sourceKind,
        List<HcaCandidate> candidates,
        HashSet<ulong> seenCodes)
    {
        int i = 0;
        while (i < text.Length)
        {
            char c = text[i];
            if (c == '0' && i + 1 < text.Length && text[i + 1] is 'x' or 'X')
            {
                int start = i + 2;
                int end = start;
                while (end < text.Length && end - start < 16 && IsHexChar(text[end])) end++;
                if (end > start &&
                    ulong.TryParse(text[start..end], NumberStyles.AllowHexSpecifier,
                        CultureInfo.InvariantCulture, out ulong hexValue) &&
                    hexValue != 0 &&
                    seenCodes.Add(hexValue))
                {
                    candidates.Add(new HcaCandidate(hexValue, sourceKind));
                }
                i = Math.Max(end, i + 2);
                continue;
            }
            if (IsHexChar(c))
            {
                int start = i;
                int end = i;
                while (end < text.Length && end - start < 32 && IsHexChar(text[end])) end++;
                int length = end - start;
                bool allDigits = true;
                for (int k = 0; k < length; k++)
                {
                    if (char.IsAsciiDigit(text[start + k])) continue;
                    allDigits = false;
                    break;
                }
                if (allDigits && length is >= 3 and <= 20 &&
                    ulong.TryParse(text.Slice(start, length), NumberStyles.None,
                        CultureInfo.InvariantCulture, out ulong decimalValue) &&
                    decimalValue != 0 &&
                    seenCodes.Add(decimalValue))
                {
                    candidates.Add(new HcaCandidate(decimalValue, sourceKind));
                }
                bool boundaryOk = (start == 0 || !char.IsAsciiLetterOrDigit(text[start - 1])) &&
                                  (end == text.Length || !char.IsAsciiLetterOrDigit(text[end]));
                if ((length == 16 || (length is >= 8 and <= 15 && boundaryOk)) &&
                    ulong.TryParse(text.Slice(start, length), NumberStyles.AllowHexSpecifier,
                        CultureInfo.InvariantCulture, out ulong hexValue) &&
                    hexValue != 0 &&
                    seenCodes.Add(hexValue))
                {
                    candidates.Add(new HcaCandidate(hexValue, sourceKind));
                }
                i = end > i ? end : i + 1;
                continue;
            }
            i++;
        }
    }

    private static void ScanAsciiRuns(ReadOnlySpan<byte> data, KeyKind kind, ScanAccumulator accumulator,
        int locationPriority, CancellationToken ct)
    {
        int pos = 0;
        while (pos < data.Length)
        {
            if ((pos & 0xFFFF) == 0) ct.ThrowIfCancellationRequested();
            if (!IsPrintableAscii(data[pos]))
            {
                pos++;
                continue;
            }

            int start = pos;
            while (pos < data.Length && IsPrintableAscii(data[pos]) && pos - start <= 4096) pos++;
            int runLength = pos - start;
            if (runLength > 4096)
            {
                while (pos < data.Length && IsPrintableAscii(data[pos])) pos++;
                continue;
            }

            bool zeroBounded = (start > 0 && data[start - 1] == 0) ||
                               (pos < data.Length && data[pos] == 0);
            ReadOnlySpan<byte> run = data.Slice(start, runLength);
            ProcessAsciiRun(run, kind, accumulator, zeroBounded, locationPriority);
        }
    }

    private static void ProcessAsciiRun(ReadOnlySpan<byte> run, KeyKind kind, ScanAccumulator accumulator,
        bool highConfidence, int locationPriority)
    {
        if (run.Length >= 2)
        {
            if (kind == KeyKind.JsonScheme && run.Length <= 4096 && ContainsJsonMarker(run))
            {
                int open = run.IndexOf((byte)'{');
                int close = run.LastIndexOf((byte)'}');
                if (open >= 0 && close > open)
                {
                    string json = Encoding.ASCII.GetString(run[open..(close + 1)]);
                    if (TryParseJson(json) is not null) accumulator.AddJson(json);
                }
            }

            int i = 0;
            while (i < run.Length)
            {
                if (!IsHexAscii(run[i]))
                {
                    i++;
                    continue;
                }
                int hs = i;
                while (i < run.Length && IsHexAscii(run[i])) i++;
                int hexLength = i - hs;
                if (kind == KeyKind.HexKey && hexLength is >= 2 and <= 256 && hexLength % 2 == 0)
                {
                    int prefix = hs >= 2 && run[hs - 2] == (byte)'0' &&
                                 run[hs - 1] is (byte)'x' or (byte)'X' ? 2 : 0;
                    string source = prefix > 0 ? "ASCII 0x 十六进制字符串" : "ASCII 十六进制候选";
                    foreach (int candidateLength in new[] { 16, 8, 4, 2 })
                    {
                        if (candidateLength > hexLength) continue;
                        if (hexLength == candidateLength)
                        {
                            accumulator.AddHex(
                                Encoding.ASCII.GetString(run.Slice(hs, candidateLength)),
                                source,
                                locationPriority);
                        }
                    }
                }
                if (hexLength == 32 || (hexLength > 32 && hexLength <= 256 && hexLength % 32 == 0))
                {
                    int prefix = hs >= 2 && run[hs - 2] == (byte)'0' && (run[hs - 1] is (byte)'x' or (byte)'X') ? 2 : 0;
                    string source = prefix > 0 ? "ASCII 0x 十六进制字符串" : "ASCII 字符串";
                    for (int off = 0; off + 32 <= hexLength; off += 32)
                    {
                        accumulator.AddHex(Encoding.ASCII.GetString(run.Slice(hs + off, 32)), source, locationPriority);
                    }
                }
            }

            if (kind is KeyKind.Passphrase or KeyKind.Generic && run.Length >= 3)
            {
                int alphaNumeric = 0;
                foreach (byte b in run)
                {
                    if (IsAsciiAlphaNumeric(b)) alphaNumeric++;
                }
                if (alphaNumeric >= 2)
                {
                    AddStringCandidates(Encoding.ASCII.GetString(run), "ASCII 字符串", accumulator,
                        highConfidence, locationPriority);
                }
            }
        }
    }

    private static void ScanUtf16Runs(ReadOnlySpan<byte> data, KeyKind kind, ScanAccumulator accumulator,
        int locationPriority, CancellationToken ct)
    {
        int pos = 0;
        var builder = new StringBuilder(64);
        while (pos + 1 < data.Length)
        {
            if ((pos & 0xFFFF) == 0) ct.ThrowIfCancellationRequested();
            if (!TryReadPrintableUtf16(data, pos, out char c))
            {
                pos += 2;
                continue;
            }

            int start = pos;
            int count = 0;
            int ascii = 0;
            int kana = 0;
            int cjk = 0;
            while (pos + 1 < data.Length && TryReadPrintableUtf16(data, pos, out c))
            {
                if (c is >= (char)0x20 and <= (char)0x7E) ascii++;
                else if (c is (>= (char)0x3000 and <= (char)0x30FF) or (>= (char)0xFF01 and <= (char)0xFF9F)) kana++;
                else if (c is >= (char)0x4E00 and <= (char)0x9FFF) cjk++;
                count++;
                pos += 2;
                if (count > 4096) break;
            }

            if (count < 2)
            {
                continue;
            }

            if (!IsPlausibleUtf16Text(count, ascii, kana, cjk)) continue;
            builder.Clear();
            for (int off = start; off < pos && builder.Length < 4096; off += 2)
            {
                builder.Append((char)(data[off] | (data[off + 1] << 8)));
            }

            bool zeroBounded = (start >= 2 && data[start - 1] == 0 && data[start - 2] == 0) ||
                               (pos + 1 < data.Length && data[pos] == 0 && data[pos + 1] == 0);
            string text = builder.ToString();
            if (kind == KeyKind.JsonScheme && text.Length <= 4096 && ContainsJsonMarker(text))
            {
                int open = text.IndexOf('{');
                int close = text.LastIndexOf('}');
                if (open >= 0 && close > open)
                {
                    string json = text[open..(close + 1)];
                    if (TryParseJson(json) is not null) accumulator.AddJson(json);
                }
            }

            for (int i = 0; i < text.Length;)
            {
                if (!IsHexChar(text[i]))
                {
                    i++;
                    continue;
                }
                int hs = i;
                while (i < text.Length && IsHexChar(text[i])) i++;
                int len = i - hs;
                if (kind == KeyKind.HexKey && len is >= 2 and <= 256 && len % 2 == 0)
                {
                    foreach (int candidateLength in new[] { 16, 8, 4, 2 })
                    {
                        if (candidateLength > len) continue;
                        if (len == candidateLength)
                        {
                            accumulator.AddHex(text.Substring(hs, candidateLength), "UTF-16LE 十六进制候选", locationPriority);
                        }
                    }
                }
                if (len == 32 || (len > 32 && len <= 256 && len % 32 == 0))
                {
                    for (int off = 0; off + 32 <= len; off += 32)
                    {
                        accumulator.AddHex(text.Substring(hs + off, 32), "UTF-16LE 字符串", locationPriority);
                    }
                }
            }

            if (kind is KeyKind.Passphrase or KeyKind.Generic)
            {
                AddStringCandidates(text, "UTF-16LE 字符串", accumulator, zeroBounded, locationPriority);
            }
        }
    }

    private static void AddStringCandidates(string text, string source, ScanAccumulator accumulator,
        bool highConfidence, int locationPriority)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        if (text.Length <= MaxTokenLength && IsUsefulPassphraseCandidate(text))
        {
            accumulator.AddString(text, source, highConfidence, locationPriority);
        }

        int start = 0;
        for (int i = 0; i <= text.Length; i++)
        {
            if (i != text.Length && !IsCandidateSeparator(text[i])) continue;
            int length = i - start;
            if (length is >= 3 and <= 32)
            {
                string part = text.Substring(start, length);
                if (IsUsefulPassphraseCandidate(part))
                {
                    accumulator.AddString(part, source, highConfidence, locationPriority);
                }
            }
            start = i + 1;
        }
    }

    private static bool IsUsefulPassphraseCandidate(string text)
    {
        if (text.Length is < 3 or > MaxTokenLength) return false;
        int alphaNumeric = 0;
        foreach (char c in text)
        {
            if (char.IsLetterOrDigit(c)) alphaNumeric++;
            else if (c is '\\' or '/' or '<' or '>' or '|' or '*') return false;
        }
        return alphaNumeric >= 2;
    }

    private static bool IsCandidateSeparator(char c) =>
        c is ' ' or '\t' or '\r' or '\n' or '=' or ':' or ';' or ',' or '"' or '\'' or '(' or ')'
            or '[' or ']' or '{' or '}' or '<' or '>' or '|' or '/' or '\\' or '-';

    private static bool HasAlphaNumeric(string text)
    {
        foreach (char c in text)
        {
            if (char.IsLetterOrDigit(c)) return true;
        }
        return false;
    }

    private static int PassphrasePriority(string text)
    {
        if (text.Length is >= 4 and <= 24 && text.Any(char.IsAsciiLetter)) return 0;
        if (text.Length is >= 4 and <= 24) return 1;
        if (text.Length is >= 2 and <= 48) return 2;
        return 3;
    }

    private static bool TryReadPrintableUtf16(ReadOnlySpan<byte> data, int offset, out char value)
    {
        value = '\0';
        if (offset + 1 >= data.Length) return false;
        ushort unit = (ushort)(data[offset] | (data[offset + 1] << 8));
        if (unit is >= 0xD800 and <= 0xDFFF) return false;
        if (unit < 0x20 || unit == 0x7F) return false;
        value = (char)unit;
        return true;
    }

    private static bool IsPlausibleUtf16Text(int total, int ascii, int kana, int cjk)
    {
        if (total <= 0) return false;
        if (ascii * 100 >= total * 60) return true;
        return kana > 0 && (kana + cjk + ascii) * 100 >= total * 80;
    }

    private static PreparedValidation PrepareValidation(RuntimeKeyExtractionRequest request, ResourceLimits limits)
    {
        var prepared = new PreparedValidation();
        string? archivePath = null;
        if (!string.IsNullOrWhiteSpace(request.ArchivePath))
        {
            try
            {
                string full = Path.GetFullPath(request.ArchivePath);
                if (File.Exists(full)) archivePath = full;
                else prepared.Notes.Add($"找不到用于校验的封包文件：{request.ArchivePath}");
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException
                                           or PathTooLongException or System.Security.SecurityException)
            {
                prepared.Notes.Add($"用于校验的封包路径无效：{request.ArchivePath}");
            }
        }
        prepared.ArchivePath = archivePath;

        string formatId = request.FormatId.ToLowerInvariant();
        try
        {
            if (formatId == "archive.siglus.pck" && archivePath is not null)
            {
                using var src = new FileBinarySource(archivePath);
                var sample = SiglusSceneKeyValidator.TryReadSample(src, limits);
                if (sample.IsSuccess) prepared.SiglusSample = sample.Value;
                else prepared.Notes.Add($"无法读取 Siglus 场景样本用于校验：{sample.Error?.Message}");
            }
            else if (formatId == "archive.catsystem2.int" && archivePath is not null)
            {
                prepared.CatSystem2Source = new FileBinarySource(archivePath);
            }
            else if (formatId == "archive.entis.noa" && archivePath is not null)
            {
                prepared.EntisNoaSource = new FileBinarySource(archivePath);
            }
            else if (formatId == "archive.xp3" && archivePath is not null)
            {
                using var source = new FileBinarySource(archivePath);
                var plan = Xp3SchemeValidator.LoadPlanAsync(
                    Path.GetFileName(archivePath),
                    source,
                    limits,
                    CancellationToken.None).GetAwaiter().GetResult();
                if (plan.IsSuccess)
                {
                    prepared.Xp3Plan = plan.Value;
                    if (plan.Value.Hxv4 is not null)
                    {
                        prepared.Notes.Add(
                            "用于校验的 XP3 使用 HXV4 索引保护；普通 XOR/32 位种子方案不会通过该校验，只有匹配的 HXV4 方案 JSON 可以确认。");
                    }
                }
                else prepared.Notes.Add($"无法建立 XP3 校验样本：{plan.Error?.Message}");
            }
            else if (formatId == "media.rpgmaker")
            {
                prepared.RpgMakerSample = TryReadRpgMakerSample(request.GameFolder, archivePath);
                if (prepared.RpgMakerSample is null)
                {
                    prepared.Notes.Add("未找到可用于校验的 .rpgmvp/.rpgmvo 等媒体文件。");
                }
            }
            else if (formatId == "audio.cri.hca")
            {
                var sample = TryLoadHcaSampleAsync(request, limits, CancellationToken.None).GetAwaiter().GetResult();
                if (sample.IsSuccess) prepared.HcaSample = sample.Value;
                else prepared.Notes.Add(sample.Error?.Message ?? "未找到可用于校验的 CRI HCA 类型 56 样本。");
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            prepared.Notes.Add($"读取校验样本失败：{ex.Message}");
        }

        return prepared;
    }

    private static byte[]? TryReadRpgMakerSample(string gameFolder, string? hintPath)
    {
        if (hintPath is not null && File.Exists(hintPath))
        {
            var direct = ReadMediaSample(hintPath);
            if (direct is not null) return direct;
        }

        try
        {
            var options = new EnumerationOptions
            {
                RecurseSubdirectories = true,
                MaxRecursionDepth = 4,
                IgnoreInaccessible = true,
                AttributesToSkip = FileAttributes.ReparsePoint
            };
            int seen = 0;
            foreach (string file in Directory.EnumerateFiles(gameFolder, "*", options))
            {
                if (++seen > 50_000) break;
                string ext = Path.GetExtension(file).ToLowerInvariant();
                if (ext is not (".rpgmvp" or ".png_" or ".rpgmvo" or ".ogg_" or ".rpgmvm" or ".m4a_")) continue;
                var sample = ReadMediaSample(file);
                if (sample is not null) return sample;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Ignore inaccessible folders while looking for a sample.
        }
        return null;
    }

    private static byte[]? ReadMediaSample(string path)
    {
        try
        {
            byte[] sample = new byte[64];
            using var fs = File.OpenRead(path);
            int read = fs.Read(sample, 0, sample.Length);
            if (read < 32) return null;
            if (!sample.AsSpan(0, 8).SequenceEqual("RPGMV\0\0\0"u8)) return null;
            return sample[..read];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static KeyKind ClassifyKeyKind(RuntimeKeyExtractionRequest request)
    {
        string key = request.KeyName.ToLowerInvariant();
        string format = request.FormatId.ToLowerInvariant();
        string hint = request.FormatHint ?? string.Empty;

        if (format == "audio.cri.hca" || key == "hca_key")
        {
            return KeyKind.HcaKeyCode;
        }
        if (key is "siglus_key" or "encryptionkey" || hint.Contains("32 hex", StringComparison.OrdinalIgnoreCase))
        {
            return KeyKind.HexKey;
        }
        if (key == "v_code2" || hint.Contains("passphrase", StringComparison.OrdinalIgnoreCase))
        {
            return KeyKind.Passphrase;
        }
        if (key is "lpk_scheme" or "xp3_cxdec_scheme" ||
            format is "archive.lucifen.lpk" || key.Contains("scheme", StringComparison.Ordinal))
        {
            return KeyKind.JsonScheme;
        }
        if (key.Contains("key", StringComparison.Ordinal)) return KeyKind.HexKey;
        return KeyKind.Generic;
    }

    private static string? ResolveGameFolder(string requested, string executable)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(requested))
            {
                if (Directory.Exists(requested)) return Path.GetFullPath(requested);
                if (File.Exists(requested))
                {
                    var dir = Path.GetDirectoryName(Path.GetFullPath(requested));
                    if (dir is not null && Directory.Exists(dir)) return dir;
                }
            }

            var exeDir = Path.GetDirectoryName(executable);
            return exeDir is not null && Directory.Exists(exeDir) ? exeDir : null;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException
                                       or PathTooLongException or System.Security.SecurityException)
        {
            return null;
        }
    }

    private static Process? FindRunningProcess(string executablePath)
    {
        Process[] processes;
        try { processes = Process.GetProcesses(); }
        catch { return null; }

        Process? match = null;
        foreach (var process in processes)
        {
            if (match is not null)
            {
                process.Dispose();
                continue;
            }

            try
            {
                if (process.Id != Environment.ProcessId &&
                    process.MainModule?.FileName is { } runningPath &&
                    string.Equals(Path.GetFullPath(runningPath), executablePath, StringComparison.OrdinalIgnoreCase))
                {
                    match = process;
                    continue;
                }
            }
            catch
            {
                // Ignore processes we cannot inspect.
            }
            process.Dispose();
        }
        return match;
    }

    private static Process? FindRunningProcessInFolder(string gameFolder, string? excludeExecutable)
    {
        Process[] processes;
        try { processes = Process.GetProcesses(); }
        catch { return null; }

        Process? best = null;
        long bestSize = -1;
        try
        {
            gameFolder = Path.GetFullPath(gameFolder);
        }
        catch
        {
            foreach (var process in processes) process.Dispose();
            return null;
        }

        foreach (var process in processes)
        {
            try
            {
            if (process.Id == Environment.ProcessId)
            {
                process.Dispose();
                continue;
            }
                string? runningPath = process.MainModule?.FileName;
            if (string.IsNullOrWhiteSpace(runningPath))
            {
                process.Dispose();
                continue;
            }
                runningPath = Path.GetFullPath(runningPath);
                if (excludeExecutable is not null &&
                    string.Equals(runningPath, excludeExecutable, StringComparison.OrdinalIgnoreCase))
                {
                process.Dispose();
                    continue;
                }

                string? dir = Path.GetDirectoryName(runningPath);
                if (dir is null ||
                    !dir.Equals(gameFolder, StringComparison.OrdinalIgnoreCase) &&
                    !dir.StartsWith(gameFolder.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                string name = Path.GetFileNameWithoutExtension(runningPath);
                if (name.StartsWith("unins", StringComparison.OrdinalIgnoreCase) ||
                    name.StartsWith("setup", StringComparison.OrdinalIgnoreCase) ||
                    name.StartsWith("vcredist", StringComparison.OrdinalIgnoreCase) ||
                    name.StartsWith("dxsetup", StringComparison.OrdinalIgnoreCase) ||
                    name.StartsWith("crash", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                long size = 0;
                try { size = new FileInfo(runningPath).Length; } catch { }
                if (size >= bestSize)
                {
                    best?.Dispose();
                    best = process;
                    bestSize = size;
                    continue;
                }
            }
            catch
            {
                // Ignore processes that deny module inspection.
            }
            process.Dispose();
        }
        return best;
    }

    private static SafeProcessHandle OpenProcessHandle(int processId)
    {
        SafeProcessHandle handle = OpenProcess(ProcessVmRead | ProcessQueryInformation, false, processId);
        if (!handle.IsInvalid) return handle;
        handle.Dispose();
        return OpenProcess(ProcessVmRead | ProcessQueryLimitedInformation, false, processId);
    }

    private readonly record struct MemoryRegion(
        ulong BaseAddress,
        ulong Size,
        uint Type,
        int Priority);

    private static List<MemoryRegion> EnumerateReadableRegions(SafeProcessHandle handle, int processId)
    {
        ulong mainModuleBase = 0;
        try
        {
            using var process = Process.GetProcessById(processId);
            mainModuleBase = (ulong)(process.MainModule?.BaseAddress.ToInt64() ?? 0);
        }
        catch
        {
            // Main module base is only used for prioritization.
        }

        var regions = new List<MemoryRegion>();
        ulong address = 0;
        const ulong maxAddress = 0x00007FFFFFFEFFFFUL;
        uint mbiSize = (uint)Marshal.SizeOf<MemoryBasicInformation>();
        while (address <= maxAddress &&
               VirtualQueryEx(handle, (nuint)address, out var mbi, (nuint)mbiSize) != 0)
        {
            ulong baseAddress = (ulong)mbi.BaseAddress;
            ulong regionSize = (ulong)mbi.RegionSize;
            if (regionSize == 0) break;

            if (mbi.State == MemCommit && IsReadableProtection(mbi.Protect))
            {
                int priority = mbi.Type switch
                {
                    MemImage when baseAddress == mainModuleBase => 0,
                    MemPrivate => 1,
                    MemImage => 2,
                    MemMapped => 3,
                    _ => 4
                };
                regions.Add(new MemoryRegion(baseAddress, regionSize, mbi.Type, priority));
            }

            ulong next = baseAddress + regionSize;
            if (next <= address) break;
            address = next;
        }

        regions.Sort(static (a, b) =>
        {
            int p = a.Priority.CompareTo(b.Priority);
            return p != 0 ? p : a.BaseAddress.CompareTo(b.BaseAddress);
        });
        return regions;
    }

    private static bool IsReadableProtection(uint protect)
    {
        if ((protect & (PageGuard | PageNoAccess)) != 0) return false;
        uint value = protect & 0xFF;
        return value is PageReadOnly or PageReadWrite or PageWriteCopy or PageExecuteRead
            or PageExecuteReadWrite or PageExecuteWriteCopy;
    }

    private static bool IsPrintableAscii(byte b) => b is >= 0x20 and <= 0x7E;
    private static bool IsAsciiAlphaNumeric(byte b) =>
        b is (>= (byte)'0' and <= (byte)'9') or (>= (byte)'A' and <= (byte)'Z')
            or (>= (byte)'a' and <= (byte)'z');
    private static bool IsHexAscii(byte b) => b is (>= (byte)'0' and <= (byte)'9')
        or (>= (byte)'A' and <= (byte)'F') or (>= (byte)'a' and <= (byte)'f');
    private static bool IsHexChar(char c) => c is (>= '0' and <= '9') or (>= 'A' and <= 'F') or (>= 'a' and <= 'f');

    private static bool ContainsJsonMarker(ReadOnlySpan<byte> span) =>
        span.IndexOf("\"baseKey"u8) >= 0 ||
        span.IndexOf("\"mask\""u8) >= 0 ||
        span.IndexOf("\"blocks\""u8) >= 0;

    private static bool ContainsJsonMarker(string text) =>
        text.Contains("\"baseKey", StringComparison.Ordinal) ||
        text.Contains("\"mask\"", StringComparison.Ordinal) ||
        text.Contains("\"blocks\"", StringComparison.Ordinal);

    private static string? TryParseJson(string text)
    {
        try
        {
            using var doc = JsonDocument.Parse(text);
            return doc.RootElement.ValueKind == JsonValueKind.Object ? text : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static int AlignmentPadding(ulong address, int alignment)
    {
        int remainder = (int)(address % (ulong)alignment);
        return remainder == 0 ? 0 : alignment - remainder;
    }

    private static string NormalizeHex(string value)
    {
        var sb = new StringBuilder(value.Length);
        for (int i = 0; i < value.Length; i++)
        {
            char c = value[i];
            if (c == '0' && i + 1 < value.Length && (value[i + 1] is 'x' or 'X'))
            {
                i++;
                continue;
            }
            if (char.IsWhiteSpace(c) || c is '-' or ':' or ',') continue;
            sb.Append(char.ToUpperInvariant(c));
        }
        return sb.ToString();
    }

    private static string FormatBytes(long bytes)
    {
        string[] units = ["B", "KiB", "MiB", "GiB"];
        double value = bytes;
        int unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }
        return unit == 0 ? $"{bytes:N0} B" : $"{value:0.#} {units[unit]}";
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryBasicInformation
    {
        public nuint BaseAddress;
        public nuint AllocationBase;
        public uint AllocationProtect;
        public nuint RegionSize;
        public uint State;
        public uint Protect;
        public uint Type;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeProcessHandle OpenProcess(uint desiredAccess, bool inheritHandle, int processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool ReadProcessMemory(
        SafeProcessHandle process,
        nuint baseAddress,
        [Out] byte[] buffer,
        nuint size,
        out nuint bytesRead);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nuint VirtualQueryEx(
        SafeProcessHandle process,
        nuint address,
        out MemoryBasicInformation buffer,
        nuint length);
}
