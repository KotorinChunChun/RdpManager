using System.Runtime.InteropServices;

namespace RdpManager.Windows;

internal sealed class RemoteClickMenuDismissal
{
    private const int LowLevelMouseHook = 14;
    private readonly ContextMenuStrip _menu;
    private readonly Control _desktop;
    private readonly NativeInput.HookProcedure _callback;
    private nint _hook;

    internal RemoteClickMenuDismissal(ContextMenuStrip menu, Control desktop)
    {
        _menu = menu;
        _desktop = desktop;
        _callback = ObserveMouse;
        menu.Opened += (_, _) =>
            _hook = NativeInput.SetWindowsHookEx(LowLevelMouseHook, _callback, NativeInput.GetModuleHandle(null), 0);
        menu.Closed += (_, _) => Stop();
        menu.Disposed += (_, _) => Stop();
    }

    private nint ObserveMouse(int code, nint message, nint data)
    {
        if (code == 0 && message is 0x0201 or 0x0204 or 0x0207 or 0x020b &&
            _menu.Visible && _desktop is { IsHandleCreated: true, Visible: true })
        {
            Point point = new(Marshal.ReadInt32(data), Marshal.ReadInt32(data, sizeof(int)));
            if (!_menu.Bounds.Contains(point) &&
                NativeInput.IsFocusWithin(_desktop.Handle, NativeInput.WindowFromPoint(point)))
            {
                // Native RDP input can bypass WinForms' menu message filter. Close on the UI queue and leave the click alone.
                _menu.BeginInvoke(() =>
                {
                    if (!_menu.IsDisposed && _menu.Visible)
                        _menu.Close(ToolStripDropDownCloseReason.AppClicked);
                });
            }
        }
        return NativeInput.CallNextHookEx(0, code, message, data);
    }

    private void Stop()
    {
        if (_hook == 0)
            return;
        NativeInput.UnhookWindowsHookEx(_hook);
        _hook = 0;
    }
}
