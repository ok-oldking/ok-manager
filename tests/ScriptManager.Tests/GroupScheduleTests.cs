using ScriptManager.App.ViewModels;
using ScriptManager.Core.Models;
using ScriptManager.Core.Services;

namespace ScriptManager.Tests;

public class GroupScheduleTests
{
    private static readonly DateTime Day = new(2026, 12, 15);
    private static ScheduledRunTime At(int hour, bool enabled = true) => new()
    {
        Time = $"{hour:D2}:00", Enabled = enabled, LastFiredSlot = ScheduledRunPlanner.FormatSlot(Day)
    };

    private static SchedulingSettings Example() => new()
    {
        Groups =
        [
            new() { Name = "Daily", ProjectIds = ["A"], Times = [At(8)] },
            new() { Name = "Event", ProjectIds = ["B"], SkipCompleted = false, Times = [At(12), At(18), At(23)] }
        ]
    };

    [Fact]
    public void GroupsFireIndependentlyAndSurviveReload()
    {
        var settings = Example();
        foreach (var hour in new[] { 8, 12, 18, 23 })
        {
            var now = Day.AddHours(hour);
            var batch = GroupSchedulePlanner.FindDue(settings, now, Day)!;
            Assert.Equal(now, batch.Slot);
            Assert.Equal(hour == 8 ? "A" : "B", Assert.Single(batch.SelectProjects(_ => hour != 8)));
            batch.MarkFired();
            settings = settings.Clone();
            Assert.Null(GroupSchedulePlanner.FindDue(settings, now, now));
        }
    }

    [Fact]
    public void BusyQueueWaitsForEachSlotAndOfflineCatchUpUsesLatestPerGroup()
    {
        var settings = Example();
        var now = Day.AddHours(20);
        foreach (var hour in new[] { 8, 12, 18 })
        {
            var pending = GroupSchedulePlanner.FindDue(settings, now, Day)!;
            Assert.Equal(hour, pending.Slot.Hour);
            pending.MarkFired();
        }
        settings = Example();
        foreach (var hour in new[] { 8, 18 })
        {
            var missed = GroupSchedulePlanner.FindDue(settings, now, now)!;
            Assert.Equal(hour, missed.Slot.Hour);
            missed.MarkFired();
        }
        Assert.Null(GroupSchedulePlanner.FindDue(settings, now, now));
    }

    [Fact]
    public void SimultaneousGroupsCombineOnceAndRepeatOverridesDailySkip()
    {
        var settings = Example();
        settings.Groups[0].ProjectIds.Add("B");
        settings.Groups[0].Times = [At(12), At(12)];
        var batch = GroupSchedulePlanner.FindDue(settings, Day.AddHours(12), Day)!;
        Assert.Equal(2, batch.Groups.Count);
        Assert.Equal(2, batch.SelectProjects(_ => false).Count);
        Assert.Equal("B", Assert.Single(batch.SelectProjects(_ => true)));
        batch.MarkFired();
        Assert.Null(GroupSchedulePlanner.FindDue(settings, Day.AddHours(12), Day));
    }

    [Fact]
    public void PowerOnlyAfterFinalEnabledSlotAndWakeTriggersIgnoreEmptyGroups()
    {
        var settings = Example();
        settings.Groups[1].Times.Last().Enabled = false;
        settings.Groups.Add(new() { Times = [At(22)] });
        settings.Groups[0].Times.Add(At(12));
        Assert.Equal(3, ScheduledRunPlanner.BuildWakeTriggers(settings.ActiveTimes(), 2).Count);
        Assert.False(GroupSchedulePlanner.AllowPower(settings, null, Day));
        Assert.False(GroupSchedulePlanner.AllowPower(settings, Day.AddHours(8), Day.AddHours(19)));
        Assert.True(GroupSchedulePlanner.AllowPower(settings, Day.AddHours(18), Day.AddHours(19)));
        Assert.False(GroupSchedulePlanner.AllowPower(settings, Day.AddHours(18), Day.AddDays(1)));
        Assert.True(GroupSchedulePlanner.AllowPower(new(), null, Day));
    }

    [Fact]
    public void EveryTargetMustSucceedAndManualLaunchDoesNotCount()
    {
        var time = new DateTimeOffset(Day.AddHours(10));
        RunHistoryItem Result(string id, RunHistoryItemStatus status) => new() { ScriptId = id, StartedAt = time, Status = status };
        var entries = new RunHistoryEntry[]
        {
            new() { IsQueueRun = true, Items = [Result("A", RunHistoryItemStatus.Succeeded),
                Result("B", RunHistoryItemStatus.Succeeded), Result("B", RunHistoryItemStatus.Failed)] },
            new() { IsQueueRun = false, Items = [Result("C", RunHistoryItemStatus.Succeeded)] }
        };
        Assert.Equal("A", Assert.Single(GroupSchedulePlanner.SuccessfulProjects(entries, DateOnly.FromDateTime(Day), 5)));
        Assert.Empty(GroupSchedulePlanner.SuccessfulProjects(entries, DateOnly.FromDateTime(Day.AddDays(1)), 5));
    }

    [Fact]
    public void LegacyMigrationPreservesAllTimesAndMembership()
    {
        var settings = new SchedulingSettings { Times = [new() { Time = "06:00" }, new() { Time = "18:30" }],
            LastFiredSlot = ScheduledRunPlanner.FormatSlot(Day.AddHours(6)) };
        settings.MigrateLegacyTimes(["A"], "daily");
        settings.MigrateLegacyTimes([], "other");
        var group = Assert.Single(settings.Groups);
        Assert.Equal(2, group.Times.Count);
        Assert.Equal("A", Assert.Single(group.ProjectIds));
        Assert.Null(GroupSchedulePlanner.FindDue(settings, Day.AddHours(12), Day));
    }

    [Fact]
    public async Task EditorPersistsIndependentTimesAndMembers()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var paths = new AppPaths(dir.FullName);
            var store = new StateStoreService(paths);
            var state = new AppState();
            var item = new ScriptItemViewModel(new ScriptManifest { Id = "A", Name = "A", Executable = "a.exe" }, null, paths);
            var vm = new SchedulingViewModel(store, state, new PowerCountdownViewModel()) { Projects = () => [item] };
            vm.AddGroupCommand.Execute(null);
            var group = Assert.Single(vm.Groups);
            group.Members.Single().Selected = true;
            group.Name = "Events";
            group.Frequency = 1;
            group.Times[0].Enabled = true;
            group.AddTimeCommand.Execute(null);
            group.Times[1].Time = new TimeSpan(18, 26, 0);
            await vm.SaveNowAsync();
            var saved = Assert.Single(store.Load().Scheduling.Groups);
            Assert.Equal("Events", saved.Name);
            Assert.Equal("A", Assert.Single(saved.ProjectIds));
            Assert.False(saved.SkipCompleted);
            Assert.Equal("18:20", saved.Times[1].Time);
            Assert.True(saved.Times[0].Enabled);
            Assert.False(saved.Times[1].Enabled);
            Assert.Null(GroupSchedulePlanner.FindDue(state.Scheduling, DateTime.Now, DateTime.Now));
            group.RemoveTimeCommand.Execute(group.Times[1]);
            vm.ForgetProject("A");
            await vm.SaveNowAsync();
            Assert.Empty(store.Load().Scheduling.ActiveTimes());
            Assert.Single(state.Scheduling.Groups.Single().Times);
        }
        finally { dir.Delete(true); }
    }
}
