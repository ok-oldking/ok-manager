using ScriptManager.Core.Localization;
using ScriptManager.Core.Models;
using ScriptManager.Core.Services;
using ScriptManager.Core.Services.RunAdapters;
using ScriptManager.Win32;

namespace ScriptManager.Tests;

public sealed class CustomScriptTests : IDisposable
{
    private readonly string _tempRoot;

    public CustomScriptTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "ScriptManagerTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempRoot, recursive: true); } catch { }
    }

    private string WriteFile(string relativePath, string content = "")
    {
        var path = Path.Combine(_tempRoot, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        return path;
    }

    private sealed class FakeShortcutResolver(ShortcutInfo? info) : IShortcutResolver
    {
        public ShortcutInfo? Resolve(string lnkPath) => info;
    }

    [Fact]
    public async Task CustomEmulatorRun_ExpandsInstanceArgumentsAndIsolatesEnvironment()
    {
        var script = WriteFile("daily.py");
        var instance = new EmulatorInstanceInfo("ld", EmulatorType.LDPlayer, "LD", WriteFile("manager.exe"),
            "3", "Test", EmulatorInstanceStatus.Online, "emulator-5560");
        var adb = WriteFile("adb.exe");
        var manifest = CustomScriptService.CreateManifest(new CustomProjectDefinition
        {
            Id = "custom-test",
            Name = "Test",
            ScriptPath = script,
            Arguments = "--device {adbAddress} --index {emulatorIndex}",
            FailurePattern = "FAILED"
        });

        Assert.True(manifest.SupportsEmulator);
        Assert.True(manifest.SupportsDesktop);

        var registry = new ScriptRunAdapterRegistry();
        using var openRun = await registry.PrepareAsync(
            manifest, _tempRoot, ExecutionTarget.Emulator(instance), null, isQueueRun: false);
        Assert.Null(openRun.Manifest.EnvironmentVariables);

        using var run = await registry.PrepareAsync(
            ManifestService.CreateQueueRunManifest(manifest), _tempRoot, ExecutionTarget.Emulator(instance), null, isQueueRun: true);
        Assert.Equal("FAILED", run.Manifest.FailureLogPattern);
        Assert.Equal("--device emulator-5560 --index 3", run.ArgumentsOverride);
        Assert.Equal("emulator-5560", run.Manifest.EnvironmentVariables!["ANDROID_SERIAL"]);
        Assert.Equal(adb, run.Manifest.EnvironmentVariables["OK_ADB_PATH"]);
        Assert.Equal("3", run.Manifest.EnvironmentVariables["OK_EMULATOR_INDEX"]);
        Assert.Equal("LDPlayer", run.Manifest.EnvironmentVariables["OK_EMULATOR_TYPE"]);
        Assert.Null(manifest.EnvironmentVariables);
    }

    [Fact]
    public async Task GameLaunch_RoundTripsAndIsPreparedOnlyForDesktopRun()
    {
        var definition = new CustomProjectDefinition
        {
            Id = "custom-demo", Name = "Demo", ScriptPath = WriteFile("demo.cmd"), CompletionPattern = "done",
            GameLaunch = new CustomGameLaunch(WriteFile("game.exe"), "--window", "com.example.demo", 5)
        };
        var store = new StateStoreService(new AppPaths(_tempRoot));
        await store.SaveAsync(new AppState { CustomProjects = [definition] });
        var manifest = CustomScriptService.CreateManifest(Assert.Single(store.Load().CustomProjects));
        using var run = await new ScriptRunAdapterRegistry().PrepareAsync(
            ManifestService.CreateQueueRunManifest(manifest), _tempRoot,
            ExecutionTarget.Desktop(ExecutionSessionMode.ChildSession), null, true);
        Assert.Null(manifest.DesktopGame);
        Assert.Equal(definition.GameLaunch, run.Manifest.DesktopGame);
        var request = new AgentMessage { Type = AgentMessageType.StartScript, DesktopGame = run.Manifest.DesktopGame };
        Assert.Equal(definition.GameLaunch, AgentMessage.DeserializeLine(request.SerializeLine())!.DesktopGame);
    }

    [Theory]
    [InlineData("HD", "", "-krqlv=hd")]
    [InlineData("UHD", "-krqlv=sd", "-krqlv=sd")]
    [InlineData("other", "", "")]
    public async Task WutheringWaves_UsesBootstrapAndRespectsExplicitArguments(string bundle, string args, string expected)
    {
        var client = WriteFile(@"Client\Binaries\Win64\Client-Win64-Shipping.exe");
        var bootstrap = WriteFile("Wuthering Waves.exe");
        WriteFile("launcherDownloadConfig.json", "{\"bundles\":{\"" + bundle + "\":{}}}");
        var manifest = new ScriptManifest { Id = "okww", GameWindow = new() { Process = Path.GetFileName(client) },
            CustomGame = new(client, args, "", 3) };
        using var run = await new ScriptRunAdapterRegistry().PrepareAsync(manifest, _tempRoot,
            ExecutionTarget.Desktop(ExecutionSessionMode.MainDesktop), null, true);
        Assert.Equal(bootstrap, run.Manifest.DesktopGame?.Executable);
        Assert.Equal(expected, run.Manifest.DesktopGame?.Arguments);
        Assert.Equal(Path.GetFileName(client), run.Manifest.GameWindow?.Process);
        Assert.Equal(client, manifest.CustomGame.Executable);
    }

    [Fact]
    public void MaaNikki_DefaultsToUtf8AndHonorsManualEncoding()
    {
        var definition = new CustomProjectDefinition
        {
            Id = "custom-nikki", Name = "Nikki", ScriptPath = WriteFile("MaaNikki.exe")
        };
        Assert.Equal("utf-8", CustomScriptService.CreateManifest(definition).OutputEncoding);
        definition.OutputEncoding = "ansi";
        Assert.Equal("ansi", CustomScriptService.CreateManifest(definition).OutputEncoding);
    }

    [Fact]
    public void NikkiLauncher_MonitorsClientInsteadOfLauncher()
    {
        var game = new CustomGameLaunch(WriteFile("launcher.exe"), "", "", 3);
        var manifest = new ScriptManifest { Executable = WriteFile("MaaNikki.exe") };
        Assert.Equal("X6Game-Win64-Shipping.exe", manifest.WithDesktopGame(game).GameWindow?.Process);
        Assert.Equal("Other.exe", manifest.WithDesktopGame(game with { WindowProcess = "Other.exe" }).GameWindow?.Process);
        Assert.Null(manifest.ForScriptWindow().DesktopGame);
    }

    private sealed class FakeAdb : IEmulatorCliRunner
    {
        public int StartsRequired { get; init; } = 1;
        public bool AlreadyFocused { get; set; }
        public List<string> Commands { get; } = [];
        public Task<ProcessResult> RunAsync(string fileName, IReadOnlyList<string> arguments,
            string workingDirectory, TimeSpan timeout, CancellationToken cancellationToken = default)
        {
            Commands.Add(string.Join(" ", arguments));
            if (arguments.Contains("pidof")) return Task.FromResult(new ProcessResult(1, "", ""));
            var output = arguments.Contains("resolve-activity") ? "com.example.game/.Main" : arguments.Contains("dumpsys")
                ? AlreadyFocused || Commands.Count(c => c.Contains("am start")) >= StartsRequired ? "mCurrentFocus=Window{ab u0 com.example.game/.Main}"
                    : "mCurrentFocus=Window{ab u0 com.example.game.other/.Main}"
                : "1";
            return Task.FromResult(new ProcessResult(0, output, ""));
        }
    }

    [Fact]
    public async Task AndroidGame_BuiltInReusesForegroundAndSkipsStartupForOpen()
    {
        var adb = new FakeAdb { AlreadyFocused = true };
        var target = ExecutionTarget.Emulator(new EmulatorInstanceInfo("mumu", EmulatorType.MuMu, "MuMu",
            WriteFile("manager.exe"), "0", "Test", EmulatorInstanceStatus.Online, "127.0.0.1:5555"));
        WriteFile("adb.exe");
        var registry = new ScriptRunAdapterRegistry(gameCli: adb);
        var manifest = new ScriptManifest { Id = "maa", AppAdapter = ScriptAppAdapter.Maa,
            CustomGame = new("", "", "com.example.game", 0) };
        using var open = await registry.PrepareAsync(manifest, _tempRoot, target, null, false);
        Assert.Empty(adb.Commands);
        using var run = await registry.PrepareAsync(manifest, _tempRoot, target, null, true);
        Assert.Contains(adb.Commands, command => command.EndsWith("dumpsys window"));
        Assert.DoesNotContain(adb.Commands, command => command.Contains("am start"));
    }

    [Fact]
    public async Task AndroidGame_AbortsIfWindowDisappearsDuringDelay()
    {
        var adb = new FakeAdb { AlreadyFocused = true };
        var instance = new EmulatorInstanceInfo("mumu", EmulatorType.MuMu, "MuMu", WriteFile("manager.exe"),
            "0", "Test", EmulatorInstanceStatus.Online, "127.0.0.1:5555");
        WriteFile("adb.exe");
        await Assert.ThrowsAsync<InvalidOperationException>(() => CustomGameLauncher.StartAndroidAsync(
            new("", "", "com.example.game", 1), instance, adb, CancellationToken.None, _ => {
                if (adb.Commands.Count(c => c.EndsWith("dumpsys window")) == 2) adb.AlreadyFocused = false;
            }));
        Assert.Equal(3, adb.Commands.Count(c => c.EndsWith("dumpsys window")));
    }

    [Fact]
    public async Task AndroidGame_RetriesOnceWhenColdBootDroppedLaunch()
    {
        var adb = new FakeAdb { StartsRequired = 2 };
        var instance = new EmulatorInstanceInfo("mumu", EmulatorType.MuMu, "MuMu", WriteFile("manager.exe"),
            "0", "Test", EmulatorInstanceStatus.Online, "127.0.0.1:5555");
        WriteFile("adb.exe");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await CustomGameLauncher.StartAndroidAsync(new("", "", "com.example.game", 0), instance, adb, timeout.Token);
        Assert.Equal(2, adb.Commands.Count(c => c.Contains("am start")));
        Assert.Single(adb.Commands, c => c.Contains("pidof"));
    }

    [Fact]
    public async Task AndroidGame_StartsOnSelectedDeviceOnlyAfterBoot()
    {
        var adb = new FakeAdb();
        var instance = new EmulatorInstanceInfo("mumu", EmulatorType.MuMu, "MuMu", WriteFile("manager.exe"),
            "0", "Test", EmulatorInstanceStatus.Online, "127.0.0.1:5555");
        WriteFile("adb.exe");
        var game = new CustomGameLaunch("", "", "com.example.game", 0);
        Assert.Null(CustomGameLauncher.Validate(game, false, true));
        Assert.NotNull(CustomGameLauncher.Validate(game, true, true));
        Assert.NotNull(CustomGameLauncher.Validate(game with { AndroidPackage = "bad package" }, false, true));
        await CustomGameLauncher.StartAndroidAsync(game, instance, adb, CancellationToken.None);
        Assert.Equal("connect 127.0.0.1:5555", adb.Commands[0]);
        Assert.Equal("-s 127.0.0.1:5555 wait-for-device", adb.Commands[1]);
        Assert.Equal("-s 127.0.0.1:5555 shell getprop sys.boot_completed", adb.Commands[2]);
        Assert.EndsWith("-p com.example.game", adb.Commands[4]);
        Assert.Equal("-s 127.0.0.1:5555 shell am start -n com.example.game/.Main", adb.Commands[5]);
        Assert.EndsWith("shell dumpsys window", adb.Commands[6]);
    }

    [Fact]
    public void Validate_RejectsInvalidFailurePattern()
    {
        var error = CustomScriptService.Validate(new CustomProjectDefinition
        {
            Name = "Test",
            ScriptPath = WriteFile("a.cmd"),
            FailurePattern = "["
        });

        Assert.NotNull(error);
    }

    // ---- filling in the form ----

    [Fact]
    public void AutoFill_UsesScriptFolderAsWorkingDirectory_AndFileNameAsName()
    {
        var script = WriteFile(@"tools\daily-farm.bat", "@echo off");

        var fill = CustomScriptService.AutoFill(script, null, out var error);

        Assert.Null(error);
        Assert.NotNull(fill);
        Assert.Equal(script, fill!.ScriptPath);
        Assert.Equal(Path.GetDirectoryName(script), fill.WorkingDirectory);
        Assert.Equal("daily-farm", fill.Name);
        Assert.Equal(string.Empty, fill.Arguments);
    }

    [Fact]
    public void AutoFill_GenericFileName_UsesFolderName()
    {
        var script = WriteFile(@"StarRailHelper\main.py", "print('hi')");

        var fill = CustomScriptService.AutoFill(script, null, out _);

        Assert.Equal("StarRailHelper", fill!.Name);
    }

    [Fact]
    public void AutoFill_Shortcut_TakesTargetArgumentsAndStartInFolder()
    {
        var target = WriteFile(@"app\run.ps1", "Write-Output hi");
        var startIn = Path.Combine(_tempRoot, "data");
        Directory.CreateDirectory(startIn);
        var lnk = WriteFile(@"My Farm.lnk");
        var resolver = new FakeShortcutResolver(new ShortcutInfo(lnk, target, startIn, "--daily --fast"));

        var fill = CustomScriptService.AutoFill(lnk, resolver, out var error);

        Assert.Null(error);
        Assert.Equal(target, fill!.ScriptPath);
        Assert.Equal("--daily --fast", fill.Arguments);
        Assert.Equal(startIn, fill.WorkingDirectory);
        Assert.Equal("My Farm", fill.Name);
    }

    [Fact]
    public void AutoFill_UnsupportedFile_ReturnsError()
    {
        var file = WriteFile("notes.txt", "x");

        Assert.Null(CustomScriptService.AutoFill(file, null, out var error));
        Assert.False(string.IsNullOrEmpty(error));
    }

    [Fact]
    public void GameProcessFromExecutable_IsTheFileName()
    {
        Assert.Equal("StarRail.exe", CustomScriptService.GameProcessFromExecutable(@"D:\Games\Star Rail\Game\StarRail.exe"));
    }

    [Fact]
    public void NewId_HasPrefix_AndAvoidsTakenIds()
    {
        var id = CustomScriptService.NewId(new[] { "okww", "maa" });

        Assert.StartsWith(CustomScriptService.IdPrefix, id);
        Assert.Equal(CustomScriptService.IdPrefix.Length + 8, id.Length);
        Assert.True(CustomScriptService.IsCustomId(id));
        Assert.False(CustomScriptService.IsCustomId("okww"));
    }

    // ---- validation ----

    [Fact]
    public void Validate_RejectsMissingNameFileAndBadPattern()
    {
        var script = WriteFile("a.bat", "@echo off");

        Assert.Null(CustomScriptService.Validate(new CustomProjectDefinition { Id = "custom-1", Name = "A", ScriptPath = script }));
        Assert.NotNull(CustomScriptService.Validate(new CustomProjectDefinition { Id = "custom-1", Name = " ", ScriptPath = script }));
        Assert.NotNull(CustomScriptService.Validate(new CustomProjectDefinition { Id = "custom-1", Name = "A", ScriptPath = script + ".missing" }));
        Assert.NotNull(CustomScriptService.Validate(new CustomProjectDefinition { Id = "custom-1", Name = "A", ScriptPath = script, CompletionPattern = "(unclosed" }));
        Assert.NotNull(CustomScriptService.Validate(new CustomProjectDefinition { Id = "custom-1", Name = "A", ScriptPath = script, WorkingDirectory = Path.Combine(_tempRoot, "nope") }));
    }

    [Fact]
    public void CatalogManifest_CannotUseCustomSource()
    {
        Assert.NotNull(ManifestService.ValidateSource(new DownloadSource { Type = DownloadSourceType.Custom }));
    }

    // ---- manifest and game tracking ----

    [Fact]
    public void CreateManifest_TracksGameLikeBuiltInProjects()
    {
        var script = WriteFile(@"farm\go.cmd", "@echo off");
        var icon = WriteFile(@"icons\farm.png", "png");
        var definition = new CustomProjectDefinition
        {
            Id = "custom-abcd1234",
            Name = "Farm",
            ScriptPath = script,
            Arguments = "--all",
            GameProcess = "StarRail.exe",
            GameTitle = "崩坏：星穹铁道",
            CompletionPattern = "All done",
            IconPath = icon
        };

        var manifest = CustomScriptService.CreateManifest(definition);

        Assert.Equal(DownloadSourceType.Custom, manifest.Source.Type);
        Assert.Equal("StarRail.exe", manifest.GameWindow!.Process);
        Assert.Equal("崩坏：星穹铁道", manifest.GameWindow.Title);
        Assert.Equal("All done", manifest.QueueCompletionPattern);
        Assert.Equal(icon, manifest.IconPath);
        Assert.True(manifest.SupportsChildSession);
        Assert.Null(manifest.WorkingDirectory);

        // A run's game processes are recognized by the same tracker as built-in projects.
        var processes = new List<JobProcessInfo>
        {
            new(10, 1, script),
            new(20, 10, @"D:\Games\Star Rail\Game\StarRail.exe")
        };
        Assert.Equal(new HashSet<int> { 20 }, GameProcessTree.Find(processes, manifest.GameWindow.Process));
    }

    [Fact]
    public void CreateManifest_WithoutGame_HasNoGameWindow()
    {
        var script = WriteFile("x.exe", "MZ");
        var manifest = CustomScriptService.CreateManifest(new CustomProjectDefinition { Id = "custom-1", Name = "X", ScriptPath = script, GameProcess = " " });

        Assert.Null(manifest.GameWindow);
    }

    // ---- launching ----

    [Fact]
    public void ResolveLaunch_Exe_RunsDirectly()
    {
        var launch = CustomScriptService.ResolveLaunch(@"C:\Tools\farm.exe", "--x", @"C:\Tools");

        Assert.Equal(@"C:\Tools\farm.exe", launch.ExecutablePath);
        Assert.Equal("--x", launch.Arguments);
        Assert.Null(launch.Error);
    }

    [Fact]
    public void ResolveLaunch_Batch_RunsThroughCmdWithQuotedPath()
    {
        var launch = CustomScriptService.ResolveLaunch(@"C:\My Tools\farm.bat", "\"a b\" c", @"C:\My Tools");

        Assert.Equal(Path.Combine(Environment.SystemDirectory, "cmd.exe"), launch.ExecutablePath);
        Assert.Equal("/d /s /c \"\"C:\\My Tools\\farm.bat\" \"a b\" c\"", launch.Arguments);
    }

    [Fact]
    public void ResolveLaunch_PowerShell_BypassesExecutionPolicy()
    {
        var launch = CustomScriptService.ResolveLaunch(@"C:\T\farm.ps1", "-Fast", @"C:\T");

        Assert.EndsWith(@"WindowsPowerShell\v1.0\powershell.exe", launch.ExecutablePath, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("-NoProfile -NonInteractive -ExecutionPolicy Bypass -File \"C:\\T\\farm.ps1\" -Fast", launch.Arguments);
    }

    [Fact]
    public void ResolveLaunch_Python_PrefersVirtualEnvironmentAboveScript()
    {
        var venvPython = WriteFile(@"proj\.venv\Scripts\python.exe", "MZ");
        var script = WriteFile(@"proj\src\bot\main.py", "print(1)");

        var launch = CustomScriptService.ResolveLaunch(script, "--once", Path.GetDirectoryName(script)!, pathVariable: string.Empty);

        Assert.Equal(venvPython, launch.ExecutablePath);
        Assert.Equal($"-X utf8 -u \"{script}\" --once", launch.Arguments);
        Assert.Equal("utf-8", launch.EnvironmentVariables!["PYTHONIOENCODING"]);
        Assert.Null(launch.Error);
    }

    [Fact]
    public void ResolveLaunch_Python_UsesPyLauncherOnPath_SkippingStoreStubs()
    {
        var stubDir = Path.Combine(_tempRoot, "WindowsApps");
        WriteFile(@"WindowsApps\py.exe", "stub");
        var realDir = Path.Combine(_tempRoot, "Python");
        var py = WriteFile(@"Python\py.exe", "MZ");
        var script = WriteFile(@"solo\farm.py", "print(1)");

        var launch = CustomScriptService.ResolveLaunch(script, string.Empty, _tempRoot, pathVariable: $"{stubDir};{realDir}");

        Assert.Equal(py, launch.ExecutablePath);
        Assert.StartsWith("-3 -X utf8 -u ", launch.Arguments);
    }

    [Fact]
    public void ResolveLaunch_Python_NotFound_ReportsError()
    {
        var script = WriteFile(@"solo\farm.py", "print(1)");

        var launch = CustomScriptService.ResolveLaunch(script, string.Empty, _tempRoot, pathVariable: string.Empty);

        Assert.False(string.IsNullOrEmpty(launch.Error));
    }

    [Fact]
    public void AppPaths_ResolveLaunch_RoutesCustomScriptsAndUsesScriptFolder()
    {
        var script = WriteFile(@"my tools\farm.ps1", "Write-Output hi");
        var manifest = CustomScriptService.CreateManifest(new CustomProjectDefinition { Id = "custom-1", Name = "Farm", ScriptPath = script });
        var paths = new AppPaths(_tempRoot);

        var launch = paths.ResolveLaunch(manifest);

        Assert.EndsWith("powershell.exe", launch.ExecutablePath, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(Path.GetDirectoryName(script), launch.WorkingDirectory);
        Assert.Equal(script, paths.ResolveExecutablePath(manifest));
    }

    [Fact]
    public void CreateManifest_UsesNotesAsDescriptionWhenProvided()
    {
        var script = WriteFile(@"bgi\BetterGI.exe", "MZ");
        var withNotes = CustomScriptService.CreateManifest(new CustomProjectDefinition
        {
            Id = "custom-notes",
            Name = "BetterGI",
            Notes = "  Account B daily  ",
            ScriptPath = script
        });
        var withoutNotes = CustomScriptService.CreateManifest(new CustomProjectDefinition
        {
            Id = "custom-nonotes",
            Name = "BetterGI",
            ScriptPath = script
        });

        Assert.Equal("Account B daily", withNotes.Description);
        Assert.Equal(Path.GetFullPath(script), withoutNotes.Description);
    }

    [Theory]
    [InlineData("farm.bat", "@echo off\r\necho custom-bat-ran %1\r\n")]
    [InlineData("farm.ps1", "Write-Output \"custom-ps1-ran $($args[0])\"")]
    public async Task MainDesktopRunner_RunsCustomScript(string fileName, string content)
    {
        var script = WriteFile(Path.Combine("with space", fileName), content);
        var manifest = CustomScriptService.CreateManifest(new CustomProjectDefinition
        {
            Id = "custom-run",
            Name = "Run",
            ScriptPath = script,
            Arguments = "hello"
        });
        var paths = new AppPaths(_tempRoot);
        using var logs = new LogHubService(paths);
        using var runner = new MainDesktopScriptRunner(paths, logs, new Win32ProcessJobFactory());
        var captured = new List<LogEntry>();
        logs.EntryLogged += e => { lock (captured) captured.Add(e); };

        var result = await runner.RunAsync(manifest);

        Assert.Equal(0, result.ExitCode);
        lock (captured)
            Assert.Contains(captured, e => e.Level == LogLevelKind.StdOut && e.Message.Contains("ran hello"));
    }

    // ---- saved state ----

    [Fact]
    public async Task State_SavesAndLoadsCustomProjects()
    {
        var paths = new AppPaths(_tempRoot);
        var store = new StateStoreService(paths);
        var state = new AppState();
        state.CustomProjects.Add(new CustomProjectDefinition
        {
            Id = "custom-1234abcd",
            Name = "Farm",
            ScriptPath = @"C:\Tools\farm.py",
            GameProcess = "YuanShen.exe"
        });
        state.AddedProjectIds.Add("custom-1234abcd");

        await store.SaveAsync(state);
        var loaded = store.Load();

        var custom = Assert.Single(loaded.CustomProjects);
        Assert.Equal("Farm", custom.Name);
        Assert.Equal("YuanShen.exe", custom.GameProcess);

        var copy = new AppState();
        copy.CopyFrom(loaded);
        Assert.Equal("custom-1234abcd", Assert.Single(copy.CustomProjects).Id);
        Assert.NotSame(loaded.CustomProjects[0], copy.CustomProjects[0]);
    }

    [Fact]
    public void IconExtractor_SavesPngForExe_AndSkipsScripts()
    {
        var png = Path.Combine(_tempRoot, "icons", "cmd.png");
        Assert.True(ExecutableIconExtractor.TrySave(Path.Combine(Environment.SystemDirectory, "notepad.exe"), png));
        Assert.True(new FileInfo(png).Length > 0);

        Assert.False(ExecutableIconExtractor.TrySave(WriteFile("a.bat", "@echo off"), Path.Combine(_tempRoot, "icons", "bat.png")));
    }

    [Fact]
    public void OutputEncoding_IsValidated_AndPassedToManifest()
    {
        var exe = WriteFile("tool.exe", "");
        var py = WriteFile("tool.py", "");

        Assert.Null(CustomScriptService.Validate(new CustomProjectDefinition { Id = "custom-1", Name = "A", ScriptPath = exe, OutputEncoding = "utf-8" }));
        Assert.NotNull(CustomScriptService.Validate(new CustomProjectDefinition { Id = "custom-1", Name = "A", ScriptPath = exe, OutputEncoding = "not-a-real-encoding" }));

        Assert.Equal("utf-8", CustomScriptService.CreateManifest(new CustomProjectDefinition { Id = "custom-1", Name = "A", ScriptPath = exe, OutputEncoding = " utf-8 " }).OutputEncoding);
        Assert.Null(CustomScriptService.CreateManifest(new CustomProjectDefinition { Id = "custom-1", Name = "A", ScriptPath = exe }).OutputEncoding);
        Assert.Equal("utf-8", CustomScriptService.CreateManifest(new CustomProjectDefinition { Id = "custom-1", Name = "A", ScriptPath = py }).OutputEncoding);
    }
}
