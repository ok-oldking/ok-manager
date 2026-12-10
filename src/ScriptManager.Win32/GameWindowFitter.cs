using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Text;
using ScriptManager.Core.Models;

namespace ScriptManager.Win32;

/// <summary>
/// Child Session helper: a windowed game whose client area is as large as the session desktop
/// (e.g. 1920x1080 in a 1920x1080 session) cannot fit with its title bar and borders, so the game
/// either shrinks its client area or leaves part of it off-screen, and screen capture fails.
/// This watches the game window and, only when its frame does not fit the monitor's work area,
/// removes the frame and moves the window to the monitor origin (borderless windowed).
/// </summary>
public sealed class GameWindowFitter
{
    /// <summary>How many times one window is fixed before giving up (the game keeps restoring its frame).</summary>
    public const int MaxAttemptsPerWindow = 5;

    private const int MinGameWindowSide = 400;

    // Slack used to decide that a shrunk client area was meant to fill the screen:
    // caption (~30-40 px) + borders + taskbar (~40-50 px) at up to 150% scale.
    private const int FullWidthSlack = 64;
    private const int FullHeightSlack = 128;

    private readonly GameWindowSpec _spec;
    private readonly Action<string> _log;
    private readonly Dictionary<IntPtr, int> _attempts = new();

    public GameWindowFitter(GameWindowSpec spec, Action<string> log)
    {
        _spec = spec;
        _log = log;
    }

    /// <summary>Polls for the game window until cancelled and fits it whenever its frame overflows the screen.</summary>
    public async Task RunAsync(TimeSpan interval, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                TryFitOnce();
            }
            catch (Exception ex)
            {
                _log($"调整游戏窗口失败：{ex.Message}");
            }

            try
            {
                await Task.Delay(interval, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    /// <summary>Checks the game window once. Returns true when the window was changed.</summary>
    public bool TryFitOnce()
    {
        if (_spec.IsEmpty) return false;

        var previous = SetThreadDpiAwarenessContext(DpiAwarenessPerMonitorV2);
        try
        {
            var hwnd = FindGameWindow();
            if (hwnd == IntPtr.Zero) return false;

            var style = (long)GetWindowLongPtrW(hwnd, GWL_STYLE);
            var hasFrame = (style & (WS_CAPTION | WS_THICKFRAME)) != 0;
            if (!GetWindowRect(hwnd, out var wr) || !GetClientRect(hwnd, out var cr)) return false;

            var monitor = MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST);
            var mi = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
            if (monitor == IntPtr.Zero || !GetMonitorInfoW(monitor, ref mi)) return false;

            var windowRect = Rectangle.FromLTRB(wr.Left, wr.Top, wr.Right, wr.Bottom);
            var clientSize = new Size(cr.Right - cr.Left, cr.Bottom - cr.Top);
            var monitorRect = Rectangle.FromLTRB(mi.rcMonitor.Left, mi.rcMonitor.Top, mi.rcMonitor.Right, mi.rcMonitor.Bottom);
            var workArea = Rectangle.FromLTRB(mi.rcWork.Left, mi.rcWork.Top, mi.rcWork.Right, mi.rcWork.Bottom);
            var maximized = IsZoomed(hwnd);

            var target = ComputeFitTarget(windowRect, clientSize, monitorRect, workArea, hasFrame, maximized);
            if (target is null) return false;

            _attempts.TryGetValue(hwnd, out var attempts);
            if (attempts >= MaxAttemptsPerWindow) return false;
            _attempts[hwnd] = attempts + 1;

            if (maximized) ShowWindow(hwnd, SW_RESTORE);

            SetLastError(0);
            var newStyle = style & ~(WS_CAPTION | WS_THICKFRAME | WS_MINIMIZEBOX | WS_MAXIMIZEBOX | WS_SYSMENU);
            if (SetWindowLongPtrW(hwnd, GWL_STYLE, (IntPtr)newStyle) == IntPtr.Zero && Marshal.GetLastWin32Error() != 0)
            {
                _log($"无法去除游戏窗口边框（错误 {Marshal.GetLastWin32Error()}），游戏可能以更高权限运行。");
                return false;
            }

            var exStyle = (long)GetWindowLongPtrW(hwnd, GWL_EXSTYLE);
            var newExStyle = exStyle & ~(WS_EX_DLGMODALFRAME | WS_EX_WINDOWEDGE | WS_EX_CLIENTEDGE | WS_EX_STATICEDGE);
            if (newExStyle != exStyle) SetWindowLongPtrW(hwnd, GWL_EXSTYLE, (IntPtr)newExStyle);

            var t = target.Value;
            if (!SetWindowPos(hwnd, IntPtr.Zero, t.X, t.Y, t.Width, t.Height,
                    SWP_FRAMECHANGED | SWP_NOZORDER | SWP_NOOWNERZORDER | SWP_NOACTIVATE))
            {
                _log($"无法移动游戏窗口（错误 {Marshal.GetLastWin32Error()}）。");
                return false;
            }

            GetClientRect(hwnd, out var after);
            _log($"游戏窗口边框超出子会话屏幕（窗口 {windowRect.Width}x{windowRect.Height}，客户区 {clientSize.Width}x{clientSize.Height}，" +
                 $"屏幕 {monitorRect.Width}x{monitorRect.Height}），已改为无边框：客户区 {after.Right - after.Left}x{after.Bottom - after.Top} @ ({t.X},{t.Y})。");
            return true;
        }
        finally
        {
            if (previous != IntPtr.Zero) SetThreadDpiAwarenessContext(previous);
        }
    }

    /// <summary>
    /// Returns where the borderless client area should go, or null when the window already fits
    /// (or has no frame to remove).
    /// </summary>
    public static Rectangle? ComputeFitTarget(
        Rectangle windowRect, Size clientSize, Rectangle monitor, Rectangle workArea, bool hasFrame, bool isMaximized)
    {
        if (!hasFrame) return null;
        if (clientSize.Width < MinGameWindowSide || clientSize.Height < MinGameWindowSide) return null;
        if (monitor.Width <= 0 || monitor.Height <= 0) return null;

        var fits = !isMaximized &&
                   workArea.Contains(windowRect) &&
                   windowRect.Width < workArea.Width &&
                   windowRect.Height < workArea.Height;
        if (fits) return null;

        // Only full-screen sized games are touched: a smaller window that merely sits off-screen
        // is left for the game / user (its frame would fit).
        var nearFullWidth = clientSize.Width >= monitor.Width - FullWidthSlack;
        var nearFullHeight = clientSize.Height >= monitor.Height - FullHeightSlack;
        if (!isMaximized && !nearFullWidth && !nearFullHeight) return null;

        // The game either kept its full client size (frame off-screen) or shrank it to fit the
        // work area; either way it was meant to fill the screen in that dimension.
        var width = nearFullWidth || isMaximized ? monitor.Width : Math.Min(clientSize.Width, monitor.Width);
        var height = nearFullHeight || isMaximized ? monitor.Height : Math.Min(clientSize.Height, monitor.Height);
        var x = monitor.Left + (monitor.Width - width) / 2;
        var y = monitor.Top + (monitor.Height - height) / 2;
        return new Rectangle(x, y, width, height);
    }

    private IntPtr FindGameWindow()
    {
        IntPtr best = IntPtr.Zero;
        long bestArea = 0;
        var names = new Dictionary<uint, string?>();
        EnumWindows((hwnd, _) =>
        {
            if (!IsWindowVisible(hwnd) || IsIconic(hwnd) || GetWindow(hwnd, GW_OWNER) != IntPtr.Zero) return true;
            if (!GetWindowRect(hwnd, out var r)) return true;
            long area = (long)(r.Right - r.Left) * (r.Bottom - r.Top);
            if (area <= bestArea) return true;

            GetWindowThreadProcessId(hwnd, out var pid);
            if (!names.TryGetValue(pid, out var name))
                names[pid] = name = GetProcessName((int)pid);
            if (!_spec.Matches(name, GetTitle(hwnd))) return true;

            best = hwnd;
            bestArea = area;
            return true;
        }, IntPtr.Zero);
        return best;
    }

    private static string GetTitle(IntPtr hwnd)
    {
        var length = GetWindowTextLengthW(hwnd);
        if (length <= 0) return string.Empty;
        var sb = new StringBuilder(length + 1);
        GetWindowTextW(hwnd, sb, sb.Capacity);
        return sb.ToString();
    }

    private static string? GetProcessName(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return process.ProcessName + ".exe";
        }
        catch
        {
            return null;
        }
    }

    private const int GWL_STYLE = -16;
    private const int GWL_EXSTYLE = -20;
    private const long WS_CAPTION = 0x00C00000;
    private const long WS_THICKFRAME = 0x00040000;
    private const long WS_SYSMENU = 0x00080000;
    private const long WS_MINIMIZEBOX = 0x00020000;
    private const long WS_MAXIMIZEBOX = 0x00010000;
    private const long WS_EX_DLGMODALFRAME = 0x00000001;
    private const long WS_EX_WINDOWEDGE = 0x00000100;
    private const long WS_EX_CLIENTEDGE = 0x00000200;
    private const long WS_EX_STATICEDGE = 0x00020000;
    private const uint SWP_NOZORDER = 0x0004;
    private const uint SWP_NOACTIVATE = 0x0010;
    private const uint SWP_FRAMECHANGED = 0x0020;
    private const uint SWP_NOOWNERZORDER = 0x0200;
    private const int SW_RESTORE = 9;
    private const uint GW_OWNER = 4;
    private const uint MONITOR_DEFAULTTONEAREST = 2;
    private static readonly IntPtr DpiAwarenessPerMonitorV2 = new(-4);

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MONITORINFO
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
    }

    private delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr lParam);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr lParam);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(IntPtr hwnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsIconic(IntPtr hwnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsZoomed(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern IntPtr GetWindow(IntPtr hwnd, uint cmd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(IntPtr hwnd, out RECT rect);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetClientRect(IntPtr hwnd, out RECT rect);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint processId);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowTextLengthW(IntPtr hwnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowTextW(IntPtr hwnd, StringBuilder text, int maxCount);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr GetWindowLongPtrW(IntPtr hwnd, int index);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowLongPtrW(IntPtr hwnd, int index, IntPtr value);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(IntPtr hwnd, IntPtr insertAfter, int x, int y, int cx, int cy, uint flags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShowWindow(IntPtr hwnd, int cmd);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfoW(IntPtr monitor, ref MONITORINFO info);

    [DllImport("user32.dll")]
    private static extern IntPtr SetThreadDpiAwarenessContext(IntPtr dpiContext);

    [DllImport("kernel32.dll")]
    private static extern void SetLastError(uint code);
}
