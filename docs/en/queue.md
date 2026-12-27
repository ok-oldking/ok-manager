# Queue and Run Targets

## Run queue

Click "Start Queue" to run the queued projects in card order. Selections persist by default. You can rerun the queue the same day. In Task plans, expand settings to optionally remove projects after all targets succeed. Failed, cancelled and unreached projects remain selected.

- **Open script** defaults to the main desktop. The arrow offers a one-time **Open in child session** action without changing the task target. This skips the UU Remote and MuMu prompt. Signing in to a new child session can still interrupt MuMu.
- Open different projects together and use **Stop** on each card independently. While a single task runs, you can open other scripts. Close all managed script windows before starting a new task, queue or plan. A running queue disables both launch buttons.
- **Scripts only** keeps tasks, queues and plans disabled even after the last script closes. The setting lasts for the current app session. Scheduled runs due during this time are skipped.
- **Run task** runs the selected task on the chosen desktop, child session or emulator. Multiple targets run in the order shown. Manual runs leave today's queue progress unchanged.
- **In queue** controls the manual queue. Task plans keep their own project selections. With the switch off, you can still choose tasks and targets. Changes save automatically.
- Queued projects always stay at the top of the list; drag cards to reorder them within their group.

### March 7th Assistant

Use **Open script** to complete first-run setup. Open the task dropdown on the project card to load the tasks supported by your installed version and connection mode through the [March 7th Assistant CLI](https://github.com/moesnow/March7thAssistant/blob/main/assets/docs/Agent.md). Choose the default full run or an individual task such as Daily Training. Manual and queued runs share your selection.

Choose **Full run** and set **Account** to **Rotate all accounts** for the equivalent of `main --account all`. Manual and queued runs share the account selection.

- **Automatic (M7A settings)** keeps the existing behavior. OK-Manager adds `--account all` when it detects rotation in the configuration for a supported task.
- **Current login** uses the account logged into the game and omits `--account`, even when rotation is configured.
- **Rotate all accounts** runs only accounts marked for rotation in March 7th Assistant. You can also choose a specific account, including one outside the rotation.

To rotate or select accounts, choose the local client, add accounts and enable rotation in March 7th Assistant. Opening the account list refreshes it using `m7a.exe --status`. OK-Manager checks explicit account selections again before launch. If the account is missing, the task is incompatible or account status is unavailable, it reports the problem and skips that project.

If a selected task becomes unavailable, OK-Manager keeps your selection and asks you to choose again. If the list fails to load, check for `m7a.exe` in the installation folder, update March 7th Assistant if needed and reopen the dropdown.

### Startup settings

Expand a project and enable **Start the game before the script**. This applies to tasks, queues and schedules. **Open script** skips game startup.

- For desktop and child sessions, select the executable and optional arguments. If the launcher opens a separate game process, enter the process name that owns the game window. Some launchers require you to click Play.
- For emulators, enter the package name installed on the selected device.
- The manager waits up to 120 seconds for a game window or foreground Android app, then waits another 0–300 seconds as configured. A visible window does not guarantee loading has finished. If the window times out or disappears during the delay, the manager skips the script for this attempt and applies the retry setting.

For MaaNikki, select the official Infinity Nikki launcher (`launcher.exe`) and leave the arguments empty. The manager uses the installed MaaNikki startup module to operate the launcher before starting the main script. This requires the bundled Python runtime and `agent/start_game.py`.

For OK-WW, select `Wuthering Waves.exe` in the game folder. When given the client in the standard Win64 folder, the manager resolves the bootstrap executable in the same installation. If only one resource bundle is installed, the manager uses its quality setting unless you supply your own arguments.

### Run targets

| Run target | What it means |
|---|---|
| Main Desktop | Runs on your current desktop, as if you started it yourself; it uses the mouse and screen |
| Child Session | Runs on a separate desktop on the same PC, so you can keep using yours; see [Child Session](child-session.md) |
| Emulator | Runs on a MuMu Player or LDPlayer instance; MAA can run on several ticked instances in turn; see [Android emulators](#android-emulators) |

### When the script or game exits

For queues and task plans on the main desktop or in a child session, the manager closes games started and managed by the current task before moving on. If the game exits first, the script has 15 seconds to finish or restart the game. If neither happens, the manager ends the attempt, marks it as failed and applies the retry setting. Manually stopping the queue still cancels the remaining tasks.

For custom scripts, specify the game process name if possible. Otherwise the manager checks processes launched by the script for games listed in the catalog. It never closes an existing game based on its name alone. Running a task individually leaves this cleanup disabled.

For MAA, ALAS and custom projects with an Android package name, the manager checks the selected device through ADB and allows 15 seconds after the game exits. It closes emulators started by the queue when no longer needed. On retained devices it only closes games confirmed to have started during the current task.

### Timeouts and retries

Expand a project card to set the time limit per attempt (one hour by default, 15 minutes to 12 hours or unlimited). In **Settings → Automatic retries after failure**, choose 0–10 retries. The default is three additional attempts, five seconds apart. Set it to zero to disable retries.

- Individual tasks, queues and plans retry only the failed target. Each retry restarts that target and may repeat completed steps. Stopping, cancelling sign-in or only opening a script never triggers a retry. Remaining targets proceed after the last attempt.
- Expand a run to see individual attempts. Daily completion uses the final outcome for each target. Warnings and individual step completions alone do not decide the outcome.
- For OK-WW, OK-AP, OK-NTE and MaaNikki with default log detection, the manager looks for task startup and terminal summaries. It treats a five-minute startup stall, ten minutes of silence after task entry or an early exit after confirmed task entry as incomplete. Desktop game prelaunch has a separate allowance. After terminal success the script has up to 30 seconds to exit.
- Other projects use their existing log rules and exit codes. Custom scripts can specify success and failure expressions. Disable retries before running non-repeatable tasks.

## Task plans

Use **Run plan** in the queue bar even when the manual queue is empty. Select a sequence to start it now. For a timeline, choose a single time or run all enabled times in order, starting each row as soon as the previous one finishes. Manual runs ignore automatic scheduling switches and daily limits and leave the schedule unchanged.

Select **Run task plans**, then **New plan**. Name and enable each plan separately. Use **Choose tasks** on a row to select projects. For each project, choose a specific task or follow the project card. Targets come from the card. Plans are saved separately from the manual queue.

- **Timeline** starts each row at the specified minute without waiting for earlier rows. For example, run OK-WW at 09:00, OK-AP and OK-NTE together at 11:00, and MAA and ALAS together at both 12:00 and 18:00.
- **Sequence** starts the entire flow at each enabled time or with **Run now**. Reorder steps with the arrows. All tasks in a step run together. The next step waits for all of them to finish. Stopping the queue cancels subsequent steps.

Switch on each new time after configuring it. Missed times are skipped, including when a manual queue or standalone run is busy. Plans can overlap. Tasks sharing a project or emulator instance run one at a time. Put scripts that need exclusive desktop input in separate steps.

Choose to run every time or skip projects that already succeeded on all targets in a queue since the daily reset. Manual starts ignore the daily limit. Existing groups migrate to sequences.

All targets must succeed in the same attempt. For example, if one of two emulators fails at 08:00 and both succeed on retry at 12:00, the 18:00 slot skips the project. Partial successes from different attempts do not add up. The attempt start time determines the day. Restarting the manager or clearing reports preserves daily completion.

Expand the settings below the plans for Windows startup, wake timers and power actions. Windows wake timers can wake a sleeping or hibernating computer. Scheduled power actions wait for the last active time of the day and all running tasks to finish.

### Parallel execution

In **Task plans**, expand settings and turn on **Manual queue parallelism**. Select two or three environments. This applies to the project list queue. Each environment runs one project at a time in card order. All emulator instances share one queue.

For example, set ALAS to an emulator and OK-WW and OK-AP to the child session. Select **Emulators** and **Child Session**. OK-Manager connects the child session first, then runs OK-WW followed by OK-AP while ALAS runs. If ALAS starts the emulator itself and its target is Main Desktop, select **Main Desktop** instead of **Emulators**.

A project with multiple targets reserves all its environments and runs its targets in the configured order. Projects with any unchecked environment run sequentially after the parallel projects finish. Queue result notifications and power actions wait for all projects to finish.

## Tray and startup

- **Tray icon**: closing the window minimizes the app to the tray, where you can show the window, start or stop the queue, or exit.
- **Start with Windows**: on by default; turn it off in "Settings".

## Android emulators

The "Emulators" page detects MuMu Player and LDPlayer instances. Click "Scan & Refresh" after adding one. MAA can run on several instances in turn.

**BAAH** — Open the GUI and save an Android configuration. Put BAAH immediately after MAA and select the same emulator instance on both cards. OK-Manager keeps it running, waits for ADB, then runs the most recently saved configuration. It restores BAAH’s connection and emulator settings afterward and only closes instances it started. Choose **Main Desktop** for Steam or to use BAAH’s own connection settings.

**M9A (MFAAvalonia)** — Open the GUI and save one profile per emulator with its ADB serial and tasks. When OK-Manager starts the emulator, set M9A’s pre-launch action to **None**. For multiple emulators, leave the queue profile at its default. Each target needs one matching profile. If several profiles share one address, select a specific profile by name. A missing or ambiguous match stops that target. Select **Main Desktop** instead to let M9A choose its own device.

## Run reports

Each run can produce a report with screenshots that marks frozen screens, stalled logs, and errors. Reports keeps 7 days of history by default. Settings can extend this to 90 days. Each project keeps up to 20 reports with screenshots.

After running tasks finish, use “Clean up reports” to remove all reports or those older than 3 days, 7 days or one calendar month. Confirmation permanently removes matching history and screenshots. Completed scheduled tasks still count for the day.
