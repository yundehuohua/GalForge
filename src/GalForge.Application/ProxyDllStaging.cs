using System.Buffers.Binary;
using System.Diagnostics;
using System.Reflection.PortableExecutable;
using System.Text;

namespace GalForge.Application;

internal sealed record PeImportInfo(bool Is32Bit, IReadOnlyList<string> ImportedDlls);

internal sealed record ProxyTargetSelection(string ExecutablePath, PeImportInfo Info, bool ViaLauncher);

internal static class PeImportInspector
{
    private const int ImportDescriptorSize = 20;
    private const int MaxImportDescriptors = 128;

    public static bool TryRead(string executablePath, out PeImportInfo? info, out string? error)
    {
        info = null;
        error = null;
        try
        {
            using var stream = new FileStream(
                executablePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            using var pe = new PEReader(stream, PEStreamOptions.LeaveOpen);
            PEHeaders headers = pe.PEHeaders;
            PEHeader? optional = headers.PEHeader;
            if (optional is null)
            {
                error = "PE 文件缺少可选头。";
                return false;
            }

            bool is32Bit;
            if (headers.CoffHeader.Machine == Machine.I386) is32Bit = true;
            else if (headers.CoffHeader.Machine == Machine.Amd64) is32Bit = false;
            else
            {
                error = $"不支持的 PE 机器类型：{headers.CoffHeader.Machine}。";
                return false;
            }

            int importRva = optional.ImportTableDirectory.RelativeVirtualAddress;
            int importSize = optional.ImportTableDirectory.Size;
            if (importRva <= 0 || importSize <= 0)
            {
                error = "PE 文件没有静态导入表。";
                return false;
            }

            int descriptorOffset = RvaToFileOffset(headers, importRva);
            if (descriptorOffset < 0)
            {
                error = "无法定位 PE 导入表。";
                return false;
            }

            var imports = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            byte[] descriptor = new byte[ImportDescriptorSize];
            int availableDescriptors = Math.Max(1, importSize / ImportDescriptorSize);
            for (int index = 0; index < Math.Min(MaxImportDescriptors, availableDescriptors); index++)
            {
                long position = (long)descriptorOffset + (long)index * ImportDescriptorSize;
                if (!TryReadExactly(stream, position, descriptor)) break;
                bool empty = true;
                for (int i = 0; i < descriptor.Length; i++)
                {
                    if (descriptor[i] != 0)
                    {
                        empty = false;
                        break;
                    }
                }
                if (empty) break;

                int nameRva = BinaryPrimitives.ReadInt32LittleEndian(descriptor.AsSpan(12, 4));
                if (nameRva <= 0) continue;
                int nameOffset = RvaToFileOffset(headers, nameRva);
                if (nameOffset < 0) continue;
                string? name = ReadAsciiZ(stream, nameOffset, 260);
                if (string.IsNullOrWhiteSpace(name)) continue;
                if (seen.Add(name)) imports.Add(name);
            }

            info = new PeImportInfo(is32Bit, imports);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                                       or BadImageFormatException or InvalidOperationException
                                       or ArgumentException)
        {
            error = ex.Message;
            return false;
        }
    }

    private static int RvaToFileOffset(PEHeaders headers, int rva)
    {
        foreach (SectionHeader section in headers.SectionHeaders)
        {
            long virtualSize = Math.Max(section.VirtualSize, section.SizeOfRawData);
            long relative = (long)rva - section.VirtualAddress;
            if (relative < 0 || relative >= virtualSize) continue;
            if (section.PointerToRawData <= 0) continue;
            long offset = (long)section.PointerToRawData + relative;
            return offset is > 0 and <= int.MaxValue ? (int)offset : -1;
        }
        return -1;
    }

    private static bool TryReadExactly(FileStream stream, long position, Span<byte> destination)
    {
        if (position < 0 || position + destination.Length > stream.Length) return false;
        stream.Position = position;
        int read = 0;
        while (read < destination.Length)
        {
            int current = stream.Read(destination[read..]);
            if (current == 0) return false;
            read += current;
        }
        return true;
    }

    private static string? ReadAsciiZ(FileStream stream, long position, int maximumLength)
    {
        if (position < 0 || position >= stream.Length) return null;
        int length = (int)Math.Min(maximumLength, stream.Length - position);
        byte[] buffer = new byte[length];
        if (!TryReadExactly(stream, position, buffer)) return null;
        int end = Array.IndexOf(buffer, (byte)0);
        if (end < 0) end = buffer.Length;
        if (end == 0) return null;
        return Encoding.ASCII.GetString(buffer, 0, end);
    }
}

internal sealed class ProxyDllStaging : IAsyncDisposable
{
    private static readonly string[] CandidateDlls =
    [
        "glu32.dll",
        "winmm.dll",
        "version.dll",
        "msacm32.dll",
        "avifil32.dll",
        "d3d8.dll",
        "d3d9.dll",
        "dinput8.dll",
        "dsound.dll",
        "ddraw.dll"
    ];

    private readonly string _probePath;
    private int _processId;

    private ProxyDllStaging(
        string dllName,
        string proxyPath,
        string realDllPath,
        string probePath)
    {
        DllName = dllName;
        ProxyPath = proxyPath;
        RealDllPath = realDllPath;
        _probePath = probePath;
    }

    public string DllName { get; }
    public string ProxyPath { get; }
    public string RealDllPath { get; }
    public bool IsInstalled => File.Exists(ProxyPath) && File.Exists(RealDllPath);

    public static async ValueTask<(ProxyDllStaging? Staging, string? Error)> TryCreateAsync(
        ProxyTargetSelection target,
        string gameFolder,
        string probePath,
        CancellationToken cancellationToken)
    {
        string targetDirectory =
            Path.GetDirectoryName(Path.GetFullPath(target.ExecutablePath)) ?? gameFolder;
        string? dllName = SelectProxyDll(target.Info, targetDirectory);
        if (dllName is null)
            return (null, "没有可用于该游戏静态导入的系统 DLL 代理目标，或游戏目录不可写。");
        if (!NativeProbeAssets.HasEmbeddedProxyDll(dllName, target.Info.Is32Bit))
            return (null, $"当前构建未嵌入 {dllName} 的 {target.Info.Is32Bit switch { true => "32", false => "64" }} 位代理。");
        string? realSource = FindSystemDll(dllName, target.Info.Is32Bit);
        if (realSource is null)
            return (null, $"系统中不存在可转发的 {dllName} 真实副本。");

        string proxyPath = Path.Combine(targetDirectory, dllName);
        string token = Guid.NewGuid().ToString("N");
        string tempProxy = Path.Combine(targetDirectory, $".{dllName}.galforge-{token}.tmp");
        string tempReal = Path.Combine(targetDirectory, $".{dllName}.galforge-real-{token}.tmp");
        string realPath = Path.Combine(
            targetDirectory,
            $"{Path.GetFileNameWithoutExtension(dllName)}.galforge-real.{token}.dll");
        bool proxyInstalled = false;
        try
        {
            await NativeProbeAssets.WriteEmbeddedProxyDllAsync(
                dllName,
                tempProxy,
                target.Info.Is32Bit,
                cancellationToken).ConfigureAwait(false);
            File.Move(tempProxy, proxyPath, overwrite: false);
            proxyInstalled = true;

            File.Copy(realSource, tempReal, overwrite: false);
            File.Move(tempReal, realPath, overwrite: false);

            return (new ProxyDllStaging(
                dllName,
                proxyPath,
                realPath,
                probePath), null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                                       or InvalidOperationException)
        {
            TryDelete(tempProxy);
            TryDelete(tempReal);
            if (proxyInstalled) TryDelete(proxyPath);
            return (null, $"无法在游戏目录安装 {dllName} 代理：{ex.Message}");
        }
    }

    public static bool TryResolveTarget(
        string executablePath,
        string? arguments,
        string gameFolder,
        out ProxyTargetSelection? target,
        out string? error)
    {
        target = null;
        error = null;
        string launcherPath;
        try
        {
            launcherPath = Path.GetFullPath(executablePath);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException
                                       or PathTooLongException)
        {
            error = $"游戏程序路径无效：{ex.Message}";
            return false;
        }

        if (PeImportInspector.TryRead(launcherPath, out PeImportInfo? launcherInfo, out error))
        {
            string launcherDirectory = Path.GetDirectoryName(launcherPath) ?? gameFolder;
            CleanupStaleArtifacts(launcherDirectory);
            if (SelectProxyDll(launcherInfo!, launcherDirectory) is not null)
            {
                target = new ProxyTargetSelection(launcherPath, launcherInfo!, ViaLauncher: false);
                return true;
            }
        }

        foreach (string argumentPath in EnumerateArgumentExecutables(arguments, launcherPath))
        {
            if (TrySelectTarget(argumentPath, out ProxyTargetSelection? argumentTarget))
            {
                target = argumentTarget! with { ViaLauncher = true };
                return true;
            }
        }

        string directory = Path.GetDirectoryName(launcherPath) ?? gameFolder;
        try
        {
            foreach (FileInfo candidate in new DirectoryInfo(directory)
                         .EnumerateFiles("*.exe", SearchOption.TopDirectoryOnly)
                         .Where(file => !file.FullName.Equals(launcherPath, StringComparison.OrdinalIgnoreCase))
                         .Where(file => !IsUtilityExecutable(file.Name))
                         .OrderByDescending(file =>
                         {
                             try { return file.Length; }
                             catch { return 0L; }
                         })
                         .Take(64))
            {
                if (TrySelectTarget(candidate.FullName, out ProxyTargetSelection? sibling))
                {
                    target = sibling! with { ViaLauncher = true };
                    return true;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            error = ex.Message;
        }

        error ??= "启动程序及其同目录游戏 EXE 都没有可用的静态系统 DLL 代理目标。";
        return false;
    }

    private static bool IsUtilityExecutable(string fileName)
    {
        string name = Path.GetFileNameWithoutExtension(fileName);
        return name.StartsWith("unins", StringComparison.OrdinalIgnoreCase) ||
               name.StartsWith("setup", StringComparison.OrdinalIgnoreCase) ||
               name.StartsWith("install", StringComparison.OrdinalIgnoreCase) ||
               name.StartsWith("update", StringComparison.OrdinalIgnoreCase) ||
               name.StartsWith("vcredist", StringComparison.OrdinalIgnoreCase) ||
               name.StartsWith("dxsetup", StringComparison.OrdinalIgnoreCase) ||
               name.StartsWith("crash", StringComparison.OrdinalIgnoreCase);
    }

    private static bool TrySelectTarget(string executablePath, out ProxyTargetSelection? target)
    {
        target = null;
        if (!File.Exists(executablePath)) return false;
        if (!PeImportInspector.TryRead(executablePath, out PeImportInfo? info, out _)) return false;
        string? directory = Path.GetDirectoryName(Path.GetFullPath(executablePath));
        if (directory is null) return false;
        CleanupStaleArtifacts(directory);
        if (SelectProxyDll(info!, directory) is null) return false;
        target = new ProxyTargetSelection(Path.GetFullPath(executablePath), info!, ViaLauncher: false);
        return true;
    }

    private static IEnumerable<string> EnumerateArgumentExecutables(string? arguments, string launcherPath)
    {
        if (string.IsNullOrWhiteSpace(arguments)) yield break;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string directory = Path.GetDirectoryName(launcherPath) ?? string.Empty;
        int position = 0;
        while (position < arguments.Length)
        {
            while (position < arguments.Length && char.IsWhiteSpace(arguments[position])) position++;
            if (position >= arguments.Length) break;
            string token;
            if (arguments[position] == '"')
            {
                int end = arguments.IndexOf('"', position + 1);
                if (end < 0) break;
                token = arguments[(position + 1)..end];
                position = end + 1;
            }
            else
            {
                int end = position;
                while (end < arguments.Length && !char.IsWhiteSpace(arguments[end])) end++;
                token = arguments[position..end];
                position = end;
            }
            if (!token.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) continue;
            string candidate = Path.IsPathRooted(token)
                ? token
                : Path.GetFullPath(Path.Combine(directory, token));
            if (seen.Add(candidate)) yield return candidate;
        }
    }

    private static string? SelectProxyDll(PeImportInfo info, string targetDirectory)
    {
        var imported = new HashSet<string>(info.ImportedDlls, StringComparer.OrdinalIgnoreCase);
        foreach (string dllName in CandidateDlls)
        {
            if (!imported.Contains(dllName)) continue;
            if (!NativeProbeAssets.HasEmbeddedProxyDll(dllName, info.Is32Bit)) continue;
            if (File.Exists(Path.Combine(targetDirectory, dllName))) continue;
            if (FindSystemDll(dllName, info.Is32Bit) is null) continue;
            return dllName;
        }
        return null;
    }

    private static void CleanupStaleArtifacts(string directory)
    {
        if (HasProcessInDirectory(directory)) return;
        foreach (string dllName in CandidateDlls)
        {
            string proxyPath = Path.Combine(directory, dllName);
            if (!File.Exists(proxyPath)) continue;
            if (!NativeProbeAssets.MatchesEmbeddedProxyDll(dllName, x86: false, proxyPath) &&
                !NativeProbeAssets.MatchesEmbeddedProxyDll(dllName, x86: true, proxyPath))
                continue;
            if (!TryDelete(proxyPath)) continue;
            string stem = Path.GetFileNameWithoutExtension(dllName);
            try
            {
                foreach (string realDll in Directory.EnumerateFiles(
                             directory,
                             $"{stem}.galforge-real.*.dll",
                             SearchOption.TopDirectoryOnly))
                {
                    TryDelete(realDll);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
        try
        {
            foreach (string realDll in Directory.EnumerateFiles(
                         directory,
                         "*.galforge-real.*.dll",
                         SearchOption.TopDirectoryOnly))
            {
                TryDelete(realDll);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static bool HasProcessInDirectory(string directory)
    {
        Process[] processes;
        try
        {
            processes = Process.GetProcesses();
        }
        catch
        {
            return false;
        }
        foreach (Process process in processes)
        {
            try
            {
                string? path = process.HasExited ? null : process.MainModule?.FileName;
                if (!string.IsNullOrWhiteSpace(path) &&
                    string.Equals(
                        Path.GetDirectoryName(Path.GetFullPath(path)),
                        Path.GetFullPath(directory),
                        StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
            catch
            {
            }
            finally
            {
                process.Dispose();
            }
        }
        return false;
    }

    public void ApplyEnvironment(IDictionary<string, string?> environment)
    {
        environment["GALFORGE_PROXY_PROBE"] = _probePath;
        environment["GALFORGE_PROXY_REAL"] = RealDllPath;
    }

    public void AttachProcess(int processId) => _processId = processId;

    public ValueTask DisposeAsync()
    {
        if (TryDeleteInstalledFiles()) return ValueTask.CompletedTask;
        string[] remaining = [ProxyPath, RealDllPath];
        _ = Task.Run(() => CleanupWhenProcessExitsAsync(_processId, remaining));
        return ValueTask.CompletedTask;
    }

    private bool TryDeleteInstalledFiles()
    {
        try
        {
            if (File.Exists(ProxyPath) && !TryDelete(ProxyPath)) return false;
            TryDelete(RealDllPath);
            return true;
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static async Task CleanupWhenProcessExitsAsync(int processId, string[] files)
    {
        DateTime deadline = DateTime.UtcNow.AddMinutes(30);
        while (DateTime.UtcNow < deadline)
        {
            bool running = false;
            if (processId > 0)
            {
                try
                {
                    using Process process = Process.GetProcessById(processId);
                    running = !process.HasExited;
                }
                catch (ArgumentException)
                {
                }
                catch (InvalidOperationException)
                {
                }
            }
            if (!running && CleanupFiles(files)) return;
            try
            {
                await Task.Delay(500).ConfigureAwait(false);
            }
            catch (Exception)
            {
                return;
            }
        }
    }

    private static bool CleanupFiles(string[] files)
    {
        foreach (string file in files)
        {
            if (File.Exists(file) && !TryDelete(file)) return false;
        }
        return true;
    }

    private static string? FindSystemDll(string dllName, bool is32Bit)
    {
        string windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        string systemDirectory = Environment.Is64BitProcess
            ? Path.Combine(windows, is32Bit ? "SysWOW64" : "System32")
            : Environment.SystemDirectory;
        string path = Path.Combine(systemDirectory, dllName);
        return File.Exists(path) ? path : null;
    }

    private static bool TryDelete(string path)
    {
        try
        {
            if (!File.Exists(path)) return true;
            File.Delete(path);
            return true;
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }
}
