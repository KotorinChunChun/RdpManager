using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace RdpManager.Windows;

public sealed record ExternalWindow(nint Handle, uint ProcessId, string Title);

public static class DesktopWindows
{
    private const string RdpWindowClass = "TscShellContainerClass";
    private const int RestoreWindow = 9;
    private const uint AsyncWindowPlacement = 4;
    private const uint CloseWindowMessage = 0x0010;
    private const uint NonClientLeftButtonDown = 0x00a1;
    private const int CaptionHitTest = 2;

    internal static void ContinueWindowDrag(Form window, Point pointer)
    {
        if ((Control.MouseButtons & MouseButtons.Left) == 0 || !window.IsHandleCreated)
            return;
        int coordinates = (ushort)pointer.X | ((ushort)pointer.Y << 16);
        PostMessage(window.Handle, NonClientLeftButtonDown, CaptionHitTest, coordinates);
    }

    public static IEnumerable<ExternalWindow> FindRdpWindows()
    {
        var windows = new List<ExternalWindow>();
        var names = new StringBuilder(256);
        var title = new StringBuilder(1024);
        EnumWindows((window, _) =>
        {
            if (!IsWindowVisible(window) ||
                GetClassName(window, names, names.Capacity) == 0 ||
                !names.ToString().Equals(RdpWindowClass, StringComparison.Ordinal))
            {
                return true;
            }

            var processId = GetProcessId(window);
            if (processId == 0 || !IsRemoteDesktopProcess(processId) ||
                GetWindowText(window, title, title.Capacity) == 0 ||
                !IsAlive(window, processId))
            {
                return true;
            }

            windows.Add(new ExternalWindow(window, processId, title.ToString()));
            return true;
        }, 0);

        return windows;
    }

    internal static Form? FirstWindowInZOrder(Func<Form, bool> matches)
    {
        Form? found = null;
        EnumWindows((handle, _) =>
        {
            if (Control.FromHandle(handle) is not Form form || !matches(form))
                return true;
            found = form;
            return false;
        }, 0);
        return found;
    }

    public static bool IsAlive(nint handle, uint processId) =>
        processId != 0 && GetProcessId(handle) == processId;

    internal static bool IsRdpWindow(nint handle, uint processId)
    {
        var name = new StringBuilder(256);
        return IsAlive(handle, processId) && GetClassName(handle, name, name.Capacity) > 0 &&
               name.ToString() == RdpWindowClass;
    }

    public static bool RequestRdpClose(nint handle, uint processId) =>
        IsRemoteDesktopProcess(processId) && IsRdpWindow(handle, processId) && PostMessage(handle, CloseWindowMessage, 0, 0);

    public static bool IsMinimized(nint handle) => IsIconic(handle);

    public static bool Activate(nint handle)
    {
        if (GetProcessId(handle) == 0)
        {
            return false;
        }

        if (IsMinimized(handle))
        {
            ShowWindowAsync(handle, RestoreWindow);
        }

        return SetForegroundWindow(handle) || GetForegroundWindow() == handle;
    }

    internal static bool BringVisibleToFront(nint handle) =>
        !IsMinimized(handle) && (SetForegroundWindow(handle) || GetForegroundWindow() == handle);

    public static uint GetProcessId(nint handle)
    {
        return GetWindowThreadProcessId(handle, out var processId) != 0 ? processId : 0;
    }

    public static WindowPlacement? GetPlacement(nint handle)
    {
        var processId = GetProcessId(handle);
        if (processId == 0)
        {
            return null;
        }

        var placement = new NativePlacement { Length = (uint)Marshal.SizeOf<NativePlacement>() };
        return GetWindowPlacement(handle, ref placement) && IsAlive(handle, processId)
            ? new WindowPlacement(handle, processId, placement)
            : null;
    }

    public static bool RestorePlacement(nint handle, WindowPlacement placement)
    {
        if (handle != placement.Handle || !IsAlive(handle, placement.ProcessId))
        {
            return false;
        }

        var native = placement.Native;
        native.Flags |= AsyncWindowPlacement;
        // Windows adjusts a position that would leave the window entirely off-screen.
        return SetWindowPlacement(handle, in native);
    }

    internal static bool IsRemoteDesktopProcess(uint processId)
    {
        try
        {
            using var process = Process.GetProcessById(checked((int)processId));
            return process.ProcessName.Equals("mstsc", StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException
                                          or System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }

    [return: MarshalAs(UnmanagedType.Bool)]
    private delegate bool EnumWindowCallback(nint handle, nint data);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumWindows(EnumWindowCallback callback, nint data);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(nint handle, StringBuilder className, int capacity);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(nint handle, StringBuilder text, int capacity);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint handle, out uint processId);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(nint handle);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsIconic(nint handle);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShowWindowAsync(nint handle, int command);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(nint handle);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AllowSetForegroundWindow(uint processId);

    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostMessage(nint handle, uint message, nint wParam, nint lParam);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowPlacement(nint handle, ref NativePlacement placement);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPlacement(nint handle, in NativePlacement placement);
}

public sealed class WindowPlacement
{
    internal WindowPlacement(nint handle, uint processId, NativePlacement native)
    {
        Handle = handle;
        ProcessId = processId;
        Native = native;
    }

    internal nint Handle { get; }
    internal uint ProcessId { get; }
    internal NativePlacement Native { get; }
}

[StructLayout(LayoutKind.Sequential)]
internal struct NativePlacement
{
    internal uint Length;
    internal uint Flags;
    internal uint ShowCommand;
    internal Point MinimizedPosition;
    internal Point MaximizedPosition;
    internal NativeRectangle NormalPosition;
}

[StructLayout(LayoutKind.Sequential)]
internal struct NativeRectangle
{
    internal NativeRectangle(Rectangle rectangle)
    {
        Left = rectangle.Left;
        Top = rectangle.Top;
        Right = rectangle.Right;
        Bottom = rectangle.Bottom;
    }

    internal int Left, Top, Right, Bottom;
}
