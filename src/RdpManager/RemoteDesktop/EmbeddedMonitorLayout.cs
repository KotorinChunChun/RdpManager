using RdpManager.Core;
using RdpManager.Windows;

namespace RdpManager.RemoteDesktop;

internal sealed class EmbeddedMonitorLayout
{
    internal Rectangle[] Monitors { get; }
    internal Rectangle Frame { get; }
    internal MonitorDisplay[]? Displays { get; }
    internal bool[] RatioLocks { get; }
    internal Guid[] ScreenIds { get; }
    internal int PrimaryIndex { get; }
    private readonly bool _customGeometry;

    private EmbeddedMonitorLayout(Rectangle[] monitors, MonitorDisplay[]? displays, bool[]? ratioLocks = null,
        bool customGeometry = false, int primaryIndex = 0, Guid[]? screenIds = null)
    {
        Monitors = monitors;
        Displays = displays;
        RatioLocks = ratioLocks ?? displays?.Select(display => display.LockAspectRatio).ToArray() ??
            Enumerable.Repeat(true, monitors.Length).ToArray();
        _customGeometry = customGeometry;
        PrimaryIndex = primaryIndex;
        ScreenIds = Enumerable.Range(0, monitors.Length)
            .Select(index => screenIds is not null && screenIds[index] != Guid.Empty ? screenIds[index] : LegacyScreenId(index))
            .ToArray();
        Frame = DesktopMonitorMap.BoundsOf(monitors);
        if (monitors.Any(rectangle => rectangle.Width is < 200 or > VirtualMonitorLimits.MaximumSide ||
            rectangle.Height is < 200 or > VirtualMonitorLimits.MaximumSide) ||
            Frame.Width > VirtualMonitorLimits.MaximumFrameSide || Frame.Height > VirtualMonitorLimits.MaximumFrameSide ||
            (long)Frame.Width * Frame.Height > VirtualMonitorLimits.MaximumFramePixels)
            throw new InvalidDataException($"外接範囲 {Frame.Width} × {Frame.Height} はアプリ内接続の上限を超えます。" +
                "外接面積は32 Mi画素（33,554,432画素）、各辺は32,766以下です。画面の配置や解像度を変更してください。");
    }

    internal static Guid LegacyScreenId(int index) => new(index + 1, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0);

    internal static EmbeddedMonitorLayout FromGeometry(Rectangle[] rectangles, bool[] ratioLocks, MonitorDisplay[]? displays = null,
        int primaryIndex = 0, Guid[]? screenIds = null)
    {
        if (rectangles.Length is < 1 or > VirtualMonitorLimits.MaximumCount)
            throw new InvalidDataException($"アプリ内の画面は1～{VirtualMonitorLimits.MaximumCount}枚で指定してください。");
        if (ratioLocks.Length != rectangles.Length ||
            (uint)primaryIndex >= rectangles.Length || (screenIds is not null && screenIds.Length != rectangles.Length) ||
            !MonitorGeometry.IsValid(rectangles))
            throw new InvalidDataException("画面を重ねず、辺を接して配置してください。");
        var origin = rectangles[0].Location;
        return new(rectangles.Select(rectangle => new Rectangle(rectangle.X - origin.X, rectangle.Y - origin.Y,
            rectangle.Width, rectangle.Height)).ToArray(), displays, ratioLocks, customGeometry: true, primaryIndex, screenIds);
    }

    internal static EmbeddedMonitorLayout Legacy(Size size) => new(
        [new(Point.Empty, size), new(new Point(size.Width, 0), size)], null);

    internal static EmbeddedMonitorLayout FromSession(MonitorSelection selection, Size fallback,
        IReadOnlyList<ResolutionPreset?>? overrides, IReadOnlyList<DesktopMonitor> current)
    {
        ResolutionPreset? Override(int index) => overrides is null ? null : overrides[index];
        if (selection.Layout is { } saved)
        {
            var currentLayout = FromGeometry(saved.Screens.Select(screen =>
                new Rectangle(screen.X, screen.Y, screen.Resolution.Width, screen.Resolution.Height)).ToArray(),
                saved.Screens.Select(screen => screen.LockAspectRatio).ToArray(),
                primaryIndex: saved.PrimaryIndex, screenIds: saved.Screens.Select(screen => screen.Id).ToArray());
            return overrides is null ? currentLayout : currentLayout.WithResolutions(currentLayout.Resolutions
                .Select((size, index) => Override(index) ?? size).ToArray());
        }
        if (selection.Displays is { } displays)
        {
            if (overrides is not null)
                displays = displays.Select((display, index) => display with
                    { Resolution = Override(index) ?? display.Resolution }).ToArray();
            return FromSelection(displays, current, selection.Positions);
        }
        if (overrides is null)
            return Legacy(fallback);
        Size Resolution(int index) => Override(index) is { } preset ? new Size(preset.Width, preset.Height) : fallback;
        Size first = Resolution(0);
        Size second = Resolution(1);
        return new([new(Point.Empty, first), new(new Point(first.Width, 0), second)], null);
    }

    internal static EmbeddedMonitorLayout FromSelection(MonitorDisplay[] displays, IReadOnlyList<DesktopMonitor> current,
        MonitorPosition[]? positions = null)
    {
        if (displays.Length is < 1 or > VirtualMonitorLimits.MaximumCount)
            throw new InvalidDataException($"アプリ内の画面は1～{VirtualMonitorLimits.MaximumCount}枚で指定してください。");
        DesktopMonitor[] outputs = DesktopMonitorMap.Resolve(displays.Select(display => display.DeviceName).ToArray(),
            current, positions);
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

    internal MonitorSelection WithDestinations(string[] destinations, bool keepEmbeddedSingle = false) => new(
        Monitors.Length == 1 && !keepEmbeddedSingle ? MonitorMode.Single : MonitorMode.EmbeddedDual,
        Layout: new MonitorLayoutPreference(Monitors.Select((screen, index) =>
            new RemoteMonitor(screen.X, screen.Y, new ResolutionPreset(screen.Width, screen.Height), RatioLocks[index], ScreenIds[index])).ToArray(),
            destinations, PrimaryIndex));

    internal IEnumerable<Rectangle> TransportMonitors()
    {
        Point origin = Monitors[PrimaryIndex].Location;
        yield return new Rectangle(Point.Empty, Monitors[PrimaryIndex].Size);
        for (int index = 0; index < Monitors.Length; index++)
        {
            if (index == PrimaryIndex) continue;
            Rectangle monitor = Monitors[index];
            monitor.Offset(-origin.X, -origin.Y);
            yield return monitor;
        }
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
        if (_customGeometry && sizes.Count == Monitors.Length)
            return FromGeometry(MonitorGeometry.Resize(Monitors, sizes.Select(size => new Size(size.Width, size.Height)).ToArray()),
                RatioLocks, Displays, PrimaryIndex, ScreenIds);
        return new(Arrange(sizes), Displays, Enumerable.Range(0, sizes.Count).Select(index =>
            index >= RatioLocks.Length || RatioLocks[index]).ToArray(), primaryIndex: PrimaryIndex < sizes.Count ? PrimaryIndex : 0,
            screenIds: Enumerable.Range(0, sizes.Count).Select(index => index < ScreenIds.Length ? ScreenIds[index] : Guid.NewGuid()).ToArray());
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
