using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace FFXIVSimpleLauncher.Services;

/// <summary>Tells whether the game or the official launcher of one specific installation is running.</summary>
internal static class InstallationUsage
{
    private const string GameLabel = "遊戲";

    private static readonly (string ProcessName, string Label)[] WatchedProcesses =
    {
        ("ffxiv_dx11", GameLabel),
        ("ffxivboot", "官方啟動器"),
        ("ffxivboot64", "官方啟動器"),
        ("ffxivlauncher64", "官方啟動器"),
        ("FfxivLauncherTC", "官方啟動器"),
        ("ffxivupdater64", "官方更新程式")
    };

    /// <summary>Names of the programs to close before touching the files below <paramref name="installationPath"/>.</summary>
    internal static IReadOnlyList<string> FindBlockers(string installationPath)
    {
        var running = new List<(string Label, string? Path)>();
        foreach (var (processName, label) in WatchedProcesses)
        {
            foreach (var process in Process.GetProcessesByName(processName))
            {
                using (process)
                    running.Add((label, GetImagePath(process.Id)));
            }
        }

        var blockers = SelectBlockers(running, installationPath);

        // 安裝目錄若是連結或網路資料夾，行程路徑會對不上；執行檔被占用仍看得出來。
        if (!blockers.Contains(GameLabel) &&
            IsFileInUse(Path.Combine(installationPath, "game", "ffxiv_dx11.exe")))
            blockers.Add(GameLabel);

        return blockers;
    }

    /// <summary>A process whose path cannot be read counts as a blocker; another installation's process does not.</summary>
    internal static List<string> SelectBlockers(
        IEnumerable<(string Label, string? Path)> running, string installationPath)
    {
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(installationPath)) + Path.DirectorySeparatorChar;
        return running
            .Where(process => process.Path == null ||
                Path.GetFullPath(process.Path).StartsWith(root, StringComparison.OrdinalIgnoreCase))
            .Select(process => process.Label)
            .Distinct()
            .ToList();
    }

    /// <summary>True when a running program has the file loaded or open in a way that prevents replacing it.</summary>
    internal static bool IsFileInUse(string path)
    {
        const int sharingViolation = unchecked((int)0x80070020);
        const int lockViolation = unchecked((int)0x80070021);
        const int userMappedFile = unchecked((int)0x800704C8);

        if (!File.Exists(path))
            return false;

        try
        {
            using var stream = new FileStream(
                path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
            return false;
        }
        catch (IOException ex)
        {
            return ex.HResult is sharingViolation or lockViolation or userMappedFile;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static string? GetImagePath(int processId)
    {
        const uint queryLimitedInformation = 0x1000;
        var handle = OpenProcess(queryLimitedInformation, false, processId);
        if (handle == IntPtr.Zero)
            return null;

        try
        {
            var buffer = new StringBuilder(32768);
            var length = buffer.Capacity;
            return QueryFullProcessImageName(handle, 0, buffer, ref length) ? buffer.ToString() : null;
        }
        finally
        {
            CloseHandle(handle);
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint access, bool inheritHandle, int processId);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool QueryFullProcessImageName(IntPtr process, int flags, StringBuilder path, ref int length);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr handle);
}

/// <summary>Cross-process lock held as an exclusively opened file; Windows releases it even when the launcher crashes.</summary>
internal static class UpdateLock
{
    /// <summary>Wait for another launcher to finish instead of failing right away.</summary>
    internal static async Task<IDisposable> AcquireAsync(string directory, TimeSpan timeout, Action<string> reportStatus)
    {
        var deadline = DateTime.UtcNow + timeout;
        var reported = false;
        while (true)
        {
            if (TryAcquire(directory) is { } acquired)
                return acquired;
            if (DateTime.UtcNow >= deadline)
                throw new TimeoutException("另一個啟動器正在更新 Dalamud，等待太久沒有完成。請關閉那個啟動器後再試一次");

            if (!reported)
                reportStatus("等待另一個啟動器完成 Dalamud 更新...");
            reported = true;
            await Task.Delay(500);
        }
    }

    internal static IDisposable? TryAcquire(string directory)
    {
        Directory.CreateDirectory(directory);
        try
        {
            return new FileStream(
                Path.Combine(directory, "update.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite,
                FileShare.None, 1, FileOptions.DeleteOnClose);
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            // 對方正在關閉、檔案處於待刪除狀態。
            return null;
        }
    }
}
