using System.Diagnostics;
using System.Runtime.InteropServices;
using FFXIVSimpleLauncher.Models;
using FFXIVSimpleLauncher.Services;
using Xunit;

namespace FFXIVSimpleLauncher.Tests;

public sealed class InstallationUsageTests : IDisposable
{
    private readonly string _root =
        Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"xiv-usage-test-{Guid.NewGuid():N}")).FullName;

    [Fact]
    public void OnlyProcessesOfThisInstallationBlock()
    {
        var running = new (string, string?)[]
        {
            ("遊戲", Path.Combine(_root + " JP", "game", "ffxiv_dx11.exe")),
            ("官方啟動器", Path.Combine(_root, "boot", "ffxivlauncher64.exe").ToUpperInvariant())
        };

        Assert.Equal(new[] { "官方啟動器" }, InstallationUsage.SelectBlockers(running, _root + "/"));
    }

    [Fact]
    public void UnreadableProcessPathBlocks() =>
        Assert.Equal(new[] { "遊戲" },
            InstallationUsage.SelectBlockers(new (string, string?)[] { ("遊戲", null), ("遊戲", null) }, _root));

    [Fact]
    public void RunningGameExecutableIsFoundWithoutMatchingTheProcessPath()
    {
        var game = Directory.CreateDirectory(Path.Combine(_root, "game")).FullName;
        var executable = Path.Combine(game, "ffxiv_dx11.exe");
        File.Copy(Path.Combine(Environment.SystemDirectory, "ping.exe"), executable);
        Assert.False(InstallationUsage.IsFileInUse(executable));

        using var process = Process.Start(new ProcessStartInfo(executable, "-n 60 127.0.0.1")
            { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true })!;
        try
        {
            Assert.True(InstallationUsage.IsFileInUse(executable));
            Assert.Equal(new[] { "遊戲" }, InstallationUsage.FindBlockers(_root));
            Assert.Empty(InstallationUsage.SelectBlockers(
                new (string, string?)[] { ("遊戲", executable) }, Path.Combine(_root, "other")));
        }
        finally
        {
            process.Kill();
            process.WaitForExit();
        }
    }

    [Fact]
    public void LoadedLibraryIsInUseAndAReadOnlyReaderIsNot()
    {
        var library = Path.Combine(_root, "loaded.dll");
        File.Copy(Path.Combine(Environment.SystemDirectory, "version.dll"), library);
        using (new FileStream(library, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            Assert.False(InstallationUsage.IsFileInUse(library));

        var handle = NativeLibrary.Load(library);
        try { Assert.True(InstallationUsage.IsFileInUse(library)); }
        finally { NativeLibrary.Free(handle); }
        Assert.False(InstallationUsage.IsFileInUse(library));
    }

    [Fact]
    public void LockIsExclusiveAndReleasedOnDispose()
    {
        using (var first = UpdateLock.TryAcquire(_root))
        {
            Assert.NotNull(first);
            Assert.Null(UpdateLock.TryAcquire(_root));
        }
        using var again = UpdateLock.TryAcquire(_root);
        Assert.NotNull(again);
    }

    [Fact]
    public async Task UpdateDoesNotStartWhileTheGameRuns()
    {
        var cache = Path.Combine(_root, "cache");
        var service = new GameUpdateService(cache, _ => new[] { "遊戲", "官方啟動器" });

        // 若真的開始下載，這個網址會讓狀態變成 Failed 而不是 Blocked。
        var patches = new List<PatchInfo> { new() { Size = 1, Url = "http://127.0.0.1:9/D2026.01.01.0000.0000.patch" } };
        Assert.False(await service.UpdateGameAsync(_root, patches));

        Assert.Equal(GameUpdateService.UpdateState.Blocked, service.State);
        Assert.Contains("遊戲、官方啟動器", service.ErrorMessage);
        Assert.Empty(Directory.GetFiles(cache));
    }

    [Fact]
    public async Task UpdateDoesNotStartWhileAnotherLauncherUpdates()
    {
        var cache = Path.Combine(_root, "cache");
        using var other = UpdateLock.TryAcquire(cache);
        var service = new GameUpdateService(cache, _ => Array.Empty<string>());

        Assert.False(await service.UpdateGameAsync(_root, new List<PatchInfo>()));

        Assert.Equal(GameUpdateService.UpdateState.Blocked, service.State);
        Assert.Contains("另一個啟動器", service.ErrorMessage);
    }

    [Fact]
    public async Task EveryPatchRechecksBeforeInstalling()
    {
        var cache = Path.Combine(_root, "cache");
        var checks = 0;
        var service = new GameUpdateService(cache, _ => ++checks >= 3 ? new[] { "遊戲" } : Array.Empty<string>());
        var patches = new[] { "D2026.01.01.0000.0000.patch", "D2026.01.02.0000.0000.patch" }.Select(name =>
        {
            var path = Path.Combine(cache, "ex0", name);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, EmptyPatch);
            return new PatchInfo { Size = EmptyPatch.Length, Version = name[1..21], Url = $"http://127.0.0.1:9/{name}" };
        }).ToList();

        Assert.False(await service.UpdateGameAsync(_root, patches));

        Assert.Equal(GameUpdateService.UpdateState.Blocked, service.State);
        Assert.Contains("2/2", service.ErrorMessage);
        Assert.Equal("2026.01.01.0000.0000", File.ReadAllText(Path.Combine(_root, "game", "ffxivgame.ver")));

        // 第一個已裝好：就算快取檔不在了，再按一次也只處理第二個。
        File.Delete(Path.Combine(cache, "ex0", "D2026.01.01.0000.0000.patch"));
        checks = -100;
        Assert.True(await service.UpdateGameAsync(_root, patches));
        Assert.Equal("2026.01.02.0000.0000", File.ReadAllText(Path.Combine(_root, "game", "ffxivgame.ver")));
    }

    // ZiPatch 標頭＋一個長度 0 的 EOF_ 區塊（CRC 不檢查）。
    internal static readonly byte[] EmptyPatch =
    {
        0x91, 0x5A, 0x49, 0x50, 0x41, 0x54, 0x43, 0x48, 0x0D, 0x0A, 0x1A, 0x0A,
        0, 0, 0, 0, (byte)'E', (byte)'O', (byte)'F', (byte)'_', 0, 0, 0, 0
    };

    public void Dispose() => Directory.Delete(_root, true);
}
