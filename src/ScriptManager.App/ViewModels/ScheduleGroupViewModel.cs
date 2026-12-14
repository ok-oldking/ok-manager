using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ScriptManager.Core.Models;
using ScriptManager.Core.Services;

namespace ScriptManager.App.ViewModels;

public sealed partial class ScheduleMemberViewModel(string id, string name, bool selected, Action<string, bool> change) : ViewModelBase
{
    public string Name { get; } = name;
    [ObservableProperty] private bool _selected = selected;
    partial void OnSelectedChanged(bool value) => change(id, value);
}

public sealed partial class ScheduleTimeViewModel : ViewModelBase
{
    internal ScheduledRunTime Model { get; }
    private readonly Action _changed;
    [ObservableProperty] private bool _enabled;
    [ObservableProperty] private TimeSpan? _time;

    public ScheduleTimeViewModel(ScheduledRunTime model, Action changed)
    {
        Model = model;
        _changed = changed;
        _enabled = model.Enabled;
        _time = model.TryGetTimeOfDay();
    }

    partial void OnEnabledChanged(bool value)
    {
        Model.Enabled = value;
        Edited();
    }

    partial void OnTimeChanged(TimeSpan? value)
    {
        if (value is not { } time) return;
        var snapped = SchedulingViewModel.Snap(time);
        if (snapped != time) { Time = snapped; return; }
        Model.Time = ScheduledRunTime.FormatTime(time);
        Edited();
    }

    private void Edited()
    {
        // Editing or enabling a time never starts a retroactive run.
        Model.LastFiredSlot = ScheduledRunPlanner.FormatSlot(DateTime.Now);
        _changed();
    }
}

public sealed partial class ScheduleGroupViewModel : ViewModelBase
{
    internal ScheduleGroup Model { get; }
    private readonly Action _changed;
    public ObservableCollection<ScheduleTimeViewModel> Times { get; } = [];
    public ObservableCollection<ScheduleMemberViewModel> Members { get; } = [];
    [ObservableProperty] private string _name;
    [ObservableProperty] private int _frequency;
    [ObservableProperty] private bool _empty;

    public ScheduleGroupViewModel(ScheduleGroup model, Action changed)
    {
        Model = model;
        _changed = changed;
        _name = model.Name;
        _frequency = model.SkipCompleted ? 0 : 1;
        _empty = model.ProjectIds.Count == 0;
        foreach (var time in model.Times) Times.Add(new(time, changed));
    }

    partial void OnNameChanged(string value)
    {
        Model.Name = value?.Trim() ?? string.Empty;
        _changed();
    }

    partial void OnFrequencyChanged(int value)
    {
        if (value < 0) return;
        Model.SkipCompleted = value == 0;
        _changed();
    }

    public void RefreshMembers(IEnumerable<ScriptItemViewModel> projects)
    {
        Members.Clear();
        foreach (var project in projects)
            Members.Add(new(project.Id, project.Name, Model.ProjectIds.Contains(project.Id, StringComparer.OrdinalIgnoreCase), SetMember));
        Empty = !Members.Any(m => m.Selected);
    }

    private void SetMember(string id, bool selected)
    {
        Model.ProjectIds.RemoveAll(x => string.Equals(x, id, StringComparison.OrdinalIgnoreCase));
        if (selected)
        {
            if (Model.ProjectIds.Count == 0)
                foreach (var time in Model.Times) time.LastFiredSlot = ScheduledRunPlanner.FormatSlot(DateTime.Now);
            Model.ProjectIds.Add(id);
        }
        Empty = Model.ProjectIds.Count == 0;
        _changed();
    }

    [RelayCommand]
    private void AddTime()
    {
        var time = new ScheduledRunTime { Enabled = false, Time = "08:00" };
        Model.Times.Add(time);
        Times.Add(new(time, _changed));
        _changed();
    }

    [RelayCommand]
    private void RemoveTime(ScheduleTimeViewModel? row)
    {
        if (row is null || !Times.Remove(row)) return;
        Model.Times.Remove(row.Model);
        _changed();
    }
}
