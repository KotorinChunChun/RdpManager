using System.Runtime.InteropServices;
using RdpManager.RemoteDesktop;

namespace RdpManager.Windows;

internal sealed class FocusReleaseShortcut(Func<SessionWindow?> remoteWithFocus, Control dispatch,
    Func<Form?> foregroundFullScreen, Action<Form> leaveFullScreen) : IDisposable
{
    private const int LowLevelKeyboardHook = 13;
    private readonly AltCtrlGesture _gesture = new();
    private readonly HashSet<Keys> _otherKeysDown = [];
    private readonly Dictionary<int, DualMonitorView> _forwardedKeys = [];
    private SessionWindow? _session;
    private NativeInput.HookProcedure? _callback;
    private nint _hook;
    private bool _fullScreenKeyDown;
    internal Func<Keys, bool, bool>? LanWindowsKey { get; set; }

    internal void Refresh()
    {
        // Install after the RDP control so we can observe modifier releases even when its keyboard hook handles them.
        Uninstall();
        _callback = ObserveKey;
        _hook = NativeInput.SetWindowsHookEx(LowLevelKeyboardHook, _callback, NativeInput.GetModuleHandle(null), 0);
    }

    private nint ObserveKey(int code, nint message, nint data)
    {
        if (code == 0)
        {
            var key = (Keys)Marshal.ReadInt32(data);
            bool released = message is 0x0101 or 0x0105;
            // Win is intercepted by the local shell before the usual KeyDown.
            // The LAN view is eligible only after its picture has been clicked.
            if (key is Keys.LWin or Keys.RWin && LanWindowsKey?.Invoke(key, released) == true)
                return 1;
            SessionWindow? session = remoteWithFocus();
            if (session != _session)
            {
                _session = session;
                _gesture.Reset();
                _otherKeysDown.Clear();
                if (session is not null)
                    NativeInput.ReadOtherKeysDown(_otherKeysDown);
            }
            if (session is not null && NativeInput.IsOtherKeyboardKey(key))
            {
                if (released)
                    _otherKeysDown.Remove(key);
                else
                    _otherKeysDown.Add(key);
            }
            bool releaseFocus = session is not null && _gesture.Observe(key, released, _otherKeysDown.Count != 0) &&
                session.ReleaseFocusWithAltCtrl;
            var redirect = session?.KeyboardRedirectView;
            if (key == Keys.F10)
            {
                if (_fullScreenKeyDown)
                {
                    _fullScreenKeyDown = !released;
                    return 1;
                }
                bool controlsHeld = redirect is null ? NativeInput.IsControlAltPressed() :
                    _gesture.ControlAltHeld && !_otherKeysDown.Overlaps([Keys.LShiftKey, Keys.RShiftKey, Keys.LWin, Keys.RWin]);
                if (!released && controlsHeld && !dispatch.IsDisposed &&
                    foregroundFullScreen() is { } window)
                {
                    _fullScreenKeyDown = true;
                    dispatch.BeginInvoke(() =>
                    {
                        if (foregroundFullScreen() == window)
                            leaveFullScreen(window);
                    });
                    return 1;
                }
            }
            int scan = NativeInput.KeyboardHookScan(key, Marshal.ReadInt32(data, 4), Marshal.ReadInt32(data, 8));
            bool redirected = scan != 0 && RouteKey(redirect, key, scan, released);

            if (releaseFocus && session is not null && !dispatch.IsDisposed)
            {
                dispatch.BeginInvoke(() =>
                {
                    if (remoteWithFocus() == session)
                        session.FocusLocally();
                });
            }
            if (redirected)
                return 1;
        }
        return NativeInput.CallNextHookEx(0, code, message, data);
    }

    private bool RouteKey(DualMonitorView? view, Keys key, int scan, bool released)
    {
        if (_forwardedKeys.TryGetValue(scan, out var owner))
        {
            if (released)
                _forwardedKeys.Remove(scan);
            if (released || view == owner)
                owner.QueueKeyboardInput(scan, released);
            return true;
        }
        // During the hook callback the asynchronous state still describes the previous event.
        // Leave any key that was already held on the local PC with its original input target.
        if (released || view is null || NativeInput.KeyWasAlreadyDown(key) || !view.QueueKeyboardInput(scan, released: false))
            return false;
        _forwardedKeys.Add(scan, view);
        return true;
    }

    private void Uninstall()
    {
        if (_hook != 0)
            NativeInput.UnhookWindowsHookEx(_hook);
        _hook = 0;
    }

    public void Dispose()
    {
        Uninstall();
        _session = null;
        _fullScreenKeyDown = false;
        _gesture.Reset();
        _otherKeysDown.Clear();
        _forwardedKeys.Clear();
    }
}

internal sealed class AltCtrlGesture
{
    private const int Control = 3;
    private const int Alt = 12;
    private int _held;
    private int _participating;
    private bool _paired;
    private bool _usedWithOtherKey;

    internal bool ControlAltHeld => (_held & Control) != 0 && (_held & Alt) != 0;

    internal static bool IsModifier(Keys key) => key is >= Keys.LControlKey and <= Keys.RMenu;

    internal bool Observe(Keys key, bool released, bool otherKeyDown = false)
    {
        int modifier = key switch
        {
            Keys.LControlKey => 1,
            Keys.RControlKey => 2,
            Keys.LMenu => 4,
            Keys.RMenu => 8,
            _ => 0
        };
        if (modifier == 0)
        {
            if (_held != 0)
                _usedWithOtherKey = true;
            return false;
        }
        if (!released)
        {
            int group = (modifier & Control) != 0 ? Control : Alt;
            _usedWithOtherKey |= otherKeyDown || (_participating & group & ~modifier) != 0;
            _participating |= modifier;
            _held |= modifier;
            _paired |= (_held & Control) != 0 && (_held & Alt) != 0;
            return false;
        }
        if ((_held & modifier) == 0)
        {
            // ActiveX can return the same modifier release through the hook a second time.
            _usedWithOtherKey |= _held != 0 && (_participating & modifier) == 0;
            return false;
        }
        _usedWithOtherKey |= otherKeyDown;
        _held &= ~modifier;
        if (_held != 0)
            return false;

        bool releaseFocus = _paired && !_usedWithOtherKey;
        Reset();
        return releaseFocus;
    }

    internal void Reset()
    {
        _held = 0;
        _participating = 0;
        _paired = false;
        _usedWithOtherKey = false;
    }
}

internal readonly record struct KeyboardScan(Keys VirtualKey, int ScanCode);

internal static class NativeInput
{
    internal static KeyboardScan ScanFor(Keys key)
    {
        uint mapped = MapVirtualKeyW((uint)key, 4);
        if (mapped == 0 || (mapped & 0xff00) == 0xe100)
            throw new InvalidDataException($"このキーは送信できません。{key}");
        // The navigation keys use extended scans even when the active layout maps them to keypad scans.
        bool extended = (mapped & 0xff00) == 0xe000 || key is Keys.PageUp or Keys.PageDown or Keys.Home or
            Keys.End or Keys.Left or Keys.Right or Keys.Up or Keys.Down or Keys.Insert or Keys.Delete or Keys.Snapshot;
        return new KeyboardScan(key, (int)(mapped & 0xff) | (extended ? 0x100 : 0));
    }

    internal static bool IsFocusWithin(nint root, nint focus) => root != 0 && focus != 0 &&
        (root == focus || IsChild(root, focus));

    internal static void FocusInputWindow(nint window)
    {
        if (FocusedWindow != window)
            _ = SetFocus(window);
    }

    [DllImport("user32.dll")]
    private static extern nint SetFocus(nint window);

    internal static nint FocusedWindow
    {
        get
        {
            var info = new GuiThreadInfo { Size = (uint)Marshal.SizeOf<GuiThreadInfo>() };
            return GetGUIThreadInfo(0, ref info) ? info.Focus : 0;
        }
    }

    internal static bool HasOtherModifier() =>
        GetAsyncKeyState((int)Keys.ShiftKey) < 0 || GetAsyncKeyState((int)Keys.LWin) < 0 ||
        GetAsyncKeyState((int)Keys.RWin) < 0;

    internal static bool IsOtherKeyboardKey(Keys key) =>
        key == Keys.Cancel || key is >= Keys.Back and <= (Keys)0xfe &&
        key is not (Keys.ShiftKey or Keys.ControlKey or Keys.Menu) && !AltCtrlGesture.IsModifier(key);

    internal static void ReadOtherKeysDown(HashSet<Keys> held)
    {
        const uint VirtualKeyToScanCode = 4;
        // Seed at focus entry only. IME state codes without a scan code are not held keys.
        for (int key = (int)Keys.Cancel; key <= 0xfe; key++)
        {
            if (IsOtherKeyboardKey((Keys)key) && GetAsyncKeyState(key) < 0 && MapVirtualKeyW((uint)key, VirtualKeyToScanCode) != 0)
                held.Add((Keys)key);
        }
    }

    internal static bool IsControlAltPressed() =>
        GetAsyncKeyState((int)Keys.ControlKey) < 0 && GetAsyncKeyState((int)Keys.Menu) < 0 && !HasOtherModifier();

    internal static bool KeyWasAlreadyDown(Keys key) => GetAsyncKeyState((int)key) < 0;

    internal static int KeyboardHookScan(Keys key, int scan, int flags) => key switch
    {
        // With Alt held, Windows may report the same key as the legacy SysRq scan.
        Keys.Snapshot => 0xe037,
        Keys.Packet or Keys.ProcessKey or Keys.Pause => 0,
        // Let lock keys toggle the local state too; the focused view forwards them and lock sync stays consistent.
        Keys.NumLock or Keys.CapsLock or Keys.Scroll => 0,
        _ when scan == 0x36 && key is Keys.RShiftKey or Keys.ShiftKey => 0x36,
        _ when scan is > 0 and <= 0xff => (flags & 1) == 0 ? scan : 0xe000 | scan,
        _ => 0
    };

    internal static int KeyMessageScan(Keys key, int details)
    {
        int scan = (details >> 16) & 0xff;
        // Pause needs the E1 prefix, and its plain 0x45 scan would toggle NumLock on the remote PC.
        if (scan == 0 || key == Keys.Pause)
            return 0;
        if (scan == 0x36 && key is Keys.RShiftKey or Keys.ShiftKey) return scan;
        // Windows flags NumLock as extended, but RDP expects the plain 0x45 make code.
        return (details & 0x01000000) != 0 && key != Keys.NumLock ? 0xe000 | scan : scan;
    }

    // Bits follow the RDP synchronize event: scroll, num, caps and kana lock.
    internal static int LockKeyFlags() =>
        (GetKeyState((int)Keys.Scroll) & 1) | (GetKeyState((int)Keys.NumLock) & 1) << 1 |
        (GetKeyState((int)Keys.CapsLock) & 1) << 2 | (GetKeyState((int)Keys.KanaMode) & 1) << 3;

    // Type, subtype, function key count and input locale, as the Windows RDP client reports them to the server.
    internal static string KeyboardDescription()
    {
        var name = new System.Text.StringBuilder(9);
        uint layout = GetKeyboardLayoutName(name) && uint.TryParse(name.ToString(),
            System.Globalization.NumberStyles.HexNumber, null, out uint parsed) ? parsed : 0;
        // IME layout identifiers are not keyboard layouts; report the language as the RDP client does.
        if ((layout & 0xf0000000) == 0xe0000000)
            layout &= 0xffff;
        return FormattableString.Invariant($"{GetKeyboardType(0)},{GetKeyboardType(1)},{GetKeyboardType(2)},{layout:x8}");
    }

    [DllImport("user32.dll")]
    private static extern short GetKeyState(int key);

    [DllImport("user32.dll")]
    private static extern int GetKeyboardType(int type);

    [DllImport("user32.dll", EntryPoint = "GetKeyboardLayoutNameW", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetKeyboardLayoutName(System.Text.StringBuilder name);

    internal static void PostChord(nint focusedWindow, ReadOnlySpan<KeyboardScan> chord)
    {
        bool alt = false;
        int pressed = 0;
        try
        {
            foreach (KeyboardScan key in chord)
            {
                PostKey(focusedWindow, key, release: false, alt);
                pressed++;
                alt |= IsAlt(key.VirtualKey);
            }
        }
        finally
        {
            for (int index = pressed - 1; index >= 0; index--)
            {
                KeyboardScan key = chord[index];
                PostKey(focusedWindow, key, release: true, alt);
                if (IsAlt(key.VirtualKey))
                    alt = false;
            }
        }
    }

    private static bool IsAlt(Keys key) => key is Keys.Menu or Keys.LMenu or Keys.RMenu;

    internal static void PostKey(nint target, KeyboardScan key, bool release, bool? altDown = null)
    {
        bool systemKey = altDown is not null && (altDown.Value || IsAlt(key.VirtualKey));
        int flags = (key.ScanCode << 16) | 1;
        if (altDown == true)
            flags |= 0x20000000;
        if (release)
            flags |= unchecked((int)0xc0000000);
        uint message = (systemKey ? 0x0104u : 0x0100u) + (release ? 1u : 0u);
        if (!PostMessage(target, message, (nint)key.VirtualKey, flags))
            throw new InvalidOperationException("接続先の入力ウィンドウにキーを送れません。");
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct GuiThreadInfo
    {
        internal uint Size, Flags;
        internal nint Active, Focus, Capture, MenuOwner, MoveSize, Caret;
        internal int Left, Top, Right, Bottom;
    }

    internal delegate nint HookProcedure(int code, nint message, nint data);

    [DllImport("user32.dll")]
    internal static extern nint GetForegroundWindow();

    [DllImport("user32.dll")]
    internal static extern nint WindowFromPoint(Point point);

    // Unlike FocusedWindow, this does not depend on which application is in front.
    [DllImport("user32.dll")]
    internal static extern nint GetFocus();

    [DllImport("imm32.dll")]
    internal static extern nint ImmAssociateContext(nint window, nint context);

    [DllImport("user32.dll")]
    private static extern bool IsChild(nint parent, nint child);

    [DllImport("user32.dll")]
    private static extern bool GetGUIThreadInfo(uint thread, ref GuiThreadInfo info);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int key);

    [DllImport("user32.dll")]
    private static extern uint MapVirtualKeyW(uint code, uint mapType);

    [DllImport("user32.dll", EntryPoint = "PostMessageW")]
    internal static extern bool PostMessage(nint window, uint message, nint wParam, nint lParam);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    internal static extern nint GetModuleHandle(string? module);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    internal static extern nint SetWindowsHookEx(int type, HookProcedure hook, nint module, uint thread);

    [DllImport("user32.dll")]
    internal static extern bool UnhookWindowsHookEx(nint hook);

    [DllImport("user32.dll")]
    internal static extern nint CallNextHookEx(nint hook, int code, nint message, nint data);
}
