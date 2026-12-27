using ScriptManager.Core.Models;

namespace ScriptManager.Core.Services;

public static class TaskRetry
{
    public static async Task<RunHistoryItem> RunAsync(int retries, Func<Task<RunHistoryItem>> execute,
        Action<int, string?> onRetry, CancellationToken ct, TimeSpan? delay = null)
    {
        List<RunHistoryItem>? previous = null;
        for (var n = 0; ; n++)
        {
            var result = await execute();
            if (result.Status != RunHistoryItemStatus.Failed || result.SuppressRetry || n >= retries || ct.IsCancellationRequested)
            {
                result.PreviousAttempts = previous;
                return result;
            }

            (previous ??= []).Add(result);
            onRetry(n + 1, result.ErrorMessage);
            try
            {
                await Task.Delay(delay ?? TimeSpan.FromSeconds(5), ct);
                ct.ThrowIfCancellationRequested();
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return new RunHistoryItem
                {
                    ScriptId = result.ScriptId, ScriptName = result.ScriptName, TargetName = result.TargetName,
                    TaskName = result.TaskName, March7thAccountKey = result.March7thAccountKey,
                    StartedAt = result.EndedAt, EndedAt = DateTimeOffset.Now,
                    Status = RunHistoryItemStatus.Cancelled, ExitCode = -1, PreviousAttempts = previous
                };
            }
        }
    }
}
