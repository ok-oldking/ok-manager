using System.Diagnostics;

namespace ScriptManager.Core.Services;

/// <summary>Wait for the separately launched game tree before releasing the queue slot.</summary>
public sealed class QueueGameScope(IProcessJob job, Action<string> log) : IAsyncDisposable
{
    private int _closed;
    public IProcessJob Job { get; } = job;

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0) return;
        using (Job)
        {
            if (Job.ActiveProcessCount == 0) return;
            var owned = Job.GetProcesses();
            log($"正在清理本项启动的游戏进程（PID {string.Join(", ", owned.Select(p => p.Id))}）。");
            Job.Terminate();
            var timer = Stopwatch.StartNew();
            // Job accounting can reach zero before Windows removes the client
            // from its process list. Wait for the old paths without killing by name.
            while (Job.ActiveProcessCount != 0 || owned.Any(p => p.ExecutablePath is not null &&
                       string.Equals(ScriptProcessWait.QueryImagePath(p.Id), p.ExecutablePath, StringComparison.OrdinalIgnoreCase)))
            {
                if (timer.Elapsed >= TimeSpan.FromSeconds(10))
                    throw new TimeoutException("等待游戏进程退出超时。");
                await Task.Delay(100).ConfigureAwait(false);
            }
            log("本项启动的游戏进程已退出。");
        }
    }
}
