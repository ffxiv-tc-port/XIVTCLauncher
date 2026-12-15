using FFXIVSimpleLauncher.Models;
using FFXIVSimpleLauncher.Services;
using Xunit;

namespace FFXIVSimpleLauncher.Tests;

public sealed class SettingsServiceTests : IDisposable
{
    private readonly string _root =
        Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"xiv-settings-test-{Guid.NewGuid():N}")).FullName;

    private string SettingsPath => Path.Combine(_root, "settings.json");

    [Fact]
    public void SaveWorksWhileAnotherLauncherHoldsTheOldTemporaryName()
    {
        using var otherLauncher = new FileStream(
            SettingsPath + ".tmp", FileMode.Create, FileAccess.Write, FileShare.None);

        new SettingsService(SettingsPath).Save(new LauncherSettings { GamePath = "D:/game" });

        Assert.Equal("D:/game", new SettingsService(SettingsPath).Load().GamePath);
    }

    [Fact]
    public void ConcurrentSavesNeverThrowOrLeaveTemporaryFiles()
    {
        Parallel.For(0, 40, new ParallelOptions { MaxDegreeOfParallelism = 4 }, i =>
            new SettingsService(SettingsPath).Save(new LauncherSettings { GamePath = $"D:/game{i}" }));

        Assert.StartsWith("D:/game", new SettingsService(SettingsPath).Load().GamePath);
        Assert.Empty(Directory.GetFiles(_root, "*.tmp"));
    }

    [Fact]
    public void SettingsWrittenByAnOlderVersionStillLoad()
    {
        File.WriteAllText(SettingsPath, """
            {"SchemaVersion":2,"GamePath":"D:/game","EnableDalamud":true,"DalamudSourceMode":1,"LocalDalamudPath":"D:/Dalamud"}
            """);

        var settings = new SettingsService(SettingsPath).Load();

        Assert.True(settings.EnableDalamud);
        Assert.Equal(DalamudSourceMode.LocalPath, settings.DalamudSourceMode);
        Assert.Equal("D:/Dalamud", settings.LocalDalamudPath);
    }

    public void Dispose() => Directory.Delete(_root, true);
}
