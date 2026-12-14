using ScriptManager.Core.Models;

namespace ScriptManager.Core.Services;

/// <summary>Groups that share a local minute form one batch. Project IDs are deduplicated before execution.</summary>
public sealed record ScheduledBatch(DateTime Slot, IReadOnlyList<ScheduleGroup> Groups)
{
    public string Names => string.Join(" · ", Groups.Select(g => g.Name).Distinct());

    public HashSet<string> SelectProjects(Func<string, bool> completedToday)
    {
        var selected = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var group in Groups)
            foreach (var id in group.ProjectIds)
                if (!group.SkipCompleted || !completedToday(id))
                    selected.Add(id);
        return selected;
    }

    public void MarkFired()
    {
        // Advance all earlier slots in each participating group, including superseded catch-up slots.
        foreach (var time in Groups.SelectMany(g => g.Times))
            if (ScheduledRunPlanner.TryParseSlot(time.LastFiredSlot) is not { } last || last < Slot)
                time.LastFiredSlot = ScheduledRunPlanner.FormatSlot(Slot);
    }
}

public static class GroupSchedulePlanner
{
    public static ScheduledBatch? FindDue(SchedulingSettings settings, DateTime now, DateTime started)
    {
        var due = new List<(DateTime Slot, ScheduleGroup Group)>();
        var from = now - ScheduledRunPlanner.CatchUpWindow;
        foreach (var group in settings.Groups.Where(g => g.ProjectIds.Count > 0))
        {
            // On restart catch up only the most recent missed time per group. While running,
            // keep each elapsed time pending until the current queue has released the runner.
            DateTime? missed = null, pending = null;
            foreach (var time in group.Times)
            {
                var last = ScheduledRunPlanner.TryParseSlot(time.LastFiredSlot);
                foreach (var slot in ScheduledRunPlanner.Occurrences(time, from, now))
                {
                    if (last.HasValue && slot <= last.Value) continue;
                    if (slot <= started)
                    {
                        if (missed is null || slot > missed) missed = slot;
                    }
                    else if (pending is null || slot < pending) pending = slot;
                }
            }
            if ((missed ?? pending) is { } first) due.Add((first, group));
        }
        if (due.Count == 0) return null;
        var earliest = due.Min(d => d.Slot);
        return new ScheduledBatch(earliest, due.Where(d => d.Slot == earliest).Select(d => d.Group).ToList());
    }

    public static bool IsFinalSlot(SchedulingSettings settings, DateTime slot) =>
        !settings.ActiveTimes().Any(t => ScheduledRunPlanner.Occurrences(t, slot, slot.Date.AddDays(1).AddTicks(-1)).Any());

    public static bool AllowPower(SchedulingSettings settings, DateTime? slot, DateTime now)
    {
        var times = settings.ActiveTimes().ToList();
        if (slot is not { } fired)
            return !times.Any(t => t.Days.Contains(now.DayOfWeek) && t.TryGetTimeOfDay() is not null);
        return fired.Date == now.Date && IsFinalSlot(settings, fired);
    }

    public static HashSet<string> SuccessfulProjects(IEnumerable<RunHistoryEntry> history, DateOnly day, int resetHour)
    {
        var completed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in history.Where(e => e.IsQueueRun))
        {
            foreach (var items in entry.Items.GroupBy(i => i.ScriptId, StringComparer.OrdinalIgnoreCase))
            {
                var start = items.First().StartedAt;
                if (DailyResetSchedule.GetLogicalDate(start == default ? entry.StartedAt : start, resetHour) == day &&
                    items.All(i => i.Status == RunHistoryItemStatus.Succeeded))
                    completed.Add(items.Key);
            }
        }
        return completed;
    }
}
