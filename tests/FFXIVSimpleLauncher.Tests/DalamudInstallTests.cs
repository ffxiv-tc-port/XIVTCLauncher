using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using FFXIVSimpleLauncher.Models;
using FFXIVSimpleLauncher.Services;
using Xunit;

namespace FFXIVSimpleLauncher.Tests;

public sealed class DalamudInstallTests : IDisposable
{
    private const string AssetList = "https://raw.githubusercontent.com/yanmucorp/DalamudAssets/master/assetCN.json";
    private const string GitHubPackage = "https://github.com/test/latest.7z";
    private const string MirrorPackage = "https://cdn.jsdelivr.net/test/latest.7z";

    private static readonly string[] CoreFiles = { "Dalamud.Injector.exe", "Dalamud.dll", "FFXIVClientStructs.dll" };

    private readonly string _root = Directory.CreateDirectory(
        Path.Combine(Path.GetTempPath(), $"DalamudInstallTests-{Guid.NewGuid():N}")).FullName;
    private readonly Dictionary<string, Func<HttpContent>> _responses = new();
    private readonly List<string> _requests = new();

    private string Injector => Path.Combine(_root, "Injector");

    [Theory]
    [InlineData(null)]
    [InlineData("sha256")]
    [InlineData("digest")]
    [InlineData("unknown format")]
    public async Task InstallsWithAndWithoutPublishedHash(string? hashField)
    {
        var package = CreatePackage("v2");
        Publish("v2", package, hashField, package);

        var downloader = CreateDownloader();
        await downloader.EnsureDalamudAsync();

        AssertInstalled("v2");
        Assert.Equal("v2", downloader.InstalledVersion);
        Assert.Null(downloader.UpdateNotice);
        AssertNothingLeftBehind();
    }

    [Fact]
    public async Task WrongContentIsSkippedInFavorOfTheNextSource()
    {
        var package = CreatePackage("v2");
        Publish("v2", package, "sha256", Corrupt(package), package);

        await CreateDownloader().EnsureDalamudAsync();

        AssertInstalled("v2");
        Assert.Contains(MirrorPackage, _requests);
    }

    [Fact]
    public async Task InstalledVersionSurvivesWhenEverySourceIsWrong()
    {
        Install("v1");
        var package = CreatePackage("v2");
        Publish("v2", package, "sha256", Corrupt(package));

        await Assert.ThrowsAsync<HttpRequestException>(() => CreateDownloader().EnsureDalamudAsync());

        AssertInstalled("v1");
        AssertNothingLeftBehind();
    }

    [Fact]
    public async Task InstalledVersionSurvivesWhenPackageIsIncomplete()
    {
        Install("v1");
        var package = CreatePackage("v2", files => File.WriteAllText(Path.Combine(files, "Dalamud.dll"), "damaged"));
        Publish("v2", package, "sha256", package);

        var exception = await Assert.ThrowsAsync<InvalidDataException>(() => CreateDownloader().EnsureDalamudAsync());

        Assert.Contains("Dalamud.dll", exception.Message);
        AssertInstalled("v1");
        AssertNothingLeftBehind();
    }

    [Fact]
    public async Task FilesUsedByARunningGameAreNotReplaced()
    {
        Install("v1");
        var package = CreatePackage("v2");
        Publish("v2", package, "sha256", package);
        var downloader = CreateDownloader();

        using (File.Open(Path.Combine(Injector, "Dalamud.dll"), FileMode.Open, FileAccess.Read, FileShare.Read))
            await downloader.EnsureDalamudAsync();

        AssertInstalled("v1");
        Assert.Contains("v2", downloader.UpdateNotice);
        Assert.DoesNotContain(GitHubPackage, _requests);

        await downloader.EnsureDalamudAsync();
        AssertInstalled("v2");
        Assert.Null(downloader.UpdateNotice);
    }

    [Fact]
    public async Task GameStartedDuringTheDownloadKeepsItsFiles()
    {
        Install("v1");
        var package = CreatePackage("v2");
        Publish("v2", package, "sha256", package);
        FileStream? loaded = null;
        var original = _responses[GitHubPackage];
        _responses[GitHubPackage] = () =>
        {
            loaded = File.Open(Path.Combine(Injector, "Dalamud.dll"), FileMode.Open, FileAccess.Read, FileShare.Read);
            return original();
        };

        var downloader = CreateDownloader();
        await downloader.EnsureDalamudAsync();
        loaded!.Dispose();

        AssertInstalled("v1");
        Assert.NotNull(downloader.UpdateNotice);
        AssertNothingLeftBehind();
    }

    [Fact]
    public async Task DamagedInstallationIsRepaired()
    {
        Install("v2");
        File.WriteAllText(Path.Combine(Injector, "FFXIVClientStructs.dll"), "damaged");
        var package = CreatePackage("v2");
        Publish("v2", package, "sha256", package);

        await CreateDownloader().EnsureDalamudAsync();

        AssertInstalled("v2");
    }

    [Fact]
    public async Task HealthyCurrentInstallationIsNotDownloadedAgain()
    {
        Install("v2");
        var package = CreatePackage("v2");
        Publish("v2", package, "sha256", package);

        await CreateDownloader().EnsureDalamudAsync();

        Assert.DoesNotContain(GitHubPackage, _requests);
    }

    [Fact]
    public void FailedReplacementPutsTheOldDirectoryBack()
    {
        Install("v1");

        Assert.ThrowsAny<IOException>(() => DalamudPackage.Replace(Path.Combine(_root, "missing"), Injector));

        AssertInstalled("v1");
    }

    [Fact]
    public async Task InterruptedReplacementIsRecoveredBeforeDownloading()
    {
        Install("v2");
        Directory.Move(Injector, Injector + ".old");
        var package = CreatePackage("v2");
        Publish("v2", package, "sha256", package);

        await CreateDownloader().EnsureDalamudAsync();

        AssertInstalled("v2");
        Assert.DoesNotContain(GitHubPackage, _requests);
    }

    [Fact]
    public void ManuallySelectedDirectoryIsNeverCheckedAgainstHashes()
    {
        var local = Path.Combine(_root, "my-build");
        CreateFiles(local, "v1");
        File.WriteAllText(Path.Combine(local, "Dalamud.dll"), "my own build");
        CreateFiles(Injector, "v1");
        File.WriteAllText(Path.Combine(Injector, "Dalamud.dll"), "damaged");
        Directory.CreateDirectory(Path.Combine(_root, "Runtime", "host", "fxr", "9.0.11"));
        File.WriteAllText(Path.Combine(_root, "Runtime", "host", "fxr", "9.0.11", "hostfxr.dll"), "test");
        Directory.CreateDirectory(Path.Combine(_root, "Runtime", "shared", "Microsoft.NETCore.App", "9.0.11"));
        Directory.CreateDirectory(Path.Combine(_root, "Assets", "1"));
        File.WriteAllText(Path.Combine(_root, "Assets", "1", "a.dat"), "test");

        var service = new DalamudService(_root) { SourceMode = DalamudSourceMode.LocalPath, LocalDalamudPath = local };
        service.PrepareExistingDalamud();
        Assert.Equal(DalamudService.DalamudState.Ready, service.State);

        service.SourceMode = DalamudSourceMode.AutoDownload;
        Assert.Throws<InvalidOperationException>(service.PrepareExistingDalamud);
    }

    [Fact]
    public void PathsOutsideTheTargetAreRefused()
    {
        Assert.Throws<InvalidDataException>(() => VerifiedDownload.ResolveInside(_root, "../evil.dll"));
        Assert.Throws<InvalidDataException>(() => VerifiedDownload.ResolveInside(_root, "C:/Windows/evil.dll"));
        Assert.Equal(Path.Combine(_root, "UIRes", "a.ttf"), VerifiedDownload.ResolveInside(_root, "UIRes/a.ttf"));
    }

    [Fact]
    public async Task StalledDownloadTimesOutInsteadOfHangingOrLookingCancelled()
    {
        _responses["https://x.test/slow"] = () => new StreamContent(new StalledStream());

        await Assert.ThrowsAsync<TimeoutException>(() => VerifiedDownload.DownloadAsync(
            CreateClient(), "https://x.test/slow", Path.Combine(_root, "slow"), readTimeout: TimeSpan.FromMilliseconds(200)));
    }

    [Fact]
    public async Task AssetsAreMarkedCompleteOnlyWhenEveryFileIsRight()
    {
        Directory.CreateDirectory(Path.Combine(_root, "Assets", "1"));
        File.WriteAllText(Path.Combine(_root, "Assets", "1", "old.dat"), "old");
        File.WriteAllText(Path.Combine(_root, "Assets", "asset.ver"), "1");
        Directory.CreateDirectory(Path.Combine(_root, "Assets", "local"));
        PublishAssets(2, ("good.dat", "good", null), ("UIRes/bad.dat", "expected", null));
        var changing = 0;
        _responses["https://assets.test/UIRes/bad.dat"] = () => new StringContent($"broken {changing++}");
        var service = CreateService();

        await service.EnsureAssetsAsync();

        Assert.Equal("1", File.ReadAllText(Path.Combine(_root, "Assets", "asset.ver")));
        Assert.Contains("bad.dat", service.Notice);
        Assert.Contains("沿用舊版", service.Notice);
        Assert.False(File.Exists(Path.Combine(_root, "Assets", "2", "UIRes", "bad.dat")));
        Assert.Equal(3, changing);

        _requests.Clear();
        _responses["https://assets.test/UIRes/bad.dat"] = () => new StringContent("expected");
        await service.EnsureAssetsAsync();

        Assert.Equal("2", File.ReadAllText(Path.Combine(_root, "Assets", "asset.ver")));
        Assert.Null(service.Notice);
        Assert.DoesNotContain("https://assets.test/good.dat", _requests);
        Assert.Equal("expected", File.ReadAllText(Path.Combine(_root, "Assets", "dev", "UIRes", "bad.dat")));
        Assert.True(Directory.Exists(Path.Combine(_root, "Assets", "local")));
        Assert.Empty(Directory.GetFiles(_root, "*.part", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task OutdatedHashInTheAssetListDoesNotBlockForever()
    {
        PublishAssets(2, ("font.otf", "new font", "0000000000000000000000000000000000000000"), ("nohash.dat", "x", ""));

        var service = CreateService();
        await service.EnsureAssetsAsync();

        Assert.Equal("2", File.ReadAllText(Path.Combine(_root, "Assets", "asset.ver")));
        Assert.Equal("new font", File.ReadAllText(Path.Combine(_root, "Assets", "2", "font.otf")));
        Assert.Null(service.Notice);
    }

    [Fact]
    public async Task AssetMissingFromAnInstallationMarkedCompleteIsFetched()
    {
        Directory.CreateDirectory(Path.Combine(_root, "Assets", "2"));
        File.WriteAllText(Path.Combine(_root, "Assets", "2", "a.dat"), "edited by hand");
        File.WriteAllText(Path.Combine(_root, "Assets", "asset.ver"), "2");
        PublishAssets(2, ("a.dat", "a", null));
        await CreateService().EnsureAssetsAsync();
        Assert.Equal(new[] { AssetList }, _requests);

        File.Delete(Path.Combine(_root, "Assets", "2", "a.dat"));
        await CreateService().EnsureAssetsAsync();
        Assert.Equal("a", File.ReadAllText(Path.Combine(_root, "Assets", "2", "a.dat")));
    }

    private DalamudDownloader CreateDownloader() => new(new DirectoryInfo(Injector), CreateClient());

    private DalamudService CreateService() => new(_root, _ => CreateClient(), TimeSpan.Zero);

    private HttpClient CreateClient() => new(new Stub(request =>
    {
        var url = request.RequestUri!.ToString();
        lock (_requests)
            _requests.Add(url);
        return _responses.TryGetValue(url, out var content)
            ? new HttpResponseMessage(HttpStatusCode.OK) { Content = content() }
            : new HttpResponseMessage(HttpStatusCode.NotFound);
    }));

    private void Publish(string tag, byte[] announced, string? hashField, params byte[][] servedBySource)
    {
        var asset = new Dictionary<string, object?>
        {
            ["name"] = "latest.7z",
            ["browser_download_url"] = GitHubPackage,
            ["size"] = announced.Length
        };
        if (servedBySource.Length > 1)
            asset["mirrors"] = new[] { MirrorPackage };
        var hash = Convert.ToHexString(SHA256.HashData(announced)).ToLowerInvariant();
        if (hashField == "sha256")
            asset["sha256"] = hash;
        else if (hashField == "digest")
            asset["digest"] = "sha256:" + hash;
        else if (hashField != null)
            asset["digest"] = "sha512:abc";

        var manifest = JsonSerializer.Serialize(new { tag_name = tag, assets = new[] { asset } });
        _responses["https://api.github.com/repos/ffxiv-tc-port/Dalamud/releases/latest"] = () => new StringContent(manifest);
        _responses[GitHubPackage] = () => new ByteArrayContent(servedBySource[0]);
        if (servedBySource.Length > 1)
            _responses[MirrorPackage] = () => new ByteArrayContent(servedBySource[1]);
    }

    private void PublishAssets(int version, params (string Name, string Content, string? Hash)[] files)
    {
        var list = files.Select(file => new
        {
            Url = "https://assets.test/" + file.Name,
            FileName = file.Name,
            Hash = file.Hash ?? Convert.ToHexString(SHA1.HashData(System.Text.Encoding.UTF8.GetBytes(file.Content)))
        }).ToList();
        _responses[AssetList] = () => new StringContent(JsonSerializer.Serialize(new { Version = version, Assets = list }));
        foreach (var file in files)
            _responses["https://assets.test/" + file.Name] = () => new StringContent(file.Content, null, "application/octet-stream");
    }

    private void Install(string version)
    {
        CreateFiles(Injector, version);
        File.WriteAllText(Path.Combine(Injector, "version.txt"), version);
    }

    private static void CreateFiles(string directory, string version)
    {
        Directory.CreateDirectory(directory);
        var hashes = new Dictionary<string, string>();
        foreach (var file in CoreFiles)
        {
            File.WriteAllText(Path.Combine(directory, file), $"{file} {version}");
            hashes[file] = Convert.ToHexString(MD5.HashData(File.ReadAllBytes(Path.Combine(directory, file))));
        }
        hashes[@"runtimes\linux-x64\native\lib.so"] = "00";
        File.WriteAllText(Path.Combine(directory, "hashes.json"), JsonSerializer.Serialize(hashes));
    }

    private byte[] CreatePackage(string version, Action<string>? change = null)
    {
        var files = Path.Combine(_root, "package-" + Guid.NewGuid().ToString("N"));
        CreateFiles(files, version);
        change?.Invoke(files);
        var archive = files + ".7z";

        // Windows 內建的 bsdtar 會寫 7z。
        using var tar = Process.Start(new ProcessStartInfo(
            Path.Combine(Environment.SystemDirectory, "tar.exe"),
            $"--format=7zip -cf \"{archive}\" -C \"{files}\" .") { UseShellExecute = false, CreateNoWindow = true })!;
        tar.WaitForExit();
        Assert.Equal(0, tar.ExitCode);
        return File.ReadAllBytes(archive);
    }

    // 大小不變，只有雜湊看得出來。
    private static byte[] Corrupt(byte[] package)
    {
        var copy = (byte[])package.Clone();
        copy[^1] ^= 1;
        return copy;
    }

    private void AssertInstalled(string version)
    {
        Assert.Equal(version, File.ReadAllText(Path.Combine(Injector, "version.txt")));
        foreach (var file in CoreFiles)
            Assert.Equal($"{file} {version}", File.ReadAllText(Path.Combine(Injector, file)));
    }

    private void AssertNothingLeftBehind()
    {
        Assert.False(Directory.Exists(Injector + ".new"));
        Assert.False(Directory.Exists(Injector + ".old"));
        Assert.False(File.Exists(Path.Combine(_root, "update.lock")));
    }

    public void Dispose() => Directory.Delete(_root, true);

    private sealed class Stub(Func<HttpRequestMessage, HttpResponseMessage> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(send(request));
    }

    private sealed class StalledStream : MemoryStream
    {
        public StalledStream() : base(new byte[1]) { }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return 0;
        }

        public override Task CopyToAsync(Stream destination, int bufferSize, CancellationToken cancellationToken) =>
            Task.Delay(Timeout.Infinite, cancellationToken);
    }
}
