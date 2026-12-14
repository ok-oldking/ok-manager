# Queue and Run Targets

## Run queue

Click "Start Queue" to run the queued projects in card order. Finished projects leave the queue automatically. You can requeue them the same day. Cancelled and unreached entries remain queued.

- **Open UI** opens the app for setup. Custom scripts show **Launch**. Both use the child session when selected and the main desktop otherwise. Hover over the button to check where the app will open.
- **Run task** runs the selected task on the chosen desktop, child session or emulator. Multiple targets run in the order shown. Manual runs leave today's queue progress unchanged.
- **In queue** controls the manual queue. Scheduled groups keep their own project selections. With the switch off, you can still choose tasks and targets. Changes save automatically.
- Queued projects always stay at the top of the list; drag cards to reorder them within their group.

### Run targets

| Run target | What it means |
|---|---|
| Main Desktop | Runs on your current desktop, as if you started it yourself; it uses the mouse and screen |
| Child Session | Runs on a separate desktop on the same PC, so you can keep using yours; see [Child Session](child-session.md) |
| Emulator | Runs on a MuMu Player or LDPlayer instance; MAA can run on several ticked instances in turn; see [Android emulators](#android-emulators) |

### Run timeout

Click the down arrow beside **Run task** and choose a timeout on the left (1 hour by default, from 15 minutes up to 12 hours or no timeout). On timeout the project's process tree is terminated, the project is marked failed and skipped, and the queue moves on, so one stuck project cannot block the rest.

## Scheduling

Automatic runs and the power action are set on the "Scheduling" page; the queue bar shows a one-line summary and a link to it.

| Setting | What it does |
|---|---|
| Scheduled groups | Select projects and enable one or more daily times per group in 10-minute steps. Each group can skip projects that already succeeded in a queue today or run them at every time. Groups sharing a time run overlapping projects once. When busy, the queue processes waiting slots in order. After a restart, each group catches up its latest missed time. |
| When OK-Manager starts | Start with Windows, and running the queue after the app starts or after the PC has been idle for 15 minutes (at most once a day) |
| Wake this PC | Wakes the PC from sleep or hibernation a few minutes before each scheduled run. Windows wake timers must be allowed; the page shows whether they are and can turn them on. A PC that is shut down cannot be woken |
| After the queue finishes | Do nothing, sleep, hibernate or shut down, after a countdown you can cancel. It can be limited to automatic runs, so a queue you start yourself never turns the PC off |

On days with scheduled runs, only the final enabled slot can trigger a power action. The daily success check uses the configured daily reset hour.

## Tray and startup

- **Tray icon**: closing the window minimizes the app to the tray, where you can show the window, start or stop the queue, or exit.
- **Start with Windows**: on by default; turn it off in "Settings".

## Android emulators

The "Emulators" page detects MuMu Player and LDPlayer instances. Click "Scan & Refresh" after adding one. MAA can run on several instances in turn.

## Run reports

Each run can produce a report with screenshots that marks frozen screens, stalled logs, and errors. The "Reports" page keeps the last 7 days. You can turn reports off in "Settings".
