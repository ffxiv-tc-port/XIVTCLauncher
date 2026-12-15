using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using FFXIVSimpleLauncher.Models;

namespace FFXIVSimpleLauncher.Services;

/// <summary>
/// 遊戲更新服務
/// </summary>
public class GameUpdateService
{
    private const int MAX_RETRY_COUNT = 3;
    private const int RETRY_DELAY_MS = 2000;

    // 檔名來自未加密的 HTTP 回應，只接受官方補丁的命名格式。
    private static readonly Regex PatchFileName = new(
        @"\A[DH][0-9]{4}\.[0-9]{2}\.[0-9]{2}\.[0-9]{4}\.[0-9]{4}[a-z]?\.patch\z", RegexOptions.IgnoreCase);

    private static readonly Regex ExpansionInUrl = new(@"/ex([0-9]+)/");

    private readonly PatchListParser _patchListParser;
    private readonly HttpClient _httpClient;
    private readonly DirectoryInfo _patchDirectory;
    private readonly Func<string, IReadOnlyList<string>> _findBlockers;
    private readonly Func<string, long?> _getFreeSpace;
    private readonly TimeSpan _retryDelay;

    private CancellationTokenSource? _cts;
    private Stopwatch _downloadStopwatch = new();
    private long _downloadedBytes;
    private long _networkBytes;
    private long _lastReportedBytes;
    private DateTime _lastSpeedUpdate;

    public event Action<string>? StatusChanged;
    public event Action<double>? ProgressChanged;
    public event Action<UpdateDetailedProgress>? DetailedProgressChanged;

    /// <summary>下載放得下、但安裝時可能不夠放：傳入說明，回傳是否仍要繼續。沒有設定時直接繼續。</summary>
    public Func<string, bool>? ConfirmLowDiskSpace { get; set; }

    public UpdateState State { get; private set; } = UpdateState.Idle;
    public string? ErrorMessage { get; private set; }

    public enum UpdateState
    {
        Idle,
        CheckingVersion,
        Downloading,
        Installing,
        Completed,
        Failed,
        Cancelled,
        /// <summary>沒有開始或中途停下：使用者要先關閉 <see cref="ErrorMessage"/> 列出的程式。</summary>
        Blocked
    }

    public GameUpdateService() : this(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "FFXIVSimpleLauncher", "Patches")) { }

    internal GameUpdateService(
        string patchDirectory,
        Func<string, IReadOnlyList<string>>? findBlockers = null,
        HttpClient? httpClient = null,
        Func<string, long?>? getFreeSpace = null,
        TimeSpan? retryDelay = null)
    {
        _findBlockers = findBlockers ?? InstallationUsage.FindBlockers;
        _getFreeSpace = getFreeSpace ?? GetFreeSpace;
        _retryDelay = retryDelay ?? TimeSpan.FromMilliseconds(RETRY_DELAY_MS);
        _patchListParser = new PatchListParser();
        _patchListParser.StatusChanged += status => StatusChanged?.Invoke(status);

        _httpClient = httpClient ?? DownloadHttpClientFactory.Create(TimeSpan.FromMinutes(30));
        _httpClient.DefaultRequestHeaders.CacheControl = new CacheControlHeaderValue { NoCache = true };
        _httpClient.DefaultRequestHeaders.UserAgent.ParseAdd("XIVTCLauncher/1.0");

        // 補丁儲存目錄
        _patchDirectory = new DirectoryInfo(patchDirectory);
    }

    /// <summary>
    /// 檢查更新
    /// </summary>
    public async Task<UpdateCheckResult> CheckForUpdatesAsync(string gamePath, bool skipPatchServerCheck = false, CancellationToken cancellationToken = default)
    {
        State = UpdateState.CheckingVersion;
        var result = new UpdateCheckResult();
        var contactingPatchServer = false;

        try
        {
            ReportStatus("檢查遊戲版本...");

            // 讀取本地版本
            result.LocalVersions = _patchListParser.GetLocalVersions(gamePath);

            if (result.LocalVersions.Count == 0 || !result.LocalVersions.ContainsKey(0))
            {
                result.ErrorMessage = "無法讀取遊戲版本檔案，請確認遊戲路徑正確";
                State = UpdateState.Failed;
                return result;
            }

            var baseVersion = result.LocalVersions[0];

            // Startup already checks versions; clean locally even when the update server is offline.
            await Task.Run(() => PatchCacheCleaner.Clean(_patchDirectory.FullName, result.LocalVersions));
            cancellationToken.ThrowIfCancellationRequested();
            if (skipPatchServerCheck)
            {
                State = UpdateState.Idle;
                return result;
            }

            // 顯示所有本地版本
            var versionInfo = string.Join(", ", result.LocalVersions.Select(kv => $"ex{kv.Key}={kv.Value}"));
            ReportStatus($"本地版本: {versionInfo}");

            // 使用官方 API 檢查版本
            contactingPatchServer = true;
            var patchResponse = await CheckVersionWithOfficialApiAsync(baseVersion, result.LocalVersions, cancellationToken);
            contactingPatchServer = false;

            if (patchResponse == null)
            {
                // API 回傳 204 No Content = 不需要更新
                ReportStatus("遊戲版本已是最新");
                result.NeedsUpdate = false;
                State = UpdateState.Idle;
                return result;
            }

            // 有更新，解析補丁清單
            ApplyPatchResponse(result, patchResponse);

            if (result.NeedsUpdate)
            {
                ReportStatus($"發現 {result.PatchCount} 個補丁需要下載，共 {result.FormattedTotalSize}");
            }
            else
            {
                ReportStatus("遊戲版本已是最新");
            }

            State = UpdateState.Idle;
            return result;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            result.ErrorMessage = ex.Message;
            result.PatchServerCheckFailed = contactingPatchServer;
            State = UpdateState.Failed;
            ReportStatus($"檢查更新失敗: {ex.Message}");
            return result;
        }
    }

    /// <summary>
    /// 使用官方 API 檢查版本
    /// POST http://patch-gamever.ffxiv.com.tw/http/win32/ffxivtc_release_tc_game/{version}/
    /// </summary>
    /// <remarks>
    /// 台灣版格式特點：
    /// - Body 開頭需要換行符 (TC Region skip boot version check)
    /// - 每行格式: ex{n}\t{version}
    /// - 回應是 multipart/mixed 格式
    /// </remarks>
    private async Task<string?> CheckVersionWithOfficialApiAsync(
        string baseVersion,
        Dictionary<int, string> localVersions, CancellationToken cancellationToken)
    {
        var url = $"http://patch-gamever.ffxiv.com.tw/http/win32/ffxivtc_release_tc_game/{baseVersion}/";

        // 建立請求 body
        // 台灣版格式：開頭是換行符（跳過 boot version hash），然後是各擴展包版本
        var sb = new System.Text.StringBuilder();
        sb.Append("\n"); // TC Region: 開頭換行符，跳過 boot version check

        for (int i = 1; i <= 5; i++)
        {
            if (localVersions.TryGetValue(i, out var version))
            {
                sb.Append($"ex{i}\t{version}\n");
            }
        }

        var body = sb.ToString();

        ReportStatus($"檢查伺服器版本...");

        // 使用獨立的 HttpClient
        using var patchClient = DownloadHttpClientFactory.Create(TimeSpan.FromSeconds(8));

        using var request = new HttpRequestMessage(HttpMethod.Post, url);
        request.Headers.Add("X-Hash-Check", "enabled");
        request.Content = new ByteArrayContent(System.Text.Encoding.UTF8.GetBytes(body));

        using var response = await patchClient.SendAsync(request, cancellationToken);

        // 嘗試取得最新版本資訊
        string? latestVersion = null;
        if (response.Headers.TryGetValues("X-Latest-Version", out var latestVersions))
        {
            latestVersion = latestVersions.FirstOrDefault();
            ReportStatus($"伺服器版本: {latestVersion}");
        }

        // 204 No Content = 不需要更新
        if (response.StatusCode == System.Net.HttpStatusCode.NoContent)
        {
            return null;
        }

        // 200 OK = 可能需要更新，檢查 X-Patch-Length
        response.EnsureSuccessStatusCode();

        var responseBody = await response.Content.ReadAsStringAsync(cancellationToken);

        return responseBody;
    }

    /// <summary>清單讀不懂時擲例外，並保留 <see cref="UpdateCheckResult.NeedsUpdate"/>＝true，讓畫面不放行登入。</summary>
    internal static void ApplyPatchResponse(UpdateCheckResult result, string response)
    {
        result.NeedsUpdate = true;
        result.RequiredPatches = ParsePatchResponse(response);
        result.NeedsUpdate = result.RequiredPatches.Count > 0;
    }

    /// <summary>
    /// 解析版本檢查 API 回傳的補丁清單
    /// </summary>
    /// <remarks>
    /// 回應格式是 multipart/mixed，每個補丁一行：
    /// {size}\t{totalSize}\t{count}\t{parts}\t{version}\t{hashType}\t{blockSize}\t{hashes}\t{url}
    ///
    /// 範例:
    /// 366840724	366356708	2	2	2025.05.29.0000.0000	sha1	50000000	hash1,hash2...	http://patch-dl.ffxiv.com.tw/game/ex1/be3c0f25/D2025.05.29.0000.0000.patch
    /// </remarks>
    internal static List<PatchInfo> ParsePatchResponse(string response)
    {
        var patches = new List<PatchInfo>();

        foreach (var line in response.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            // 跳過 multipart boundary 和 header 行
            var trimmedLine = line.Trim();
            if (trimmedLine.StartsWith("--") ||
                trimmedLine.StartsWith("Content-") ||
                trimmedLine.StartsWith("X-") ||
                string.IsNullOrWhiteSpace(trimmedLine))
            {
                continue;
            }

            var parts = trimmedLine.Split('\t');

            // 不是補丁行（multipart 的其他文字）
            if (parts.Length == 1 && !trimmedLine.Contains(".patch", StringComparison.OrdinalIgnoreCase)) continue;

            // 格式: size, totalSize, count, parts, version, hashType, blockSize, hashes, url
            // 看不懂就停止整次更新，不可略過：漏裝一個補丁會弄壞遊戲。
            if (parts.Length < 9 || !parts[8].StartsWith("http://"))
                throw UnreadablePatchLine(trimmedLine);

            var url = parts[8];

            try
            {
                // 從 URL 判斷 repository
                // http://patch-dl.ffxiv.com.tw/game/ex1/... → ex1 → 1
                // http://patch-dl.ffxiv.com.tw/game/0b90d03e/... → base → 0
                var expansion = ExpansionInUrl.Match(url);
                var repo = expansion.Success ? int.Parse(expansion.Groups[1].Value) : 0;
                if (repo > 5)
                    throw new FormatException();

                var patch = new PatchInfo
                {
                    Size = long.Parse(parts[0]),
                    TotalSize = long.Parse(parts[1]),
                    Count = int.Parse(parts[2]),
                    Parts = int.Parse(parts[3]),
                    Version = parts[4],
                    HashType = parts[5],
                    // 讀不懂就當作沒提供：少驗一項，不可以因此漏掉這個補丁。
                    BlockSize = long.TryParse(parts[6], out var blockSize) ? blockSize : 0,
                    Hash = parts[7], // SHA1 hashes (comma separated)
                    Url = url,
                    Repository = repo
                };
                patches.Add(patch);
            }
            catch (Exception ex) when (ex is FormatException or OverflowException)
            {
                throw UnreadablePatchLine(trimmedLine);
            }
        }

        return patches;
    }

    private static InvalidDataException UnreadablePatchLine(string line) =>
        new($"補丁清單有看不懂的項目，已停止更新。請改用官方啟動器更新遊戲，或等啟動器新版。（{(line.Length > 160 ? line[..160] + "…" : line)}）");

    /// <summary>
    /// 下載並安裝更新
    /// </summary>
    public async Task<bool> UpdateGameAsync(
        string gamePath,
        List<PatchInfo> patches,
        CancellationToken cancellationToken = default)
    {
        _cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        ErrorMessage = null;

        using var updateLock = UpdateLock.TryAcquire(_patchDirectory.FullName);
        if (updateLock == null)
            return Block("另一個啟動器正在更新遊戲。請等它完成，或關閉那個啟動器後再按一次「開始更新」。");

        patches = patches.Where(patch => !patch.Installed).ToList();

        try
        {
            if (IsInstallationBusy(gamePath, "再按一次「開始更新」。"))
                return false;

            if (!HasEnoughDiskSpace(gamePath, patches))
            {
                State = UpdateState.Cancelled;
                ReportStatus("更新已取消");
                return false;
            }

            // Phase 1: 下載補丁。全部下載並驗證完才進入 Phase 2，下載失敗時遊戲檔案完全沒動過。
            State = UpdateState.Downloading;
            ReportStatus("開始下載補丁...");

            await DownloadPatchesAsync(patches, _cts.Token);

            // Phase 2: 安裝補丁
            State = UpdateState.Installing;
            ReportStatus("開始安裝補丁...");

            if (!await InstallPatchesAsync(gamePath, patches, _cts.Token))
            {
                return false;
            }

            // Cleanup is best effort and must never turn a successful update into a failure.
            ReportStatus("清理已安裝的更新包...");
            await Task.Run(() =>
            {
                try { PatchCacheCleaner.Clean(_patchDirectory.FullName, _patchListParser.GetLocalVersions(gamePath)); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                { Debug.WriteLine($"Patch cache cleanup skipped: {ex.Message}"); }
            });

            // Phase 3: 完成
            State = UpdateState.Completed;
            ReportStatus("遊戲更新完成！");
            ReportProgress(100);

            return true;
        }
        catch (OperationCanceledException) when (_cts.IsCancellationRequested)
        {
            State = UpdateState.Cancelled;
            ReportStatus("更新已取消");
            return false;
        }
        catch (Exception ex)
        {
            State = UpdateState.Failed;
            ErrorMessage = ex.Message;
            ReportStatus($"更新失敗: {ex.Message}");
            return false;
        }
    }

    private bool Block(string message)
    {
        State = UpdateState.Blocked;
        ErrorMessage = message;
        ReportStatus(message);
        return false;
    }

    private bool IsInstallationBusy(string gamePath, string whatNext)
    {
        var blockers = _findBlockers(gamePath);
        if (blockers.Count == 0)
            return false;

        Block($"更新遊戲前請先關閉：{string.Join("、", blockers)}。關閉後{whatNext}");
        return true;
    }

    /// <summary>補丁在快取目錄中的位置；檔名不像官方補丁時拒絕整次更新，不可略過（漏一個補丁會弄壞遊戲）。</summary>
    internal string GetPatchPath(PatchInfo patch)
    {
        if (patch.Repository is < 0 or > 5 || !PatchFileName.IsMatch(patch.FileName))
            throw new InvalidDataException($"補丁清單有不認得的檔名：{patch.FileName}");
        return Path.Combine(_patchDirectory.FullName, patch.LocalPath);
    }

    private bool HasEnoughDiskSpace(string gamePath, List<PatchInfo> patches)
    {
        var missing = patches.Where(patch =>
        {
            var file = new FileInfo(GetPatchPath(patch));
            return !file.Exists || file.Length != patch.Size;
        }).Sum(patch => patch.Size);

        var cacheFree = _getFreeSpace(_patchDirectory.FullName);
        if (cacheFree < missing)
            throw new IOException(
                $"磁碟空間不足：補丁要下載 {FormatSize(missing)}，{DriveName(_patchDirectory.FullName)} 只剩 {FormatSize(cacheFree.Value)}。請清出空間後再更新");

        // 實際會多占多少要裝了才知道（多半是覆蓋既有檔案），所以只提醒、不擋。
        var sameDrive = DriveName(_patchDirectory.FullName) == DriveName(gamePath);
        var gameFree = sameDrive ? cacheFree - missing : _getFreeSpace(gamePath);
        var install = patches.Sum(patch => patch.Size);
        if (gameFree >= install || gameFree == null || ConfirmLowDiskSpace == null)
            return true;

        return ConfirmLowDiskSpace(
            $"磁碟空間可能不夠：補丁下載完後 {DriveName(gamePath)} 會剩 {FormatSize(gameFree.Value)}，安裝最多可能再用掉約 {FormatSize(install)}。\n\n" +
            "安裝到一半空間用完，遊戲檔案會不完整。建議先清出空間再更新。\n\n仍要繼續嗎？");
    }

    private static string DriveName(string path) => (Path.GetPathRoot(Path.GetFullPath(path)) ?? "").ToUpperInvariant();

    private static long? GetFreeSpace(string path)
    {
        try
        {
            return new DriveInfo(DriveName(path)).AvailableFreeSpace;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException)
        {
            // 網路資料夾等查不到剩餘空間的位置：不檢查。
            return null;
        }
    }

    private static string FormatSize(long bytes) => $"{bytes / 1073741824.0:0.##} GB";

    /// <summary>
    /// 取消更新
    /// </summary>
    public void Cancel()
    {
        _cts?.Cancel();
    }

    /// <summary>
    /// 下載所有補丁
    /// </summary>
    private async Task DownloadPatchesAsync(List<PatchInfo> patches, CancellationToken ct)
    {
        _patchDirectory.Create();

        var totalSize = patches.Sum(p => p.Size);
        _downloadedBytes = 0;
        _networkBytes = 0;
        _downloadStopwatch.Reset();
        _lastSpeedUpdate = DateTime.Now;

        for (int i = 0; i < patches.Count; i++)
        {
            ct.ThrowIfCancellationRequested();

            var patch = patches[i];
            var patchPath = GetPatchPath(patch);

            ReportStatus($"下載 ({i + 1}/{patches.Count}): {patch.FileName}");
            ReportDetailedProgress(new UpdateDetailedProgress
            {
                CurrentFile = i + 1,
                TotalFiles = patches.Count,
                CurrentFileName = patch.FileName,
                TotalBytes = totalSize,
                DownloadedBytes = _downloadedBytes
            });

            // 檢查是否已下載
            if (File.Exists(patchPath))
            {
                ReportStatus($"檢查已下載的 {patch.FileName}...");
                var problem = await Task.Run(() => PatchVerifier.FindProblem(patch, patchPath, ct), ct);
                if (problem == null)
                {
                    ReportStatus($"已存在: {patch.FileName}");
                    _downloadedBytes += patch.Size;
                    ReportProgress((double)_downloadedBytes / totalSize * 100);
                    continue;
                }

                ReportStatus($"重新下載 {patch.FileName}：{problem}");
                File.Delete(patchPath);
            }

            await DownloadPatchAsync(patch, patchPath, totalSize, ct);
        }
    }

    /// <summary>
    /// 下載單一補丁並驗證，失敗會重試。<paramref name="destinationPath"/> 只會出現驗證過的完整檔案。
    /// </summary>
    private async Task DownloadPatchAsync(PatchInfo patch, string destinationPath, long totalSize, CancellationToken ct)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(destinationPath)!);
        var partPath = destinationPath + ".part";

        for (var attempt = 1; ; attempt++)
        {
            var received = 0L;
            try
            {
                _downloadStopwatch.Start();
                await VerifiedDownload.DownloadAsync(_httpClient, patch.Url, partPath, (read, _) =>
                {
                    received += read;
                    _downloadedBytes += read;
                    _networkBytes += read;
                    ReportProgress((double)_downloadedBytes / totalSize * 100);

                    // 更新速度 (每 500ms)
                    if ((DateTime.Now - _lastSpeedUpdate).TotalMilliseconds > 500)
                        UpdateSpeed(totalSize);
                }, ct: ct);
                _downloadStopwatch.Stop();

                ReportStatus(PatchVerifier.CanVerify(patch)
                    ? $"驗證 {patch.FileName}..."
                    : $"{patch.FileName} 沒有可用的校驗資訊，只核對大小");
                if (await Task.Run(() => PatchVerifier.FindProblem(patch, partPath, ct), ct) is { } problem)
                    throw new InvalidDataException(problem);

                File.Move(partPath, destinationPath, overwrite: true);
                return;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                _downloadedBytes -= received;
                if (attempt >= MAX_RETRY_COUNT)
                    throw new IOException($"下載 {patch.FileName} 失敗（已試 {attempt} 次）：{ex.Message}", ex);

                ReportStatus($"下載錯誤 (重試 {attempt}/{MAX_RETRY_COUNT - 1}): {ex.Message}");
                await Task.Delay(_retryDelay * attempt, ct);
            }
            finally
            {
                _downloadStopwatch.Stop();
                VerifiedDownload.TryDeleteFile(partPath);
            }
        }
    }

    /// <summary>
    /// 更新下載速度
    /// </summary>
    private void UpdateSpeed(long totalSize)
    {
        var elapsed = _downloadStopwatch.Elapsed.TotalSeconds;
        if (elapsed > 0)
        {
            var bytesPerSecond = _networkBytes / elapsed;
            var remainingBytes = totalSize - _downloadedBytes;
            var remainingSeconds = remainingBytes / bytesPerSecond;

            DetailedProgressChanged?.Invoke(new UpdateDetailedProgress
            {
                BytesPerSecond = (long)bytesPerSecond,
                RemainingSeconds = (int)remainingSeconds,
                TotalBytes = totalSize,
                DownloadedBytes = _downloadedBytes
            });
        }

        _lastSpeedUpdate = DateTime.Now;
        _lastReportedBytes = _downloadedBytes;
    }

    /// <summary>
    /// 安裝所有補丁
    /// </summary>
    private async Task<bool> InstallPatchesAsync(
        string gamePath,
        List<PatchInfo> patches,
        CancellationToken ct)
    {
        for (int i = 0; i < patches.Count; i++)
        {
            ct.ThrowIfCancellationRequested();

            var patch = patches[i];
            var patchFile = new FileInfo(GetPatchPath(patch));

            ReportStatus($"安裝 ({i + 1}/{patches.Count}): {patch.FileName}");
            ReportProgress((double)i / patches.Count * 100);

            if (!patchFile.Exists)
            {
                ErrorMessage = $"補丁檔案不存在: {patch.FileName}";
                return false;
            }

            // 下載可能花很久，期間使用者可能已經開了遊戲。
            if (IsInstallationBusy(gamePath, $"再按一次「開始更新」，會從第 {i + 1}/{patches.Count} 個補丁繼續，不用重新下載。"))
                return false;

            try
            {
                // 決定安裝目標目錄
                var targetPath = Path.Combine(gamePath, "game");

                // 套用補丁
                await Task.Run(() => PatchInstaller.InstallPatch(patchFile.FullName, targetPath), ct);

                // 更新版本檔案
                UpdateVersionFile(gamePath, patch);
                patch.Installed = true;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                ErrorMessage = $"安裝補丁失敗 ({patch.FileName}): {ex.Message}";
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// 更新版本檔案
    /// </summary>
    private void UpdateVersionFile(string gamePath, PatchInfo patch)
    {
        string verFilePath;

        if (patch.Repository == 0)
        {
            verFilePath = Path.Combine(gamePath, "game", "ffxivgame.ver");
        }
        else
        {
            verFilePath = Path.Combine(gamePath, "game", "sqpack", $"ex{patch.Repository}", $"ex{patch.Repository}.ver");
        }

        var dir = Path.GetDirectoryName(verFilePath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        // 版本檔寫到一半斷電，遊戲與啟動器都會認不得版本。
        VerifiedDownload.WriteTextAtomically(verFilePath, patch.Version);
    }

    private void ReportStatus(string status)
    {
        StatusChanged?.Invoke(status);
    }

    private void ReportProgress(double progress)
    {
        ProgressChanged?.Invoke(Math.Min(100, Math.Max(0, progress)));
    }

    private void ReportDetailedProgress(UpdateDetailedProgress progress)
    {
        DetailedProgressChanged?.Invoke(progress);
    }
}

/// <summary>
/// 詳細進度資訊
/// </summary>
public class UpdateDetailedProgress
{
    public int CurrentFile { get; set; }
    public int TotalFiles { get; set; }
    public string CurrentFileName { get; set; } = "";
    public long TotalBytes { get; set; }
    public long DownloadedBytes { get; set; }
    public long BytesPerSecond { get; set; }
    public int RemainingSeconds { get; set; }

    public string FormattedSpeed => FormatBytes(BytesPerSecond) + "/s";

    public string FormattedRemaining
    {
        get
        {
            if (RemainingSeconds < 60)
                return $"{RemainingSeconds}s";
            if (RemainingSeconds < 3600)
                return $"{RemainingSeconds / 60}m {RemainingSeconds % 60}s";
            return $"{RemainingSeconds / 3600}h {(RemainingSeconds % 3600) / 60}m";
        }
    }

    private static string FormatBytes(long bytes)
    {
        string[] sizes = { "B", "KB", "MB", "GB" };
        int order = 0;
        double size = bytes;

        while (size >= 1024 && order < sizes.Length - 1)
        {
            order++;
            size /= 1024;
        }

        return $"{size:0.##} {sizes[order]}";
    }
}
