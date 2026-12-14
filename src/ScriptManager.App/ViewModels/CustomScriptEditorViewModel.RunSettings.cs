using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ScriptManager.Core.Localization;
using ScriptManager.Core.Models;
using ScriptManager.Core.Services;

namespace ScriptManager.App.ViewModels;

public sealed partial class CustomScriptEditorViewModel
{
    [ObservableProperty] private bool _launchGame;
    [ObservableProperty] private string _gameExecutable = string.Empty;
    [ObservableProperty] private string _gameArguments = string.Empty;
    [ObservableProperty] private string _androidPackage = string.Empty;
    [ObservableProperty] private decimal _delaySeconds;
    [ObservableProperty] private string _failurePattern = string.Empty;
    [ObservableProperty] private bool _joinQueue;
    [ObservableProperty] private QueueTimeoutOption _timeout = QueueTimeoutOption.For(QueueTimeout.DefaultMinutes);
    [ObservableProperty] private SessionModeOption? _session;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(UseDesktop))]
    [NotifyPropertyChangedFor(nameof(UseEmulators))]
    private int _targetMode;

    public bool UseDesktop => TargetMode is 0 or 2;
    public bool UseEmulators => TargetMode is 1 or 2;
    public IReadOnlyList<QueueTimeoutOption> Timeouts { get; } = QueueTimeout.Presets.Select(QueueTimeoutOption.For).ToArray();
    public List<SessionModeOption> Sessions { get; } = new();
    public List<EmulatorTargetOptionViewModel> Instances { get; private set; } = new();
    public bool NoInstances => Instances.Count == 0;
    private readonly HashSet<string> _selectedKeys = new(StringComparer.OrdinalIgnoreCase);
    public string UnavailableInstances => string.Join(", ", _selectedKeys.Except(
        Instances.Select(i => i.InstanceKey), StringComparer.OrdinalIgnoreCase));

    public void LoadRunSettings(InstalledScriptState? state, bool supportsChild, IReadOnlyList<EmulatorInstanceInfo> instances)
    {
        Sessions.Add(new(ExecutionSessionMode.MainDesktop, Loc.Get("Common_MainDesktop")));
        if (supportsChild) Sessions.Add(new(ExecutionSessionMode.ChildSession, Loc.Get("Common_ChildSession")));
        Session = Sessions.FirstOrDefault(s => s.Mode == state?.PreferredSessionMode) ?? Sessions[0];
        Timeout = Timeouts.First(o => o.Minutes == QueueTimeout.Resolve(state?.QueueTimeoutMinutes));
        JoinQueue = state?.QueueTask != null;
        _selectedKeys.UnionWith(state?.SelectedEmulatorInstanceKeys ?? []);
        TargetMode = state?.DesktopTargetEnabled == false ? 1 : _selectedKeys.Count > 0 ? 2 : 0;
        SyncInstances(instances);
    }

    public void SyncInstances(IReadOnlyList<EmulatorInstanceInfo> instances)
    {
        foreach (var option in Instances)
        {
            if (option.IsSelected) _selectedKeys.Add(option.InstanceKey);
            else _selectedKeys.Remove(option.InstanceKey);
        }
        Instances = instances.Select(i => new EmulatorTargetOptionViewModel(i, _selectedKeys.Contains(i.InstanceKey))).ToList();
        OnPropertyChanged(nameof(Instances));
        OnPropertyChanged(nameof(NoInstances));
        OnPropertyChanged(nameof(UnavailableInstances));
    }

    [RelayCommand]
    private void ForgetUnavailable()
    {
        _selectedKeys.IntersectWith(Instances.Select(i => i.InstanceKey));
        OnPropertyChanged(nameof(UnavailableInstances));
    }

    private List<string> SelectedKeys() => Instances.Where(i => i.IsSelected).Select(i => i.InstanceKey)
        .Concat(_selectedKeys.Except(Instances.Select(i => i.InstanceKey), StringComparer.OrdinalIgnoreCase)).ToList();

    public string? ValidateRunSettings(CustomProjectDefinition definition)
    {
        if ((!UseDesktop && !UseEmulators) || (UseEmulators && SelectedKeys().Count == 0))
            return Loc.Get("Custom_SelectInstance");
        return definition.GameLaunch is { } game ? CustomGameLauncher.Validate(game, UseDesktop, UseEmulators) : null;
    }

    public void SaveRunSettings(InstalledScriptState state)
    {
        state.PreferredSessionMode = Session?.Mode ?? ExecutionSessionMode.MainDesktop;
        state.DesktopTargetEnabled = UseDesktop;
        state.SelectedEmulatorInstanceKeys = UseEmulators ? SelectedKeys() : [];
        state.QueueTask = JoinQueue ? string.Empty : null;
        state.QueueTimeoutMinutes = Timeout.Minutes;
    }
}
