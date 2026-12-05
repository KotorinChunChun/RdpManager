using System.Runtime.InteropServices;
using RdpManager.RemoteDesktop;
using RdpManager.Windows;

namespace RdpManager.Sharing;

internal sealed class RdpSharedInput(Control view, Func<bool> connected, Func<Point, nint> hitTest,
    Action<nint>? focusInput = null)
{
    private readonly Dictionary<string, (nint Window, KeyboardScan Key)> _keys = [];
    private readonly HashSet<int> _buttons = [];
    private nint _pointerWindow;
    private Point _lastPoint;
    private nint _keyboardWindow;

    internal RdpSharedInput(RdpView view) : this(view, () => view.IsConnected, NativeInput.WindowFromPoint,
        NativeInput.FocusInputWindow) { }

    internal void Apply(SharedInput input, Rectangle viewport)
    {
        if (input.Kind == "release")
        {
            Release();
            return;
        }
        if (input.Kind == "key" && !input.Pressed && _keys.Remove(input.Code!, out var held))
        {
            if (Owns(held.Window))
                NativeInput.PostKey(held.Window, held.Key, release: true);
            return;
        }
        if (!connected())
            return;
        if (input.Kind == "key")
        {
            Key(input, viewport);
            return;
        }
        var point = new Point(viewport.X + (int)(input.X * viewport.Width),
            viewport.Y + (int)(input.Y * viewport.Height));
        nint hit = _buttons.Count > 0 ? _pointerWindow : hitTest(point);
        if (!Owns(hit))
        {
            Release();
            return;
        }
        _pointerWindow = _keyboardWindow = hit;
        _lastPoint = point;
        switch (input.Kind)
        {
            case "move":
                PostPointer(hit, 0x0200, point);
                break;
            case "button":
                if (input.Pressed && _buttons.Count == 0)
                    focusInput?.Invoke(hit);
                if (input.Pressed ? _buttons.Add(input.Button) : _buttons.Remove(input.Button))
                    PostPointer(hit, ButtonMessage(input.Button, input.Pressed), point);
                break;
            case "wheel":
                PostPointer(hit, input.Horizontal ? 0x020eu : 0x020au, point, input.Delta);
                break;
        }
    }

    internal void Release()
    {
        foreach (var button in _buttons.ToArray())
        {
            _buttons.Remove(button);
            if (Owns(_pointerWindow))
                PostPointer(_pointerWindow, ButtonMessage(button, false), _lastPoint);
        }
        foreach (var held in _keys.Values.Reverse())
        {
            if (Owns(held.Window))
            {
                try { NativeInput.PostKey(held.Window, held.Key, release: true); }
                catch (InvalidOperationException) { }
            }
        }
        _keys.Clear();
        _keyboardWindow = _pointerWindow = 0;
    }

    private void Key(SharedInput input, Rectangle viewport)
    {
        if (!input.Pressed || input.Code is not string code || ScanFor(code) is not KeyboardScan key)
            return;
        nint focus = NativeInput.FocusedWindow;
        nint target = Owns(focus) ? focus : Owns(_keyboardWindow) ? _keyboardWindow :
            hitTest(new Point(viewport.Left + viewport.Width / 2, viewport.Top + viewport.Height / 2));
        if (_keys.TryGetValue(code, out var held))
            target = held.Window;
        if (!Owns(target))
            return;
        if (!Owns(focus))
            focusInput?.Invoke(target);
        NativeInput.PostKey(target, key, release: false);
        _keys[code] = (target, key);
    }

    private bool Owns(nint target) => view.IsHandleCreated && target != view.Handle &&
        NativeInput.IsFocusWithin(view.Handle, target);

    private void PostPointer(nint target, uint message, Point point, int delta = 0)
    {
        if (delta == 0 && !ScreenToClient(target, ref point))
            return;
        int flags = (_buttons.Contains(0) ? 1 : 0) | (_buttons.Contains(2) ? 2 : 0) |
            (_keys.ContainsKey("ShiftLeft") || _keys.ContainsKey("ShiftRight") ? 4 : 0) |
            (_keys.ContainsKey("ControlLeft") || _keys.ContainsKey("ControlRight") ? 8 : 0) |
            (_buttons.Contains(1) ? 16 : 0);
        NativeInput.PostMessage(target, message, (nint)((delta << 16) | flags),
            (nint)((point.Y << 16) | (point.X & 0xffff)));
    }

    private static uint ButtonMessage(int button, bool pressed) => (button, pressed) switch
    {
        (0, true) => 0x0201, (0, false) => 0x0202,
        (1, true) => 0x0207, (1, false) => 0x0208,
        (2, true) => 0x0204, _ => 0x0205
    };

    internal static KeyboardScan? ScanFor(string code)
    {
        Keys key;
        if (code is ['K', 'e', 'y', >= 'A' and <= 'Z'])
            key = (Keys)code[3];
        else if (code is ['D', 'i', 'g', 'i', 't', >= '0' and <= '9'])
            key = (Keys)code[5];
        else if (code.Length is 2 or 3 && code[0] == 'F' && uint.TryParse(code.AsSpan(1), out uint function) &&
            function is >= 1 and <= 12)
            key = Keys.F1 + (int)function - 1;
        else if (code is ['N', 'u', 'm', 'p', 'a', 'd', >= '0' and <= '9'])
            key = Keys.NumPad0 + code[6] - '0';
        else
        {
            key = code switch
            {
                "Enter" or "NumpadEnter" => Keys.Enter, "Escape" => Keys.Escape, "Tab" => Keys.Tab,
                "Space" => Keys.Space, "Backspace" => Keys.Back, "Delete" => Keys.Delete,
                "Insert" => Keys.Insert, "Home" => Keys.Home, "End" => Keys.End,
                "PageUp" => Keys.PageUp, "PageDown" => Keys.PageDown, "ArrowLeft" => Keys.Left,
                "ArrowRight" => Keys.Right, "ArrowUp" => Keys.Up, "ArrowDown" => Keys.Down,
                "ShiftLeft" => Keys.LShiftKey, "ShiftRight" => Keys.RShiftKey,
                "ControlLeft" => Keys.LControlKey, "ControlRight" => Keys.RControlKey,
                "AltLeft" => Keys.LMenu, "AltRight" => Keys.RMenu,
                "MetaLeft" => Keys.LWin, "MetaRight" => Keys.RWin, "ContextMenu" => Keys.Apps,
                "CapsLock" => Keys.CapsLock, "NumLock" => Keys.NumLock,
                "Backquote" => Keys.Oemtilde, "Minus" => Keys.OemMinus, "Equal" => Keys.Oemplus,
                "BracketLeft" => Keys.OemOpenBrackets, "BracketRight" => Keys.OemCloseBrackets,
                "Backslash" => Keys.OemPipe, "Semicolon" => Keys.OemSemicolon, "Quote" => Keys.OemQuotes,
                "Comma" => Keys.Oemcomma, "Period" => Keys.OemPeriod, "Slash" => Keys.OemQuestion,
                "IntlBackslash" or "IntlRo" => Keys.OemBackslash, "IntlYen" => Keys.OemPipe,
                "NumpadAdd" => Keys.Add, "NumpadSubtract" => Keys.Subtract, "NumpadMultiply" => Keys.Multiply,
                "NumpadDivide" => Keys.Divide, "NumpadDecimal" => Keys.Decimal,
                _ => Keys.None
            };
        }
        if (key == Keys.None)
            return null;
        int mapped = (int)MapVirtualKey((uint)key, 4);
        bool extended = (mapped & 0xff00) != 0 || code is "NumpadEnter" or "NumpadDivide" or
            "ArrowLeft" or "ArrowRight" or "ArrowUp" or "ArrowDown" or "Insert" or "Delete" or
            "Home" or "End" or "PageUp" or "PageDown" or "ControlRight" or "AltRight" or "MetaLeft" or "MetaRight" or "ContextMenu";
        int scan = (mapped & 0xff) | (extended ? 0x100 : 0);
        return mapped != 0 ? new KeyboardScan(key, scan) : null;
    }

    [DllImport("user32.dll")]
    private static extern uint MapVirtualKey(uint code, uint mapType);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ScreenToClient(nint window, ref Point point);
}
