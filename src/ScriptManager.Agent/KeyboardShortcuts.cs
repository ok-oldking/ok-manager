using System.Runtime.InteropServices;
using ScriptManager.Core.Services;

namespace ScriptManager.Agent;

/// <summary>
/// Presses Windows shortcuts inside the Child Session. The preview window keeps Alt+Tab and the Windows key on the
/// main desktop, so the preview's buttons ask the agent, which runs in the session, to press them there.
/// </summary>
internal static class KeyboardShortcuts
{
    private const ushort VkTab = 0x09;
    private const ushort VkControl = 0x11;
    private const ushort VkMenu = 0x12; // Alt
    private const ushort VkLWin = 0x5B;

    /// <summary>Presses <paramref name="shortcut"/>; returns an error message, or null when it was sent.</summary>
    public static string? Press(string? shortcut)
    {
        (ushort Vk, bool Extended)[] keys = shortcut switch
        {
            // Ctrl+Alt+Tab opens the switcher and keeps it open, so a window can be clicked in the preview.
            ChildSessionShortcuts.WindowSwitcher => [(VkControl, false), (VkMenu, false), (VkTab, false)],
            ChildSessionShortcuts.Start => [(VkLWin, true)],
            _ => []
        };
        if (keys.Length == 0)
            return $"未知的子会话快捷键：{shortcut}";

        var inputs = new List<INPUT>();
        foreach (var (vk, extended) in keys)
            inputs.Add(Key(vk, extended, up: false));
        for (var i = keys.Length - 1; i >= 0; i--)
            inputs.Add(Key(keys[i].Vk, keys[i].Extended, up: true));

        var array = inputs.ToArray();
        var sent = SendInput((uint)array.Length, array, Marshal.SizeOf<INPUT>());
        return sent == array.Length
            ? null
            : $"子会话快捷键 {shortcut} 发送失败（{sent}/{array.Length}，错误 {Marshal.GetLastWin32Error()}）。";
    }

    private static INPUT Key(ushort vk, bool extended, bool up) => new()
    {
        type = 1, // INPUT_KEYBOARD
        u = new InputUnion
        {
            ki = new KEYBDINPUT
            {
                wVk = vk,
                dwFlags = (extended ? 0x0001u : 0u) | (up ? 0x0002u : 0u) // KEYEVENTF_EXTENDEDKEY | KEYEVENTF_KEYUP
            }
        }
    };

    [StructLayout(LayoutKind.Sequential)]
    private struct INPUT
    {
        public uint type;
        public InputUnion u;
    }

    // Sized by MOUSEINPUT, the largest member, as SendInput expects.
    [StructLayout(LayoutKind.Explicit)]
    private struct InputUnion
    {
        [FieldOffset(0)] public MOUSEINPUT mi;
        [FieldOffset(0)] public KEYBDINPUT ki;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MOUSEINPUT
    {
        public int dx;
        public int dy;
        public uint mouseData;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KEYBDINPUT
    {
        public ushort wVk;
        public ushort wScan;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);
}
