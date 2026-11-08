using System.Runtime.InteropServices;
using System.Text;

namespace Roost.Interop;

/// <summary>
/// Raw Win32 P/Invoke. Nothing virtual-desktop specific lives here.
/// </summary>
public static class Native
{
    // ---- windows -----------------------------------------------------------

    public delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll")]
    public static extern bool EnumWindows(EnumWindowsProc callback, IntPtr lParam);

    [DllImport("user32.dll")]
    public static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    public static extern bool IsWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    public static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool ShowWindowAsync(IntPtr hWnd, int command);

    private const int SW_RESTORE = 9;

    [DllImport("user32.dll")]
    public static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

    [DllImport("user32.dll")]
    public static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    public static extern bool SetForegroundWindow(IntPtr hWnd);

    /// <summary>Restores a minimized window; a no-op for every other window.</summary>
    public static void RestoreIfMinimized(IntPtr hWnd)
    {
        if (IsIconic(hWnd))
            ShowWindowAsync(hWnd, SW_RESTORE);
    }

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int command);

    private const int SW_SHOWNOACTIVATE = 4;
    private const int SW_SHOWMINNOACTIVE = 7;

    /// <summary>
    /// Restores a minimized window WITHOUT giving it the foreground. Synchronous, so the
    /// window has its real size and content by the time this returns, which is what a
    /// PrintWindow straight afterwards needs.
    ///
    /// The point of not activating: activating a window on another virtual desktop makes
    /// Windows switch to that desktop, and activating one on this desktop would pull focus
    /// off the palette. Neither happens with SW_SHOWNOACTIVATE. Verified 2026-09-09: a
    /// minimized Chrome window on another desktop was restored, captured and re-minimized
    /// with the current desktop and the foreground window both unchanged, and nothing
    /// visible on screen because the window was cloaked the whole time.
    /// </summary>
    public static void RestoreWithoutActivating(IntPtr hWnd) => ShowWindow(hWnd, SW_SHOWNOACTIVATE);

    /// <summary>
    /// Minimizes without activating whatever is next in the Z order. SW_MINIMIZE would
    /// activate the next window, which on another desktop means switching to it.
    /// </summary>
    public static void MinimizeWithoutActivating(IntPtr hWnd) => ShowWindow(hWnd, SW_SHOWMINNOACTIVE);

    /// <summary>
    /// Raises a window to the top of the normal Z order without activating it, so it appears
    /// directly beneath any topmost window (the palette) while focus stays where it was.
    /// </summary>
    public static void BringToTopWithoutActivating(IntPtr hWnd) =>
        SetWindowPos(hWnd, IntPtr.Zero, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);

    private const uint GW_HWNDPREV = 3;

    /// <summary>The window directly above this one in the Z order, or zero at the top.</summary>
    public static IntPtr GetWindowAbove(IntPtr hWnd) => GetWindow(hWnd, GW_HWNDPREV);

    /// <summary>
    /// Puts a window back directly beneath <paramref name="above"/> in the Z order without
    /// activating anything: the undo for <see cref="BringToTopWithoutActivating"/>.
    /// </summary>
    public static void PlaceBelowWithoutActivating(IntPtr hWnd, IntPtr above) =>
        SetWindowPos(hWnd, above, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);

    [DllImport("user32.dll")]
    private static extern bool AttachThreadInput(uint attach, uint attachTo, bool attaching);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    /// <summary>
    /// Takes the foreground back after this process gave it away on purpose. Windows only
    /// honours SetForegroundWindow from the process that has the foreground or last got
    /// input; attaching to the current foreground thread's input queue for the duration of
    /// the call makes Windows treat the two as one input context. No keystrokes involved.
    /// </summary>
    public static bool ForceForeground(IntPtr hWnd)
    {
        var current = GetForegroundWindow();
        if (current == hWnd)
            return true;

        var theirs = GetWindowThreadProcessId(current, out _);
        var mine = GetCurrentThreadId();
        var attached = theirs != 0 && theirs != mine && AttachThreadInput(mine, theirs, true);

        try
        {
            return SetForegroundWindow(hWnd);
        }
        finally
        {
            if (attached)
                AttachThreadInput(mine, theirs, false);
        }
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool PostMessageW(IntPtr hWnd, uint message, IntPtr wParam, IntPtr lParam);

    private const uint WM_CLOSE = 0x0010;

    /// <summary>
    /// Asks a window to close, the way its own close button does. Posted, not sent, so an
    /// app that puts up a "save changes?" prompt does not block the caller. The app decides
    /// what happens next, which is the point: nothing is killed.
    /// </summary>
    public static bool CloseWindow(IntPtr hWnd) => PostMessageW(hWnd, WM_CLOSE, IntPtr.Zero, IntPtr.Zero);

    // ---- WinEvent hooks ---------------------------------------------------
    //
    // Used to notice when the foreground window changes, so the window that was just left
    // can have its picture taken while it is still fully drawn. Out-of-context hooks run
    // the callback on the hooking thread's message loop, so no injection into other
    // processes and no threading surprises: the WPF UI thread pumps messages.

    public delegate void WinEventProc(
        IntPtr hook, uint eventId, IntPtr hWnd, int objectId, int childId, uint thread, uint time);

    [DllImport("user32.dll")]
    public static extern IntPtr SetWinEventHook(
        uint eventMin, uint eventMax, IntPtr module, WinEventProc callback,
        uint processId, uint threadId, uint flags);

    [DllImport("user32.dll")]
    public static extern bool UnhookWinEvent(IntPtr hook);

    public const uint EVENT_SYSTEM_FOREGROUND = 0x0003;
    public const uint EVENT_SYSTEM_MINIMIZESTART = 0x0016;
    public const uint WINEVENT_OUTOFCONTEXT = 0x0000;
    public const uint WINEVENT_SKIPOWNPROCESS = 0x0002;
    public const int OBJID_WINDOW = 0;

    [DllImport("user32.dll")]
    public static extern IntPtr GetShellWindow();

    [StructLayout(LayoutKind.Sequential)]
    public struct RECT
    {
        public int Left, Top, Right, Bottom;

        public int Width => Right - Left;
        public int Height => Bottom - Top;
    }

    [DllImport("user32.dll")]
    public static extern bool GetWindowRect(IntPtr hWnd, out RECT rect);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hWnd, uint flags);

    [DllImport("shcore.dll")]
    private static extern int GetDpiForMonitor(IntPtr monitor, int type, out uint dpiX, out uint dpiY);

    private const uint MONITOR_DEFAULTTONEAREST = 2;
    private const int MDT_EFFECTIVE_DPI = 0;

    /// <summary>
    /// Scale factor of the monitor holding a window: 1.0 at 100%, 1.5 at 150%.
    ///
    /// Asked of the monitor directly rather than read off a WPF visual, because the caller
    /// needs it for a monitor the window has not been moved to yet, and WPF's own DPI only
    /// updates once the window is actually there and has pumped a message.
    /// Falls back to 1.0 if the shell cannot answer.
    /// </summary>
    public static double GetMonitorScale(IntPtr hWnd)
    {
        var monitor = MonitorFromWindow(hWnd, MONITOR_DEFAULTTONEAREST);

        if (monitor == IntPtr.Zero
            || GetDpiForMonitor(monitor, MDT_EFFECTIVE_DPI, out _, out var dpiY) != 0
            || dpiY == 0)
            return 1.0;

        return dpiY / 96.0;
    }

    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool SetWindowPos(
        IntPtr hWnd, IntPtr insertAfter, int x, int y, int cx, int cy, uint flags);

    public const uint SWP_NOSIZE = 0x0001;
    public const uint SWP_NOMOVE = 0x0002;
    public const uint SWP_NOZORDER = 0x0004;
    public const uint SWP_NOACTIVATE = 0x0010;

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int GetWindowTextW(IntPtr hWnd, StringBuilder text, int maxCount);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int GetClassNameW(IntPtr hWnd, StringBuilder text, int maxCount);

    public static string GetWindowTitle(IntPtr hWnd)
    {
        var sb = new StringBuilder(512);
        var n = GetWindowTextW(hWnd, sb, sb.Capacity);
        return n > 0 ? sb.ToString() : string.Empty;
    }

    public static string GetWindowClass(IntPtr hWnd)
    {
        var sb = new StringBuilder(256);
        var n = GetClassNameW(hWnd, sb, sb.Capacity);
        return n > 0 ? sb.ToString() : string.Empty;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr GetWindowLongPtrW(IntPtr hWnd, int index);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr GetWindow(IntPtr hWnd, uint command);

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(IntPtr hWnd, int attribute, out int value, int size);

    private const int GWL_EXSTYLE = -20;
    private const long WS_EX_TOOLWINDOW = 0x00000080;
    private const uint GW_OWNER = 4;

    /// <summary>DWMWA_CLOAKED. Non-zero means the window is hidden by the shell.</summary>
    private const int DWMWA_CLOAKED = 14;

    /// <summary>
    /// Structural test for "a window the user would recognise as theirs": visible, titled,
    /// top-level, not a tool window, not owned by another window, not the shell.
    ///
    /// Deliberately does NOT consider DWM cloaking. Cloaking cannot be judged without
    /// knowing which desktop the window is on, because Windows cloaks every window that
    /// sits on a virtual desktop other than the current one. Filtering on cloaked alone
    /// makes every other desktop look empty. See <see cref="IsCloaked"/>.
    /// </summary>
    public static bool IsUserWindow(IntPtr hWnd)
    {
        if (hWnd == IntPtr.Zero || hWnd == GetShellWindow())
            return false;

        if (!IsWindowVisible(hWnd))
            return false;

        if (GetWindowTitle(hWnd).Length == 0)
            return false;

        // Tool windows are palettes and helpers; they never appear in Alt-Tab.
        var exStyle = GetWindowLongPtrW(hWnd, GWL_EXSTYLE).ToInt64();
        if ((exStyle & WS_EX_TOOLWINDOW) != 0)
            return false;

        // Owned windows are dialogs and popups belonging to another window. Counting both
        // would double-count one application window the user sees as one thing.
        if (GetWindow(hWnd, GW_OWNER) != IntPtr.Zero)
            return false;

        return true;
    }

    /// <summary>
    /// Whether DWM is hiding this window, and why (0 when it is not).
    ///
    /// The value is a bit field: 1 the app cloaked itself, 2 the shell cloaked it,
    /// 4 inherited from an owner. The shell bit is doing double duty, which is the trap:
    /// it means both "this window is on another virtual desktop" (a perfectly real window)
    /// and "this is a suspended UWP app" (a ghost that should not be counted).
    ///
    /// The usable rule is therefore positional, not absolute: a window that is cloaked
    /// while sitting on the CURRENT desktop is a ghost, because a real window there would
    /// be on screen. A cloaked window on any other desktop is just off-screen.
    ///
    /// A failed DWM call reports 0, so an unexpected error cannot silently empty the list.
    /// </summary>
    public static int IsCloaked(IntPtr hWnd) =>
        DwmGetWindowAttribute(hWnd, DWMWA_CLOAKED, out var cloaked, sizeof(int)) == 0 ? cloaked : 0;

    /// <summary>
    /// Top-level windows the user would recognise as theirs, front to back.
    /// </summary>
    public static List<IntPtr> GetUserWindows()
    {
        var result = new List<IntPtr>();

        EnumWindows((hWnd, _) =>
        {
            if (IsUserWindow(hWnd))
                result.Add(hWnd);
            return true;
        }, IntPtr.Zero);

        return result;
    }

    /// <summary>
    /// Visible top-level windows with a title, excluding the shell window itself.
    /// Deliberately not filtering further: callers decide what counts.
    /// </summary>
    public static List<IntPtr> GetTopLevelWindows()
    {
        var shell = GetShellWindow();
        var result = new List<IntPtr>();

        EnumWindows((hWnd, _) =>
        {
            if (hWnd != shell && IsWindowVisible(hWnd) && GetWindowTitle(hWnd).Length > 0)
                result.Add(hWnd);
            return true;
        }, IntPtr.Zero);

        return result;
    }

    // ---- icons and pixels --------------------------------------------------

    private const uint WM_GETICON = 0x007F;

    /// <summary>ICON_SMALL, ICON_BIG, ICON_SMALL2. Asked in that quality order.</summary>
    private static readonly IntPtr[] IconSizes = [1, 2, 0];

    private const int GCLP_HICON = -14;
    private const int GCLP_HICONSM = -34;

    private const uint SMTO_ABORTIFHUNG = 0x0002;

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SendMessageTimeoutW(
        IntPtr hWnd, uint message, IntPtr wParam, IntPtr lParam,
        uint flags, uint timeoutMs, out IntPtr result);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr GetClassLongPtrW(IntPtr hWnd, int index);

    /// <summary>
    /// The window's own icon, or IntPtr.Zero. The handle belongs to the owning application,
    /// so it must not be destroyed.
    ///
    /// WM_GETICON is a synchronous message to another process, so it goes through
    /// SendMessageTimeout: a hung app would otherwise block whoever asked for the icon
    /// until it woke up, which for a palette means a visible freeze.
    /// </summary>
    public static IntPtr GetWindowIcon(IntPtr hWnd)
    {
        foreach (var size in IconSizes)
        {
            if (SendMessageTimeoutW(hWnd, WM_GETICON, size, IntPtr.Zero,
                    SMTO_ABORTIFHUNG, 120, out var icon) != IntPtr.Zero
                && icon != IntPtr.Zero)
                return icon;
        }

        // Class icons are read straight out of the window class, with no message to the
        // owning thread, so they still answer when the app is busy.
        foreach (var index in new[] { GCLP_HICON, GCLP_HICONSM })
        {
            var icon = GetClassLongPtrW(hWnd, index);
            if (icon != IntPtr.Zero)
                return icon;
        }

        return IntPtr.Zero;
    }

    [DllImport("user32.dll")]
    private static extern bool PrintWindow(IntPtr hWnd, IntPtr hdc, uint flags);

    /// <summary>
    /// PW_RENDERFULLCONTENT. Without it anything drawing through DirectComposition
    /// (Chrome, Electron, Terminal, most modern apps) prints as an empty rectangle.
    /// </summary>
    private const uint PW_RENDERFULLCONTENT = 0x00000002;

    /// <summary>Renders a window into a device context. False if the app declined to draw.</summary>
    public static bool RenderWindow(IntPtr hWnd, IntPtr hdc) =>
        PrintWindow(hWnd, hdc, PW_RENDERFULLCONTENT);

    // ---- synthetic keystrokes ---------------------------------------------
    //
    // Used for the operations that have no stable API: creating and closing
    // desktops, switching as a fallback when COM SwitchDesktop is unavailable, and
    // bringing a background Obsidian tab to the front.

    public const ushort VK_TAB = 0x09;
    public const ushort VK_SHIFT = 0x10;
    public const ushort VK_CONTROL = 0x11;
    public const ushort VK_LWIN = 0x5B;
    public const ushort VK_LEFT = 0x25;
    public const ushort VK_RIGHT = 0x27;
    public const ushort VK_D = 0x44;
    public const ushort VK_F4 = 0x73;

    private const uint INPUT_KEYBOARD = 1;
    private const uint KEYEVENTF_KEYUP = 0x0002;

    [StructLayout(LayoutKind.Sequential)]
    private struct MOUSEINPUT
    {
        public int dx, dy;
        public uint mouseData, dwFlags, time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KEYBDINPUT
    {
        public ushort wVk, wScan;
        public uint dwFlags, time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct HARDWAREINPUT
    {
        public uint uMsg;
        public ushort wParamL, wParamH;
    }

    // Explicit union so the struct size matches native INPUT (40 bytes on x64).
    // MOUSEINPUT is the largest member and therefore sets the size.
    [StructLayout(LayoutKind.Explicit)]
    private struct InputUnion
    {
        [FieldOffset(0)] public MOUSEINPUT mi;
        [FieldOffset(0)] public KEYBDINPUT ki;
        [FieldOffset(0)] public HARDWAREINPUT hi;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct INPUT
    {
        public uint type;
        public InputUnion u;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint count, INPUT[] inputs, int size);

    private static INPUT Key(ushort vk, bool up) => new()
    {
        type = INPUT_KEYBOARD,
        u = new InputUnion { ki = new KEYBDINPUT { wVk = vk, dwFlags = up ? KEYEVENTF_KEYUP : 0 } }
    };

    /// <summary>
    /// Presses modifiers + key, then releases in reverse order, in a single
    /// SendInput batch so nothing can interleave.
    /// </summary>
    public static void SendChord(ushort key, params ushort[] modifiers)
    {
        var inputs = new List<INPUT>();

        foreach (var m in modifiers)
            inputs.Add(Key(m, up: false));

        inputs.Add(Key(key, up: false));
        inputs.Add(Key(key, up: true));

        for (var i = modifiers.Length - 1; i >= 0; i--)
            inputs.Add(Key(modifiers[i], up: true));

        var arr = inputs.ToArray();
        var sent = SendInput((uint)arr.Length, arr, Marshal.SizeOf<INPUT>());

        if (sent != arr.Length)
            throw new InvalidOperationException(
                $"SendInput sent {sent}/{arr.Length} events, last error {Marshal.GetLastWin32Error()}");
    }
}
