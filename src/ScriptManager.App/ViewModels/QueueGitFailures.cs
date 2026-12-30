using ScriptManager.Core.Localization;
using ScriptManager.Core.Models;
using ScriptManager.Core.Services;

namespace ScriptManager.App.ViewModels;

/// <summary>One queue, including any plan slots added while it runs. Other checkouts can still run.</summary>
public sealed class QueueGitFailures
{
    private readonly Dictionary<string, string> _errors = new(StringComparer.OrdinalIgnoreCase);

    public bool Record(ScriptItemViewModel item, InstallResult result)
    {
        if (!item.UsesGit || !result.SkipQueueRun) return false;
        _errors[Path.TrimEndingDirectorySeparator(item.InstallDirectory)] =
            Loc.Format("Main_InstallFailedFmt", result.Error ?? "");
        return true;
    }

    public string? ErrorFor(ScriptItemViewModel item) =>
        item.UsesGit && _errors.Count > 0
            ? _errors.GetValueOrDefault(Path.TrimEndingDirectorySeparator(item.InstallDirectory))
            : null;

    public QueueEnvironment EnvironmentsFor(ScriptItemViewModel item) =>
        ErrorFor(item) is null && item.CanStart && item.HasValidTask
            ? ParallelQueue.RequiredEnvironments(item.ResolveExecutionTargets())
            : QueueEnvironment.None;
}
