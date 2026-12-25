using System.Diagnostics;
using ScriptManager.Core.Models;
using ScriptManager.Core.Services;
using ScriptManager.Win32;

namespace ScriptManager.Tests;

public class ScriptProcessWaitTests
{
    private static Process Start(string file, string args) =>
        Process.Start(new ProcessStartInfo(file, args) { UseShellExecute = false, CreateNoWindow = true })!;

    [Fact]
    public async Task QueueScope_WaitsForOwnedProcessesAndPreservesOtherInstances()
    {
        using var otherJob = new JobObject();
        using var other = Start("ping.exe", "-n 30 127.0.0.1");
        otherJob.AssignProcess(other);
        var messages = new List<string>();
        await using var scope = new QueueGameScope(new JobObject(), messages.Add);
        using var game = Start("ping.exe", "-n 30 127.0.0.1");
        scope.Job.AssignProcess(game);
        Assert.Equal("ping.exe", Path.GetFileName(ScriptProcessWait.QueryImagePath(game.Id)), ignoreCase: true);
        await scope.DisposeAsync();
        Assert.True(game.HasExited);
        Assert.False(other.HasExited);
        Assert.Equal(2, messages.Count);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task ScriptExitClosesOnlyOwnedGame(int exitCode)
    {
        using var job = new JobObject();
        using var otherJob = new JobObject();
        using var other = Start("ping.exe", "-n 30 127.0.0.1");
        otherJob.AssignProcess(other);
        using var game = Start("ping.exe", "-n 30 127.0.0.1");
        job.AssignProcess(game);
        using var script = Start("cmd.exe", $"/c exit {exitCode}");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));

        var error = await ScriptProcessWait.WaitAsync(script, job, new("ping.exe"), true, _ => { }, timeout.Token);

        Assert.Null(error);
        Assert.Equal(exitCode, script.ExitCode);
        Assert.True(game.HasExited);
        Assert.False(other.HasExited);
    }

    [Fact]
    public async Task GameExitStopsStuckScriptAsFailure()
    {
        using var job = new JobObject();
        using var script = Start("ping.exe", "-n 30 127.0.0.1");
        job.AssignProcess(script);
        using var game = Start("cmd.exe", "/c ping -n 30 127.0.0.1");
        job.AssignProcess(game);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var tracker = new GameProcessTracker("cmd.exe", Environment.SystemDirectory, _ => []);
        var wait = ScriptProcessWait.WaitAsync(script, job, tracker, true, _ => { }, timeout.Token,
            gameExitGrace: TimeSpan.Zero);
        game.Kill(entireProcessTree: true);

        Assert.Contains("游戏退出", await wait);
        Assert.True(script.HasExited);
    }

    [Fact]
    public async Task SuccessfulLauncherWaitsForActualScriptBeforeGameStarts()
    {
        using var job = new JobObject();
        using var script = Start("ping.exe", "-n 30 127.0.0.1");
        job.AssignProcess(script);
        using var launcher = Start("cmd.exe", "/c exit 0");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var wait = ScriptProcessWait.WaitAsync(launcher, job, new("absent-game.exe"), true,
            _ => waiting.TrySetResult(), timeout.Token, gameExitGrace: TimeSpan.Zero);
        await waiting.Task.WaitAsync(timeout.Token);
        Assert.False(wait.IsCompleted);
        script.Kill();
        Assert.Null(await wait);
    }

    [Fact]
    public async Task ReplacementExitCleansOrphanedHelpers()
    {
        using var job = new JobObject();
        var path = Path.Combine(Environment.SystemDirectory, "ping.exe");
        using var launcher = Start(path, "-n 1 127.0.0.1");
        using var replacement = Start(path, "-n 30 127.0.0.1");
        job.AssignProcess(replacement);
        using var helper = Start("powershell.exe", "-NoProfile -NonInteractive -Command Start-Sleep 30");
        job.AssignProcess(helper);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        await launcher.WaitForExitAsync(timeout.Token);
        var tracker = new GameProcessTracker("game.exe", Environment.SystemDirectory, _ => [@"D:\Games\game.exe"]);
        var wait = ScriptProcessWait.WaitAsync(launcher, job, tracker, true, _ => { }, timeout.Token,
            gameExitGrace: TimeSpan.Zero);
        Assert.False(wait.IsCompleted);
        replacement.Kill();
        Assert.Contains("异常退出", await wait);
        Assert.True(helper.HasExited);
    }

    [Fact]
    public void CustomRunDiscoversCatalogGameAndDistinguishesItsLauncher()
    {
        var tracker = new GameProcessTracker(null, @"C:\MaaNikki",
            _ => throw new InvalidOperationException("Only inspect this job"), ["X6Game-Win64-Shipping.exe"]);
        JobProcessInfo script = new(1, 0, @"C:\MaaNikki\MaaNikki.exe");
        JobProcessInfo launcher = new(2, 1, @"D:\Nikki\InfinityNikki.exe");
        JobProcessInfo game = new(3, 2, @"D:\Nikki\Game\X6Game-Win64-Shipping.exe");
        Assert.Empty(tracker.Observe([script]));
        Assert.False(tracker.GameRunning);
        Assert.True(tracker.Observe([script, launcher, game]).SetEquals([2, 3]));
        Assert.True(tracker.GameRunning);
        Assert.True(tracker.Observe([script, launcher]).SetEquals([2]));
        Assert.False(tracker.GameRunning);
    }

    [Fact]
    public void QueueFlagIsLocalToOnePreparedRun()
    {
        var manifest = new ScriptManifest { DesktopGame = new("test.exe", "", "", 0) };
        var queued = manifest.ForDesktopQueue();
        Assert.True(queued.ManageQueueGame);
        Assert.Same(manifest.DesktopGame, queued.DesktopGame);
        Assert.False(manifest.ManageQueueGame);
    }
}
