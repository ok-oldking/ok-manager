using System.Text.RegularExpressions;
using ScriptManager.Core.Models;

namespace ScriptManager.Core.Services;

// Only recognize complete task protocols. A generic error, reward or "done" may be a single step.
internal enum TaskSignal { None, Starting, Started, Success, Failure }

internal sealed partial class TaskLogOutcome
{
    private readonly string _id;
    private bool _dailyCompleted;

    private TaskLogOutcome(string id) => _id = id;

    public static bool Supports(ScriptManifest manifest) =>
        (manifest.IsOkScript && manifest.Id is "okww" or "ok-ap" or "ok-nte") ||
        string.Equals(Path.GetFileName(manifest.Executable), "MaaNikki.exe", StringComparison.OrdinalIgnoreCase);

    public static TaskLogOutcome? Create(ScriptManifest manifest)
    {
        if (!manifest.IsQueueRun ||
            (!string.IsNullOrWhiteSpace(manifest.CompletionLogPattern) &&
             manifest.CompletionLogPattern != "TaskExecutor:Successfully Executed Task, Exiting Game and App!")) return null;
        if (!Supports(manifest)) return null;
        return new(manifest.IsOkScript ? manifest.Id : "MaaNikki");
    }

    [GeneratedRegex(@"^(?:成功\s*\d+\s*项\s*\|\s*失败\s*(?<failed>\d+)\s*项\s*\|\s*跳过\s*\d+\s*项|Succeeded:\s*\d+\s*\|\s*Failed:\s*(?<failed>\d+)\s*\|\s*Skipped:\s*\d+)")]
    private static partial Regex NteTotals();

    [GeneratedRegex(@"(?:失败|未完成|中止)\s*[:：]?\s*[1-9]\d*\s*项")]
    private static partial Regex FailedCount();

    [GeneratedRegex(@"^本轮队列结束[：:]\s*完成\s*[1-9]\d*\s*项")]
    private static partial Regex NikkiSummary();

    public TaskSignal Observe(string message)
    {
        var line = message.Trim();
        if (_id == "MaaNikki")
        {
            if (line.StartsWith("[20", StringComparison.Ordinal) && line.IndexOf(']') is > 0 and < 32)
                line = line[(line.IndexOf(']') + 1)..].TrimStart();
            if (line.StartsWith("正在执行预任务", StringComparison.Ordinal) ||
                line.StartsWith("正在连接窗口", StringComparison.Ordinal) ||
                line.StartsWith("正在加载资源", StringComparison.Ordinal)) return TaskSignal.Starting;
            if (line.StartsWith("本轮队列结束", StringComparison.Ordinal))
                return NikkiSummary().IsMatch(line) && !FailedCount().IsMatch(line)
                    ? TaskSignal.Success : TaskSignal.Failure;
            if (line.StartsWith("预任务执行失败", StringComparison.Ordinal) ||
                line.StartsWith("本轮队列中止", StringComparison.Ordinal) ||
                line.StartsWith("本轮队列失败", StringComparison.Ordinal)) return TaskSignal.Failure;
            return line.StartsWith("资源加载成功", StringComparison.Ordinal) ||
                   line.StartsWith("已完成：", StringComparison.Ordinal) ||
                   line.StartsWith("已跳过：", StringComparison.Ordinal) ? TaskSignal.Started : TaskSignal.None;
        }

        if (line.Contains("TaskExecutor:Successfully Executed Task, Exiting Game and App!", StringComparison.Ordinal))
            return TaskSignal.Success;
        if (_id == "ok-nte" && line.Contains("TaskExecutor:日常任务 exception stopped", StringComparison.Ordinal))
            return TaskSignal.Failure;
        if (line.Contains("TaskExecutor:start execute", StringComparison.Ordinal) ||
            line.Contains("start_controller:do_start", StringComparison.Ordinal) ||
            line.Contains("TaskExecutor:queued onetime_task ", StringComparison.Ordinal)) return TaskSignal.Starting;
        if (_id == "ok-nte" && NteTotals().Match(line) is { Success: true } totals)
            return totals.Groups["failed"].Value == "0" ? TaskSignal.Success : TaskSignal.Failure;
        if (_id == "ok-ap")
        {
            if (line.Contains("DailyTask:以下任务未完成或失败", StringComparison.Ordinal)) return TaskSignal.Failure;
            if (line.EndsWith("DailyTask:日常完成!", StringComparison.Ordinal)) _dailyCompleted = true;
            if (_dailyCompleted && line.Contains("DailyTask:日常执行情况汇总已创建", StringComparison.Ordinal))
                return TaskSignal.Success;
        }
        return line.Contains("TaskExecutor:get queued onetime_task ", StringComparison.Ordinal) &&
               !line.EndsWith(" Start Game", StringComparison.Ordinal) ? TaskSignal.Started : TaskSignal.None;
    }
}
