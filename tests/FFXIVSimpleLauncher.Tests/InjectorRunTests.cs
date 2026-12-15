using System.Diagnostics;
using FFXIVSimpleLauncher.Services;
using Xunit;

namespace FFXIVSimpleLauncher.Tests;

public sealed class InjectorRunTests
{
    private static ProcessStartInfo Cmd(string command) => new(Environment.GetEnvironmentVariable("ComSpec")!)
    {
        Arguments = $"/d /c \"{command}\"",
        RedirectStandardOutput = true,
        RedirectStandardError = true,
        UseShellExecute = false,
        CreateNoWindow = true
    };

    [Fact]
    public void SuccessReturnsEveryLineEvenWhenTheStatusHandlerIsSlow()
    {
        // 慢的狀態回呼讓輸出事件落在行程結束之後；沒有沖洗就會少行。
        var output = DalamudService.RunInjector(
            Cmd("for /l %i in (1,1,40) do @echo line%i"), TimeSpan.FromSeconds(20), _ => Thread.Sleep(5));

        var lines = output.Split('\n').Select(line => line.Trim()).ToArray();
        Assert.Equal(Enumerable.Range(1, 40).Select(i => $"line{i}"), lines);
    }

    [Fact]
    public void FailureCarriesExitCodeInBothBasesAndBothStreams()
    {
        var error = Assert.Throws<Exception>(() => DalamudService.RunInjector(
            Cmd("echo to-out& echo to-err 1>&2& exit 5"), TimeSpan.FromSeconds(20), _ => { }));

        Assert.Contains("退出碼 5", error.Message);
        Assert.Contains("0x00000005", error.Message);
        Assert.Contains("to-out", error.Message);
        Assert.Contains("to-err", error.Message);
    }

    [Fact]
    public void SilentFailureSaysSo()
    {
        var error = Assert.Throws<Exception>(() => DalamudService.RunInjector(
            Cmd("exit -1073741819"), TimeSpan.FromSeconds(20), _ => { }));

        Assert.Contains("0xC0000005", error.Message);
        Assert.Contains("沒有輸出", error.Message);
    }

    [Fact]
    public void TimeoutKillsTheInjectorAndKeepsItsOutput()
    {
        var watch = Stopwatch.StartNew();
        var error = Assert.Throws<Exception>(() => DalamudService.RunInjector(
            Cmd("echo started& for /l %i in () do @rem"), TimeSpan.FromSeconds(1), _ => { }));

        Assert.Contains("逾時", error.Message);
        Assert.Contains("started", error.Message);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(15));
    }

    [Fact]
    public void GrandchildHoldingThePipeDoesNotBlockForever()
    {
        var watch = Stopwatch.StartNew();
        var output = DalamudService.RunInjector(
            Cmd("echo done& start /b ping -n 16 127.0.0.1"), TimeSpan.FromSeconds(20), _ => { });

        Assert.Contains("done", output);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(12));
    }

    [Fact]
    public void RefusesAProcessThatIsNotTheGame()
    {
        var error = Assert.Throws<InvalidOperationException>(
            () => DalamudService.ThrowIfNotGameProcess(Environment.ProcessId));

        Assert.Contains("不是遊戲", error.Message);
    }
}
