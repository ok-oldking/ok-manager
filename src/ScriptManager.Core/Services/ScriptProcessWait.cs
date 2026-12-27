using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace ScriptManager.Core.Services;

/// <summary>Shared by the main desktop and the child-session agent.</summary>
public static class ScriptProcessWait
{
    // A replacement script can run elevated. Process.Handle requests full access,
    // although reading and retaining its exit status only needs limited query rights.
    private const uint QueryLimitedInformation = 0x1000;

    [DllImport("kernel32.dll")]
    private static extern SafeProcessHandle OpenProcess(uint access, bool inheritHandle, int processId);

    [DllImport("kernel32.dll")]
    private static extern bool GetExitCodeProcess(SafeProcessHandle process, out int exitCode);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern bool QueryFullProcessImageNameW(SafeProcessHandle handle, uint flags, [Out] char[] path, ref uint size);

    // Game clients can stop allowing module enumeration once their window opens.
    public static string? QueryImagePath(int processId)
    {
        using var handle = OpenProcess(QueryLimitedInformation, false, processId);
        if (handle.IsInvalid) return null;
        var path = new char[1024];
        var size = (uint)path.Length;
        return QueryFullProcessImageNameW(handle, 0, path, ref size) ? new string(path, 0, (int)size) : null;
    }

    public static async Task<string?> WaitAsync(Process root, IProcessJob? job, GameProcessTracker tracker,
        bool manageQueueGame, Action<string> log, CancellationToken cancellationToken,
        int? m9aProcessId = null, TimeSpan? gameExitGrace = null)
    {
        using var watch = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var grace = gameExitGrace ?? TimeSpan.FromSeconds(15);
        var seen = false;
        long? missingSince = null;
        // Some launchers hand off to a second instance of the same executable.
        // Once that instance exits, orphaned WebView and Python helpers are not the script.
        var scriptPath = root.StartInfo.FileName;
        var trackReplacement = Path.IsPathFullyQualified(scriptPath) &&
            Path.GetFileNameWithoutExtension(scriptPath).ToLowerInvariant() is not
                ("cmd" or "python" or "pythonw" or "powershell" or "pwsh" or "dotnet");
        SafeProcessHandle? replacement = null;
        int? replacementId = null;
        string? ReplacementError()
        {
            if (replacementId is null) return null;
            if (replacement is not { IsInvalid: false } || !GetExitCodeProcess(replacement, out var code))
                return $"无法确认脚本进程（PID {replacementId}）的退出状态。";
            return code == 0 ? null : $"脚本进程异常退出，退出码 {code}。";
        }
        var replacementExited = false;
        long? scriptMissingSince = null;
        void Sample(bool running, IReadOnlyList<JobProcessInfo> processes)
        {
            if (trackReplacement && root.HasExited && running)
            {
                if (processes.FirstOrDefault(p => p.Id != root.Id && string.Equals(p.ExecutablePath, scriptPath, StringComparison.OrdinalIgnoreCase)) is { } child)
                {
                    if (replacementId != child.Id || replacement is not { IsInvalid: false })
                    {
                        replacement?.Dispose();
                        replacementId = child.Id;
                        replacement = OpenProcess(QueryLimitedInformation, false, child.Id);
                    }
                    scriptMissingSince = null;
                }
                else if (replacementId is not null)
                {
                    scriptMissingSince ??= Stopwatch.GetTimestamp();
                    if (Stopwatch.GetElapsedTime(scriptMissingSince.Value) >= grace)
                    {
                        replacementExited = true;
                        wait.Cancel();
                    }
                }
            }

            if (running)
            {
                seen = true;
                missingSince = null;
            }
            else if (seen)
            {
                missingSince ??= Stopwatch.GetTimestamp();
                if (Stopwatch.GetElapsedTime(missingSince.Value) >= grace)
                    wait.Cancel();
            }
        }

        var watcher = tracker.Watch(job, watch.Token, manageQueueGame ? Sample : null);
        try
        {
            await root.WaitForProcessExitOnlyAsync(wait.Token).ConfigureAwait(false);
            if (job is null || job.ActiveProcessCount == 0) return null;

            // A failed launcher must not leave its helpers blocking the next task.
            if (manageQueueGame && root.ExitCode != 0)
            {
                await CloseRemainingAsync(job, job.GetProcesses(), log).ConfigureAwait(false);
                return null;
            }

            var remaining = await job.WaitForScriptProcessesExitAsync(tracker,
                waiting => log($"仍在等待脚本进程退出：{ProcessJobExtensions.DescribeProcesses(waiting)}"),
                wait.Token, m9aProcessId, ignoreQueueHelpers: manageQueueGame).ConfigureAwait(false);
            if (remaining.Count > 0)
            {
                if (manageQueueGame)
                    await CloseRemainingAsync(job, remaining, log).ConfigureAwait(false);
                else
                {
                    job.KeepProcessesOnClose();
                    log($"脚本进程已全部退出，以下游戏或后台服务进程保持运行：{ProcessJobExtensions.DescribeProcesses(remaining)}。");
                }
            }
            return ReplacementError();
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && wait.IsCancellationRequested)
        {
            if (job is not null)
                await CloseRemainingAsync(job, job.GetProcesses(), log).ConfigureAwait(false);
            else if (!root.HasExited)
            {
                root.Kill(entireProcessTree: true);
                await root.WaitForProcessExitOnlyAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            }
            cancellationToken.ThrowIfCancellationRequested();
            if (replacementExited) return ReplacementError(); // Replacement exited, only helpers remained.
            return $"游戏退出后脚本仍未结束（已等待 {grace.TotalSeconds:g} 秒），已停止本项并继续队列。";
        }
        finally
        {
            watch.Cancel();
            await watcher.ConfigureAwait(false);
            replacement?.Dispose();
        }
    }

    private static async Task CloseRemainingAsync(IProcessJob job, IReadOnlyList<JobProcessInfo> remaining, Action<string> log)
    {
        // Only close processes owned by this run. External game paths help identify
        // launchers, but a name match alone never grants ownership of a process.
        var targets = remaining.Where(p => !BackgroundServiceProcesses.IsBackgroundService(p.ExecutablePath)).ToList();
        if (targets.Count < remaining.Count)
            job.KeepProcessesOnClose();
        if (targets.Count == 0) return;

        log($"正在清理本项残留进程：{ProcessJobExtensions.DescribeProcesses(targets)}");
        if (targets.Count == remaining.Count)
            job.Terminate();
        else
        {
            foreach (var target in targets)
            {
                try
                {
                    using var process = Process.GetProcessById(target.Id);
                    _ = process.Handle;
                    if (job.GetProcessIds().Contains(target.Id)) process.Kill();
                }
                catch (ArgumentException) { } // Already exited.
                catch (InvalidOperationException) { }
                catch (System.ComponentModel.Win32Exception ex) { log($"无法结束 PID {target.Id}：{ex.Message}"); }
            }
        }

        var timer = Stopwatch.StartNew();
        while (job.GetProcessIds().Any(id => targets.Any(p => p.Id == id)))
        {
            if (timer.Elapsed >= TimeSpan.FromSeconds(5))
                throw new TimeoutException("清理残留进程超时。");
            await Task.Delay(100).ConfigureAwait(false);
        }
    }
}
