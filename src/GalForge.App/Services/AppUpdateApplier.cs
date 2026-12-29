using System.Diagnostics;
using System.Globalization;
using System.Text;
using GalForge.Infrastructure.IO;

namespace GalForge.App.Services;

public sealed record ApplyUpdateResult(bool Succeeded, string? ErrorMessage = null);

public static class AppUpdateApplier
{
    private static readonly string[] RequiredLayoutFiles =
    [
        "GalForge.exe",
        "runtime/GalForge.App.dll",
        "runtime/GalForge.App.runtimeconfig.json",
        "runtime/GalForge.App.deps.json",
        "runtime/hostfxr.dll",
        "runtime/coreclr.dll",
        "data/schemes.builtin.json",
        "data/licenses/LICENSE",
        "data/licenses/THIRD_PARTY_NOTICES.md"
    ];

    private static readonly string[] ManagedEntries = ["GalForge.exe", "runtime", "data"];
    private static readonly string[] OptionalManagedFiles = ["galforge-cli.exe", "README.txt"];
    private static readonly TimeSpan WaitForParentTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan WaitForUnlockTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan PostUpdateWaitTimeout = TimeSpan.FromSeconds(15);

    public static bool HasValidDesktopLayout(string rootDir)
    {
        if (string.IsNullOrWhiteSpace(rootDir) || !Directory.Exists(rootDir))
            return false;

        foreach (string relative in RequiredLayoutFiles)
        {
            string full = Path.Combine(rootDir, relative.Replace('/', Path.DirectorySeparatorChar));
            if (!File.Exists(full))
                return false;
        }
        return true;
    }

    public static ApplyUpdateResult ApplyDirectorySwap(
        string sourcePayloadDir,
        string targetInstallDir,
        int? waitProcessId = null,
        string? errorLogPath = null,
        Action<string>? beforeMoveNewHook = null)
    {
        string? newDir = null;
        string? backupDir = null;
        List<string> movedToBackup = [];
        List<string> movedFromNew = [];

        try
        {
            if (string.IsNullOrWhiteSpace(sourcePayloadDir) || !Path.IsPathFullyQualified(sourcePayloadDir))
                return Fail("源更新目录必须是完整路径。", errorLogPath);
            if (string.IsNullOrWhiteSpace(targetInstallDir) || !Path.IsPathFullyQualified(targetInstallDir))
                return Fail("目标安装目录必须是完整路径。", errorLogPath);

            string srcFull = Path.TrimEndingDirectorySeparator(Path.GetFullPath(sourcePayloadDir));
            string dstFull = Path.TrimEndingDirectorySeparator(Path.GetFullPath(targetInstallDir));

            if (string.Equals(srcFull, Path.GetPathRoot(srcFull)?.TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase) ||
                string.Equals(dstFull, Path.GetPathRoot(dstFull)?.TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase))
            {
                return Fail("拒绝在磁盘根目录执行更新替换。", errorLogPath);
            }

            if (string.Equals(srcFull, dstFull, StringComparison.OrdinalIgnoreCase))
                return Fail("源更新目录与目标安装目录不能相同。", errorLogPath);

            if (!HasValidDesktopLayout(srcFull))
                return Fail("源更新目录缺少必要程序文件。", errorLogPath);

            string targetExe = Path.Combine(dstFull, "GalForge.exe");
            if (!Directory.Exists(dstFull) || !File.Exists(targetExe))
                return Fail("目标目录不是有效的 GalForge 桌面安装目录。", errorLogPath);

            if (waitProcessId is > 0)
                WaitForProcessExit(waitProcessId.Value, WaitForParentTimeout);

            string token = Guid.NewGuid().ToString("N");
            newDir = Path.Combine(dstFull, $".galforge-update-new-{token}");
            backupDir = Path.Combine(dstFull, $".galforge-update-backup-{token}");
            Directory.CreateDirectory(newDir);

            // Copy onto the target volume before swapping so subsequent moves stay atomic renames.
            List<string> entriesToSwap = [.. ManagedEntries];
            CopyEntry(Path.Combine(srcFull, "GalForge.exe"), Path.Combine(newDir, "GalForge.exe"));
            CopyDirectoryRecursive(Path.Combine(srcFull, "runtime"), Path.Combine(newDir, "runtime"));
            CopyDirectoryRecursive(Path.Combine(srcFull, "data"), Path.Combine(newDir, "data"));
            foreach (string file in OptionalManagedFiles)
            {
                string srcFile = Path.Combine(srcFull, file);
                if (File.Exists(srcFile) && !File.GetAttributes(srcFile).HasFlag(FileAttributes.ReparsePoint))
                {
                    CopyEntry(srcFile, Path.Combine(newDir, file));
                    entriesToSwap.Add(file);
                }
            }

            WaitForFileUnlock(targetExe, WaitForUnlockTimeout);
            string targetCliExe = Path.Combine(dstFull, "galforge-cli.exe");
            if (entriesToSwap.Contains("galforge-cli.exe") && File.Exists(targetCliExe))
                WaitForFileUnlock(targetCliExe, TimeSpan.FromSeconds(3));

            Directory.CreateDirectory(backupDir);

            foreach (string entry in entriesToSwap)
            {
                string destPath = Path.Combine(dstFull, entry);
                string bakPath = Path.Combine(backupDir, entry);
                if (MoveIfExists(destPath, bakPath))
                    movedToBackup.Add(entry);
            }

            beforeMoveNewHook?.Invoke(dstFull);

            foreach (string entry in entriesToSwap)
            {
                string stagedPath = Path.Combine(newDir, entry);
                string destPath = Path.Combine(dstFull, entry);
                MoveIfExists(stagedPath, destPath);
                movedFromNew.Add(entry);
            }

            TryDeleteDirectoryWithRetries(newDir);
            TryDeleteDirectoryWithRetries(backupDir);
            return new ApplyUpdateResult(true);
        }
        catch (Exception ex)
        {
            if (backupDir is not null)
            {
                string dstFull = Path.TrimEndingDirectorySeparator(Path.GetFullPath(targetInstallDir));
                for (int i = movedFromNew.Count - 1; i >= 0; i--)
                {
                    string entry = movedFromNew[i];
                    TryDeleteEntry(Path.Combine(dstFull, entry));
                }

                for (int i = movedToBackup.Count - 1; i >= 0; i--)
                {
                    string entry = movedToBackup[i];
                    try
                    {
                        MoveIfExists(Path.Combine(backupDir, entry), Path.Combine(dstFull, entry));
                    }
                    catch { }
                }

                TryDeleteDirectoryIfEmpty(backupDir);
            }

            if (newDir is not null)
                TryDeleteDirectoryWithRetries(newDir);

            return Fail(ex.Message, errorLogPath);
        }
    }

    public static int RunApplyUpdate(string[] args)
    {
        int? waitPid = null;
        string? sourceDir = null;
        string? targetDir = null;
        string? cleanupDir = null;
        bool noRelaunch = false;

        for (int i = 1; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--pid" when i + 1 < args.Length:
                    if (int.TryParse(args[++i], NumberStyles.Integer, CultureInfo.InvariantCulture, out int pid) && pid > 0)
                        waitPid = pid;
                    break;
                case "--source" when i + 1 < args.Length:
                    sourceDir = args[++i];
                    break;
                case "--target" when i + 1 < args.Length:
                    targetDir = args[++i];
                    break;
                case "--cleanup-dir" when i + 1 < args.Length:
                    cleanupDir = args[++i];
                    break;
                case "--no-relaunch":
                    noRelaunch = true;
                    break;
            }
        }

        string errorLog = Path.Combine(GalForgePaths.UpdatesDirectory, "last-update-error.log");
        var result = ApplyDirectorySwap(sourceDir ?? string.Empty, targetDir ?? string.Empty, waitPid, errorLog);

        if (!noRelaunch && !string.IsNullOrWhiteSpace(targetDir))
        {
            try
            {
                string relaunchExe = Path.Combine(Path.GetFullPath(targetDir), "GalForge.exe");
                if (File.Exists(relaunchExe))
                {
                    var psi = new ProcessStartInfo(relaunchExe)
                    {
                        UseShellExecute = false,
                        WorkingDirectory = Path.GetFullPath(targetDir)
                    };
                    if (result.Succeeded && !string.IsNullOrWhiteSpace(cleanupDir))
                    {
                        psi.ArgumentList.Add("--post-update-cleanup");
                        psi.ArgumentList.Add(cleanupDir);
                        psi.ArgumentList.Add("--wait-pid");
                        psi.ArgumentList.Add(Environment.ProcessId.ToString(CultureInfo.InvariantCulture));
                    }
                    Process.Start(psi);
                }
            }
            catch (Exception ex)
            {
                WriteErrorLog(errorLog, $"Relaunch failed: {ex.Message}");
            }
        }

        return result.Succeeded ? 0 : 1;
    }

    public static bool TryDeleteAllowedUpdateDirectory(string candidateDir, string? allowedUpdatesRoot = null)
    {
        if (string.IsNullOrWhiteSpace(candidateDir))
            return false;

        try
        {
            string allowedRoot = Path.TrimEndingDirectorySeparator(
                Path.GetFullPath(allowedUpdatesRoot ?? GalForgePaths.UpdatesDirectory));
            string allowedRootWithSep = allowedRoot + Path.DirectorySeparatorChar;
            string candidateFull = Path.TrimEndingDirectorySeparator(Path.GetFullPath(candidateDir));

            if (string.Equals(candidateFull, allowedRoot, StringComparison.OrdinalIgnoreCase) ||
                !candidateFull.StartsWith(allowedRootWithSep, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            if (!Directory.Exists(candidateFull))
                return true;

            for (int attempt = 0; attempt < 5; attempt++)
            {
                try
                {
                    Directory.Delete(candidateFull, recursive: true);
                    return true;
                }
                catch (DirectoryNotFoundException)
                {
                    return true;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    if (attempt < 4)
                        Thread.Sleep(300);
                }
            }

            return !Directory.Exists(candidateFull);
        }
        catch
        {
            return false;
        }
    }

    public static void SchedulePostUpdateCleanup(string[] args, string? allowedUpdatesRoot = null)
    {
        if (args.Length < 2)
            return;

        string cleanupDir = args[1];
        int? waitPid = null;
        for (int i = 2; i < args.Length; i++)
        {
            if (args[i] == "--wait-pid" && i + 1 < args.Length &&
                int.TryParse(args[++i], NumberStyles.Integer, CultureInfo.InvariantCulture, out int pid) && pid > 0)
            {
                waitPid = pid;
            }
        }

        string installDir = GalForgePaths.InstallationDirectory;
        _ = Task.Run(() =>
        {
            if (waitPid is > 0)
                WaitForProcessExit(waitPid.Value, PostUpdateWaitTimeout);

            TryDeleteAllowedUpdateDirectory(cleanupDir, allowedUpdatesRoot);
            CleanupStaleSwapDirectories(installDir);
        });
    }

    private static void CleanupStaleSwapDirectories(string installDir)
    {
        try
        {
            if (!Directory.Exists(installDir))
                return;

            foreach (var dir in Directory.EnumerateDirectories(installDir, ".galforge-update-backup-*"))
                TryDeleteDirectoryWithRetries(dir);
            foreach (var dir in Directory.EnumerateDirectories(installDir, ".galforge-update-new-*"))
                TryDeleteDirectoryWithRetries(dir);
        }
        catch { }
    }

    private static void WaitForProcessExit(int pid, TimeSpan timeout)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            process.WaitForExit((int)Math.Min(timeout.TotalMilliseconds, int.MaxValue));
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            // Parent process already exited.
        }
    }

    private static void WaitForFileUnlock(string path, TimeSpan timeout)
    {
        var sw = Stopwatch.StartNew();
        while (true)
        {
            try
            {
                using var _ = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                return;
            }
            catch (IOException) when (sw.Elapsed < timeout)
            {
                Thread.Sleep(200);
            }
        }
    }

    private static void CopyEntry(string sourceFile, string destFile)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(destFile)!);
        File.Copy(sourceFile, destFile, overwrite: true);
    }

    private static void CopyDirectoryRecursive(string sourceDir, string destDir)
    {
        Directory.CreateDirectory(destDir);
        foreach (string file in Directory.EnumerateFiles(sourceDir))
            File.Copy(file, Path.Combine(destDir, Path.GetFileName(file)), overwrite: true);

        foreach (string subDir in Directory.EnumerateDirectories(sourceDir))
            CopyDirectoryRecursive(subDir, Path.Combine(destDir, Path.GetFileName(subDir)));
    }

    private static bool MoveIfExists(string source, string destination)
    {
        if (File.Exists(source))
        {
            File.Move(source, destination);
            return true;
        }
        if (Directory.Exists(source))
        {
            Directory.Move(source, destination);
            return true;
        }
        return false;
    }

    private static void TryDeleteEntry(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
            else if (Directory.Exists(path))
                Directory.Delete(path, recursive: true);
        }
        catch { }
    }

    private static void TryDeleteDirectoryWithRetries(string dir)
    {
        for (int attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                if (!Directory.Exists(dir))
                    return;
                Directory.Delete(dir, recursive: true);
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (attempt < 2)
                    Thread.Sleep(150);
            }
        }
    }

    private static void TryDeleteDirectoryIfEmpty(string dir)
    {
        try
        {
            if (Directory.Exists(dir) && !Directory.EnumerateFileSystemEntries(dir).Any())
                Directory.Delete(dir, recursive: false);
        }
        catch { }
    }

    private static ApplyUpdateResult Fail(string message, string? errorLogPath)
    {
        WriteErrorLog(errorLogPath, message);
        return new ApplyUpdateResult(false, message);
    }

    private static void WriteErrorLog(string? errorLogPath, string message)
    {
        if (string.IsNullOrWhiteSpace(errorLogPath))
            return;

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(errorLogPath))!);
            string line = $"[{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss zzz}] {message}{Environment.NewLine}";
            File.AppendAllText(errorLogPath, line, new UTF8Encoding(false));
        }
        catch { }
    }
}
