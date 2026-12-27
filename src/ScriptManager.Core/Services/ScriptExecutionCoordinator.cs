using ScriptManager.Core.Models;

namespace ScriptManager.Core.Services;

public sealed class ScriptExecutionCoordinator
{
    private readonly Dictionary<ExecutionSessionMode, IScriptSessionRunner> _runners;
    private readonly LogHubService _logs;
    private readonly AppPaths? _paths;
    private readonly Func<RunMonitorOptions?>? _reportOptions;

    /// <param name="paths">Where run reports go (logs/reports); null = no reports.</param>
    /// <param name="reportOptions">Current run report settings, read at the start of each run; null result = off.</param>
    public ScriptExecutionCoordinator(
        IEnumerable<IScriptSessionRunner> runners,
        LogHubService logs,
        AppPaths? paths = null,
        Func<RunMonitorOptions?>? reportOptions = null)
    {
        _runners = runners.ToDictionary(r => r.SessionMode);
        _logs = logs;
        _paths = paths;
        _reportOptions = reportOptions;
    }

    public bool IsRunning(string scriptId)
        => _runners.Values.Any(r => r.IsRunning(scriptId));

    public async Task<ScriptRunResult> RunAsync(
        ScriptManifest manifest,
        ExecutionSessionMode mode,
        string? argumentsOverride = null,
        CancellationToken cancellationToken = default,
        Func<string?>? getTimeoutError = null)
    {
        if (mode == ExecutionSessionMode.ChildSession && !manifest.SupportsChildSession)
        {
            var err = $"脚本「{manifest.Name}」不支持在子会话中运行。";
            _logs.LogError(manifest.Id, err, "调度器");
            return new ScriptRunResult(manifest.Id, -1, false, err);
        }

        if (!_runners.TryGetValue(mode, out var runner))
        {
            var err = $"未注册「{mode}」模式对应的执行器。";
            _logs.LogError(manifest.Id, err, "调度器");
            return new ScriptRunResult(manifest.Id, -1, false, err);
        }

        var monitor = StartMonitor(manifest, mode, argumentsOverride);
        var maaProgress = StartMaaOutcomeWatcher(manifest);
        // An elevated shell launch cannot redirect the script's output.
        var noOutputPipe = runner is MainDesktopScriptRunner && manifest.RequiresAdmin &&
                           !MainDesktopScriptRunner.IsProcessElevated();
        using var completion = noOutputPipe ? null : CompletionWatcher.TryStart(manifest, cancellationToken, _logs);
        ScriptRunResult result;
        try
        {
            result = await runner.RunAsync(manifest, argumentsOverride, completion?.Token ?? cancellationToken, monitor?.Capture).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (completion?.Token.IsCancellationRequested == true || cancellationToken.IsCancellationRequested)
        {
            result = new ScriptRunResult(manifest.Id, -1, WasCancelled: true);
        }
        catch
        {
            monitor?.Dispose();
            throw;
        }

        if (result.WasCancelled && getTimeoutError?.Invoke() is { } timeoutError)
        {
            // Classify the timeout before writing the HTML report as well as the queue history.
            result = result with { WasCancelled = false, TimedOut = true, ErrorMessage = timeoutError };
        }
        else if (completion is { MissingOutcome: true } && !cancellationToken.IsCancellationRequested &&
                 ((result.ExitCode == 0 && !result.WasCancelled && result.ErrorMessage is null) ||
                  (completion.Token.IsCancellationRequested && result.WasCancelled)))
        {
            var error = completion.Token.IsCancellationRequested
                ? completion.Started ? "任务已连续 10 分钟没有脚本输出，已停止本次运行。"
                    : "脚本启动后 5 分钟未进入任务，已停止本次运行。"
                : "脚本已退出，但没有收到本轮任务完成标志。结果未确认，未自动重试。";
            _logs.LogError(manifest.Id, error, "调度器");
            result = result with
            {
                WasCancelled = false, ErrorMessage = error,
                OutcomeUnconfirmed = !completion.Token.IsCancellationRequested
            };
        }
        else if (completion is { FailureLine: { } failureLine } && !cancellationToken.IsCancellationRequested)
        {
            if (manifest.QueueWaitForExitOnFailure && !completion.Token.IsCancellationRequested)
            {
                // Keep the real exit code and any runner error. A manual stop during cleanup takes priority.
                if (!result.WasCancelled && result.ErrorMessage is null)
                {
                    var error = $"脚本报告任务失败：{failureLine}";
                    _logs.LogError(manifest.Id, error, "调度器");
                    result = result with { ErrorMessage = error };
                }
            }
            else
            {
                var error = $"脚本报告任务失败，已结束脚本：{failureLine}";
                _logs.LogError(manifest.Id, error, "调度器");
                result = result with { ExitCode = result.ExitCode == 0 ? -1 : result.ExitCode, WasCancelled = false, ErrorMessage = error };
            }
        }
        else if (completion is { Token.IsCancellationRequested: true } && result.WasCancelled &&
                 !cancellationToken.IsCancellationRequested)
        {
            _logs.LogInfo(manifest.Id, "已按完成标志结束脚本，本次运行视为成功。", "调度器");
            result = result with { ExitCode = 0, WasCancelled = false, ErrorMessage = null };
        }
        else if (!result.WasCancelled && result.ErrorMessage is null && !cancellationToken.IsCancellationRequested &&
                 maaProgress?.ReadFailureSummary(DateTimeOffset.Now.AddSeconds(5)) is { } maaError)
        {
            // MAA exits with code 0 after running its post-action even when queued tasks failed (#130).
            _logs.LogError(manifest.Id, maaError, "调度器");
            result = result with { ErrorMessage = maaError };
        }

        return monitor is null ? result : FinishMonitor(monitor, manifest, result);
    }

    private MaaTaskProgress? StartMaaOutcomeWatcher(ScriptManifest manifest)
    {
        if (manifest.AppAdapter != ScriptAppAdapter.Maa || !manifest.IsQueueRun) return null;
        var installDir = _paths?.ResolveInstallDirectory(manifest) ?? manifest.InstallDirectory;
        return !string.IsNullOrWhiteSpace(installDir) && Path.IsPathFullyQualified(installDir)
            ? new MaaTaskProgress(installDir, DateTimeOffset.Now)
            : null;
    }

    /// <summary>
    /// Watches for completion or failure in script output. Most matches stop an idle program immediately.
    /// Scripts that exit on their own can request time to clean up after a terminal failure.
    /// </summary>
    private sealed class CompletionWatcher : IDisposable
    {
        private readonly ScriptManifest _manifest;
        private readonly CancellationTokenSource _run;
        private readonly LogHubService _logs;
        private readonly System.Text.RegularExpressions.Regex? _pattern;
        private readonly System.Text.RegularExpressions.Regex? _failurePattern;
        private readonly BetterGiOneDragonService.AttemptFailures? _attempts;
        private readonly object _gate = new();
        private readonly TaskLogOutcome? _outcome;
        private bool _sawOutput;
        private bool _starting;
        public bool Started { get; private set; }
        private int _matched;
        public bool MissingOutcome => _outcome is not null && (!_sawOutput || _starting || Started || Token.IsCancellationRequested) &&
            Volatile.Read(ref _matched) == 0 && FailureLine is null;
        private string? _failureLine;

        private CompletionWatcher(
            ScriptManifest manifest,
            CancellationToken cancellationToken,
            LogHubService logs,
            System.Text.RegularExpressions.Regex? pattern,
            System.Text.RegularExpressions.Regex? failurePattern, TaskLogOutcome? outcome)
        {
            _manifest = manifest;
            _run = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            _logs = logs;
            _pattern = pattern;
            _failurePattern = failurePattern;
            if (manifest.Id == "bettergi" && failurePattern is not null && manifest.QueueWaitForExitOnFailure)
                _attempts = new();
            _outcome = outcome;
            if (_outcome is not null) _logs.ScriptStarted += OnScriptStarted;
            _logs.EntryLogged += OnEntry;
        }

        // Desktop preparation and child-session sign-in happen before the script can produce output.
        // The first output can race the agent's start notification. Never reset a later deadline.
        private bool _startupArmed;
        private void OnScriptStarted(string scriptId)
        {
            if (!string.Equals(scriptId, _manifest.Id, StringComparison.OrdinalIgnoreCase)) return;
            lock (_gate)
            {
                if (_startupArmed || _run.IsCancellationRequested) return;
                try { ArmStartupTimeout(); }
                catch (ObjectDisposedException) { } // Late notification after the runner returned.
            }
        }

        private void ArmStartupTimeout()
        {
            if (_outcome is null || _startupArmed) return;
            _startupArmed = true;
            _run.CancelAfter(TimeSpan.FromMinutes(5));
        }

        // Scope delayed cancellation to this invocation, even if the next run has the same script id.
        public CancellationToken Token => _run.Token;

        /// <summary>Prefer a terminal failure over an unretried attempt error.</summary>
        public string? FailureLine => Volatile.Read(ref _failureLine) ?? _attempts?.First;

        public static CompletionWatcher? TryStart(ScriptManifest manifest, CancellationToken cancellationToken, LogHubService logs)
        {
            var pattern = TryCreate(manifest, manifest.CompletionLogPattern, "完成标志", logs);
            var failurePattern = TryCreate(manifest, manifest.FailureLogPattern, "失败标志", logs);
            var outcome = TaskLogOutcome.Create(manifest);
            return pattern is null && failurePattern is null && outcome is null
                ? null
                : new CompletionWatcher(manifest, cancellationToken, logs, pattern, failurePattern, outcome);
        }

        private static System.Text.RegularExpressions.Regex? TryCreate(ScriptManifest manifest, string? pattern, string label, LogHubService logs)
        {
            if (string.IsNullOrWhiteSpace(pattern)) return null;
            try
            {
                return new System.Text.RegularExpressions.Regex(
                    pattern,
                    System.Text.RegularExpressions.RegexOptions.CultureInvariant,
                    TimeSpan.FromSeconds(1));
            }
            catch (ArgumentException ex)
            {
                logs.LogWarning(manifest.Id, $"{label}「{pattern}」不是有效的正则表达式：{ex.Message}", "调度器");
                return null;
            }
        }

        private static bool IsMatch(System.Text.RegularExpressions.Regex? pattern, string line)
        {
            if (pattern is null) return false;
            try { return pattern.IsMatch(line); }
            catch (System.Text.RegularExpressions.RegexMatchTimeoutException) { return false; }
        }

        private void OnEntry(LogEntry entry)
        {
            if ((_outcome is null && Volatile.Read(ref _matched) == 1 && _manifest.QueueCompletionGraceSeconds <= 0) ||
                entry.Level is not (LogLevelKind.StdOut or LogLevelKind.StdErr) ||
                !string.Equals(entry.ScriptId, _manifest.Id, StringComparison.OrdinalIgnoreCase))
                return;

            lock (_gate)
            {
                if (_run.IsCancellationRequested) return;
                try { Observe(entry); }
                catch (ObjectDisposedException) { } // Output raced the end of this run.
            }
        }

        private void Observe(LogEntry entry)
        {
            ArmStartupTimeout();
            _sawOutput |= !string.IsNullOrWhiteSpace(entry.Message);
            var signal = _outcome?.Observe(entry.Message) ?? TaskSignal.None;
            if (signal == TaskSignal.Starting) _starting = true;
            if (signal == TaskSignal.Started) Started = true;
            if (Started && _matched == 0 && FailureLine is null && !string.IsNullOrWhiteSpace(entry.Message))
                _run.CancelAfter(TimeSpan.FromMinutes(10));
            var failed = signal == TaskSignal.Failure || IsMatch(_failurePattern, entry.Message);
            if (_attempts?.Observe(entry.Message, failed) == true) return;
            if (failed)
            {
                // Keep the first failure, including one reported during cleanup. Continue watching
                // for the end marker even if a subtask failed earlier.
                Interlocked.CompareExchange(ref _failureLine, entry.Message.Trim(), null);
                if (_manifest.QueueWaitForExitOnFailure)
                {
                    // Bound cleanup for OK scripts that keep their UI open after a terminal exception.
                    if (_outcome is not null && Interlocked.Exchange(ref _matched, 1) == 0)
                        _run.CancelAfter(TimeSpan.FromSeconds(30));
                    return;
                }
            }
            else if (signal != TaskSignal.Success && !IsMatch(_pattern, entry.Message)) return;
            if (Interlocked.Exchange(ref _matched, 1) == 1) return;

            var seconds = failed ? 0 : _outcome is not null ? 30 : Math.Clamp(_manifest.QueueCompletionGraceSeconds, 0, 3600);
            _logs.LogInfo(_manifest.Id, seconds > 0
                ? $"任务流程结束，等待程序自行退出，{seconds} 秒后仍未退出将结束本次运行。"
                : failed ? "检测到失败标志，正在结束脚本..." : "检测到完成标志，正在结束脚本...", "调度器");
            if (seconds == 0) _ = _run.CancelAsync();
            else _run.CancelAfter(TimeSpan.FromSeconds(seconds));
        }

        public void Dispose()
        {
            _logs.ScriptStarted -= OnScriptStarted;
            _logs.EntryLogged -= OnEntry;
            lock (_gate) _run.Dispose();
        }
    }

    private RunMonitor? StartMonitor(ScriptManifest manifest, ExecutionSessionMode mode, string? argumentsOverride)
    {
        if (_paths is null || _reportOptions?.Invoke() is not { } options) return null;

        // Another run of the same project is refused by the runner; do not let it write a report.
        if (IsRunning(manifest.Id)) return null;

        try
        {
            var launch = _paths.ResolveLaunch(manifest, argumentsOverride);
            var command = $"\"{launch.ExecutablePath}\" {launch.DisplayArguments}".TrimEnd();
            var dir = RunMonitor.NewReportDirectory(_paths, manifest.Id, DateTimeOffset.Now);
            return new RunMonitor(manifest, mode, command, dir, options, _logs, _paths.ResolveInstallDirectory(manifest));
        }
        catch (Exception ex)
        {
            _logs.LogWarning(manifest.Id, $"无法开始记录运行报告: {ex.Message}", RunMonitor.LogSource);
            return null;
        }
    }

    private ScriptRunResult FinishMonitor(RunMonitor monitor, ScriptManifest manifest, ScriptRunResult result)
    {
        try
        {
            var path = monitor.Finish(result);
            var issues = monitor.Issues;
            var summary = issues.Count == 0 ? "未发现问题" : $"发现 {issues.Count} 个问题";
            _logs.LogInfo(manifest.Id, $"运行报告（{summary}）: {path}", RunMonitor.LogSource);
            if (_reportOptions?.Invoke() is { } options)
            {
                RunMonitor.PruneOldReports(_paths!, manifest.Id, options.KeepReports);
                RunMonitor.DeleteExpiredReports(_paths!, maxAge: TimeSpan.FromDays(options.RetentionDays));
            }
            return result with { ReportPath = path, IssueCount = issues.Count };
        }
        catch (Exception ex)
        {
            _logs.LogWarning(manifest.Id, $"生成运行报告失败: {ex.Message}", RunMonitor.LogSource);
            return result;
        }
        finally
        {
            monitor.Dispose();
        }
    }

    public async Task StopAsync(string scriptId, CancellationToken cancellationToken = default)
    {
        foreach (var runner in _runners.Values)
        {
            if (runner.IsRunning(scriptId))
            {
                await runner.StopAsync(scriptId, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    public async Task StopAllAsync(CancellationToken cancellationToken = default)
    {
        foreach (var runner in _runners.Values)
        {
            await runner.StopAllAsync(cancellationToken).ConfigureAwait(false);
        }
    }
}
