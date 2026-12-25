using System.Diagnostics;
using ScriptManager.Core.Models;

namespace ScriptManager.Core.Services;

/// <summary>Observe only the selected Android device and exact game package, never its push services.</summary>
public sealed class EmulatorGameWatch
{
    private readonly IEmulatorCliRunner _cli;
    private readonly string _adb;
    private readonly string _serial;
    private readonly string[] _packages;
    private readonly Action<string> _log;
    private HashSet<string>? _initial;
    private string? _game;

    private EmulatorGameWatch(IEmulatorCliRunner cli, string adb, string serial, string[] packages, Action<string> log)
        => (_cli, _adb, _serial, _packages, _log) = (cli, adb, serial, packages, log);

    public static async Task<EmulatorGameWatch?> CreateAsync(ScriptManifest manifest, EmulatorInstanceInfo instance,
        Action<string> log, CancellationToken ct, IEmulatorCliRunner? cli = null)
    {
        string[] packages = manifest.CustomGame is { Enabled: true } game && CustomGameLauncher.Validate(game, false, true) is null
            ? [game.AndroidPackage]
            : manifest.AppAdapter switch
        {
            ScriptAppAdapter.Maa => ["com.hypergryph.arknights", "com.hypergryph.arknights.bilibili",
                "com.YoStarEN.Arknights", "com.YoStarJP.Arknights", "com.YoStarKR.Arknights", "tw.txwy.and.arknights"],
            ScriptAppAdapter.Alas => ["com.bilibili.azurlane", "com.bilibili.blhx.mi", "com.YoStarEN.AzurLane",
                "com.YoStarJP.AzurLane", "com.hkmanjuu.azurlane.gp", "kr.txwy.and.blhx"],
            _ => []
        };
        if (packages.Length == 0 || string.IsNullOrWhiteSpace(instance.AdbAddress) ||
            EmulatorManagerService.ResolveAdbPath(instance) is not { } adb) return null;

        var watch = new EmulatorGameWatch(cli ?? new DefaultEmulatorCliRunner(), adb, instance.AdbAddress, packages, log);
        watch._initial = await watch.SnapshotAsync(ct).ConfigureAwait(false);
        return watch;
    }

    private Task<ProcessResult> ShellAsync(CancellationToken ct, params string[] args) =>
        _cli.RunAsync(_adb, ["-s", _serial, "shell", .. args], Path.GetDirectoryName(_adb)!, TimeSpan.FromSeconds(4), ct);

    private async Task<HashSet<string>?> SnapshotAsync(CancellationToken ct)
    {
        try
        {
            var result = await ShellAsync(ct, "ps", "-A", "-o", "NAME").ConfigureAwait(false);
            var names = result.StdOut.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (result.ExitCode == 0 && names.Length > 1 && names[0] == "NAME")
                return names.Skip(1).ToHashSet(StringComparer.Ordinal);
        }
        catch (Exception ex) when (ex is InvalidOperationException or TimeoutException or IOException) { }
        return null; // An ADB connection failure is not evidence that the game exited.
    }

    public async Task<ScriptRunResult> RunAsync(Func<CancellationToken, Task<ScriptRunResult>> run,
        CancellationToken ct, TimeSpan? grace = null)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var watch = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var exited = false;
        async Task ObserveAsync()
        {
            long? missing = null;
            while (!watch.IsCancellationRequested)
            {
                var names = await SnapshotAsync(watch.Token).ConfigureAwait(false);
                if (names is not null && _game is null)
                {
                    _game = _packages.FirstOrDefault(names.Contains);
                    if (_game is not null) _log($"已检测到模拟器游戏 {_game}（{_serial}）。");
                }
                if (names is null || _game is null || names.Contains(_game))
                    missing = null;
                else
                {
                    missing ??= Stopwatch.GetTimestamp();
                    if (Stopwatch.GetElapsedTime(missing.Value) >= (grace ?? TimeSpan.FromSeconds(15)))
                    {
                        exited = true;
                        await stop.CancelAsync().ConfigureAwait(false);
                        return;
                    }
                }
                await Task.Delay(1500, watch.Token).ConfigureAwait(false);
            }
        }

        var observer = ObserveAsync();
        ScriptRunResult result;
        try { result = await run(stop.Token).ConfigureAwait(false); }
        finally
        {
            watch.Cancel();
            try { await observer.ConfigureAwait(false); }
            catch (OperationCanceledException) when (watch.IsCancellationRequested) { }
        }
        if (!ct.IsCancellationRequested && exited && result.WasCancelled)
        {
            var error = $"模拟器游戏 {_game} 已退出，脚本未结束，已停止本项并继续队列。";
            _log(error);
            return result with { ExitCode = -1, WasCancelled = false, ErrorMessage = error };
        }
        return result;
    }

    // Only stop a newly observed game when retaining the instance for another task.
    public async Task CloseGameAsync()
    {
        if (_game is null || _initial is null || _initial.Contains(_game)) return;
        try
        {
            if (await SnapshotAsync(CancellationToken.None).ConfigureAwait(false) is not { } names || !names.Contains(_game)) return;
            var result = await ShellAsync(CancellationToken.None, "am", "force-stop", _game).ConfigureAwait(false);
            _log(result.ExitCode == 0 ? $"已关闭本项启动的模拟器游戏 {_game}。" : $"关闭 {_game} 失败：{result.StdErr}");
        }
        catch (Exception ex) { _log($"关闭 {_game} 失败：{ex.Message}"); }
    }
}
