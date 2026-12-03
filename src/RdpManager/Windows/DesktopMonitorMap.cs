using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows.Automation;
using RdpManager.Core;

namespace RdpManager.Windows;

internal sealed record DesktopMonitor(string DeviceName, Rectangle Bounds, bool Primary, int Number)
{
    internal string Caption => $"モニター {Number}";
}

internal static partial class DesktopMonitorMap
{
    internal static DesktopMonitor[] Read() => Screen.AllScreens.Select((screen, index) =>
        new DesktopMonitor(screen.DeviceName, screen.Bounds, screen.Primary, index + 1)).ToArray();

    internal static DesktopMonitor[] Resolve(IEnumerable<MonitorDisplay> selection, IReadOnlyList<DesktopMonitor> current)
    {
        var map = current.ToDictionary(display => display.DeviceName, StringComparer.OrdinalIgnoreCase);
        return selection.Select(display => map.TryGetValue(display.DeviceName, out var found) ? found :
            throw new InvalidDataException("保存したモニターが見つかりません。接続先のモニター配置で選び直してください。")).ToArray();
    }

    internal static Rectangle BoundsOf(IEnumerable<Rectangle> rectangles) => rectangles.Aggregate(Rectangle.Union);

    internal static Rectangle[] DiagramBounds(IReadOnlyList<DesktopMonitor> monitors, Size area) =>
        DiagramBounds(monitors.Select(monitor => monitor.Bounds).ToArray(), area);

    internal static Rectangle[] DiagramBounds(IReadOnlyList<Rectangle> monitors, Size area)
    {
        if (monitors.Count == 0 || area.Width <= 20 || area.Height <= 20)
            return [];
        Rectangle desktop = BoundsOf(monitors);
        float scale = Math.Min((area.Width - 20f) / desktop.Width, (area.Height - 20f) / desktop.Height);
        float left = (area.Width - desktop.Width * scale) / 2;
        float top = (area.Height - desktop.Height * scale) / 2;
        return monitors.Select(monitor => new Rectangle(
            (int)(left + (monitor.X - desktop.X) * scale) + 1,
            (int)(top + (monitor.Y - desktop.Y) * scale) + 1,
            Math.Max(8, (int)(monitor.Width * scale) - 2),
            Math.Max(8, (int)(monitor.Height * scale) - 2))).ToArray();
    }

    internal static bool Adjacent(Rectangle first, Rectangle second) =>
        ((first.Right == second.Left || second.Right == first.Left) &&
         Math.Max(first.Top, second.Top) < Math.Min(first.Bottom, second.Bottom)) ||
        ((first.Bottom == second.Top || second.Bottom == first.Top) &&
         Math.Max(first.Left, second.Left) < Math.Min(first.Right, second.Right));

    internal static bool IsContiguous(IReadOnlyList<DesktopMonitor> monitors)
    {
        if (monitors.Count == 0)
            return false;
        var reached = new HashSet<DesktopMonitor> { monitors[0] };
        var queue = new Queue<DesktopMonitor>();
        queue.Enqueue(monitors[0]);
        while (queue.TryDequeue(out var display))
        {
            foreach (var candidate in monitors)
                if (Adjacent(display.Bounds, candidate.Bounds) && reached.Add(candidate))
                    queue.Enqueue(candidate);
        }
        return reached.Count == monitors.Count;
    }

    internal static Dictionary<string, int> StandardIds(IReadOnlyList<DesktopMonitor> monitors)
    {
        if (monitors.Count == 1)
            return new(StringComparer.OrdinalIgnoreCase) { [monitors[0].DeviceName] = 0 };

        // /l displays the machine-specific IDs in a native dialog. Read only the
        // controls of this short-lived local process and match the physical rectangles.
        using var process = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "mstsc.exe"), "/l")
        {
            UseShellExecute = false, CreateNoWindow = true
        }) ?? throw new InvalidOperationException("標準RDPのモニター配置を読み取れません。");
        var windows = new HashSet<nint>();
        var isText = new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Text);
        try
        {
            var deadline = Stopwatch.StartNew();
            while (!process.HasExited && deadline.ElapsedMilliseconds < 2500)
            {
                var text = new StringBuilder();
                EnumWindows((window, _) =>
                {
                    GetWindowThreadProcessId(window, out uint owner);
                    if (owner == process.Id)
                    {
                        windows.Add(window);
                        try
                        {
                            // Recent mstsc dialogs expose the monitor list as a virtual UIA element.
                            var root = AutomationElement.FromHandle(window);
                            foreach (AutomationElement element in root.FindAll(TreeScope.Descendants, isText))
                                text.AppendLine(element.Current.Name);
                        }
                        catch (Exception ex) when (ex is ElementNotAvailableException or COMException) { }
                    }
                    return true;
                }, 0);
                var result = MatchStandardIds(monitors, text.ToString());
                if (result.Count == monitors.Count)
                    return result;
                Thread.Sleep(35);
            }
        }
        finally
        {
            foreach (nint window in windows)
                PostMessage(window, 0x0010, 0, 0);
            if (!process.WaitForExit(300))
            {
                try { process.Kill(); }
                catch (Exception ex) when (ex is InvalidOperationException or Win32Exception) { }
            }
        }
        throw new InvalidDataException("標準RDPのモニター番号を現在の配置と照合できません。");
    }

    internal static Dictionary<string, int> MatchStandardIds(IReadOnlyList<DesktopMonitor> monitors, string text)
    {
        var result = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var used = new HashSet<int>();
        foreach (Match match in StandardMonitorLine().Matches(text))
        {
            int[] values = match.Groups.Cast<Group>().Skip(1)
                .Select(group => int.TryParse(group.Value, CultureInfo.InvariantCulture, out int value) ? value : int.MinValue)
                .ToArray();
            if (values.Contains(int.MinValue))
                continue;
            var bounds = new Rectangle(values[3], values[4], values[1], values[2]);
            var matches = monitors.Where(monitor => monitor.Bounds == bounds).ToArray();
            if (matches.Length != 1 || used.Contains(values[0]) || !result.TryAdd(matches[0].DeviceName, values[0]))
                continue;
            used.Add(values[0]);
        }
        return result;
    }

    [GeneratedRegex(@"([0-9]+)\s*:\s*([0-9]+)\s*[x×]\s*([0-9]+)\s*;\s*\(\s*(-?[0-9]+)\s*,\s*(-?[0-9]+)", RegexOptions.IgnoreCase)]
    private static partial Regex StandardMonitorLine();

    private delegate bool WindowCallback(nint window, nint state);
    [DllImport("user32.dll")] private static extern bool EnumWindows(WindowCallback callback, nint state);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint window, out uint process);
    [DllImport("user32.dll", EntryPoint = "PostMessageW")] private static extern bool PostMessage(nint window, uint message, nint wParam, nint lParam);
}
