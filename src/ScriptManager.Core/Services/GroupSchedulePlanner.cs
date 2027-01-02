using ScriptManager.Core.Models;

namespace ScriptManager.Core.Services;

/// <summary>
/// Plans started together share a queue and cancellation token. <paramref name="Slot"/> is the latest of
/// their times. Plans that catch up a missed time can each have an earlier one, see <see cref="SlotOf"/>.
/// </summary>
public sealed record ScheduledBatch(DateTime Slot, IReadOnlyList<ScheduleGroup> Groups)
{
    /// <summary>The planned time of each plan, where it can differ from <see cref="Slot"/>.</summary>
    public IReadOnlyDictionary<ScheduleGroup, DateTime>? Slots { get; init; }

    /// <summary>True when at least one plan starts later than its planned minute.</summary>
    public bool IsCatchUp { get; init; }

    /// <summary>Start the queue with its current projects, order and tasks. There are no flows to build.</summary>
    public bool UsesQueue => Groups.Any(plan => plan.UsesQueue);

    public DateTime SlotOf(ScheduleGroup plan) =>
        Slots is not null && Slots.TryGetValue(plan, out var slot) ? slot : Slot;

    /// <summary>Plan names with their planned times, for the log and the queue bar.</summary>
    public string Label => string.Join(" / ", Groups.GroupBy(SlotOf).OrderBy(g => g.Key)
        .Select(g => $"{string.Join(" · ", g.Select(p => p.Name).Distinct())} · {g.Key:MM-dd HH:mm}"));

    /// <summary>
    /// What counts as already done. A run caught up after the daily reset belongs to the day it runs on,
    /// and also skips what succeeded on the day it was planned for, as it would have done on time.
    /// </summary>
    public Func<string, DateTime, bool> DoneBy(Func<DateOnly, IReadOnlySet<string>> successful, DateTimeOffset now, AppState state)
    {
        // Cache by logical date, resolving both timestamps with the project's own reset.
        var done = new Dictionary<DateOnly, IReadOnlySet<string>>();
        bool Completed(string id, DateTimeOffset time)
        {
            var day = DailyResetSchedule.GetProjectDate(state, id, time);
            if (!done.TryGetValue(day, out var ids)) done[day] = ids = successful(day);
            return ids.Contains(id);
        }
        return (id, slot) => Completed(id, now) || Completed(id, new DateTimeOffset(slot));
    }

    public IReadOnlyList<PlanFlow> BuildFlows(Func<string, bool> completedToday, Func<string, bool> available) =>
        BuildFlows((id, _) => completedToday(id), available);

    /// <param name="completed">Whether a project already succeeded, given the planned time of its plan.</param>
    public IReadOnlyList<PlanFlow> BuildFlows(Func<string, DateTime, bool> completed, Func<string, bool> available)
    {
        var flows = new List<PlanFlow>();
        // Identical tasks merge only when they were planned for the same minute.
        var claimed = new HashSet<(DateTime Slot, PlannedProject Task)>();
        // For identical timeline tasks, an unconditional run must win over a conditional one.
        foreach (var plan in Groups.OrderBy(g => g.SkipCompleted))
        {
            var slot = SlotOf(plan);
            var rows = new List<IReadOnlyList<PlannedProject>>();
            IEnumerable<PlanTasks> steps = plan.Mode switch
            {
                PlanMode.Sequence => plan.Steps,
                PlanMode.Timeline => plan.ActiveTimes().Where(t => t.ActiveTimeOfDay == slot.TimeOfDay && t.Days.Contains(slot.DayOfWeek)
                    && t.LastFiredSlot != ScheduledRunPlanner.FormatSlot(slot))
                    .Select(t => t.Tasks),
                _ => plan.ProjectIds.Select(id => new PlanTasks { Projects = { [id] = null } })
            };
            var simultaneous = new List<PlannedProject>();
            foreach (var step in steps)
            {
                var row = new List<PlannedProject>();
                foreach (var (id, option) in step.Projects)
                {
                    if (!available(id) || (plan.SkipCompleted && completed(id, slot))) continue;
                    var task = new PlannedProject(id, option, step.Targets.GetValueOrDefault(id));
                    if (plan.Mode == PlanMode.Timeline)
                    {
                        if (claimed.Add((slot, task))) simultaneous.Add(task);
                    }
                    else row.Add(task);
                }
                if (row.Count > 0) rows.Add(row);
            }
            if (simultaneous.Count > 0) rows.Add(simultaneous);
            if (rows.Count > 0) flows.Add(new(plan.Name, rows, plan.SkipCompleted));
        }
        return flows;
    }

    public HashSet<string> SelectProjects(Func<string, bool> completedToday) =>
        BuildFlows(completedToday, _ => true).SelectMany(flow => flow.Projects)
            .Select(p => p.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);

    public void MarkFired()
    {
        foreach (var plan in Groups)
        {
            var slot = SlotOf(plan);
            foreach (var time in plan.ActiveTimes().Where(t => t.ActiveTimeOfDay == slot.TimeOfDay))
                time.LastFiredSlot = ScheduledRunPlanner.FormatSlot(slot);
        }
    }
}

public static class GroupSchedulePlanner
{
    /// <summary>On the first start with catching up, settle all earlier times. True when state changed.</summary>
    public static bool InitializeCatchUp(SchedulingSettings settings, DateTime now)
    {
        if (ScheduledRunPlanner.TryParseSlot(settings.CatchUpSince) is not null) return false;
        settings.CatchUpSince = ScheduledRunPlanner.FormatSlot(now);
        return true;
    }

    /// <summary>
    /// The plans due in the current minute, together with those whose latest time was missed (after launch
    /// or resume) by no more than <see cref="SchedulingSettings.CatchUpLimit"/>.
    /// </summary>
    public static ScheduledBatch? FindDue(SchedulingSettings settings, DateTime now)
    {
        // Ticks may arrive seconds late, so everything compares whole minutes.
        var minute = new DateTime(now.Year, now.Month, now.Day, now.Hour, now.Minute, 0, now.Kind);
        var due = new Dictionary<ScheduleGroup, DateTime>();
        foreach (var plan in settings.ActivePlans())
        {
            var isDueNow = plan.ActiveTimes().Any(t =>
                t.ActiveTimeOfDay == minute.TimeOfDay && t.Days.Contains(minute.DayOfWeek) &&
                t.LastFiredSlot != ScheduledRunPlanner.FormatSlot(minute)) &&
                !(plan.UsesQueue && Marks(settings, plan).Contains(ScheduledRunPlanner.FormatSlot(minute)));
            if (isDueNow) due[plan] = minute;
            else if (FindMissed(settings, plan, minute) is { } missed) due[plan] = missed;
        }
        return due.Count == 0 ? null : new ScheduledBatch(due.Values.Max(), due.Keys.ToList())
        {
            Slots = due,
            IsCatchUp = due.Values.Any(slot => slot < minute)
        };
    }

    /// <summary>
    /// The latest missed time of a plan. Times up to its last start or edit are settled: a later start
    /// replaces all earlier missed ones, and a time set to a past minute was never due.
    /// </summary>
    private static DateTime? FindMissed(SchedulingSettings settings, ScheduleGroup plan, DateTime minute)
    {
        if (!settings.CatchUpMissed || ScheduledRunPlanner.TryParseSlot(settings.CatchUpSince) is not { } settled)
            return null;
        foreach (var mark in Marks(settings, plan))
        {
            // Ignore a mark from the future, left behind by a clock that was set wrong.
            if (ScheduledRunPlanner.TryParseSlot(mark) is { } fired && fired > settled && fired <= minute)
                settled = fired;
        }

        var earliest = minute - settings.CatchUpLimit;
        var from = settled >= earliest ? settled : earliest.AddTicks(-1);
        return plan.ActiveTimes().SelectMany(t => ScheduledRunPlanner.Occurrences(t, from, minute))
            .Select(slot => (DateTime?)slot).Max();
    }

    /// <summary>
    /// When a plan last started. For the queue the saved plans count too: an older build, which knows no
    /// simple mode, may have run them in the meantime.
    /// </summary>
    private static IEnumerable<string?> Marks(SchedulingSettings settings, ScheduleGroup plan) =>
        (plan.UsesQueue ? plan.Times.Concat(settings.Groups.SelectMany(g => g.Times)) : plan.Times).Select(t => t.LastFiredSlot);

    public static bool IsFinalSlot(SchedulingSettings settings, DateTime slot) =>
        !settings.ActiveTimes().Any(t => ScheduledRunPlanner.Occurrences(t, slot, slot.Date.AddDays(1).AddTicks(-1)).Any());

    public static bool AllowPower(AppState state, DateTime? slot, DateTime now)
    {
        if (state.QueueStartMode != QueueAutoRunMode.Scheduled) return slot is null;
        var settings = state.Scheduling;
        var times = settings.ActiveTimes().ToList();
        if (slot is not { } fired)
            return !times.Any(t => t.Days.Contains(now.DayOfWeek) && t.TryGetTimeOfDay() is not null);
        // The triggering time may have been disabled or moved while a project was running.
        return fired.Date == now.Date && times.Any(t => t.Days.Contains(fired.DayOfWeek) &&
            t.ActiveTimeOfDay == fired.TimeOfDay) && IsFinalSlot(settings, fired);
    }

    public static HashSet<string> SuccessfulProjects(IEnumerable<RunHistoryEntry> history, DateOnly day, AppState state) =>
        SuccessfulProjects(history, state, (id, time) => DailyResetSchedule.GetProjectDate(state, id, time) == day);

    public static HashSet<string> SuccessfulProjects(IEnumerable<RunHistoryEntry> history, DateTimeOffset now, AppState state) =>
        SuccessfulProjects(history, state, (id, time) => DailyResetSchedule.SameProjectDay(state, id, time, now));

    private static HashSet<string> SuccessfulProjects(IEnumerable<RunHistoryEntry> history, AppState state,
        Func<string, DateTimeOffset, bool> inDay)
    {
        var completed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in history.Where(e => e.IsQueueRun))
        foreach (var result in QueueAttempt.Results(entry.Items))
        {
            var start = result.StartedAt == default ? entry.StartedAt : result.StartedAt;
            if (result.Status == RunHistoryItemStatus.Succeeded &&
                inDay(result.ScriptId, start))
                completed.Add(result.ScriptId);
        }
        if (state.ClearedProgressAt is { } cleared)
            completed.UnionWith(state.ClearedSuccessfulProjects.Where(id => inDay(id, cleared)));
        return completed;
    }
}
