using System.IO;
using System.Security.Cryptography;
using System.Text.Json;

namespace FFXIVSimpleLauncher.Services;

/// <summary>An extracted Dalamud directory: completeness check, in-use check and whole-directory replacement.</summary>
internal static class DalamudPackage
{
    private static readonly string[] RequiredFiles =
    {
        "Dalamud.Injector.exe",
        "Dalamud.dll",
        "FFXIVClientStructs.dll"
    };

    internal static bool HasRequiredFiles(string directory) =>
        RequiredFiles.All(file => File.Exists(Path.Combine(directory, file)));

    /// <summary>
    /// Files that are missing or differ from the hashes.json shipped in the package.
    /// Packages without hashes.json are only checked for the required files.
    /// </summary>
    internal static List<string> FindDamagedFiles(string directory)
    {
        var damaged = RequiredFiles.Where(file => !File.Exists(Path.Combine(directory, file))).ToList();

        var manifestPath = Path.Combine(directory, "hashes.json");
        if (!File.Exists(manifestPath))
            return damaged;

        Dictionary<string, string>? manifest;
        try
        {
            manifest = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(manifestPath));
        }
        catch (JsonException)
        {
            damaged.Add("hashes.json");
            return damaged;
        }

        foreach (var (file, expected) in manifest ?? new Dictionary<string, string>())
        {
            if (IsForOtherPlatform(file))
                continue;

            var path = VerifiedDownload.ResolveInside(directory, file);
            if (!File.Exists(path) ||
                !VerifiedDownload.HashFile(path, HashAlgorithmName.MD5).Equals(expected, StringComparison.OrdinalIgnoreCase))
                damaged.Add(file);
        }

        return damaged.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    // runtimes\linux-arm64\… 這類檔案遊戲不會載入，缺了不影響使用。
    private static bool IsForOtherPlatform(string file)
    {
        var parts = file.Split('\\', '/');
        return parts.Length > 2 &&
            parts[0].Equals("runtimes", StringComparison.OrdinalIgnoreCase) &&
            parts[1] is not ("win" or "win-x64");
    }

    /// <summary>
    /// Whether a running game (or injector) has files of this directory loaded.
    /// Windows 允許把載入中 DLL 的上層目錄改名，所以不能靠「搬移失敗」來判斷。
    /// </summary>
    internal static bool IsInUse(string directory) =>
        Directory.Exists(directory) &&
        Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories)
            .Where(file => Path.GetExtension(file).ToLowerInvariant() is ".dll" or ".exe")
            .Any(InstallationUsage.IsFileInUse);

    /// <summary>Put <paramref name="staging"/> in place of <paramref name="target"/>; on failure the old directory is put back.</summary>
    internal static void Replace(string staging, string target)
    {
        var previous = PreviousDirectory(target);
        if (Directory.Exists(previous))
            Directory.Delete(previous, true);

        var hadPrevious = Directory.Exists(target);
        if (hadPrevious)
            MoveWithRetry(target, previous);

        try
        {
            MoveWithRetry(staging, target);
        }
        catch
        {
            if (hadPrevious)
                MoveWithRetry(previous, target);
            throw;
        }

        VerifiedDownload.TryDeleteDirectory(previous);
    }

    /// <summary>Undo a replacement that was cut off (crash, power loss) between its two renames.</summary>
    internal static void RecoverInterruptedReplace(string target)
    {
        var previous = PreviousDirectory(target);
        if (!Directory.Exists(target) && Directory.Exists(previous))
            MoveWithRetry(previous, target);
    }

    private static string PreviousDirectory(string target) => target + ".old";

    // 防毒軟體掃描剛解開的檔案時，改名會短暫失敗。
    private static void MoveWithRetry(string source, string destination)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                Directory.Move(source, destination);
                return;
            }
            catch (Exception ex) when (attempt < 10 && ex is IOException or UnauthorizedAccessException)
            {
                Thread.Sleep(300);
            }
        }
    }
}
