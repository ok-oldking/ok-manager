using ScriptManager.App.ViewModels;
using ScriptManager.Core.Models;
using ScriptManager.Core.Services;

namespace ScriptManager.Tests;

public class TaskRetryTests
{
    private static RunHistoryItem Result(RunHistoryItemStatus status) =>
        new() { ScriptId = "demo", TargetName = "desktop", Status = status, StartedAt = DateTimeOffset.Now,
            EndedAt = DateTimeOffset.Now, ReportPath = Guid.NewGuid().ToString() };

    [Theory]
    [InlineData(3, 4)]
    [InlineData(0, 1)]
    [InlineData(1, 2)]
    public async Task LimitCountsExtraAttempts(int retries, int expected)
    {
        int calls = 0;
        var result = await TaskRetry.RunAsync(retries, () =>
        {
            calls++;
            return Task.FromResult(Result(RunHistoryItemStatus.Failed));
        }, (n, _) => Assert.Equal(calls, n), default, TimeSpan.Zero);
        Assert.Equal(expected, calls);
        Assert.Equal(RunHistoryItemStatus.Failed, result.Status);
        Assert.Equal(retries, result.PreviousAttempts?.Count ?? 0);
    }

    [Fact]
    public async Task OnlyFinalResultCountsForDailyCompletionButEarlierReportsAreVisible()
    {
        int calls = 0;
        var result = await TaskRetry.RunAsync(3, () => Task.FromResult(Result(++calls == 1
            ? RunHistoryItemStatus.Failed : RunHistoryItemStatus.Succeeded)), (_, _) => { }, default, TimeSpan.Zero);
        var entry = new RunHistoryEntry { Items = [result] };
        Assert.Equal(2, calls);
        Assert.Equal(RunHistoryItemStatus.Succeeded, Assert.Single(QueueAttempt.Results(entry.Items)).Status);
        var rows = new RunHistoryEntryViewModel(entry).Items;
        Assert.Equal(2, rows.Count);
        Assert.True(rows[0].IsFailed);
        Assert.True(rows[1].IsSucceeded);
        Assert.NotEqual(rows[0].ReportPath, rows[1].ReportPath);
    }

    [Fact]
    public async Task MissingSummaryDoesNotReplayPossiblyCompletedWork()
    {
        var item = Result(RunHistoryItemStatus.Failed);
        item.SuppressRetry = true;
        var result = await TaskRetry.RunAsync(3, () => Task.FromResult(item),
            (_, _) => Assert.Fail("Unconfirmed result retried"), default, TimeSpan.Zero);
        Assert.Same(item, result);
        Assert.Null(result.PreviousAttempts);
    }

    [Fact]
    public async Task StopDuringBackoffDoesNotStartAnotherTarget()
    {
        using var stop = new CancellationTokenSource();
        int calls = 0;
        var result = await TaskRetry.RunAsync(3, () =>
        {
            calls++;
            return Task.FromResult(Result(RunHistoryItemStatus.Failed));
        }, (_, _) => stop.Cancel(), stop.Token);
        Assert.Equal(1, calls);
        Assert.Equal(RunHistoryItemStatus.Cancelled, result.Status);
        Assert.Single(result.PreviousAttempts!);
        var cancelled = await TaskRetry.RunAsync(3, () => Task.FromResult(Result(RunHistoryItemStatus.Cancelled)),
            (_, _) => Assert.Fail("User stop retried"), default);
        Assert.Null(cancelled.PreviousAttempts);
    }

    [Fact]
    public async Task RetryCountAndAllAttemptReportsSurviveRestart()
    {
        var paths = new AppPaths(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")));
        try
        {
            var store = new StateStoreService(paths);
            await store.SaveAsync(new AppState { TaskRetryCount = 0 });
            Assert.Equal(0, store.Load().TaskRetryCount);
            var history = new RunHistoryStoreService(paths);
            var failed = Result(RunHistoryItemStatus.Failed);
            var succeeded = Result(RunHistoryItemStatus.Succeeded);
            succeeded.PreviousAttempts = [failed];
            await history.AddAsync(new RunHistoryEntry
            {
                IsQueueRun = true, StartedAt = failed.StartedAt, EndedAt = succeeded.EndedAt, Items = [succeeded]
            });
            var reloaded = Assert.Single(history.Load());
            Assert.Single(reloaded.Items);
            Assert.Equal(new[] { failed.ReportPath, succeeded.ReportPath }, reloaded.ReportItems().Select(i => i.ReportPath));
        }
        finally { Directory.Delete(paths.BaseDirectory, true); }
    }

    [Fact]
    public void RetryCountDefaultsToThreeAndSurvivesStateCopy()
    {
        var loaded = System.Text.Json.JsonSerializer.Deserialize<AppState>("{}")!;
        Assert.Equal(3, loaded.TaskRetryCount);
        loaded.TaskRetryCount = 77;
        Assert.Equal(10, loaded.TaskRetryCount);
        var current = new AppState();
        current.CopyFrom(new AppState { TaskRetryCount = -2 });
        Assert.Equal(0, current.TaskRetryCount);
    }
}
