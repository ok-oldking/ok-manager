using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Text.Json;
using ScriptManager.Core.Localization;
using ScriptManager.Core.Models;

namespace ScriptManager.Core.Services;

public static class CustomGameLauncher
{
    public static string? Validate(CustomGameLaunch game, bool desktop, bool emulator)
    {
        if (desktop && (!Path.IsPathFullyQualified(game.Executable) ||
            !string.Equals(Path.GetExtension(game.Executable), ".exe", StringComparison.OrdinalIgnoreCase) ||
            !File.Exists(game.Executable)))
            return Loc.Get("Custom_GameExeRequired");
        if (emulator && !Regex.IsMatch(game.AndroidPackage ?? "", @"\A[A-Za-z][A-Za-z0-9_]*(?:\.[A-Za-z][A-Za-z0-9_]*)+\z"))
            return Loc.Get("Custom_PackageRequired");
        return null;
    }

    // OK-WW stores the running client in devices.json. The bootstrap executable
    // selects the installed resource bundle and starts that client.
    internal static CustomGameLaunch ResolveDesktopLaunch(ScriptManifest manifest, CustomGameLaunch game)
    {
        if (!manifest.Id.Equals("okww", StringComparison.OrdinalIgnoreCase)) return game;
        var path = game.Executable ?? "";
        const string client = @"\Client\Binaries\Win64\Client-Win64-Shipping.exe";
        if (path.EndsWith(client, StringComparison.OrdinalIgnoreCase))
        {
            var bootstrap = Path.Combine(path[..^client.Length], "Wuthering Waves.exe");
            if (File.Exists(bootstrap)) game = game with { Executable = bootstrap };
        }
        if (!string.IsNullOrWhiteSpace(game.Arguments) ||
            !string.Equals(Path.GetFileName(game.Executable), "Wuthering Waves.exe", StringComparison.OrdinalIgnoreCase))
            return game;
        try
        {
            var file = Path.Combine(Path.GetDirectoryName(game.Executable)!, "launcherDownloadConfig.json");
            if (!File.Exists(file)) return game;
            using var document = JsonDocument.Parse(File.ReadAllText(file));
            if (document.RootElement.TryGetProperty("bundles", out var bundles) && bundles.ValueKind == JsonValueKind.Object)
            {
                var installed = bundles.EnumerateObject().Select(p => p.Name.ToLowerInvariant())
                    .Where(key => key is "hd" or "sd" or "uhd").ToArray();
                if (installed.Length == 1) return game with { Arguments = "-krqlv=" + installed[0] };
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
        {
            // Leave bundle selection to the bootstrap when no reliable choice is available.
        }
        return game;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr window, StringBuilder name, int capacity);

    private static bool IsGameWindow(Process process, string name)
    {
        var handle = process.MainWindowHandle;
        if (handle == IntPtr.Zero) return false;
        // Both clients display crash dialogs and splash screens in the game process.
        if (!name.Equals("X6Game-Win64-Shipping", StringComparison.OrdinalIgnoreCase) &&
            !name.Equals("Client-Win64-Shipping", StringComparison.OrdinalIgnoreCase)) return true;
        var windowClass = new StringBuilder(256);
        return GetClassName(handle, windowClass, windowClass.Capacity) > 0 && windowClass.ToString() == "UnrealWindow";
    }

    // MaaNikki uses the official launcher. Its embedded launch_game stops at the
    // game window, unlike start_game.main which also performs login and setup.
    private static ProcessStartInfo? NikkiLauncher(string? script, CustomGameLaunch game)
    {
        if (!string.Equals(Path.GetFileName(script), "MaaNikki.exe", StringComparison.OrdinalIgnoreCase) ||
            !string.IsNullOrWhiteSpace(game.Arguments) ||
            Path.GetFileName(game.Executable).ToLowerInvariant() is not
                ("launcher.exe" or "infinitynikki.exe" or "x6game.exe" or "x6game-win64-shipping.exe"))
            return null;

        var root = Path.GetDirectoryName(script!);
        if (string.IsNullOrWhiteSpace(root)) return null;
        var python = Path.Combine(root, "python", "python.exe");
        var agent = Path.Combine(root, "agent");
        if (!File.Exists(python) || !File.Exists(Path.Combine(agent, "start_game.py"))) return null;
        var info = new ProcessStartInfo(python)
        {
            WorkingDirectory = root, UseShellExecute = false, CreateNoWindow = true
        };
        info.ArgumentList.Add("-c");
        info.ArgumentList.Add("import sys; sys.path.insert(0,sys.argv[1]); import start_game as s; " +
            "s.launch_game(s.resolve_program(sys.argv[2]),120,{},background=s.resolve_focus_lost_mode()=='background')");
        info.ArgumentList.Add(agent);
        info.ArgumentList.Add(game.Executable);
        return info;
    }

    public static async Task StartDesktopAsync(CustomGameLaunch game, CancellationToken ct, IProcessJob? gameJob = null,
        GameWindowSpec? gameWindow = null, Action<string>? log = null, string? scriptExecutable = null)
    {
        ct.ThrowIfCancellationRequested();
        if (Validate(game, true, false) is { } error) throw new InvalidOperationException(error);
        // Check in the runner's session, including when the runner is the child agent.
        using var self = Process.GetCurrentProcess();
        var launcher = Path.GetFileNameWithoutExtension(game.Executable);
        var name = GameWindowSpec.NormalizeProcessOrNull(game.WindowProcess)
            ?? GameWindowSpec.NormalizeProcessOrNull(gameWindow?.Process) ?? launcher;
        bool Found(string processName, bool requireWindow)
        {
            var matches = false;
            foreach (var candidate in Process.GetProcessesByName(processName))
            {
                using (candidate)
                {
                    try
                    {
                        if (candidate.SessionId != self.SessionId) continue;
                        if (processName.Equals(launcher, StringComparison.OrdinalIgnoreCase) &&
                            !string.Equals(ScriptProcessWait.QueryImagePath(candidate.Id), game.Executable, StringComparison.OrdinalIgnoreCase))
                            continue;
                        if (!requireWindow || (IsGameWindow(candidate, name) &&
                            (gameWindow is not { IsEmpty: false } || gameWindow.Matches(candidate.ProcessName, candidate.MainWindowTitle))))
                            matches = true;
                    }
                    catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
                }
            }
            return matches;
        }

        var helper = NikkiLauncher(scriptExecutable, game);
        Process? launched = null;
        try
        {
            if (!Found(name, false) && (helper is not null || !Found(launcher, false)))
            {
                ct.ThrowIfCancellationRequested();
                if (helper is not null) log?.Invoke("通过 MaaNikki 启动模块打开无限暖暖官方启动器。");
                launched = Process.Start(helper ?? new ProcessStartInfo(game.Executable, game.Arguments)
                {
                    WorkingDirectory = Path.GetDirectoryName(game.Executable)!,
                    UseShellExecute = false
                }) ?? throw new InvalidOperationException(Loc.Get("Custom_GameExeRequired"));
                try { gameJob?.AssignProcess(launched); }
                catch (Exception) when (launched.HasExited) { /* Launcher handed off to the game. */ }
                catch
                {
                    // Do not leave an untracked process behind if job assignment fails.
                    try { launched.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
                    throw;
                }
            }

            await WaitAsync(game, name, _ =>
            {
                if (Found(name, true)) return Task.FromResult(true);
                if (launched is { HasExited: true, ExitCode: not 0 } && !Found(name, false) &&
                    (helper is not null || gameJob?.ActiveProcessCount == 0))
                    throw new InvalidOperationException($"游戏启动程序已退出（退出码 {launched.ExitCode}），未找到 {name} 窗口。");
                return Task.FromResult(false);
            }, ct, log).ConfigureAwait(false);
        }
        finally
        {
            if (helper is not null && launched is { HasExited: false })
            {
                try { launched.Kill(); } catch (InvalidOperationException) { }
            }
            launched?.Dispose();
        }
    }

    public static async Task StartAndroidAsync(CustomGameLaunch game, EmulatorInstanceInfo instance,
        IEmulatorCliRunner cli, CancellationToken ct, Action<string>? log = null)
    {
        ct.ThrowIfCancellationRequested();
        if (Validate(game, false, true) is { } error) throw new InvalidOperationException(error);
        var adb = EmulatorManagerService.ResolveAdbPath(instance);
        var serial = instance.AdbAddress;
        if (adb is null || string.IsNullOrWhiteSpace(serial))
            throw new InvalidOperationException(Loc.Get("Custom_AdbMissing"));

        async Task<string> Run(params string[] args)
        {
            var result = await cli.RunAsync(adb, args, Path.GetDirectoryName(adb)!, TimeSpan.FromSeconds(30), ct)
                .ConfigureAwait(false);
            if (result.ExitCode != 0 || result.StdOut.Contains("Error:", StringComparison.OrdinalIgnoreCase) ||
                result.StdErr.Contains("Error:", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"{result.StdErr} {result.StdOut}".Trim());
            return result.StdOut;
        }

        if (serial.Contains(':')) await Run("connect", serial).ConfigureAwait(false);
        await Run("-s", serial, "wait-for-device").ConfigureAwait(false);
        // ADB can be online before Android's package manager is ready.
        for (var i = 0; i < 30; i++)
        {
            if ((await Run("-s", serial, "shell", "getprop", "sys.boot_completed").ConfigureAwait(false)).Trim() == "1")
                break;
            if (i == 29) throw new TimeoutException(Loc.Get("Custom_AndroidTimeout"));
            await Task.Delay(1000, ct).ConfigureAwait(false);
        }
        var focus = new Regex(@"mCurrentFocus=Window\{[^}\r\n]*\s" + Regex.Escape(game.AndroidPackage) + "/");
        async Task<bool> IsFocused(CancellationToken token)
        {
            var result = await cli.RunAsync(adb, ["-s", serial, "shell", "dumpsys", "window"],
                Path.GetDirectoryName(adb)!, TimeSpan.FromSeconds(10), token).ConfigureAwait(false);
            if (result.ExitCode != 0) throw new InvalidOperationException(result.StdErr);
            return focus.IsMatch(result.StdOut);
        }
        string[]? start = null;
        if (!await IsFocused(ct).ConfigureAwait(false))
        {
            // MuMu can resolve a launcher activity even when am start -p fails.
            var resolved = await Run("-s", serial, "shell", "cmd", "package", "resolve-activity", "--brief",
                "-a", "android.intent.action.MAIN", "-c", "android.intent.category.LAUNCHER", "-p", game.AndroidPackage)
                .ConfigureAwait(false);
            var component = resolved.Split(['\r', '\n'], StringSplitOptions.TrimEntries)
                .FirstOrDefault(line => Regex.IsMatch(line, @"\A" + Regex.Escape(game.AndroidPackage) + @"/[A-Za-z0-9_.]+\z"));
            start = component is not null
                ? ["-s", serial, "shell", "am", "start", "-n", component]
                : ["-s", serial, "shell", "am", "start", "-a", "android.intent.action.MAIN",
                    "-c", "android.intent.category.LAUNCHER", "-p", game.AndroidPackage];
            await Run(start).ConfigureAwait(false);
        }

        // A cold MuMu instance can acknowledge am start before it can open an activity.
        // Never retry a running game or restart one that disappeared during the delay.
        var timer = Stopwatch.StartNew();
        async Task<bool> Ready(CancellationToken token)
        {
            if (await IsFocused(token).ConfigureAwait(false))
            {
                start = null;
                return true;
            }
            if (start is not null && timer.Elapsed >= TimeSpan.FromSeconds(8))
            {
                var check = await cli.RunAsync(adb, ["-s", serial, "shell", "pidof", game.AndroidPackage],
                    Path.GetDirectoryName(adb)!, TimeSpan.FromSeconds(5), token).ConfigureAwait(false);
                if (check.ExitCode == 1 && string.IsNullOrWhiteSpace(check.StdOut) && string.IsNullOrWhiteSpace(check.StdErr))
                {
                    log?.Invoke($"未检测到游戏进程，重试一次 {game.AndroidPackage}。");
                    await Run(start).ConfigureAwait(false);
                }
                start = null;
            }
            return false;
        }
        await WaitAsync(game, game.AndroidPackage, Ready, ct, log).ConfigureAwait(false);
    }

    private static async Task WaitAsync(CustomGameLaunch game, string target, Func<CancellationToken, Task<bool>> ready,
        CancellationToken ct, Action<string>? log)
    {
        log?.Invoke($"等待游戏窗口 {target}…");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(120));
        try
        {
            while (!await ready(timeout.Token).ConfigureAwait(false))
                await Task.Delay(750, timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException($"{Loc.Get("Startup_Timeout")} {target}");
        }
        ct.ThrowIfCancellationRequested();
        var delay = Math.Clamp(game.DelaySeconds, 0, 300);
        log?.Invoke($"已检测到游戏窗口 {target}，延迟 {delay} 秒后启动脚本。");
        if (delay == 0) return;
        // A long configured delay must not stall the queue after a game crash.
        var remaining = TimeSpan.FromSeconds(delay);
        var timer = Stopwatch.StartNew();
        do
        {
            await Task.Delay(remaining.TotalSeconds > 3 ? TimeSpan.FromSeconds(3) : remaining, ct).ConfigureAwait(false);
            if (!await ready(ct).ConfigureAwait(false))
                throw new InvalidOperationException($"{Loc.Get("Startup_Lost")} {target}");
            remaining = TimeSpan.FromSeconds(delay) - timer.Elapsed;
        } while (remaining > TimeSpan.Zero);
    }
}
