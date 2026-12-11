using System.Diagnostics;

namespace ScriptManager.Core.Services;

/// <summary>
/// MuMu Player (verified on 6.8.8) closes every running emulator instance a few seconds after a new Windows
/// session of the same user logs on: its remote-access backend (MuMuRemoteBackend) restarts on the logon and
/// shuts the players down through MuMu's own gateway. Logging a Child Session on therefore stops MuMu instances
/// on the main desktop. This finds running MuMu instances so the user can be warned before that happens.
/// </summary>
public static class MuMuChildSessionCheck
{
    /// <summary>
    /// Processes of a running MuMu emulator instance (not the multi-instance manager, which survives):
    /// MuMuNxDevice for MuMu 12 v5 and later, MuMuPlayer / MuMuVMMHeadless for older MuMu 12,
    /// NemuPlayer / NemuHeadless for MuMu 6 and MuMu X.
    /// </summary>
    public static readonly IReadOnlyList<string> InstanceProcessNames =
        ["MuMuNxDevice", "MuMuPlayer", "MuMuVMMHeadless", "NemuPlayer", "NemuHeadless"];

    /// <summary>True when a MuMu emulator instance is running. Never throws.</summary>
    public static bool IsMuMuInstanceRunning() => IsMuMuInstanceRunning(CountProcesses);

    /// <param name="countProcesses">Returns how many processes have the given name (without ".exe").</param>
    public static bool IsMuMuInstanceRunning(Func<string, int> countProcesses)
    {
        foreach (var name in InstanceProcessNames)
        {
            try
            {
                if (countProcesses(name) > 0)
                    return true;
            }
            catch
            {
                // A process list that cannot be read counts as "not running": the warning is only advisory.
            }
        }
        return false;
    }

    /// <summary>
    /// Whether to warn before a run or the Connect button may log a Child Session on: only when no Child Session
    /// is logged on yet (reusing one does not log on again) and a MuMu instance is running.
    /// </summary>
    public static bool ShouldWarn(bool childSessionActive, Func<bool> isMuMuRunning)
        => !childSessionActive && isMuMuRunning();

    private static int CountProcesses(string name)
    {
        var processes = Process.GetProcessesByName(name);
        foreach (var process in processes)
            process.Dispose();
        return processes.Length;
    }
}
