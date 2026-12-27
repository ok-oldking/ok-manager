using CommunityToolkit.Mvvm.ComponentModel;
using ScriptManager.Core.Models;

namespace ScriptManager.App.ViewModels;

public sealed partial class GameStartupViewModel : ViewModelBase
{
    [ObservableProperty] private bool _enabled;
    [ObservableProperty] private string _executable;
    [ObservableProperty] private string _arguments;
    [ObservableProperty] private string _androidPackage;
    [ObservableProperty] private string _windowProcess;
    [ObservableProperty] private decimal _delaySeconds;

    public string DefaultProcess { get; }

    public GameStartupViewModel(ScriptManifest manifest, CustomGameLaunch? saved)
    {
        _enabled = saved?.Enabled == true;
        _executable = saved?.Executable ?? "";
        _arguments = saved?.Arguments ?? "";
        _androidPackage = saved?.AndroidPackage ?? (manifest.AppAdapter switch
        {
            ScriptAppAdapter.Maa => "com.hypergryph.arknights",
            ScriptAppAdapter.Alas => "com.bilibili.azurlane",
            _ => ""
        });
        _windowProcess = saved?.WindowProcess ?? "";
        DefaultProcess = manifest.GameWindow?.Process ?? (manifest.AppAdapter == ScriptAppAdapter.Maa ? "Arknights.exe" : "Game.exe");
        _delaySeconds = Math.Clamp(saved?.DelaySeconds ?? 0, 0, 300);
    }

    public CustomGameLaunch Snapshot() => new(Executable.Trim().Trim('"'), Arguments.Trim(), AndroidPackage.Trim(),
        (int)Math.Clamp(DelaySeconds, 0, 300))
    {
        Enabled = Enabled,
        WindowProcess = string.IsNullOrWhiteSpace(WindowProcess) ? null : Path.GetFileName(WindowProcess.Trim().Trim('"'))
    };
}
