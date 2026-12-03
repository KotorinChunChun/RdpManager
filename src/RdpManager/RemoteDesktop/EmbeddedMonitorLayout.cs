using RdpManager.Core;
using RdpManager.Windows;

namespace RdpManager.RemoteDesktop;

internal sealed class EmbeddedMonitorLayout
{
    internal Rectangle[] Monitors { get; }
    internal Rectangle Frame { get; }
    internal MonitorDisplay[]? Displays { get; }

    private EmbeddedMonitorLayout(Rectangle[] monitors, MonitorDisplay[]? displays)
    {
        Monitors = monitors;
        Displays = displays;
        Frame = DesktopMonitorMap.BoundsOf(monitors);
        if (monitors.Any(rectangle => rectangle.Width is < 200 or > 8192 || rectangle.Height is < 200 or > 8192) ||
            Frame.Width > 32766 || Frame.Height > 32766 || (long)Frame.Width * Frame.Height > 32L * 1024 * 1024)
            throw new InvalidDataException("このモニター構成は画面の上限を超えています。枚数または解像度を減らしてください。合計の表示領域は約3,355万画素までです。");
    }

    internal static EmbeddedMonitorLayout Legacy(Size size) => new(
        [new(Point.Empty, size), new(new Point(size.Width, 0), size)], null);

    internal static EmbeddedMonitorLayout FromSession(MonitorSelection selection, Size fallback,
        IReadOnlyList<ResolutionPreset?>? overrides, IReadOnlyList<DesktopMonitor> current)
    {
        ResolutionPreset? Override(int index) => overrides is null ? null : overrides[index];
        if (selection.Displays is { } displays)
        {
            if (overrides is not null)
                displays = displays.Select((display, index) => display with
                    { Resolution = Override(index) ?? display.Resolution }).ToArray();
            return FromSelection(displays, current);
        }
        if (overrides is null)
            return Legacy(fallback);
        Size Resolution(int index) => Override(index) is { } preset ? new Size(preset.Width, preset.Height) : fallback;
        Size first = Resolution(0);
        Size second = Resolution(1);
        return new([new(Point.Empty, first), new(new Point(first.Width, 0), second)], null);
    }

    internal static EmbeddedMonitorLayout FromSelection(MonitorDisplay[] displays, IReadOnlyList<DesktopMonitor> current)
    {
        DesktopMonitor[] outputs = DesktopMonitorMap.Resolve(displays, current);
        var rectangles = outputs.Select((monitor, index) => new Rectangle(monitor.Bounds.Location,
            displays[index].Resolution is { } preset ? new Size(preset.Width, preset.Height) : monitor.Bounds.Size)).ToArray();
        bool native = rectangles.Select((rectangle, index) => rectangle == outputs[index].Bounds).All(match => match);
        if (!native || !DesktopMonitorMap.IsContiguous(outputs))
        {
            // Different resolutions can change adjacency. Lay them out without overlaps or gaps.
            bool vertical = outputs.Max(monitor => monitor.Bounds.Left) < outputs.Min(monitor => monitor.Bounds.Right);
            var order = Enumerable.Range(0, outputs.Length).OrderBy(index => vertical ? outputs[index].Bounds.Top : outputs[index].Bounds.Left)
                .ThenBy(index => vertical ? outputs[index].Bounds.Left : outputs[index].Bounds.Top);
            int offset = 0;
            foreach (int index in order)
            {
                Size size = rectangles[index].Size;
                rectangles[index] = new Rectangle(vertical ? new Point(0, offset) : new Point(offset, 0), size);
                offset += vertical ? size.Height : size.Width;
            }
        }
        Point primary = rectangles[0].Location;
        for (int i = 0; i < rectangles.Length; i++)
            rectangles[i].Offset(-primary.X, -primary.Y);
        return new(rectangles, displays);
    }

    internal Rectangle Source(int index)
    {
        if (index < 0)
            return new(Point.Empty, Frame.Size);
        Rectangle source = Monitors[index];
        source.Offset(-Frame.X, -Frame.Y);
        return source;
    }

    internal ResolutionPreset[] Resolutions => Monitors.Select(monitor => new ResolutionPreset(monitor.Width, monitor.Height)).ToArray();

    internal EmbeddedMonitorLayout WithResolutions(IReadOnlyList<ResolutionPreset> sizes)
    {
        if (sizes.SequenceEqual(Resolutions))
            return this;
        return new(Arrange(sizes), Displays);
    }

    internal Rectangle[] Arrange(IReadOnlyList<ResolutionPreset> sizes)
    {
        if (sizes.SequenceEqual(Resolutions))
            return Monitors;

        bool vertical = Monitors.Length > 1 && Monitors.Max(monitor => monitor.Left) < Monitors.Min(monitor => monitor.Right);
        var order = Enumerable.Range(0, Math.Min(Monitors.Length, sizes.Count))
            .OrderBy(index => vertical ? Monitors[index].Top : Monitors[index].Left)
            .ThenBy(index => vertical ? Monitors[index].Left : Monitors[index].Top)
            .Concat(Enumerable.Range(Monitors.Length, Math.Max(0, sizes.Count - Monitors.Length)));
        var rectangles = new Rectangle[sizes.Count];
        int offset = 0;
        foreach (int index in order)
        {
            ResolutionPreset size = sizes[index];
            rectangles[index] = new Rectangle(vertical ? new Point(0, offset) : new Point(offset, 0), new Size(size.Width, size.Height));
            offset += vertical ? size.Height : size.Width;
        }
        Point primary = rectangles[0].Location;
        for (int index = 0; index < rectangles.Length; index++)
            rectangles[index].Offset(-primary.X, -primary.Y);
        return rectangles;
    }
}
