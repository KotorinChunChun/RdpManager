using System.Runtime.InteropServices;

namespace RdpManager.Windows;

internal sealed class NativeRdpDock(nint window, uint processId)
{
    private const int StyleIndex = -16;
    private const int Child = 0x40000000;
    private const int Popup = unchecked((int)0x80000000);
    private const int FrameStyles = 0x00CF0000;
    private const int WindowStateStyles = 0x21000000;
    private const uint FrameChanged = 0x0020;
    private const uint NoActivateOrReorder = 0x0014;
    private const uint NoMoveOrResize = 0x0003;
    private const uint OwnerWindow = 4;
    private const uint ParentWindow = 1;
    private const int ShowWithoutActivation = 4;
    private WindowPlacement? _placement;
    private int _style;
    private nint _host;
    internal bool RestoresMinimized => _placement?.Native.ShowCommand is 2 or 6 or 7;

    internal bool TryAttach(nint host, Size size)
    {
        if (_host != 0 || !DesktopWindows.IsRdpWindow(window, processId) || GetWindow(window, OwnerWindow) != 0 ||
            GetStyle(window) is not int style || (style & Child) != 0 ||
            DesktopWindows.GetPlacement(window) is not WindowPlacement placement ||
            IsHungAppWindow(window))
            return false;

        _style = style;
        _placement = placement;
        if (RestoresMinimized || placement.Native.ShowCommand == 3)
            ShowWindow(window, ShowWithoutActivation);

        if (!SetStyle(window, (style & ~(FrameStyles | WindowStateStyles | Popup)) | Child))
        {
            DesktopWindows.RestorePlacement(window, placement);
            return false;
        }
        if (!ChangeParent(window, host))
        {
            SetStyle(window, style);
            DesktopWindows.RestorePlacement(window, placement);
            return false;
        }
        _host = host;
        SetWindowPos(window, 0, 0, 0, Math.Max(1, size.Width), Math.Max(1, size.Height), NoActivateOrReorder | FrameChanged);
        return true;
    }

    internal void Resize(Size size)
    {
        if (_host != 0 && DesktopWindows.IsAlive(window, processId) && size.Width > 0 && size.Height > 0)
            SetWindowPos(window, 0, 0, 0, size.Width, size.Height, NoActivateOrReorder);
    }

    internal bool Release()
    {
        if (_host == 0 || !DesktopWindows.IsAlive(window, processId))
            return true;
        if (GetAncestor(window, ParentWindow) == _host && !ChangeParent(window, 0))
            return false;
        if (!SetStyle(window, _style & ~WindowStateStyles))
            return false;
        SetWindowPos(window, 0, 0, 0, 0, 0, NoActivateOrReorder | FrameChanged | NoMoveOrResize);
        if (_placement is not null && !DesktopWindows.RestorePlacement(window, _placement))
            return false;
        _host = 0;
        return true;
    }

    internal void EnterRemote()
    {
        if (_host != 0 && DesktopWindows.IsAlive(window, processId))
            SetFocus(window);
    }

    private static bool ChangeParent(nint handle, nint parent) =>
        SetParent(handle, parent) != 0 || Marshal.GetLastPInvokeError() == 0;

    private static int? GetStyle(nint handle)
    {
        int style = GetWindowLong(handle, StyleIndex);
        return style != 0 || Marshal.GetLastPInvokeError() == 0 ? style : null;
    }

    private static bool SetStyle(nint handle, int style) =>
        SetWindowLong(handle, StyleIndex, style) != 0 || Marshal.GetLastPInvokeError() == 0;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern nint SetParent(nint child, nint parent);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongW", SetLastError = true)]
    private static extern int GetWindowLong(nint window, int index);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongW", SetLastError = true)]
    private static extern int SetWindowLong(nint window, int index, int value);

    [DllImport("user32.dll")]
    private static extern nint GetWindow(nint window, uint command);

    [DllImport("user32.dll")]
    private static extern nint GetAncestor(nint window, uint flags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsHungAppWindow(nint window);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShowWindow(nint window, int command);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(nint window, nint insertAfter, int x, int y, int width, int height, uint flags);

    [DllImport("user32.dll")]
    private static extern nint SetFocus(nint window);

    [DllImport("user32.dll")]
    internal static extern int SetThreadDpiHostingBehavior(int behavior);
}
