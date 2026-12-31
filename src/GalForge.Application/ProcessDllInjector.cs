using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace GalForge.Application;

internal sealed record DllInjectionResult(
    bool Success,
    string? Error,
    bool ModuleVerified);

internal static class ProcessDllInjector
{
    private const uint ProcessCreateThread = 0x0002;
    private const uint ProcessVmOperation = 0x0008;
    private const uint ProcessVmRead = 0x0010;
    private const uint ProcessVmWrite = 0x0020;
    private const uint ProcessQueryInformation = 0x0400;
    private const uint ProcessQueryLimitedInformation = 0x1000;
    private const uint MemCommit = 0x00001000;
    private const uint MemReserve = 0x00002000;
    private const uint MemRelease = 0x00008000;
    private const uint WaitObject0 = 0x00000000;
    private const uint WaitTimeout = 0x00000102;
    private const uint ListModulesAll = 0x00000003;
    private const ushort ImageFileMachineI386 = 0x014c;
    private const ushort ImageFileMachineAmd64 = 0x8664;

    public static async ValueTask<DllInjectionResult> InjectAsync(
        int processId,
        string dllPath,
        string? injector32Path,
        CancellationToken cancellationToken)
    {
        if (!OperatingSystem.IsWindows() || !Environment.Is64BitProcess)
        {
            return new DllInjectionResult(
                false,
                "内置注入仅支持 64 位 Windows 主机。",
                false);
        }
        if (!File.Exists(dllPath))
            return new DllInjectionResult(false, $"找不到注入模块：{dllPath}", false);

        if (!TryDetectTargetBitness(processId, out bool is32Bit, out string? bitnessError))
            return new DllInjectionResult(false, bitnessError, false);

        if (is32Bit)
        {
            if (string.IsNullOrWhiteSpace(injector32Path) || !File.Exists(injector32Path))
                return new DllInjectionResult(false, "目标进程是 32 位，但当前构建缺少 32 位注入辅助程序。", false);
            return await Task.Run(
                () => InjectWithHelper(processId, dllPath, injector32Path, cancellationToken),
                cancellationToken).ConfigureAwait(false);
        }

        return await Task.Run(() => InjectCore(processId, dllPath, cancellationToken), cancellationToken)
            .ConfigureAwait(false);
    }

    internal static bool TryDetectTargetBitness(int processId, out bool is32Bit, out string? error)
    {
        is32Bit = false;
        if (!OperatingSystem.IsWindows())
        {
            error = "目标进程架构检测依赖 Win32 API，仅支持 Windows。";
            return false;
        }
        error = null;
        using SafeProcessHandle process = OpenProcess(ProcessQueryLimitedInformation, false, processId);
        if (process.IsInvalid)
        {
            error = $"无法打开目标进程以确认架构：{new Win32Exception(Marshal.GetLastWin32Error()).Message}";
            return false;
        }
        if (IsWow64Process2(process, out ushort processMachine, out ushort nativeMachine))
        {
            if (processMachine == ImageFileMachineI386)
            {
                is32Bit = true;
                return true;
            }
            if (processMachine == ImageFileMachineAmd64 ||
                processMachine == 0 && nativeMachine == ImageFileMachineAmd64)
            {
                return true;
            }
            error = $"目标进程机器类型 0x{nativeMachine:X4}/0x{processMachine:X4} 不受支持。";
            return false;
        }
        if (IsWow64Process(process, out bool wow64))
        {
            is32Bit = wow64;
            return true;
        }
        error = $"无法确认目标进程架构：{new Win32Exception(Marshal.GetLastWin32Error()).Message}";
        return false;
    }

    private static DllInjectionResult InjectWithHelper(
        int processId,
        string dllPath,
        string helperPath,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = Path.GetFullPath(helperPath),
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true,
                RedirectStandardOutput = true,
            };
            startInfo.ArgumentList.Add(processId.ToString(CultureInfo.InvariantCulture));
            startInfo.ArgumentList.Add(Path.GetFullPath(dllPath));
            using Process? helper = Process.Start(startInfo);
            if (helper is null)
                return new DllInjectionResult(false, "无法启动 32 位注入辅助程序。", false);
            if (!helper.WaitForExit(20_000))
            {
                try { helper.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
                return new DllInjectionResult(false, "32 位注入辅助程序等待超时。", false);
            }
            if (helper.ExitCode == 0)
                return new DllInjectionResult(true, null, true);
            string error = helper.StandardError.ReadToEnd().Trim();
            return new DllInjectionResult(
                false,
                $"32 位注入失败（退出码 {helper.ExitCode}）{(error.Length > 0 ? "：" + error : "")}",
                false);
        }
        catch (Exception e) when (e is Win32Exception or InvalidOperationException
            or IOException or UnauthorizedAccessException)
        {
            return new DllInjectionResult(false, $"32 位注入辅助程序启动失败：{e.Message}", false);
        }
    }

    private static DllInjectionResult InjectCore(
        int processId,
        string dllPath,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string fullPath = Path.GetFullPath(dllPath);
        uint access = ProcessCreateThread | ProcessVmOperation | ProcessVmRead |
                      ProcessVmWrite | ProcessQueryInformation;
        using SafeProcessHandle process = OpenProcess(access, false, processId);
        if (process.IsInvalid)
        {
            int error = Marshal.GetLastWin32Error();
            string hint = error == 5
                ? "访问被拒绝；目标可能以更高权限运行。"
                : new Win32Exception(error).Message;
            return new DllInjectionResult(false, $"无法打开目标进程进行注入：{hint}", false);
        }

        if (!IsX64Target(process, out string? architectureError))
            return new DllInjectionResult(false, architectureError, false);

        IntPtr loadLibrary = ResolveLoadLibraryAddress();
        if (loadLibrary == IntPtr.Zero)
            return new DllInjectionResult(false, "无法解析 kernel32!LoadLibraryW。", false);

        byte[] pathBytes = Encoding.Unicode.GetBytes(fullPath + '\0');
        IntPtr remoteBuffer = VirtualAllocEx(
            process,
            IntPtr.Zero,
            (nuint)pathBytes.Length,
            MemCommit | MemReserve,
            PageReadWrite);
        if (remoteBuffer == IntPtr.Zero)
        {
            int error = Marshal.GetLastWin32Error();
            return new DllInjectionResult(
                false,
                $"无法在目标进程分配路径缓冲区：{new Win32Exception(error).Message}",
                false);
        }

        try
        {
            if (!WriteProcessMemory(
                    process,
                    remoteBuffer,
                    pathBytes,
                    (nuint)pathBytes.Length,
                    out nuint written) ||
                written != (nuint)pathBytes.Length)
            {
                int error = Marshal.GetLastWin32Error();
                return new DllInjectionResult(
                    false,
                    $"无法写入目标进程路径缓冲区：{new Win32Exception(error).Message}",
                    false);
            }

            using SafeThreadHandle thread = CreateRemoteThread(
                process,
                IntPtr.Zero,
                0,
                loadLibrary,
                remoteBuffer,
                0,
                out _);
            if (thread.IsInvalid)
            {
                int error = Marshal.GetLastWin32Error();
                return new DllInjectionResult(
                    false,
                    $"CreateRemoteThread 失败：{new Win32Exception(error).Message}",
                    false);
            }

            uint wait = WaitForSingleObject(thread, 15_000);
            if (wait == WaitTimeout)
                return new DllInjectionResult(false, "注入线程等待超时，目标进程可能无响应。", false);
            if (wait != WaitObject0)
            {
                int error = Marshal.GetLastWin32Error();
                return new DllInjectionResult(
                    false,
                    $"等待注入线程失败：{new Win32Exception(error).Message}",
                    false);
            }

            if (GetExitCodeThread(thread, out uint exitCode) && exitCode != 0)
                return new DllInjectionResult(true, null, true);

            bool loaded = IsModuleLoaded(process, Path.GetFileName(fullPath));
            return loaded
                ? new DllInjectionResult(true, null, true)
                : new DllInjectionResult(
                    false,
                    "目标进程中的 LoadLibraryW 返回失败；模块位数、依赖或目标策略可能不兼容。",
                    false);
        }
        finally
        {
            VirtualFreeEx(process, remoteBuffer, 0, MemRelease);
        }
    }

    private static bool IsX64Target(SafeProcessHandle process, out string? error)
    {
        error = null;
        if (IsWow64Process2(process, out ushort processMachine, out ushort nativeMachine))
        {
            bool compatible = processMachine == ImageFileMachineAmd64 ||
                              processMachine == 0 &&
                              nativeMachine == ImageFileMachineAmd64;
            if (!compatible)
                error = $"目标进程机器类型为 0x{nativeMachine:X4}/0x{processMachine:X4}，与 x64 探针不兼容。";
            return compatible;
        }

        if (IsWow64Process(process, out bool wow64))
        {
            if (wow64)
            {
                error = "目标进程是 32 位进程，而内置探针是 x64。";
                return false;
            }
            return true;
        }

        error = $"无法确认目标进程架构：{new Win32Exception(Marshal.GetLastWin32Error()).Message}";
        return false;
    }

    private static IntPtr ResolveLoadLibraryAddress()
    {
        IntPtr kernel32 = GetModuleHandleW("kernel32.dll");
        return kernel32 == IntPtr.Zero ? IntPtr.Zero : GetProcAddress(kernel32, "LoadLibraryW");
    }

    private static bool IsModuleLoaded(SafeProcessHandle process, string fileName)
    {
        var modules = new IntPtr[512];
        if (!EnumProcessModulesEx(
                process,
                modules,
                (uint)(modules.Length * IntPtr.Size),
                out uint needed,
                ListModulesAll))
            return false;

        int count = (int)Math.Min((uint)modules.Length, needed / (uint)IntPtr.Size);
        var buffer = new char[1024];
        for (int i = 0; i < count; i++)
        {
            uint length = GetModuleBaseNameW(process, modules[i], buffer, (uint)buffer.Length);
            if (length > 0 &&
                new string(buffer, 0, (int)length).Equals(fileName, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private const uint PageReadWrite = 0x04;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeProcessHandle OpenProcess(uint desiredAccess, bool inheritHandle, int processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr VirtualAllocEx(
        SafeProcessHandle process,
        IntPtr address,
        nuint size,
        uint allocationType,
        uint protect);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool VirtualFreeEx(
        SafeProcessHandle process,
        IntPtr address,
        nuint size,
        uint freeType);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool WriteProcessMemory(
        SafeProcessHandle process,
        IntPtr baseAddress,
        [In] byte[] buffer,
        nuint size,
        out nuint bytesWritten);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeThreadHandle CreateRemoteThread(
        SafeProcessHandle process,
        IntPtr threadAttributes,
        nuint stackSize,
        IntPtr startAddress,
        IntPtr parameter,
        uint creationFlags,
        out int threadId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(SafeThreadHandle handle, uint milliseconds);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetExitCodeThread(SafeThreadHandle thread, out uint exitCode);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr GetModuleHandleW(string moduleName);

    [DllImport("kernel32.dll", CharSet = CharSet.Ansi, SetLastError = true)]
    private static extern IntPtr GetProcAddress(IntPtr module, string procedureName);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool IsWow64Process(SafeProcessHandle process, out bool wow64);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool IsWow64Process2(
        SafeProcessHandle process,
        out ushort processMachine,
        out ushort nativeMachine);

    [DllImport("psapi.dll", SetLastError = true)]
    private static extern bool EnumProcessModulesEx(
        SafeProcessHandle process,
        [Out] IntPtr[] modules,
        uint bytesNeeded,
        out uint bytesNeededOut,
        uint filterFlag);

    [DllImport("psapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetModuleBaseNameW(
        SafeProcessHandle process,
        IntPtr module,
        [Out] char[] baseName,
        uint size);

    private sealed class SafeThreadHandle : SafeHandleZeroOrMinusOneIsInvalid
    {
        private SafeThreadHandle()
            : base(true)
        {
        }

        protected override bool ReleaseHandle() => CloseHandle(handle);
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);
}
