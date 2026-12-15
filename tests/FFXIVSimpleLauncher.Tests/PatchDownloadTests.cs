using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using FFXIVSimpleLauncher.Models;
using FFXIVSimpleLauncher.Services;
using Xunit;

namespace FFXIVSimpleLauncher.Tests;

public sealed class PatchDownloadTests : IDisposable
{
    private const string Host = "http://patch-dl.ffxiv.com.tw/game/0b90d03e/";
    private const string First = "D2026.01.01.0000.0000.patch";
    private const string Second = "D2026.01.02.0000.0000.patch";

    private readonly string _root =
        Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"xiv-patch-test-{Guid.NewGuid():N}")).FullName;
    private readonly Dictionary<string, Func<int, HttpResponseMessage>> _responses = new();
    private readonly Dictionary<string, int> _requests = new();
    private readonly List<double> _progress = new();
    private long? _freeSpace = long.MaxValue;

    private string Cache => Path.Combine(_root, "cache");
    private string VersionFile => Path.Combine(_root, "game", "ffxivgame.ver");
    private static byte[] Content => InstallationUsageTests.EmptyPatch;

    [Theory]
    [InlineData(25, 10)]
    [InlineData(20, 10)]
    [InlineData(5, 10)]
    public void EveryBlockIsChecked(int size, int blockSize)
    {
        var content = Enumerable.Range(0, size).Select(value => (byte)value).ToArray();
        var patch = Describe(First, content, blockSize);
        var path = Path.Combine(_root, "file");

        File.WriteAllBytes(path, content);
        Assert.True(PatchVerifier.CanVerify(patch));
        Assert.Null(PatchVerifier.FindProblem(patch, path));

        for (var i = 0; i < size; i++)
        {
            content[i] ^= 1;
            File.WriteAllBytes(path, content);
            Assert.Contains($"第 {i / blockSize + 1}/", PatchVerifier.FindProblem(patch, path));
            content[i] ^= 1;
        }

        File.WriteAllBytes(path, content[..^1]);
        Assert.Contains("大小", PatchVerifier.FindProblem(patch, path));
    }

    [Theory]
    [InlineData("crc32", 10, null)]
    [InlineData("sha1", 0, null)]
    [InlineData("sha1", 5, null)]
    [InlineData("sha1", 10, "not,hashes,here")]
    public void UnknownHashInformationIsNotTreatedAsDamage(string type, int blockSize, string? hash)
    {
        var content = new byte[25];
        var patch = Describe(First, content, 10);
        patch.HashType = type;
        patch.BlockSize = blockSize;
        patch.Hash = hash ?? patch.Hash;
        var path = Path.Combine(_root, "file");
        File.WriteAllBytes(path, content);

        Assert.False(PatchVerifier.CanVerify(patch));
        Assert.Null(PatchVerifier.FindProblem(patch, path));
    }

    [Theory]
    [InlineData("50000000", 50000000)]
    [InlineData("x", 0)]
    public void PatchListKeepsThePatchEvenWhenTheBlockSizeIsUnreadable(string blockSize, long expected)
    {
        var line = $"273296\t1\t2\t2\t2026.01.01.0000.0000\tsha1\t{blockSize}\tabc\t{Host}{First}";
        var patch = Assert.Single(GameUpdateService.ParsePatchResponse($"--boundary\r\nContent-Type: x\r\n\r\n{line}\r\n"));

        Assert.Equal("sha1", patch.HashType);
        Assert.Equal(expected, patch.BlockSize);
    }

    [Theory]
    [InlineData("x\t1\t2\t2\t2026.01.01.0000.0000\tsha1\t50000000\tabc\thttp://patch-dl.ffxiv.com.tw/game/a/D2026.01.01.0000.0000.patch")]
    [InlineData("1\t1\t2\t2\t2026.01.01.0000.0000\tsha1\t50000000\tabc\thttps://patch-dl.ffxiv.com.tw/game/a/D2026.01.01.0000.0000.patch")]
    [InlineData("1\t1\t2\t2\t2026.01.01.0000.0000\tsha1\t50000000\tabc\thttp://patch-dl.ffxiv.com.tw/game/ex6/a/D2026.01.01.0000.0000.patch")]
    [InlineData("1\t1\t2026.01.01.0000.0000\thttp://patch-dl.ffxiv.com.tw/game/a/D2026.01.01.0000.0000.patch")]
    [InlineData("http://patch-dl.ffxiv.com.tw/game/a/D2026.01.01.0000.0000.patch")]
    public void UnreadablePatchLineStopsTheUpdateInsteadOfBeingSkipped(string line)
    {
        var good = $"273296\t1\t2\t2\t2026.01.01.0000.0000\tsha1\t50000000\tabc\t{Host}{First}";

        Assert.Throws<InvalidDataException>(() =>
            GameUpdateService.ParsePatchResponse($"--boundary\r\nContent-Type: x\r\n\r\n{good}\r\n{line}\r\n--boundary--\r\n"));
    }

    [Fact]
    public void UnreadablePatchListKeepsTheGameMarkedAsOutdated()
    {
        var result = new UpdateCheckResult();

        Assert.Throws<InvalidDataException>(() => GameUpdateService.ApplyPatchResponse(result,
            "1\t1\t2\t2\t2026.01.01.0000.0000\tsha1\t50000000\tabc\thttps://patch-dl.ffxiv.com.tw/game/a/D2026.01.01.0000.0000.patch"));

        Assert.True(result.NeedsUpdate);
        Assert.Empty(result.RequiredPatches);
    }

    [Theory]
    [InlineData("")]
    [InlineData("--boundary\r\nContent-Type: application/octet-stream\r\nX-Patch-Length: 0\r\n\r\n--boundary--\r\n")]
    public void EmptyPatchListMeansTheGameIsCurrent(string response)
    {
        var result = new UpdateCheckResult();

        GameUpdateService.ApplyPatchResponse(result, response);

        Assert.False(result.NeedsUpdate);
    }

    [Theory]
    [InlineData("game/a/", 0)]
    [InlineData("game/ex1/a/", 1)]
    [InlineData("game/ex5/a/", 5)]
    public void ExpansionComesFromThePatchAddress(string folder, int expected)
    {
        var line = $"1\t1\t2\t2\t2026.01.01.0000.0000\tsha1\t50000000\tabc\thttp://patch-dl.ffxiv.com.tw/{folder}D2026.01.01.0000.0000.patch";

        Assert.Equal(expected, Assert.Single(GameUpdateService.ParsePatchResponse($"preamble\r\n{line}\r\n")).Repository);
    }

    [Fact]
    public async Task DamagedDownloadIsRetriedAndProgressStaysCorrect()
    {
        var patch = Serve(First, attempt => attempt < 3 ? Damaged() : Content);

        Assert.True(await CreateService().UpdateGameAsync(_root, new() { patch }));

        Assert.Equal(3, _requests[First]);
        Assert.Equal("2026.01.01.0000.0000", File.ReadAllText(VersionFile));
        Assert.Equal(100, _progress.Where(value => value > 0).Max());
        Assert.Equal(Enumerable.Repeat(100d, 3), _progress.Where(value => value > 0).Take(3));
        Assert.Empty(Directory.GetFiles(_root, "*.part", SearchOption.AllDirectories));
        Assert.Empty(Directory.GetFiles(_root, "*.tmp", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task NothingIsInstalledUnlessEveryPatchIsGood()
    {
        var good = Serve(First, _ => Content);
        var bad = Serve(Second, _ => Damaged());
        var service = CreateService();

        Assert.False(await service.UpdateGameAsync(_root, new() { good, bad }));

        Assert.Equal(GameUpdateService.UpdateState.Failed, service.State);
        Assert.Contains(Second, service.ErrorMessage);
        Assert.Contains("損壞", service.ErrorMessage);
        Assert.Equal(3, _requests[Second]);
        Assert.False(File.Exists(VersionFile));
        Assert.True(File.Exists(Path.Combine(Cache, "ex0", First)));
        Assert.Single(Directory.GetFiles(Cache, "*", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task DamagedCachedPatchWithTheRightSizeIsDownloadedAgain()
    {
        var patch = Serve(First, _ => Content);
        Directory.CreateDirectory(Path.Combine(Cache, "ex0"));
        File.WriteAllBytes(Path.Combine(Cache, "ex0", First), Damaged());

        Assert.True(await CreateService().UpdateGameAsync(_root, new() { patch }));
        Assert.Equal(1, _requests[First]);
    }

    [Fact]
    public async Task GoodCachedPatchIsNotDownloadedAgain()
    {
        var patch = Serve(First, _ => Content);
        Directory.CreateDirectory(Path.Combine(Cache, "ex0"));
        File.WriteAllBytes(Path.Combine(Cache, "ex0", First), Content);

        Assert.True(await CreateService().UpdateGameAsync(_root, new() { patch }));
        Assert.Empty(_requests);
    }

    [Fact]
    public async Task HttpTimeoutIsAFailureNotACancellation()
    {
        var patch = Serve(First, _ => throw new TaskCanceledException("timeout"));
        var service = CreateService();

        Assert.False(await service.UpdateGameAsync(_root, new() { patch }));

        Assert.Equal(GameUpdateService.UpdateState.Failed, service.State);
        Assert.Equal(3, _requests[First]);
    }

    [Fact]
    public async Task UserCancellationStopsWithoutRetryOrLeftovers()
    {
        GameUpdateService service = null!;
        var patch = Serve(First, _ =>
        {
            service.Cancel();
            return Content;
        });
        service = CreateService();

        Assert.False(await service.UpdateGameAsync(_root, new() { patch }));

        Assert.Equal(GameUpdateService.UpdateState.Cancelled, service.State);
        Assert.Equal(1, _requests[First]);
        Assert.Empty(Directory.GetFiles(Cache, "*", SearchOption.AllDirectories));
    }

    [Theory]
    [InlineData("evil.exe")]
    [InlineData("D2026.01.01.0000.0000.patch.exe")]
    [InlineData("..%5C..%5Cevil.patch")]
    [InlineData("")]
    public async Task UnexpectedFileNameStopsTheWholeUpdate(string name)
    {
        var good = Serve(First, _ => Content);
        var odd = new PatchInfo { Size = 1, Version = "2026.01.02.0000.0000", Url = Host + name };
        var service = CreateService();

        Assert.False(await service.UpdateGameAsync(_root, new() { good, odd }));

        Assert.Contains("檔名", service.ErrorMessage);
        Assert.Empty(_requests);
    }

    [Fact]
    public async Task DownloadThatCannotFitIsRefusedUpFront()
    {
        var patch = Serve(First, _ => Content);
        _freeSpace = Content.Length - 1;
        var service = CreateService();

        Assert.False(await service.UpdateGameAsync(_root, new() { patch }));

        Assert.Contains("空間不足", service.ErrorMessage);
        Assert.Empty(_requests);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TightSpaceForInstallingIsTheUsersDecision(bool answer)
    {
        var patch = Serve(First, _ => Content);
        _freeSpace = Content.Length + 1;
        var service = CreateService();
        var asked = 0;
        service.ConfirmLowDiskSpace = _ => { asked++; return answer; };

        Assert.Equal(answer, await service.UpdateGameAsync(_root, new() { patch }));

        Assert.Equal(1, asked);
        Assert.Equal(answer ? GameUpdateService.UpdateState.Completed : GameUpdateService.UpdateState.Cancelled, service.State);
        Assert.Equal(answer, _requests.ContainsKey(First));
    }

    [Fact]
    public async Task UnknownFreeSpaceDoesNotBlock()
    {
        var patch = Serve(First, _ => Content);
        _freeSpace = null;
        var service = CreateService();
        service.ConfirmLowDiskSpace = _ => throw new InvalidOperationException("不該問");

        Assert.True(await service.UpdateGameAsync(_root, new() { patch }));
    }

    [Fact]
    public void LeftoverPartOfAnInstalledPatchIsCleaned()
    {
        var directory = Directory.CreateDirectory(Path.Combine(Cache, "ex0")).FullName;
        File.WriteAllText(Path.Combine(directory, First + ".part"), "x");
        File.WriteAllText(Path.Combine(directory, Second + ".part"), "x");

        Assert.Equal(1, PatchCacheCleaner.Clean(Cache, new Dictionary<int, string> { [0] = First[1..21] }));
        Assert.True(File.Exists(Path.Combine(directory, Second + ".part")));
    }

    private GameUpdateService CreateService()
    {
        var service = new GameUpdateService(
            Cache, _ => Array.Empty<string>(), new HttpClient(new Stub(Respond)), _ => _freeSpace, TimeSpan.Zero);
        service.ProgressChanged += _progress.Add;
        return service;
    }

    private HttpResponseMessage Respond(HttpRequestMessage request)
    {
        var name = Path.GetFileName(request.RequestUri!.LocalPath);
        _requests[name] = _requests.GetValueOrDefault(name) + 1;
        return _responses[name](_requests[name]);
    }

    private PatchInfo Serve(string name, Func<int, byte[]> contentByAttempt)
    {
        _responses[name] = attempt => new HttpResponseMessage(HttpStatusCode.OK)
            { Content = new ByteArrayContent(contentByAttempt(attempt)) };
        return Describe(name, Content, 10);
    }

    private static PatchInfo Describe(string name, byte[] content, int blockSize) => new()
    {
        Size = content.Length,
        Version = name[1..21],
        Url = Host + name,
        HashType = "sha1",
        BlockSize = blockSize,
        Hash = string.Join(",", content.Chunk(blockSize).Select(block => Convert.ToHexString(SHA1.HashData(block)).ToLowerInvariant()))
    };

    private static byte[] Damaged()
    {
        var copy = (byte[])Content.Clone();
        copy[^1] ^= 1;
        return copy;
    }

    public void Dispose() => Directory.Delete(_root, true);

    private sealed class Stub(Func<HttpRequestMessage, HttpResponseMessage> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(send(request));
    }
}
