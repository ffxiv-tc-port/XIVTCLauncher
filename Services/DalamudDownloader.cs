using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using SevenZipExtractor;

namespace FFXIVSimpleLauncher.Services;

/// <summary>
/// Downloads and manages Dalamud from ffxiv-tc-port/Dalamud releases.
/// </summary>
public class DalamudDownloader
{
    // ffxiv-tc-port/Dalamud release API
    private const string RELEASES_API_URL = "https://api.github.com/repos/ffxiv-tc-port/Dalamud/releases/latest";
    private static readonly string[] RELEASE_MANIFEST_URLS =
    {
        RELEASES_API_URL,
        "https://cdn.jsdelivr.net/gh/ffxiv-tc-port/XIVTCLauncher@main/cdn/dalamud/latest-release.json",
        "https://fastly.jsdelivr.net/gh/ffxiv-tc-port/XIVTCLauncher@main/cdn/dalamud/latest-release.json",
    };
    private const string RELEASES_URL = "https://github.com/ffxiv-tc-port/Dalamud/releases";

    private static readonly TimeSpan LockTimeout = TimeSpan.FromMinutes(3);

    private readonly DirectoryInfo _dalamudDirectory;
    private readonly HttpClient _httpClient;

    public event Action<string>? StatusChanged;
    public event Action<double>? ProgressChanged;

    /// <summary>
    /// Current installed version tag.
    /// </summary>
    public string? InstalledVersion { get; private set; }

    /// <summary>
    /// Latest available version tag.
    /// </summary>
    public string? LatestVersion { get; private set; }

    /// <summary>
    /// Why the installed version was kept although a newer one exists; null when nothing was postponed.
    /// </summary>
    public string? UpdateNotice { get; private set; }

    private string LockDirectory => _dalamudDirectory.Parent?.FullName ?? _dalamudDirectory.FullName;

    public DalamudDownloader(DirectoryInfo dalamudDirectory)
        : this(dalamudDirectory, null)
    {
    }

    internal DalamudDownloader(DirectoryInfo dalamudDirectory, HttpClient? httpClient)
    {
        _dalamudDirectory = dalamudDirectory;
        _httpClient = httpClient ?? DownloadHttpClientFactory.Create(TimeSpan.FromMinutes(30));
        _httpClient.DefaultRequestHeaders.CacheControl = new CacheControlHeaderValue { NoCache = true };
        _httpClient.DefaultRequestHeaders.UserAgent.ParseAdd("XIVTCLauncher/1.0");
        _httpClient.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github.v3+json"));
    }

    private void ReportStatus(string status) => StatusChanged?.Invoke(status);
    private void ReportProgress(double progress) => ProgressChanged?.Invoke(progress);

    /// <summary>
    /// Get the Dalamud installation directory.
    /// </summary>
    public string GetDalamudPath() => _dalamudDirectory.FullName;

    /// <summary>
    /// Check if Dalamud is installed and valid.
    /// </summary>
    public bool IsDalamudInstalled()
    {
        return DalamudPackage.HasRequiredFiles(_dalamudDirectory.FullName);
    }

    /// <summary>
    /// Load installed version from version file.
    /// </summary>
    public void LoadInstalledVersion()
    {
        var versionFile = Path.Combine(_dalamudDirectory.FullName, "version.txt");
        if (File.Exists(versionFile))
        {
            InstalledVersion = File.ReadAllText(versionFile).Trim();
        }
    }

    /// <summary>
    /// Fetch the latest release info from GitHub with retry mechanism.
    /// </summary>
    /// <param name="maxRetries">Maximum number of retry attempts (default: 3)</param>
    /// <param name="initialDelayMs">Initial delay in milliseconds before first retry (default: 1000)</param>
    public async Task<GitHubRelease?> FetchLatestReleaseAsync(int maxRetries = 3, int initialDelayMs = 1000)
    {
        Exception? lastException = null;

        for (int attempt = 0; attempt <= maxRetries; attempt++)
        {
            try
            {
                if (attempt == 0)
                {
                    ReportStatus("檢查 Dalamud 更新...");
                }
                else
                {
                    var delayMs = initialDelayMs * (int)Math.Pow(2, attempt - 1); // Exponential backoff
                    ReportStatus($"重試中 ({attempt}/{maxRetries})，等待 {delayMs / 1000.0:F1} 秒...");
                    await Task.Delay(delayMs);
                    ReportStatus($"重試取得 GitHub 資訊 ({attempt}/{maxRetries})...");
                }

                var release = await FetchReleaseFromAnySourceAsync();

                if (release != null)
                {
                    LatestVersion = release.TagName;
                    ReportStatus($"最新 Dalamud 版本: {LatestVersion}");
                }

                return release;
            }
            catch (Exception ex)
            {
                lastException = ex;
                if (attempt < maxRetries)
                {
                    ReportStatus($"取得 GitHub 資訊失敗: {ex.Message}");
                }
            }
        }

        ReportStatus($"檢查更新失敗 (已重試 {maxRetries} 次): {lastException?.Message}");
        return null;
    }

    private async Task<GitHubRelease?> FetchReleaseFromAnySourceAsync()
    {
        Exception? lastException = null;

        foreach (var url in RELEASE_MANIFEST_URLS)
        {
            try
            {
                ReportStatus($"Checking Dalamud release source: {GetSourceName(url)}");
                var json = await _httpClient.GetStringAsync(url);
                var release = JsonSerializer.Deserialize<GitHubRelease>(json);

                if (string.IsNullOrWhiteSpace(release?.TagName))
                    throw new InvalidDataException("release manifest is missing tag_name");

                // 同一 repo 也發插件 CI 用的相依包；latest 若指到沒有 latest.7z 的 release，改試下一個來源（CDN 清單）。
                if (release.Assets?.Any(a => a.Name?.Equals("latest.7z", StringComparison.OrdinalIgnoreCase) == true) != true)
                    throw new InvalidDataException($"release {release.TagName} has no latest.7z");

                return release;
            }
            catch (Exception ex)
            {
                lastException = ex;
                ReportStatus($"{GetSourceName(url)} release source failed: {ex.Message}");
            }
        }

        throw new HttpRequestException($"Unable to fetch Dalamud release metadata from all sources: {lastException?.Message}", lastException);
    }

    private static string GetSourceName(string url)
    {
        if (url.Contains("api.github.com", StringComparison.OrdinalIgnoreCase))
            return "GitHub";

        if (url.Contains("jsdelivr.net", StringComparison.OrdinalIgnoreCase))
            return "jsDelivr CDN";

        return new Uri(url).Host;
    }

    /// <summary>
    /// Check if an update is available.
    /// </summary>
    public async Task<bool> IsUpdateAvailableAsync()
    {
        LoadInstalledVersion();
        var release = await FetchLatestReleaseAsync();

        if (release == null || string.IsNullOrEmpty(LatestVersion))
            return false;

        if (string.IsNullOrEmpty(InstalledVersion))
            return true;

        return InstalledVersion != LatestVersion;
    }

    /// <summary>
    /// Ensure Dalamud is downloaded, undamaged and up-to-date.
    /// </summary>
    public async Task EnsureDalamudAsync()
    {
        UpdateNotice = null;
        var release = await FetchLatestReleaseAsync();
        if (await CanUseInstalledAsync(release))
            return;

        using var updateLock = await UpdateLock.AcquireAsync(LockDirectory, LockTimeout, ReportStatus);

        // 等待期間另一個啟動器可能已經裝好；也可能要先把上次換到一半的目錄換回來。
        DalamudPackage.RecoverInterruptedReplace(_dalamudDirectory.FullName);
        if (await CanUseInstalledAsync(release))
            return;

        if (release == null)
        {
            throw new Exception(IsDalamudInstalled()
                ? "已安裝的 Dalamud 檔案損壞，需要重新下載，但目前無法取得發布資訊"
                : "無法從 GitHub 取得發布資訊");
        }

        await InstallAsync(release);
    }

    private async Task<bool> CanUseInstalledAsync(GitHubRelease? release)
    {
        LoadInstalledVersion();
        if (!IsDalamudInstalled())
            return false;

        var damaged = await Task.Run(() => DalamudPackage.FindDamagedFiles(_dalamudDirectory.FullName));
        if (damaged.Count > 0)
        {
            ReportStatus($"Dalamud 有 {damaged.Count} 個檔案損壞，重新下載...");
            return false;
        }

        if (release == null)
        {
            ReportStatus($"Dalamud release metadata unavailable; using installed version {InstalledVersion ?? "unknown"}.");
            return true;
        }

        if (string.IsNullOrEmpty(InstalledVersion) || InstalledVersion != release.TagName)
            return false;

        ReportStatus($"Dalamud {InstalledVersion} 已是最新版本");
        return true;
    }

    /// <summary>
    /// Download and install the latest Dalamud release.
    /// </summary>
    public async Task DownloadAndInstallAsync()
    {
        UpdateNotice = null;
        var release = await FetchLatestReleaseAsync() ?? throw new Exception("無法從 GitHub 取得發布資訊");

        using var updateLock = await UpdateLock.AcquireAsync(LockDirectory, LockTimeout, ReportStatus);
        DalamudPackage.RecoverInterruptedReplace(_dalamudDirectory.FullName);
        LoadInstalledVersion();
        await InstallAsync(release);
    }

    // 下載、驗證、解壓都在旁邊的目錄完成，最後才整組換入；中途失敗時已安裝的版本原封不動。
    private async Task InstallAsync(GitHubRelease release)
    {
        // Find latest.7z asset
        var asset = release.Assets?.FirstOrDefault(a =>
            a.Name?.Equals("latest.7z", StringComparison.OrdinalIgnoreCase) == true);

        if (asset == null ||
            (string.IsNullOrWhiteSpace(asset.BrowserDownloadUrl) &&
             (asset.Mirrors == null || asset.Mirrors.Count == 0)))
        {
            throw new Exception("在發布資源中找不到 latest.7z");
        }

        if (await KeepInstalledWhileInUseAsync(release))
            return;

        ReportStatus($"下載 Dalamud {release.TagName}...");

        // Create temp file for download
        var tempFile = Path.Combine(Path.GetTempPath(), $"dalamud-{Guid.NewGuid()}.7z");
        var staging = _dalamudDirectory.FullName + ".new";

        try
        {
            // Download the 7z file
            await DownloadAssetAsync(asset, tempFile);

            // Extract 7z file
            ReportStatus("解壓 Dalamud...");
            if (Directory.Exists(staging))
                Directory.Delete(staging, true);
            Directory.CreateDirectory(staging);
            await ExtractArchiveAsync(tempFile, staging);

            ReportStatus("驗證 Dalamud 檔案...");
            var damaged = await Task.Run(() => DalamudPackage.FindDamagedFiles(staging));
            if (damaged.Count > 0)
                throw new InvalidDataException(
                    $"Dalamud {release.TagName} 解壓後有 {damaged.Count} 個檔案不完整（{string.Join("、", damaged.Take(3))}），" +
                    "可能被防毒軟體隔離");

            // Save version file
            await File.WriteAllTextAsync(Path.Combine(staging, "version.txt"), release.TagName ?? "unknown");

            // 下載期間遊戲可能已經載入舊版。
            if (await KeepInstalledWhileInUseAsync(release))
                return;

            await Task.Run(() => DalamudPackage.Replace(staging, _dalamudDirectory.FullName));
            InstalledVersion = release.TagName;

            ReportStatus($"Dalamud {release.TagName} 安裝成功");
        }
        finally
        {
            // Cleanup temp file
            VerifiedDownload.TryDeleteFile(tempFile);
            VerifiedDownload.TryDeleteDirectory(staging);
        }
    }

    /// <summary>True when a running game uses the installed copy, which then stays in place until the next start.</summary>
    private async Task<bool> KeepInstalledWhileInUseAsync(GitHubRelease release)
    {
        var directory = _dalamudDirectory.FullName;
        var usable = await Task.Run(() => DalamudPackage.IsInUse(directory)
            ? DalamudPackage.FindDamagedFiles(directory).Count == 0
            : (bool?)null);

        if (usable == null)
            return false;
        if (usable == false)
            throw new IOException("Dalamud 需要重新安裝，但執行中的遊戲正在使用它。請先關閉遊戲再試一次");

        UpdateNotice = $"Dalamud 有新版本 {release.TagName}，但執行中的遊戲正在使用目前的版本，" +
            $"這次先沿用 {InstalledVersion ?? "目前的版本"}；關閉遊戲後再開啟動器就會更新。";
        ReportStatus(UpdateNotice);
        return true;
    }

    /// <summary>
    /// Force re-download Dalamud.
    /// </summary>
    public Task ForceUpdateAsync() => DownloadAndInstallAsync();

    private async Task DownloadAssetAsync(GitHubAsset asset, string destinationPath)
    {
        var urls = new List<string>();

        if (!string.IsNullOrWhiteSpace(asset.BrowserDownloadUrl))
            urls.Add(asset.BrowserDownloadUrl);

        if (asset.Mirrors != null)
            urls.AddRange(asset.Mirrors.Where(url => !string.IsNullOrWhiteSpace(url)));

        Exception? lastException = null;

        foreach (var url in urls.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                ReportStatus($"Downloading Dalamud from {GetSourceName(url)}...");
                await DownloadFileAsync(url, destinationPath);
                await Task.Run(() => VerifyAsset(asset, destinationPath));
                return;
            }
            catch (Exception ex)
            {
                lastException = ex;
                ReportStatus($"{GetSourceName(url)} download failed: {ex.Message}");
            }
        }

        throw new HttpRequestException($"Unable to download Dalamud from all sources: {lastException?.Message}", lastException);
    }

    // 舊的發布清單沒有雜湊欄：只核對大小，解壓後再靠包內的 hashes.json 把關。
    private static void VerifyAsset(GitHubAsset asset, string path)
    {
        var size = new FileInfo(path).Length;
        if (asset.Size > 0 && size != asset.Size)
            throw new InvalidDataException($"檔案大小不符（{size}/{asset.Size} 位元組）");

        var expected = LauncherUpdateService.NormalizeSha256(asset.Sha256)
            ?? LauncherUpdateService.NormalizeSha256(asset.Digest);
        if (expected != null &&
            !VerifiedDownload.HashFile(path, HashAlgorithmName.SHA256).Equals(expected, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("檔案內容和發布資訊的 SHA-256 不符");
    }

    /// <summary>
    /// Download a file with progress reporting and retry mechanism.
    /// </summary>
    /// <param name="url">URL to download from</param>
    /// <param name="destinationPath">Local file path to save to</param>
    /// <param name="maxRetries">Maximum number of retry attempts (default: 3)</param>
    /// <param name="initialDelayMs">Initial delay in milliseconds before first retry (default: 2000)</param>
    private async Task DownloadFileAsync(string url, string destinationPath, int maxRetries = 3, int initialDelayMs = 2000)
    {
        Exception? lastException = null;

        for (int attempt = 0; attempt <= maxRetries; attempt++)
        {
            try
            {
                if (attempt == 0)
                {
                    ReportStatus($"下載中...");
                }
                else
                {
                    var delayMs = initialDelayMs * (int)Math.Pow(2, attempt - 1); // Exponential backoff
                    ReportStatus($"下載重試中 ({attempt}/{maxRetries})，等待 {delayMs / 1000.0:F1} 秒...");
                    await Task.Delay(delayMs);
                    ReportStatus($"重試下載 ({attempt}/{maxRetries})...");
                }

                var downloadedBytes = 0L;
                await VerifiedDownload.DownloadAsync(_httpClient, url, destinationPath, (read, total) =>
                {
                    downloadedBytes += read;
                    if (total > 0)
                        ReportProgress((double)downloadedBytes / total * 100);
                });

                // Download completed successfully
                return;
            }
            catch (Exception ex)
            {
                lastException = ex;
                if (attempt < maxRetries)
                {
                    ReportStatus($"下載失敗: {ex.Message}");
                }
            }
        }

        throw new HttpRequestException($"下載失敗 (已重試 {maxRetries} 次): {lastException?.Message}", lastException);
    }

    /// <summary>
    /// Extract 7z archive using SevenZipExtractor.
    /// </summary>
    private async Task ExtractArchiveAsync(string archivePath, string destinationPath)
    {
        await Task.Run(() =>
        {
            ReportStatus("開啟壓縮檔...");
            using var archive = new ArchiveFile(archivePath);

            var entries = archive.Entries.Where(e => !e.IsFolder).ToList();
            var totalEntries = entries.Count;
            var extractedEntries = 0;

            ReportStatus($"解壓 {totalEntries} 個檔案...");

            foreach (var entry in entries)
            {
                var destPath = VerifiedDownload.ResolveInside(destinationPath, entry.FileName);
                var destDir = Path.GetDirectoryName(destPath);

                if (!string.IsNullOrEmpty(destDir) && !Directory.Exists(destDir))
                {
                    Directory.CreateDirectory(destDir);
                }

                entry.Extract(destPath);

                extractedEntries++;

                // Report progress every 10 files to avoid too many updates
                if (extractedEntries % 10 == 0 || extractedEntries == totalEntries)
                {
                    ReportProgress((double)extractedEntries / totalEntries * 100);
                    ReportStatus($"解壓中... ({extractedEntries}/{totalEntries})");
                }
            }

            ReportStatus("解壓完成");
        });
    }
}

/// <summary>
/// GitHub release API response model.
/// </summary>
public class GitHubRelease
{
    [System.Text.Json.Serialization.JsonPropertyName("tag_name")]
    public string? TagName { get; set; }

    [System.Text.Json.Serialization.JsonPropertyName("name")]
    public string? Name { get; set; }

    [System.Text.Json.Serialization.JsonPropertyName("published_at")]
    public string? PublishedAt { get; set; }

    [System.Text.Json.Serialization.JsonPropertyName("assets")]
    public List<GitHubAsset>? Assets { get; set; }
}

/// <summary>
/// GitHub release asset model.
/// </summary>
public class GitHubAsset
{
    [System.Text.Json.Serialization.JsonPropertyName("name")]
    public string? Name { get; set; }

    [System.Text.Json.Serialization.JsonPropertyName("browser_download_url")]
    public string? BrowserDownloadUrl { get; set; }

    [System.Text.Json.Serialization.JsonPropertyName("mirrors")]
    public List<string>? Mirrors { get; set; }

    [System.Text.Json.Serialization.JsonPropertyName("size")]
    public long Size { get; set; }

    /// <summary>SHA-256 in our CDN manifest.</summary>
    [System.Text.Json.Serialization.JsonPropertyName("sha256")]
    public string? Sha256 { get; set; }

    /// <summary>"sha256:…" in the GitHub API response.</summary>
    [System.Text.Json.Serialization.JsonPropertyName("digest")]
    public string? Digest { get; set; }
}
