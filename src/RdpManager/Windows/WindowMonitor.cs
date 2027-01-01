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

// Match each monitor at most once, even if Windows reuses one DISPLAY name for
// another panel. An RDP desktop can replace *all* names when it reconnects.
internal sealed class FullScreenDisplayChange
{
    private readonly Dictionary<string, WindowMonitor> _mapped = new(StringComparer.OrdinalIgnoreCase);
    internal WindowMonitor[] Previous { get; }
    internal WindowMonitor[] Current { get; }

    internal FullScreenDisplayChange(WindowMonitor[] previous, WindowMonitor[] current)
    {
        Previous = previous;
        Current = current;
        var available = current.ToList();

        void Match(Func<WindowMonitor, WindowMonitor, bool> same)
        {
            foreach (var old in previous)
            {
                if (_mapped.ContainsKey(old.Name) || available.FirstOrDefault(candidate => same(old, candidate)) is not { } found)
                    continue;
                _mapped.Add(old.Name, found);
                available.Remove(found);
            }
        }

        Match((a, b) => a.DevicePath != null && StringComparer.OrdinalIgnoreCase.Equals(a.DevicePath, b.DevicePath));
        Match((a, b) => a.DevicePath == null && a.Bounds == b.Bounds);
        if (current.Length < previous.Length) return;
        Match((a, b) => a.DevicePath == null && StringComparer.OrdinalIgnoreCase.Equals(a.Name, b.Name));
        Match((a, b) => a.DevicePath == null && a.Bounds.Location == b.Bounds.Location);

        // Geometry, identity and names have all changed. Use relative placement
        // only for equal-sized sets of unidentified virtual displays.
        if (previous.Length != current.Length) return;
        static IEnumerable<WindowMonitor> Spatial(IEnumerable<WindowMonitor> monitors) =>
            monitors.OrderBy(m => m.Bounds.Left).ThenBy(m => m.Bounds.Top);
        var missing = previous.Where(m => !_mapped.ContainsKey(m.Name)).ToArray();
        if (missing.Any(m => m.DevicePath != null) || available.Any(m => m.DevicePath != null)) return;
        foreach (var (old, next) in Spatial(missing).Zip(Spatial(available)))
            _mapped.Add(old.Name, next);
    }

    internal WindowMonitor? Follow(string? name) => name is null ? null : _mapped.GetValueOrDefault(name);
}
