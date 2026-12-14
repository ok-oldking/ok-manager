using System.Diagnostics;
using System.Text.RegularExpressions;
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

    public static async Task StartDesktopAsync(CustomGameLaunch game, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (Validate(game, true, false) is { } error) throw new InvalidOperationException(error);
        // Check in the runner's session, including when the runner is the child agent.
        using var self = Process.GetCurrentProcess();
        var running = false;
        foreach (var candidate in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(game.Executable)))
        {
            using (candidate)
            {
                try
                {
                    if (candidate.SessionId == self.SessionId &&
                        string.Equals(candidate.MainModule?.FileName, game.Executable, StringComparison.OrdinalIgnoreCase))
                        running = true;
                }
                catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
            }
        }
        if (running) return;

        ct.ThrowIfCancellationRequested();
        using var process = Process.Start(new ProcessStartInfo(game.Executable, game.Arguments)
        {
            WorkingDirectory = Path.GetDirectoryName(game.Executable)!,
            UseShellExecute = false
        }) ?? throw new InvalidOperationException(Loc.Get("Custom_GameExeRequired"));
        await WaitAsync(game, ct).ConfigureAwait(false);
    }

    public static async Task StartAndroidAsync(CustomGameLaunch game, EmulatorInstanceInfo instance,
        IEmulatorCliRunner cli, CancellationToken ct)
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
        await Run("-s", serial, "shell", "am", "start", "-a", "android.intent.action.MAIN",
            "-c", "android.intent.category.LAUNCHER", "-p", game.AndroidPackage).ConfigureAwait(false);
        await WaitAsync(game, ct).ConfigureAwait(false);
    }

    private static Task WaitAsync(CustomGameLaunch game, CancellationToken ct) =>
        Task.Delay(TimeSpan.FromSeconds(Math.Clamp(game.DelaySeconds, 0, 300)), ct);
}
