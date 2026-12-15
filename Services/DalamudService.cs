using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FFXIVSimpleLauncher.Dalamud;
using FFXIVSimpleLauncher.Models;

namespace FFXIVSimpleLauncher.Services;

/// <summary>
/// Dalamud service supporting both auto-download and local path modes.
/// Downloads Dalamud from ffxiv-tc-port/Dalamud and assets from yanmucorp/DalamudAssets.
/// </summary>
public class DalamudService
{
    // yanmucorp DalamudAssets - GitHub raw content
    private const string ASSET_URL = "https://raw.githubusercontent.com/yanmucorp/DalamudAssets/master/assetCN.json";

    private readonly DirectoryInfo _baseDirectory;
    private readonly DirectoryInfo _configDirectory;
    private readonly DirectoryInfo _runtimeDirectory;
    private readonly DirectoryInfo _assetDirectory;
    private readonly DirectoryInfo _dalamudDirectory;
    private readonly DotNetRuntimeManager _runtimeManager;
    private readonly DalamudDownloader _dalamudDownloader;

    private readonly Func<TimeSpan, HttpClient> _createClient;
    private readonly TimeSpan _assetRetryDelay;

    private FileInfo? _runner;
    private string? _assetNotice;
    private DirectoryInfo? _currentAssetDirectory;

    public enum DalamudState
    {
        NotReady,
        Checking,
        DownloadingDalamud,
        DownloadingRuntime,
        DownloadingAssets,
        Ready,
        Failed
    }

    public DalamudState State { get; private set; } = DalamudState.NotReady;
    public string? ErrorMessage { get; private set; }

    /// <summary>
    /// What was postponed by the last preparation and why; null when everything is up to date.
    /// </summary>
    public string? Notice
    {
        get
        {
            var notices = new[]
            {
                SourceMode == DalamudSourceMode.AutoDownload ? _dalamudDownloader.UpdateNotice : null,
                _assetNotice
            }.Where(notice => notice != null).ToList();
            return notices.Count > 0 ? string.Join("\n", notices) : null;
        }
    }

    public event Action<string>? StatusChanged;
    public event Action<double>? ProgressChanged;

    /// <summary>
    /// Dalamud source mode (auto-download or local path).
    /// </summary>
    public DalamudSourceMode SourceMode { get; set; } = DalamudSourceMode.AutoDownload;

    /// <summary>
    /// Path to local Dalamud build directory (only used when SourceMode is LocalPath).
    /// </summary>
    public string? LocalDalamudPath { get; set; }

    /// <summary>
    /// Required .NET Runtime version for Dalamud (fetched from server).
    /// </summary>
    public string? RuntimeVersion => _runtimeManager.RequiredVersion;

    /// <summary>
    /// Installed Dalamud version (when using auto-download).
    /// </summary>
    public string? DalamudVersion => _dalamudDownloader.InstalledVersion;

    public DalamudService()
        : this(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "FFXIVSimpleLauncher",
            "Dalamud"))
    {
    }

    internal DalamudService(
        string baseDirectory, Func<TimeSpan, HttpClient>? createClient = null, TimeSpan? assetRetryDelay = null)
    {
        _createClient = createClient ?? (timeout => DownloadHttpClientFactory.Create(timeout));
        _assetRetryDelay = assetRetryDelay ?? TimeSpan.FromSeconds(1);
        _baseDirectory = new DirectoryInfo(baseDirectory);
        _configDirectory = new DirectoryInfo(Path.Combine(baseDirectory, "Config"));
        _runtimeDirectory = new DirectoryInfo(Path.Combine(baseDirectory, "Runtime"));
        _assetDirectory = new DirectoryInfo(Path.Combine(baseDirectory, "Assets"));
        _dalamudDirectory = new DirectoryInfo(Path.Combine(baseDirectory, "Injector"));

        // Initialize runtime manager
        _runtimeManager = new DotNetRuntimeManager(_runtimeDirectory, useCnMirror: true);
        _runtimeManager.StatusChanged += status => StatusChanged?.Invoke(status);
        _runtimeManager.ProgressChanged += progress => ProgressChanged?.Invoke(progress);

        // Initialize Dalamud downloader
        _dalamudDownloader = new DalamudDownloader(_dalamudDirectory);
        _dalamudDownloader.StatusChanged += status => StatusChanged?.Invoke(status);
        _dalamudDownloader.ProgressChanged += progress => ProgressChanged?.Invoke(progress);

        EnsureDirectories();
    }

    private void EnsureDirectories()
    {
        if (!_baseDirectory.Exists) _baseDirectory.Create();
        if (!_configDirectory.Exists) _configDirectory.Create();
        if (!_runtimeDirectory.Exists) _runtimeDirectory.Create();
        if (!_assetDirectory.Exists) _assetDirectory.Create();
    }

    private void ReportStatus(string status)
    {
        StatusChanged?.Invoke(status);
    }

    private void ReportProgress(double progress)
    {
        ProgressChanged?.Invoke(progress);
    }

    /// <summary>
    /// Get the effective Dalamud path based on source mode.
    /// </summary>
    private string GetEffectiveDalamudPath()
    {
        return SourceMode == DalamudSourceMode.AutoDownload
            ? _dalamudDirectory.FullName
            : LocalDalamudPath ?? string.Empty;
    }

    /// <summary>
    /// Ensure Dalamud is ready (downloaded/validated, runtime ready, assets ready).
    /// </summary>
    public async Task EnsureDalamudAsync()
    {
        if (State == DalamudState.Ready && Notice == null)
            return;

        State = DalamudState.Checking;
        ErrorMessage = null;

        try
        {
            // Step 1: Ensure Dalamud is available
            if (SourceMode == DalamudSourceMode.AutoDownload)
            {
                State = DalamudState.DownloadingDalamud;
                ReportStatus("檢查 Dalamud...");
                await _dalamudDownloader.EnsureDalamudAsync();
                ValidateDalamudPath(_dalamudDirectory.FullName);
            }
            else
            {
                if (string.IsNullOrEmpty(LocalDalamudPath))
                    throw new InvalidOperationException("請在設定中指定本地 Dalamud 路徑。");

                ReportStatus("驗證本地 Dalamud...");
                ValidateDalamudPath(LocalDalamudPath);
            }

            // Step 2: Ensure .NET Runtime is downloaded
            State = DalamudState.DownloadingRuntime;
            ReportStatus("檢查 .NET Runtime...");
            await _runtimeManager.EnsureRuntimeAsync();

            // Step 3: Ensure assets are downloaded
            State = DalamudState.DownloadingAssets;
            ReportStatus("檢查資源...");
            await EnsureAssetsAsync();

            State = DalamudState.Ready;
            ReportStatus("Dalamud 準備就緒！");
        }
        catch (Exception ex)
        {
            State = DalamudState.Failed;
            ErrorMessage = ex.Message;
            ReportStatus($"失敗: {ex.Message}");
            throw;
        }
    }

    /// <summary>
    /// Validate that a Dalamud path contains required files.
    /// </summary>
    private void ValidateDalamudPath(string path)
    {
        var dir = new DirectoryInfo(path);
        if (!dir.Exists)
            throw new DirectoryNotFoundException($"Dalamud 目錄不存在: {path}");

        var injectorPath = new FileInfo(Path.Combine(path, "Dalamud.Injector.exe"));
        if (!injectorPath.Exists)
            throw new FileNotFoundException($"找不到 Dalamud.Injector.exe: {path}");

        _runner = injectorPath;

        var requiredFiles = new[] { "Dalamud.dll", "FFXIVClientStructs.dll" };
        foreach (var file in requiredFiles)
        {
            var filePath = Path.Combine(path, file);
            if (!File.Exists(filePath))
                throw new FileNotFoundException($"找不到必要檔案: {file}");
        }

        ReportStatus("Dalamud 驗證通過");
    }

    internal async Task EnsureAssetsAsync()
    {
        _assetNotice = null;
        using var client = _createClient(TimeSpan.FromMinutes(5));
        client.DefaultRequestHeaders.CacheControl = new CacheControlHeaderValue { NoCache = true };

        ReportStatus("取得資源資訊...");
        var assetInfoJson = await client.GetStringAsync(ASSET_URL);
        var assetInfo = JsonSerializer.Deserialize<AssetInfo>(assetInfoJson);

        if (assetInfo == null)
            throw new Exception("無法解析資源資訊");

        var localVerFile = Path.Combine(_assetDirectory.FullName, "asset.ver");
        var currentDir = new DirectoryInfo(Path.Combine(_assetDirectory.FullName, assetInfo.Version.ToString()));

        if (UseCompletedAssets(assetInfo, localVerFile, currentDir))
            return;

        using var updateLock = await UpdateLock.AcquireAsync(_baseDirectory.FullName, TimeSpan.FromMinutes(3), ReportStatus);
        if (UseCompletedAssets(assetInfo, localVerFile, currentDir))
            return;

        State = DalamudState.DownloadingAssets;
        ReportStatus("下載資源...");
        currentDir.Create();

        if (!string.IsNullOrEmpty(assetInfo.PackageUrl))
        {
            await InstallAssetPackageAsync(client, assetInfo.PackageUrl, currentDir.FullName);
        }
        else if (assetInfo.Assets != null && assetInfo.Assets.Count > 0)
        {
            var failed = await DownloadAssetsAsync(client, assetInfo.Assets, currentDir.FullName);
            if (failed.Count > 0)
            {
                // 不寫 asset.ver：下次啟動只會補抓缺的檔案。
                var previousDir = new DirectoryInfo(
                    Path.Combine(_assetDirectory.FullName, ReadAssetVersion(localVerFile).ToString()));
                var keepPrevious = previousDir.Exists && previousDir.Name != currentDir.Name;
                _currentAssetDirectory = keepPrevious ? previousDir : currentDir;
                _assetNotice = $"有 {failed.Count} 個 Dalamud 資源檔沒有下載成功（{string.Join("、", failed.Take(3))}），" +
                    (keepPrevious ? "這次先沿用舊版資源；" : "遊戲內部分字型或圖示可能缺少；") + "下次啟動會再補抓。";
                ReportStatus(_assetNotice);
                return;
            }
        }

        VerifiedDownload.WriteTextAtomically(localVerFile, assetInfo.Version.ToString());
        _currentAssetDirectory = currentDir;

        // Create dev directory
        try
        {
            var devDir = new DirectoryInfo(Path.Combine(_assetDirectory.FullName, "dev"));
            if (devDir.Exists)
                devDir.Delete(true);
            CopyDirectory(currentDir.FullName, devDir.FullName);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // dev 只是備援；本體已經完整。
            ReportStatus($"警告: 無法更新備用資源: {ex.Message}");
        }

        CleanUpOldAssets(currentDir.Name);
        ReportStatus("資源準備就緒");
    }

    private static int ReadAssetVersion(string versionFile) =>
        File.Exists(versionFile) && int.TryParse(File.ReadAllText(versionFile).Trim(), out var version) ? version : 0;

    private bool UseCompletedAssets(AssetInfo assetInfo, string versionFile, DirectoryInfo directory)
    {
        directory.Refresh();
        if (ReadAssetVersion(versionFile) < assetInfo.Version || !directory.Exists)
            return false;

        // 舊版啟動器在檔案下載失敗時也會寫完成標記，所以還要看檔案在不在。
        if (string.IsNullOrEmpty(assetInfo.PackageUrl) &&
            assetInfo.Assets?.Any(asset => !File.Exists(Path.Combine(directory.FullName, asset.FileName))) == true)
            return false;

        _currentAssetDirectory = directory;
        ReportStatus("資源已是最新");
        return true;
    }

    private async Task InstallAssetPackageAsync(HttpClient client, string url, string directory)
    {
        var package = directory + ".part";
        var staging = directory + ".new";
        try
        {
            await VerifiedDownload.DownloadAsync(client, url, package);
            ReportStatus("解壓資源...");
            if (Directory.Exists(staging))
                Directory.Delete(staging, true);
            ZipFile.ExtractToDirectory(package, staging);
            Directory.Delete(directory, true);
            Directory.Move(staging, directory);
        }
        finally
        {
            VerifiedDownload.TryDeleteFile(package);
            VerifiedDownload.TryDeleteDirectory(staging);
        }
    }

    /// <returns>Names of the files that are still missing or wrong.</returns>
    private async Task<List<string>> DownloadAssetsAsync(HttpClient client, List<AssetEntry> assets, string directory)
    {
        var failed = new List<string>();
        var failedInARow = 0;

        for (var i = 0; i < assets.Count; i++)
        {
            var asset = assets[i];
            // 連續失敗多半是網路不通，不必把剩下的檔案逐一等到逾時。
            if (failedInARow >= 3)
            {
                failed.Add(asset.FileName);
                continue;
            }

            ReportStatus($"下載: {asset.FileName}");
            try
            {
                await DownloadAssetAsync(client, asset, VerifiedDownload.ResolveInside(directory, asset.FileName));
                failedInARow = 0;
            }
            catch (Exception ex)
            {
                failed.Add(asset.FileName);
                failedInARow++;
                ReportStatus($"警告: 無法下載 {asset.FileName}: {ex.Message}");
            }

            ReportProgress((double)(i + 1) / assets.Count * 100);
        }

        return failed;
    }

    private async Task DownloadAssetAsync(HttpClient client, AssetEntry asset, string path)
    {
        const int attempts = 3;
        var expected = asset.Hash?.Trim();
        if (File.Exists(path) && !string.IsNullOrEmpty(expected) && await HashAssetAsync(path) is { } existing &&
            existing.Equals(expected, StringComparison.OrdinalIgnoreCase))
            return;

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var partPath = path + ".part";
        string? previousHash = null;
        try
        {
            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    var mediaType = await VerifiedDownload.DownloadAsync(client, asset.Url, partPath);
                    var actual = await HashAssetAsync(partPath);
                    var matches = string.IsNullOrEmpty(expected) ||
                        actual.Equals(expected, StringComparison.OrdinalIgnoreCase);

                    // 來源兩次都給出同一份完整檔案＝清單的雜湊過期（鏡像站的字型更新過），不是下載壞掉。
                    var listIsStale = !matches && actual == previousHash && mediaType != "text/html";
                    if (listIsStale)
                        ReportStatus($"{asset.FileName} 和資源清單的雜湊不同，但來源內容一致，照常使用");
                    if (matches || listIsStale)
                    {
                        File.Move(partPath, path, overwrite: true);
                        return;
                    }

                    previousHash = actual;
                    throw new InvalidDataException("檔案內容和資源清單的 SHA-1 不符");
                }
                catch (Exception ex) when (attempt < attempts)
                {
                    ReportStatus($"{asset.FileName} 下載失敗，重試 ({attempt}/{attempts - 1}): {ex.Message}");
                    await Task.Delay(_assetRetryDelay * attempt);
                }
            }
        }
        finally
        {
            VerifiedDownload.TryDeleteFile(partPath);
        }
    }

    private static Task<string> HashAssetAsync(string path) =>
        Task.Run(() => VerifiedDownload.HashFile(path, HashAlgorithmName.SHA1));

    // 只清我們自己建的版本目錄；「local」是使用者放自訂資源的地方。執行中的遊戲可能還在讀舊版，留到下次。
    private void CleanUpOldAssets(string currentVersion)
    {
        var games = Process.GetProcessesByName("ffxiv_dx11");
        foreach (var game in games)
            game.Dispose();
        if (games.Length > 0)
            return;

        foreach (var dir in _assetDirectory.GetDirectories())
        {
            if (dir.Name != currentVersion && int.TryParse(dir.Name, out _))
                VerifiedDownload.TryDeleteDirectory(dir.FullName);
        }
    }

    private static void CopyDirectory(string sourceDir, string destDir)
    {
        Directory.CreateDirectory(destDir);

        foreach (var file in Directory.GetFiles(sourceDir))
        {
            var destFile = Path.Combine(destDir, Path.GetFileName(file));
            File.Copy(file, destFile, true);
        }

        foreach (var dir in Directory.GetDirectories(sourceDir))
        {
            var destSubDir = Path.Combine(destDir, Path.GetFileName(dir));
            CopyDirectory(dir, destSubDir);
        }
    }

    /// <summary>
    /// Validate the effective Dalamud path.
    /// </summary>
    public bool ValidateDalamud()
    {
        var path = GetEffectiveDalamudPath();
        if (string.IsNullOrEmpty(path))
            return false;

        var requiredFiles = new[]
        {
            "Dalamud.Injector.exe",
            "Dalamud.dll",
            "FFXIVClientStructs.dll"
        };

        return requiredFiles.All(f => File.Exists(Path.Combine(path, f)));
    }

    /// <summary>
    /// Launch game and inject Dalamud on a worker thread; the whole sequence blocks for up to two minutes.
    /// </summary>
    public Task<Process?> LaunchGameWithDalamudAsync(
        string gameExePath,
        string gameArgs,
        string gameVersion,
        int injectionDelay = 0,
        DalamudProfilePaths? profilePaths = null) =>
        Task.Run(() => LaunchGameWithDalamud(gameExePath, gameArgs, gameVersion, injectionDelay, profilePaths));

    private Process? LaunchGameWithDalamud(
        string gameExePath,
        string gameArgs,
        string gameVersion,
        int injectionDelay = 0,
        DalamudProfilePaths? profilePaths = null)
    {
        if (State != DalamudState.Ready || _runner == null)
            throw new InvalidOperationException("Dalamud 尚未準備就緒");

        var dalamudPath = GetEffectiveDalamudPath();
        var workingDir = Path.GetDirectoryName(_runner.FullName) ?? dalamudPath;

        var assetDir = _currentAssetDirectory?.FullName
            ?? Path.Combine(_assetDirectory.FullName, "dev");
        Directory.CreateDirectory(assetDir);

        profilePaths ??= CreateSharedProfilePaths();
        var pluginDirectory = profilePaths.InstalledPlugins;
        var devPluginDirectory = profilePaths.DevPlugins;
        var configPath = profilePaths.ConfigFile;
        var logPath = profilePaths.Logs;

        Directory.CreateDirectory(profilePaths.Root);
        Directory.CreateDirectory(pluginDirectory);
        Directory.CreateDirectory(devPluginDirectory);
        Directory.CreateDirectory(logPath);

        // Find and validate .NET Runtime
        ReportStatus("尋找 .NET Runtime...");
        var runtimePath = FindDotNetRuntime();

        if (string.IsNullOrEmpty(runtimePath))
        {
            ReportStatus("錯誤: 找不到有效的 .NET Runtime！");
            ReportStatus("已檢查位置:");
            ReportStatus($"  1. 託管: {_runtimeDirectory.FullName}");
            ReportStatus($"  2. XIVLauncherCN: {Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "XIVLauncherCN", "runtime")}");
            ReportStatus($"  3. XIVLauncher: {Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "XIVLauncher", "runtime")}");
            ReportStatus($"  4. 系統: {Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "dotnet")}");
            throw new Exception("找不到有效的 .NET Runtime。請確保 Runtime 已下載或安裝 .NET 9.0 Runtime。");
        }

        // Set environment variables for runtime
        Environment.SetEnvironmentVariable("DALAMUD_RUNTIME", runtimePath);
        Environment.SetEnvironmentVariable("DOTNET_ROOT", runtimePath);

        var gameWorkingDir = Path.GetDirectoryName(gameExePath) ?? "";
        ReportStatus("啟動遊戲...");

        // Launch game first
        var gameProcess = Process.Start(new ProcessStartInfo
        {
            FileName = gameExePath,
            WorkingDirectory = gameWorkingDir,
            Arguments = gameArgs,
            UseShellExecute = true
        });

        if (gameProcess == null)
            throw new Exception("無法啟動遊戲程序");

        // Wait for game window
        ReportStatus("等待遊戲視窗...");
        var windowWaitStart = DateTime.Now;
        var maxWindowWait = TimeSpan.FromSeconds(60);

        while (gameProcess.MainWindowHandle == IntPtr.Zero && !gameProcess.HasExited)
        {
            if (DateTime.Now - windowWaitStart > maxWindowWait)
            {
                throw new Exception("遊戲視窗在 60 秒內未出現");
            }
            Thread.Sleep(500);
            gameProcess.Refresh();
        }

        ThrowIfGameExited(gameProcess);

        // Additional wait after window appears
        var additionalWait = Math.Max(injectionDelay, 3000);
        ReportStatus($"視窗已出現。等待 {additionalWait / 1000} 秒後注入...");
        Thread.Sleep(additionalWait);
        ThrowIfGameExited(gameProcess);

        // Inject Dalamud
        ReportStatus("注入 Dalamud...");

        try
        {
            var output = InjectDalamud(
                _runner,
                gameProcess.Id,
                workingDir,
                configPath,
                pluginDirectory,
                devPluginDirectory,
                assetDir,
                4, // Language: 4 = ChineseTraditional (Taiwan)
                injectionDelay > 0 ? injectionDelay : 10000,
                runtimePath
            );
            if (!string.IsNullOrWhiteSpace(output))
            {
                ReportStatus($"注入器輸出: {output}");
            }
            ReportStatus("Dalamud 注入成功！");
        }
        catch (Exception ex)
        {
            ReportStatus($"Dalamud 注入失敗: {ex.Message}");
        }

        return gameProcess;
    }

    private static void ThrowIfGameExited(Process gameProcess)
    {
        if (gameProcess.HasExited)
            throw new Exception($"遊戲在注入完成前退出（{FormatExitCode(gameProcess.ExitCode)}）");
    }

    // 等待期間遊戲可能已結束、PID 被別的程式拿去用。
    internal static void ThrowIfNotGameProcess(int processId)
    {
        string name;
        try
        {
            using var process = Process.GetProcessById(processId);
            name = process.ProcessName;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            throw new InvalidOperationException($"遊戲（PID {processId}）已經結束，沒有注入 Dalamud");
        }

        if (!name.Equals("ffxiv_dx11", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"PID {processId} 現在是 {name}，不是遊戲，沒有注入 Dalamud");
    }

    internal static string FormatExitCode(int exitCode) => $"退出碼 {exitCode}，0x{exitCode:X8}";

    /// <summary>
    /// Find .NET runtime path.
    /// </summary>
    private string? FindDotNetRuntime()
    {
        // First check our managed runtime
        var managedRuntime = _runtimeManager.GetRuntimePath();
        if (!string.IsNullOrEmpty(managedRuntime) && ValidateRuntimeDirectory(managedRuntime))
        {
            ReportStatus($"使用託管 .NET Runtime: {managedRuntime}");
            LogRuntimeDetails(managedRuntime);
            return managedRuntime;
        }

        // Fallback: check our local runtime directory
        if (_runtimeDirectory.Exists && ValidateRuntimeDirectory(_runtimeDirectory.FullName))
        {
            ReportStatus($"使用本地 .NET Runtime: {_runtimeDirectory.FullName}");
            LogRuntimeDetails(_runtimeDirectory.FullName);
            return _runtimeDirectory.FullName;
        }

        // Fallback: XIVLauncherCN
        var xivLauncherCNRuntime = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "XIVLauncherCN", "runtime");
        if (Directory.Exists(xivLauncherCNRuntime) && ValidateRuntimeDirectory(xivLauncherCNRuntime))
        {
            ReportStatus($"使用 XIVLauncherCN .NET Runtime: {xivLauncherCNRuntime}");
            LogRuntimeDetails(xivLauncherCNRuntime);
            return xivLauncherCNRuntime;
        }

        // Fallback: XIVLauncher
        var xivLauncherRuntime = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "XIVLauncher", "runtime");
        if (Directory.Exists(xivLauncherRuntime) && ValidateRuntimeDirectory(xivLauncherRuntime))
        {
            ReportStatus($"使用 XIVLauncher .NET Runtime: {xivLauncherRuntime}");
            LogRuntimeDetails(xivLauncherRuntime);
            return xivLauncherRuntime;
        }

        // Fallback: system .NET
        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var systemDotNet = Path.Combine(programFiles, "dotnet");
        if (Directory.Exists(systemDotNet) && ValidateRuntimeDirectory(systemDotNet))
        {
            ReportStatus($"使用系統 .NET Runtime: {systemDotNet}");
            LogRuntimeDetails(systemDotNet);
            return systemDotNet;
        }

        ReportStatus("警告: 找不到有效的 .NET Runtime！");
        return null;
    }

    private bool ValidateRuntimeDirectory(string runtimePath)
    {
        if (string.IsNullOrEmpty(runtimePath) || !Directory.Exists(runtimePath))
            return false;

        var hostFxrPath = Path.Combine(runtimePath, "host", "fxr");
        if (!Directory.Exists(hostFxrPath))
            return false;

        var fxrVersions = Directory.GetDirectories(hostFxrPath);
        if (fxrVersions.Length == 0)
            return false;

        var hasHostFxr = fxrVersions.Any(v => File.Exists(Path.Combine(v, "hostfxr.dll")));
        if (!hasHostFxr)
            return false;

        var netCorePath = Path.Combine(runtimePath, "shared", "Microsoft.NETCore.App");
        if (!Directory.Exists(netCorePath) || Directory.GetDirectories(netCorePath).Length == 0)
            return false;

        return true;
    }

    private void LogRuntimeDetails(string runtimePath)
    {
        try
        {
            var hostFxrPath = Path.Combine(runtimePath, "host", "fxr");
            if (Directory.Exists(hostFxrPath))
            {
                var versions = Directory.GetDirectories(hostFxrPath).Select(Path.GetFileName);
                ReportStatus($"  - hostfxr 版本: {string.Join(", ", versions)}");
            }

            var netCorePath = Path.Combine(runtimePath, "shared", "Microsoft.NETCore.App");
            if (Directory.Exists(netCorePath))
            {
                var versions = Directory.GetDirectories(netCorePath).Select(Path.GetFileName);
                ReportStatus($"  - NETCore.App 版本: {string.Join(", ", versions)}");
            }

            var desktopPath = Path.Combine(runtimePath, "shared", "Microsoft.WindowsDesktop.App");
            if (Directory.Exists(desktopPath))
            {
                var versions = Directory.GetDirectories(desktopPath).Select(Path.GetFileName);
                ReportStatus($"  - WindowsDesktop.App 版本: {string.Join(", ", versions)}");
            }
        }
        catch { }
    }

    /// <summary>
    /// Check if the .NET Runtime is installed.
    /// </summary>
    public bool IsRuntimeInstalled() => _runtimeManager.IsRuntimeInstalled();

    /// <summary>
    /// Force re-download of the .NET Runtime.
    /// </summary>
    public async Task ForceUpdateRuntimeAsync() => await _runtimeManager.ForceUpdateAsync();

    /// <summary>
    /// Force re-download of Dalamud.
    /// </summary>
    public async Task ForceUpdateDalamudAsync() => await _dalamudDownloader.ForceUpdateAsync();

    /// <summary>
    /// Get the runtime directory path.
    /// </summary>
    public string GetRuntimeDirectoryPath() => _runtimeDirectory.FullName;

    /// <summary>
    /// Get the Dalamud directory path.
    /// </summary>
    public string GetDalamudDirectoryPath() => _dalamudDirectory.FullName;

    /// <summary>
    /// Inject Dalamud using command-line arguments.
    /// Returns the injector output for diagnostic purposes.
    /// </summary>
    /// <param name="isManualInject">true 為手動注入（使用新參數），false 為自動注入（使用原參數格式）</param>
    private string InjectDalamud(
        FileInfo runner,
        int gamePid,
        string workingDirectory,
        string configurationPath,
        string pluginDirectory,
        string devPluginDirectory,
        string assetDirectory,
        int language,
        int delayInitializeMs,
        string? runtimePath,
        bool safeMode = false,
        bool isManualInject = false)
    {
        ThrowIfNotGameProcess(gamePid);

        var launchArguments = new List<string>();

        if (isManualInject)
        {
            // 手動注入：使用新參數格式（針對已運行的遊戲）
            launchArguments.AddRange(new[]
            {
                "inject",
                gamePid.ToString(),
                $"--dalamud-working-directory=\"{workingDirectory}\"",
                $"--dalamud-configuration-path=\"{configurationPath}\"",
                $"--dalamud-plugin-directory=\"{pluginDirectory}\"",
                $"--dalamud-asset-directory=\"{assetDirectory}\"",
                $"--dalamud-client-language={language}",
                $"--dalamud-delay-initialize={delayInitializeMs}",
                "--fix-acl",
                "--se-debug-privilege"
            });
        }
        else
        {
            // 自動注入：使用原參數格式（v1.14.2 格式）
            launchArguments.AddRange(new[]
            {
                "inject",
                "-v",
                gamePid.ToString(),
                $"--dalamud-working-directory=\"{workingDirectory}\"",
                $"--dalamud-configuration-path=\"{configurationPath}\"",
                $"--dalamud-plugin-directory=\"{pluginDirectory}\"",
                $"--dalamud-dev-plugin-directory=\"{devPluginDirectory}\"",
                $"--dalamud-asset-directory=\"{assetDirectory}\"",
                $"--dalamud-client-language={language}",
                $"--dalamud-delay-initialize={delayInitializeMs}"
            });
        }

        if (safeMode)
        {
            launchArguments.Add("--no-plugin");
        }

        var argumentString = string.Join(" ", launchArguments);
        ReportStatus($"執行: Dalamud.Injector.exe inject {gamePid} ...");

        var psi = new ProcessStartInfo(runner.FullName)
        {
            Arguments = argumentString,
            WorkingDirectory = runner.Directory?.FullName ?? "",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        // Set environment variables for .NET Runtime
        if (!string.IsNullOrEmpty(runtimePath))
        {
            psi.Environment["DALAMUD_RUNTIME"] = runtimePath;
            psi.Environment["DOTNET_ROOT"] = runtimePath;
            ReportStatus($"環境變數: DALAMUD_RUNTIME = {runtimePath}");
        }
        else
        {
            ReportStatus("警告: 未指定 .NET Runtime 路徑！");
        }

        return RunInjector(psi, TimeSpan.FromSeconds(60), ReportStatus);
    }

    /// <summary>
    /// Run the injector and return everything it printed. Throws with the exit code and the output when it fails.
    /// </summary>
    internal static string RunInjector(ProcessStartInfo psi, TimeSpan timeout, Action<string> reportStatus)
    {
        using var process = Process.Start(psi) ?? throw new Exception("無法啟動 Dalamud.Injector.exe");

        var output = new StringBuilder();
        var error = new StringBuilder();
        var outputClosed = new TaskCompletionSource();
        var errorClosed = new TaskCompletionSource();

        void Collect(StringBuilder target, TaskCompletionSource closed, string prefix, string? line)
        {
            if (line == null)
            {
                closed.TrySetResult();
                return;
            }

            lock (target) target.AppendLine(line);
            reportStatus($"{prefix} {line}");
        }

        string Combined()
        {
            string text, errorText;
            lock (output) text = output.ToString().Trim();
            lock (error) errorText = error.ToString().Trim();
            return $"{text}\n{errorText}".Trim();
        }

        process.OutputDataReceived += (_, e) => Collect(output, outputClosed, "[Injector]", e.Data);
        process.ErrorDataReceived += (_, e) => Collect(error, errorClosed, "[Injector Error]", e.Data);
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        var exited = process.WaitForExit((int)timeout.TotalMilliseconds);
        if (!exited)
            process.Kill();

        // 行程結束後輸出事件可能還在路上。不用無參數的 WaitForExit()：子行程若握著管線，它會永遠等下去。
        Task.WaitAll(new Task[] { outputClosed.Task, errorClosed.Task }, TimeSpan.FromSeconds(5));

        if (!exited)
            throw new Exception($"Dalamud.Injector.exe 逾時（{timeout.TotalSeconds:0} 秒）: {Combined()}".TrimEnd(' ', ':'));

        if (process.ExitCode != 0)
        {
            var message = Combined();
            throw new Exception(
                $"注入失敗（{FormatExitCode(process.ExitCode)}）: {(message.Length == 0 ? "注入器沒有輸出任何訊息" : message)}");
        }

        return Combined();
    }

    public bool IsGameVersionSupported(string gameVersion) => true;
    public bool IsExactVersionMatch(string gameVersion) => true;
    public string? GetSupportedGameVersion() => null;

    /// <summary>
    /// 注入 Dalamud 到已運行的遊戲進程
    /// </summary>
    /// <param name="processId">目標遊戲進程 ID</param>
    /// <param name="injectionDelay">注入延遲 (毫秒)</param>
    /// <returns>注入器的輸出訊息</returns>
    public async Task<string> InjectToProcessAsync(
        int processId,
        int injectionDelay = 0,
        DalamudProfilePaths? profilePaths = null)
    {
        if (State != DalamudState.Ready || _runner == null)
            throw new InvalidOperationException("Dalamud 尚未準備就緒。請先呼叫 EnsureDalamudAsync()。");

        // 驗證進程是否存在
        Process targetProcess;
        try
        {
            targetProcess = Process.GetProcessById(processId);
            if (targetProcess.HasExited)
                throw new InvalidOperationException($"進程 {processId} 已退出");
        }
        catch (ArgumentException)
        {
            throw new InvalidOperationException($"找不到進程 ID: {processId}");
        }

        return await Task.Run(() =>
        {
            var dalamudPath = GetEffectiveDalamudPath();
            var workingDir = Path.GetDirectoryName(_runner.FullName) ?? dalamudPath;

            var assetDir = _currentAssetDirectory?.FullName
                ?? Path.Combine(_assetDirectory.FullName, "dev");
            Directory.CreateDirectory(assetDir);

            profilePaths ??= CreateSharedProfilePaths();
            var pluginDirectory = profilePaths.InstalledPlugins;
            var devPluginDirectory = profilePaths.DevPlugins;
            var configPath = profilePaths.ConfigFile;
            var logPath = profilePaths.Logs;

            Directory.CreateDirectory(profilePaths.Root);
            Directory.CreateDirectory(pluginDirectory);
            Directory.CreateDirectory(devPluginDirectory);
            Directory.CreateDirectory(logPath);

            // 找到並驗證 .NET Runtime
            ReportStatus("尋找 .NET Runtime...");
            var runtimePath = FindDotNetRuntime();

            if (string.IsNullOrEmpty(runtimePath))
            {
                throw new Exception("找不到有效的 .NET Runtime。請確保 Runtime 已下載或安裝 .NET 9.0 Runtime。");
            }

            // 設定環境變數
            Environment.SetEnvironmentVariable("DALAMUD_RUNTIME", runtimePath);
            Environment.SetEnvironmentVariable("DOTNET_ROOT", runtimePath);

            // 執行注入
            ReportStatus($"注入 Dalamud 到進程 {processId}...");

            var output = InjectDalamud(
                _runner,
                processId,
                workingDir,
                configPath,
                pluginDirectory,
                devPluginDirectory,
                assetDir,
                4, // Language: 4 = ChineseTraditional (Taiwan)
                injectionDelay > 0 ? injectionDelay : 10000,
                runtimePath,
                safeMode: false,
                isManualInject: true  // 手動注入使用新參數格式
            );

            ReportStatus("Dalamud 注入完成");
            return output;
        });
    }

    /// <summary>
    /// Prepare an already installed Dalamud without contacting update servers.
    /// This is intended as an explicit user-selected fallback when online preparation fails.
    /// </summary>
    public void PrepareExistingDalamud()
    {
        State = DalamudState.Checking;
        ErrorMessage = null;

        try
        {
            ReportStatus("驗證已安裝的 Dalamud...");
            ValidateDalamudPath(GetEffectiveDalamudPath());

            // 手動指定的目錄由使用者自己管理，內容不驗。
            if (SourceMode == DalamudSourceMode.AutoDownload &&
                DalamudPackage.FindDamagedFiles(_dalamudDirectory.FullName) is { Count: > 0 } damaged)
                throw new InvalidOperationException(
                    $"已安裝的 Dalamud 有 {damaged.Count} 個檔案損壞（{string.Join("、", damaged.Take(3))}），需要連線重新下載。");

            if (FindDotNetRuntime() == null)
                throw new InvalidOperationException("找不到可用的 .NET Runtime。");

            _currentAssetDirectory = FindCachedAssetDirectory()
                ?? throw new InvalidOperationException("找不到已下載的 Dalamud 資源快取。");

            State = DalamudState.Ready;
            ReportStatus("已使用本機既有的 Dalamud，略過線上更新檢查。");
        }
        catch (Exception ex)
        {
            State = DalamudState.Failed;
            ErrorMessage = ex.Message;
            ReportStatus($"無法使用本機 Dalamud: {ex.Message}");
            throw;
        }
    }

    private DirectoryInfo? FindCachedAssetDirectory()
    {
        var candidates = new List<DirectoryInfo>();
        var versionFile = Path.Combine(_assetDirectory.FullName, "asset.ver");

        if (File.Exists(versionFile))
        {
            var version = File.ReadAllText(versionFile).Trim();
            if (int.TryParse(version, out _))
                candidates.Add(new DirectoryInfo(Path.Combine(_assetDirectory.FullName, version)));
        }

        candidates.Add(new DirectoryInfo(Path.Combine(_assetDirectory.FullName, "dev")));
        candidates.AddRange(_assetDirectory
            .GetDirectories()
            .Where(directory => int.TryParse(directory.Name, out _))
            .OrderByDescending(directory => directory.LastWriteTimeUtc));

        return candidates
            .GroupBy(directory => directory.FullName, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.First())
            .FirstOrDefault(directory =>
                directory.Exists && directory.EnumerateFiles("*", SearchOption.AllDirectories).Any());
    }

    private DalamudProfilePaths CreateSharedProfilePaths()
    {
        return new DalamudProfilePaths(
            _configDirectory.FullName,
            Path.Combine(_configDirectory.FullName, "dalamudConfig.json"),
            Path.Combine(_configDirectory.FullName, "installedPlugins"),
            Path.Combine(_configDirectory.FullName, "devPlugins"),
            Path.Combine(_configDirectory.FullName, "logs"));
    }
}
