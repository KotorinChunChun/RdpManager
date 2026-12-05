using RdpManager.Windows;

namespace RdpManager.Sharing;

internal sealed class NativeSharedInput(Rectangle source, IReadOnlyList<Rectangle> monitors, Action<char, int, int, int, bool> send)
{
    private readonly HashSet<int> _keys = [];
    private readonly HashSet<int> _buttons = [];
    private Point _pointer;

    internal void Apply(SharedInput command)
    {
        if (command.Kind == "release")
        {
            Release();
            return;
        }
        if (command.Kind == "key")
        {
            if (command.Code is not string key || RdpSharedInput.ScanFor(key) is not KeyboardScan scan)
                return;
            int code = (scan.ScanCode & 0xff) | ((scan.ScanCode & 0x100) == 0 ? 0 : 0xe000);
            if (command.Pressed ? _keys.Add(code) : _keys.Remove(code))
                send('K', code, 0, 0, command.Pressed);
            return;
        }
        if (MapPoint(source, monitors, command.X, command.Y) is Point point)
        {
            _pointer = point;
            switch (command.Kind)
            {
                case "move": send('M', point.X, point.Y, 0, false); break;
                case "wheel": send('W', point.X, point.Y, command.Horizontal ? 1 : 0, command.Delta > 0); break;
                case "button":
                    if (command.Pressed ? _buttons.Add(command.Button) : _buttons.Remove(command.Button))
                        send('B', point.X, point.Y, command.Button, command.Pressed);
                    break;
            }
        }
        else if (command is { Kind: "button", Pressed: false } && _buttons.Remove(command.Button))
            send('B', _pointer.X, _pointer.Y, command.Button, false);
    }

    internal static Point? MapPoint(Rectangle source, IReadOnlyList<Rectangle> monitors, double x, double y)
    {
        if (x is not (>= 0 and < 1) || y is not (>= 0 and < 1) || source.IsEmpty)
            return null;
        var point = new Point(source.X + (int)(x * source.Width), source.Y + (int)(y * source.Height));
        return monitors.Any(monitor => monitor.Contains(point)) ? point : null;
    }

    internal void Release()
    {
        foreach (int button in _buttons)
            send('B', _pointer.X, _pointer.Y, button, false);
        foreach (int key in _keys.Reverse())
            send('K', key, 0, 0, false);
        _buttons.Clear();
        _keys.Clear();
    }
}
