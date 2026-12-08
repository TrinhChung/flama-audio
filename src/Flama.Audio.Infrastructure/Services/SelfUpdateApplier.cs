using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Flama.Audio.Infrastructure.Services;

public static class SelfUpdateApplier
{
    public const string ApplyUpdateFlag = "--apply-update";
    public const string TargetArg = "--target";
    public const string PidArg = "--pid";
    public const string UpdatedFromArg = "--updated-from";
    public const string OldExeArg = "--old-exe";

    public static bool IsApplyUpdateInvocation(string[]? args)
    {
        if (args == null)
        {
            return false;
        }

        foreach (string arg in args)
        {
            if (string.Equals(arg, ApplyUpdateFlag, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    public static bool HasUpdatedFromMarker(string[]? args, out string? sourcePath)
    {
        sourcePath = GetOptionValue(args, UpdatedFromArg);
        return !string.IsNullOrWhiteSpace(sourcePath);
    }

    public static bool CanSelfReplaceExecutable(string? executablePath, out string? reason)
    {
        if (string.IsNullOrWhiteSpace(executablePath))
        {
            reason = "Không xác định được đường dẫn tệp thực thi đang chạy.";
            return false;
        }

        string trimmed = executablePath!.Trim();
        if (trimmed.StartsWith("\\\\", StringComparison.Ordinal) || trimmed.StartsWith("//", StringComparison.Ordinal))
        {
            reason = "Không hỗ trợ tự ghi đè tệp thực thi từ đường dẫn mạng (UNC).";
            return false;
        }

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(trimmed);
        }
        catch (Exception ex) when (ex is ArgumentException || ex is NotSupportedException || ex is PathTooLongException)
        {
            reason = "Đường dẫn tệp thực thi không hợp lệ.";
            return false;
        }

        if (Uri.TryCreate(fullPath, UriKind.Absolute, out Uri? uri) && uri.IsUnc)
        {
            reason = "Không hỗ trợ tự ghi đè tệp thực thi từ đường dẫn mạng (UNC).";
            return false;
        }

        string fileName = Path.GetFileName(fullPath);
        if (!fileName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            reason = "Chỉ hỗ trợ tự cập nhật cho tệp thực thi .exe.";
            return false;
        }

        if (string.Equals(fileName, "dotnet.exe", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(fileName, "testhost.exe", StringComparison.OrdinalIgnoreCase))
        {
            reason = $"Không ghi đè runtime host '{fileName}' khi chạy từ SDK/test.";
            return false;
        }

        reason = null;
        return true;
    }

    public static ProcessStartInfo BuildApplyHelperStartInfo(string stagedExePath, string targetExePath, int currentPid)
    {
        if (string.IsNullOrWhiteSpace(stagedExePath))
        {
            throw new ArgumentException("Staged executable path is required.", nameof(stagedExePath));
        }

        if (!CanSelfReplaceExecutable(targetExePath, out string? reason))
        {
            throw new InvalidOperationException(reason ?? "Invalid target executable path.");
        }

        var psi = new ProcessStartInfo
        {
            FileName = Path.GetFullPath(stagedExePath),
            WorkingDirectory = Path.GetDirectoryName(Path.GetFullPath(stagedExePath)) ?? Environment.CurrentDirectory,
            UseShellExecute = false
        };
        psi.ArgumentList.Add(ApplyUpdateFlag);
        psi.ArgumentList.Add(TargetArg);
        psi.ArgumentList.Add(Path.GetFullPath(targetExePath));
        psi.ArgumentList.Add(PidArg);
        psi.ArgumentList.Add(currentPid.ToString(CultureInfo.InvariantCulture));
        return psi;
    }

    public static int RunApplyMode(
        string[] args,
        string? selfExePathOverride = null,
        Func<string, string, string?, bool>? launchUpdatedProcess = null,
        string? fallbackAppDirectoryOverride = null)
    {
        string? rawTarget = GetOptionValue(args, TargetArg);
        if (!CanSelfReplaceExecutable(rawTarget, out _))
        {
            return 1;
        }

        string targetPath = Path.GetFullPath(rawTarget!.Trim());
        string? selfPath = selfExePathOverride ?? Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(selfPath) || !File.Exists(selfPath))
        {
            return 1;
        }

        string fullSelfPath = Path.GetFullPath(selfPath);

        if (int.TryParse(GetOptionValue(args, PidArg), NumberStyles.Integer, CultureInfo.InvariantCulture, out int pid) && pid > 0)
        {
            WaitForProcessExit(pid, TimeSpan.FromSeconds(15));
        }

        Func<string, string, string?, bool> launcher = launchUpdatedProcess ?? LaunchUpdatedExecutable;

        try
        {
            string? backupOld = ReplaceExecutableAtomically(fullSelfPath, targetPath);
            return launcher(targetPath, fullSelfPath, backupOld) ? 0 : 1;
        }
        catch (UnauthorizedAccessException)
        {
            try
            {
                string fallbackDir = fallbackAppDirectoryOverride ?? GetDefaultFallbackAppDirectory();
                Directory.CreateDirectory(fallbackDir);
                string fallbackTarget = Path.Combine(fallbackDir, "FlamaAudio-Portable.exe");
                string? backupOld = ReplaceExecutableAtomically(fullSelfPath, fallbackTarget);
                return launcher(fallbackTarget, fullSelfPath, backupOld) ? 0 : 1;
            }
            catch
            {
                return 1;
            }
        }
        catch
        {
            return 1;
        }
    }

    internal static string? ReplaceExecutableAtomically(string sourceExePath, string targetExePath)
    {
        string? targetDir = Path.GetDirectoryName(targetExePath);
        if (!string.IsNullOrWhiteSpace(targetDir))
        {
            Directory.CreateDirectory(targetDir);
        }

        string tempNew = targetExePath + ".new";
        string backupOld = targetExePath + ".old";

        RetryIo(() =>
        {
            if (File.Exists(tempNew))
            {
                File.Delete(tempNew);
            }
            if (File.Exists(backupOld))
            {
                File.Delete(backupOld);
            }
        });

        File.Copy(sourceExePath, tempNew, overwrite: true);

        bool movedExistingToOld = false;
        if (File.Exists(targetExePath))
        {
            RetryIo(() => File.Move(targetExePath, backupOld, overwrite: true));
            movedExistingToOld = true;
        }

        try
        {
            RetryIo(() => File.Move(tempNew, targetExePath, overwrite: true));
            return movedExistingToOld ? backupOld : null;
        }
        catch
        {
            if (movedExistingToOld && File.Exists(backupOld) && !File.Exists(targetExePath))
            {
                try
                {
                    RetryIo(() => File.Move(backupOld, targetExePath, overwrite: true));
                }
                catch
                {
                }
            }

            try
            {
                if (File.Exists(tempNew))
                {
                    File.Delete(tempNew);
                }
            }
            catch
            {
            }

            throw;
        }
    }

    public static async Task CleanupAfterUpdateAsync(
        string[]? args,
        string updatesDirectory,
        string? currentProcessPath = null,
        int initialDelayMs = 1500)
    {
        if (args == null || args.Length == 0)
        {
            return;
        }

        string? oldExe = GetOptionValue(args, OldExeArg);
        string? stagedExe = GetOptionValue(args, UpdatedFromArg);
        if (string.IsNullOrWhiteSpace(oldExe) && string.IsNullOrWhiteSpace(stagedExe))
        {
            return;
        }

        if (initialDelayMs > 0)
        {
            await Task.Delay(initialDelayMs).ConfigureAwait(false);
        }

        string? selfFull = string.IsNullOrWhiteSpace(currentProcessPath)
            ? null
            : Path.GetFullPath(currentProcessPath);

        if (!string.IsNullOrWhiteSpace(oldExe) &&
            oldExe!.Trim().EndsWith(".old", StringComparison.OrdinalIgnoreCase))
        {
            string oldFull = Path.GetFullPath(oldExe.Trim());
            if (!string.Equals(oldFull, selfFull, StringComparison.OrdinalIgnoreCase))
            {
                TryDeleteBestEffort(oldFull);
            }
        }

        if (!string.IsNullOrWhiteSpace(stagedExe) && !string.IsNullOrWhiteSpace(updatesDirectory))
        {
            string updatesRoot = Path.GetFullPath(updatesDirectory);
            if (!updatesRoot.EndsWith(Path.DirectorySeparatorChar))
            {
                updatesRoot += Path.DirectorySeparatorChar;
            }

            string stagedFull = Path.GetFullPath(stagedExe!.Trim());
            if (stagedFull.StartsWith(updatesRoot, StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(stagedFull, selfFull, StringComparison.OrdinalIgnoreCase))
            {
                TryDeleteBestEffort(stagedFull);
            }
        }
    }

    public static string GetDefaultFallbackAppDirectory()
    {
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return Path.Combine(localAppData, "Flama", "Audio", "app");
    }

    private static bool LaunchUpdatedExecutable(string targetExePath, string updatedFromPath, string? backupOldPath)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = targetExePath,
                WorkingDirectory = Path.GetDirectoryName(targetExePath) ?? Environment.CurrentDirectory,
                UseShellExecute = false
            };
            psi.ArgumentList.Add(UpdatedFromArg);
            psi.ArgumentList.Add(updatedFromPath);
            if (!string.IsNullOrWhiteSpace(backupOldPath))
            {
                psi.ArgumentList.Add(OldExeArg);
                psi.ArgumentList.Add(backupOldPath);
            }

            return Process.Start(psi) != null;
        }
        catch
        {
            return false;
        }
    }

    private static void WaitForProcessExit(int pid, TimeSpan timeout)
    {
        try
        {
            using var proc = Process.GetProcessById(pid);
            proc.WaitForExit((int)timeout.TotalMilliseconds);
        }
        catch
        {
        }
    }

    private static void RetryIo(Action action, int maxAttempts = 15, int delayMs = 300)
    {
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                action();
                return;
            }
            catch (IOException) when (attempt < maxAttempts)
            {
                Thread.Sleep(delayMs);
            }
        }
    }

    private static void TryDeleteBestEffort(string filePath)
    {
        for (int attempt = 1; attempt <= 5; attempt++)
        {
            try
            {
                if (File.Exists(filePath))
                {
                    File.Delete(filePath);
                }
                return;
            }
            catch (IOException) when (attempt < 5)
            {
                Thread.Sleep(300);
            }
            catch
            {
                return;
            }
        }
    }

    private static string? GetOptionValue(string[]? args, string optionName)
    {
        if (args == null)
        {
            return null;
        }

        for (int i = 0; i < args.Length - 1; i++)
        {
            if (string.Equals(args[i], optionName, StringComparison.OrdinalIgnoreCase))
            {
                return args[i + 1];
            }
        }

        return null;
    }
}
