using System.Runtime.InteropServices;

namespace RdpManager.Windows;

// DISPLAY numbers can be reassigned after hot-plug or an RDP reconnect.
internal sealed record WindowMonitor(string Name, Rectangle Bounds, Rectangle WorkArea, string? DevicePath)
{
    internal static WindowMonitor[] Read() => Screen.AllScreens.Select(screen =>
        new WindowMonitor(screen.DeviceName, screen.Bounds, screen.WorkingArea,
            SystemInformation.TerminalServerSession ? null : MonitorPath(screen.DeviceName))).ToArray();

    private static string? MonitorPath(string device)
    {
        const uint interfaceName = 1; // EDD_GET_DEVICE_INTERFACE_NAME
        var info = new DisplayDevice { Size = Marshal.SizeOf<DisplayDevice>() };
        return EnumDisplayDevices(device, 0, ref info, interfaceName) && !string.IsNullOrEmpty(info.Id) ? info.Id : null;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DisplayDevice
    {
        internal int Size;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] internal string? Name;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] internal string? Description;
        internal uint StateFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] internal string? Id;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] internal string? Key;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool EnumDisplayDevices(string device, uint index, ref DisplayDevice info, uint flags);

    internal static WindowMonitor? Containing(WindowMonitor[] monitors, Rectangle bounds) =>
        monitors.Where(m => m.Bounds.IntersectsWith(bounds)).MaxBy(monitor =>
        {
            var overlap = Rectangle.Intersect(monitor.Bounds, bounds);
            return (long)overlap.Width * overlap.Height;
        });

    internal WindowMonitor? Find(WindowMonitor[] current, int previousCount)
    {
        if (DevicePath is not null)
            return current.FirstOrDefault(m => StringComparer.OrdinalIgnoreCase.Equals(m.DevicePath, DevicePath));

        // Remote desktops can renumber *all* displays. A smaller temporary desktop
        // must not claim the missing owner's position, even if its name was reused.
        if (current.Length < previousCount) return null;
        return current.FirstOrDefault(m => m.Bounds == Bounds)
            ?? current.FirstOrDefault(m => StringComparer.OrdinalIgnoreCase.Equals(m.Name, Name))
            ?? current.FirstOrDefault(m => m.Bounds.Location == Bounds.Location);
    }

    internal Rectangle MapWindow(Rectangle normal, WindowMonitor target)
    {
        Rectangle area = target.WorkArea;
        int width = Math.Min(normal.Width, area.Width);
        int height = Math.Min(normal.Height, area.Height);
        int x = Math.Clamp(normal.Left - WorkArea.Left + area.Left, area.Left, area.Right - width);
        int y = Math.Clamp(normal.Top - WorkArea.Top + area.Top, area.Top, area.Bottom - height);
        return new Rectangle(x, y, width, height);
    }
}
