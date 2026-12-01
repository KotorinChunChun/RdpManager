using System.Runtime.InteropServices;

namespace RdpManager.Windows;

internal sealed class FocusReleaseShortcut(Func<SessionWindow?> remoteWithFocus, Control dispatch,
    Func<Form?> foregroundFullScreen, Action<Form> leaveFullScreen) : IDisposable
{
    private const int LowLevelKeyboardHook = 13;
    private readonly AltCtrlGesture _gesture = new();
    private SessionWindow? _session;
    private NativeInput.HookProcedure? _callback;
    private nint _hook;
    private bool _fullScreenKeyDown;

    internal void Refresh()
    {
        // Install after the RDP control so we can observe modifier releases even when its keyboard hook handles them.
        Dispose();
        _callback = ObserveKey;
        _hook = NativeInput.SetWindowsHookEx(LowLevelKeyboardHook, _callback, NativeInput.GetModuleHandle(null), 0);
    }

    private nint ObserveKey(int code, nint message, nint data)
    {
        if (code == 0)
        {
            var key = (Keys)Marshal.ReadInt32(data);
            bool released = message is 0x0101 or 0x0105;
            if (key == Keys.F10)
            {
                if (_fullScreenKeyDown)
                {
                    _fullScreenKeyDown = !released;
                    return 1;
                }
                if (!released && NativeInput.IsControlAltPressed() && !dispatch.IsDisposed &&
                    foregroundFullScreen() is { } window)
                {
                    _fullScreenKeyDown = true;
                    _gesture.Reset();
                    dispatch.BeginInvoke(() =>
                    {
                        if (foregroundFullScreen() == window)
                            leaveFullScreen(window);
                    });
                    return 1;
                }
            }
            SessionWindow? session = remoteWithFocus();
            if (session != _session)
            {
                _session = session;
                _gesture.Reset();
            }
            if (session is not null)
            {
                if (_gesture.Observe(key, released, NativeInput.HasOtherModifier()) && !dispatch.IsDisposed)
                {
                    dispatch.BeginInvoke(() =>
                    {
                        if (remoteWithFocus() == session)
                            session.FocusLocally();
                    });
                }
            }
        }
        return NativeInput.CallNextHookEx(0, code, message, data);
    }

    public void Dispose()
    {
        if (_hook != 0)
            NativeInput.UnhookWindowsHookEx(_hook);
        _hook = 0;
        _session = null;
        _fullScreenKeyDown = false;
        _gesture.Reset();
    }
}

internal sealed class AltCtrlGesture
{
    private const int Control = 3;
    private const int Alt = 12;
    private int _held;
    private bool _paired;
    private bool _usedWithOtherKey;

    internal bool Observe(Keys key, bool released, bool otherModifier = false)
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
            if (!released && _held != 0)
                _usedWithOtherKey = true;
            return false;
        }
        if (!released)
        {
            _held |= modifier;
            _paired |= (_held & Control) != 0 && (_held & Alt) != 0;
            _usedWithOtherKey |= otherModifier;
            return false;
        }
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
        _paired = false;
        _usedWithOtherKey = false;
    }
}

internal readonly record struct KeyboardScan(Keys VirtualKey, int ScanCode);

internal static class NativeInput
{
    internal static bool IsFocusWithin(nint root, nint focus) => root != 0 && focus != 0 &&
        (root == focus || IsChild(root, focus));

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

    internal static bool IsControlAltPressed() =>
        GetAsyncKeyState((int)Keys.ControlKey) < 0 && GetAsyncKeyState((int)Keys.Menu) < 0 && !HasOtherModifier();

    internal static void PostChord(nint focusedWindow, ReadOnlySpan<KeyboardScan> chord)
    {
        foreach (KeyboardScan key in chord)
            PostKey(focusedWindow, key, false);
        for (int i = chord.Length - 1; i >= 0; i--)
            PostKey(focusedWindow, chord[i], true);
    }

    private static void PostKey(nint target, KeyboardScan key, bool release)
    {
        int flags = (key.ScanCode << 16) | 1;
        if (release)
            flags |= unchecked((int)0xc0000000);
        if (!PostMessage(target, release ? 0x0101u : 0x0100u, (nint)key.VirtualKey, flags))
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

    [DllImport("user32.dll")]
    private static extern bool IsChild(nint parent, nint child);

    [DllImport("user32.dll")]
    private static extern bool GetGUIThreadInfo(uint thread, ref GuiThreadInfo info);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int key);

    [DllImport("user32.dll", EntryPoint = "PostMessageW")]
    private static extern bool PostMessage(nint window, uint message, nint wParam, nint lParam);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    internal static extern nint GetModuleHandle(string? module);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    internal static extern nint SetWindowsHookEx(int type, HookProcedure hook, nint module, uint thread);

    [DllImport("user32.dll")]
    internal static extern bool UnhookWindowsHookEx(nint hook);

    [DllImport("user32.dll")]
    internal static extern nint CallNextHookEx(nint hook, int code, nint message, nint data);
}
