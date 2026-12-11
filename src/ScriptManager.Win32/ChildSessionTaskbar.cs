using System.Runtime.InteropServices;

namespace ScriptManager.Win32;

/// <summary>
/// Hides the taskbar inside a Child Session. <see cref="GameWindowFitter"/> makes a full-screen game borderless at
/// the monitor's size, but the always-on-top taskbar still covered its bottom edge, so a script reading the
/// screen saw a cut-off game (#47, MaaEnd at 1920×1080). Only the taskbar windows of this session are hidden:
/// unlike auto-hide (ABM_SETSTATE, saved to the account's StuckRects3), nothing is saved, so the main desktop's
/// taskbar is never affected and Explorer shows it again when it restarts — which the loop then undoes.
/// </summary>
public static class ChildSessionTaskbar
{
    private static readonly string[] TaskbarClasses = { "Shell_TrayWnd", "Shell_SecondaryTrayWnd" };

    /// <summary>Hides every visible taskbar of the current session. Returns how many were hidden.</summary>
    public static int HideVisible()
    {
        var hidden = 0;
        foreach (var className in TaskbarClasses)
        {
            var hwnd = IntPtr.Zero;
            while ((hwnd = FindWindowExW(IntPtr.Zero, hwnd, className, null)) != IntPtr.Zero)
            {
                if (!IsWindowVisible(hwnd)) continue;
                ShowWindow(hwnd, SW_HIDE);
                hidden++;
            }
        }
        return hidden;
    }

    /// <summary>Keeps the taskbar hidden until cancelled (Explorer re-creates it after a restart).</summary>
    public static async Task RunAsync(TimeSpan interval, Action<string>? log, CancellationToken ct)
    {
        var logged = false;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (HideVisible() > 0 && !logged)
                {
                    log?.Invoke("已隐藏子会话中的任务栏，避免遮挡全屏游戏窗口。");
                    logged = true;
                }
            }
            catch
            {
                // Best effort.
            }

            try
            {
                await Task.Delay(interval, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    private const int SW_HIDE = 0;

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindowExW(IntPtr parent, IntPtr childAfter, string className, string? windowName);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(IntPtr hwnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShowWindow(IntPtr hwnd, int cmd);
}
