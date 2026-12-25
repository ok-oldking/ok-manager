using ScriptManager.Core.Models;
using ScriptManager.Core.Services;

namespace ScriptManager.Tests;

public sealed class EmulatorGameWatchTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("queue-adb-").FullName;
    private const string Package = "com.hypergryph.arknights";
    private const string Device = "127.0.0.1:16384";

    public void Dispose() => Directory.Delete(_root, true);

    private async Task<EmulatorGameWatch> CreateAsync(FakeAdb adb)
    {
        File.WriteAllText(Path.Combine(_root, "adb.exe"), "");
        var instance = new EmulatorInstanceInfo("mumu", EmulatorType.MuMu, "MuMu", Path.Combine(_root, "MuMuManager.exe"),
            "0", "test", EmulatorInstanceStatus.Online, Device);
        return Assert.IsType<EmulatorGameWatch>(await EmulatorGameWatch.CreateAsync(
            new ScriptManifest { AppAdapter = ScriptAppAdapter.Maa }, instance, _ => { }, CancellationToken.None, adb));
    }

    [Fact]
    public async Task MissingMainPackageEndsTaskEvenWhenPushServiceSurvives()
    {
        var adb = new FakeAdb("system", Package, Package + ":pushservice");
        var watch = await CreateAsync(adb);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var result = await watch.RunAsync(async ct =>
        {
            try { await Task.Delay(Timeout.Infinite, ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
            return new ScriptRunResult("maa", -1, true);
        }, timeout.Token, TimeSpan.Zero);
        Assert.False(result.WasCancelled);
        Assert.Contains("游戏", result.ErrorMessage);
    }

    [Theory]
    [InlineData("system", true)]
    [InlineData(Package, false)]
    [InlineData(null, false)]
    public async Task OnlyClosesNewlyStartedGameOnTheSelectedDevice(string? initial, bool shouldStop)
    {
        var adb = new FakeAdb(initial, Package, Package);
        var watch = await CreateAsync(adb);
        await watch.RunAsync(_ => Task.FromResult(new ScriptRunResult("maa", 1, false)), CancellationToken.None);
        await watch.CloseGameAsync();
        Assert.Equal(shouldStop, adb.ForceStopped);
    }

    [Fact]
    public async Task AdbFailureDoesNotCountAsGameExit()
    {
        var adb = new FakeAdb("system", Package, null);
        var watch = await CreateAsync(adb);
        var result = await watch.RunAsync(async ct =>
        {
            await adb.ThirdProbe.Task.WaitAsync(TimeSpan.FromSeconds(8));
            return new ScriptRunResult("maa", 0, ct.IsCancellationRequested);
        }, CancellationToken.None, TimeSpan.Zero);
        Assert.False(result.WasCancelled);
        Assert.Null(result.ErrorMessage);
    }

    private sealed class FakeAdb(params string?[] samples) : IEmulatorCliRunner
    {
        private int _index;
        public bool ForceStopped { get; private set; }
        public TaskCompletionSource ThirdProbe { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<ProcessResult> RunAsync(string fileName, IReadOnlyList<string> arguments, string workingDirectory,
            TimeSpan timeout, CancellationToken cancellationToken = default)
        {
            Assert.Equal(new[] { "-s", Device, "shell" }, arguments.Take(3));
            if (arguments[3] == "am")
            {
                Assert.Equal(new[] { "force-stop", Package }, arguments.Skip(4));
                ForceStopped = true;
                return Task.FromResult(new ProcessResult(0, "", ""));
            }
            var sample = samples[Math.Min(_index++, samples.Length - 1)];
            if (_index == 3) ThirdProbe.TrySetResult();
            return Task.FromResult(sample is null
                ? new ProcessResult(1, "", "offline")
                : new ProcessResult(0, $"NAME\n{sample}\n", ""));
        }
    }
}
