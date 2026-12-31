using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Text;
using RdpManager.Windows;

namespace RdpManager.Sharing;

// A sharing session is tied to one visible monitor of the user's current desktop.
internal sealed class LanDesktop(Screen screen)
{
    private readonly Rectangle _area = screen.Bounds;
    private readonly string _device = screen.DeviceName;
    private readonly HashSet<int> _buttons = [];
    private readonly HashSet<int> _keys = [];

    internal static Size Fit(Size source, Size available)
    {
        if (source.Width <= 0 || source.Height <= 0 || available.Width <= 0 || available.Height <= 0)
            return Size.Empty;
        double scale = Math.Min((double)available.Width / source.Width, (double)available.Height / source.Height);
        return new Size(Math.Max(1, (int)Math.Round(source.Width * scale)),
            Math.Max(1, (int)Math.Round(source.Height * scale)));
    }

    private void EnsureAvailable()
    {
        if (!IsInteractiveDesktop() || !Screen.AllScreens.Any(s => s.DeviceName == _device && s.Bounds == _area))
            throw new InvalidOperationException("デスクトップまたはモニターの状態が変わったため、共有を終了しました。");
    }

    internal Task<byte[]> CaptureAsync(CancellationToken cancel) => Task.Run(() =>
    {
        cancel.ThrowIfCancellationRequested();
        EnsureAvailable();
        using var source = new Bitmap(_area.Width, _area.Height, PixelFormat.Format24bppRgb);
        using (var graphics = Graphics.FromImage(source))
        {
            graphics.CopyFromScreen(_area.Location, Point.Empty, _area.Size, CopyPixelOperation.SourceCopy);
            var pointer = Cursor.Position;
            if (_area.Contains(pointer))
                Cursors.Arrow.Draw(graphics, new Rectangle(pointer.X - _area.X, pointer.Y - _area.Y, 28, 28));
        }
        cancel.ThrowIfCancellationRequested();
        EnsureAvailable();
        return Encode(source);
    }, cancel);

    internal static byte[] Encode(Bitmap source)
    {
        Size size = Fit(source.Size, new Size(Math.Min(source.Width, 1920), Math.Min(source.Height, 1080)));
        using var scaled = size == source.Size ? null : new Bitmap(size.Width, size.Height, PixelFormat.Format24bppRgb);
        if (scaled is not null)
        {
            using var g = Graphics.FromImage(scaled);
            g.InterpolationMode = InterpolationMode.Bilinear;
            g.DrawImage(source, new Rectangle(Point.Empty, size));
        }
        using var encoded = new MemoryStream();
        (scaled ?? source).Save(encoded, ImageFormat.Jpeg);
        return encoded.ToArray();
    }

    internal static Bitmap Decode(byte[] frame)
    {
        if (frame.Length is < 4 or > LanSession.MaxJpeg || frame[0] != 0xff || frame[1] != 0xd8)
            throw new InvalidDataException("共有映像の形式が無効です。");
        using var input = new MemoryStream(frame, writable: false);
        using var image = Image.FromStream(input, useEmbeddedColorManagement: false, validateImageData: false);
        if (image.RawFormat.Guid != ImageFormat.Jpeg.Guid || image.Width > 1920 || image.Height > 1080)
            throw new InvalidDataException("共有映像の形式またはサイズが無効です。");
        return new Bitmap(image);
    }

    // Coordinates are relative to the picture, not the viewer's letterboxing or the
    // sharing PC's primary display. Windows absolute input spans the whole virtual screen.
    internal static int Normalize(int value, int length) =>
        length <= 1 ? 0 : (int)Math.Round((double)value * ushort.MaxValue / (length - 1));

    internal static Point ScreenPoint(Rectangle bounds, ushort x, ushort y) => new(
        bounds.Left + (int)Math.Round((double)x * (bounds.Width - 1) / ushort.MaxValue),
        bounds.Top + (int)Math.Round((double)y * (bounds.Height - 1) / ushort.MaxValue));

    internal void Apply(LanInput input)
    {
        EnsureAvailable();
        if (!input.Valid) return;
        if (input.Kind == LanEvent.Release) { Release(); return; }
        if (input.Kind == LanEvent.KeyUp)
        {
            if (_keys.Remove(input.Value)) Send(Key(input.Value, up: true));
            return;
        }
        if (input.Kind == LanEvent.KeyDown)
        {
            nint foreground = NativeInput.GetForegroundWindow();
            if (!OutsideManager(foreground) || Screen.FromHandle(foreground).DeviceName != _device)
            {
                Release();
                return;
            }
            // The local stop shortcut is never sent remotely.
            if ((input.Value & 255) is 0x58 or 0x5b or 0x5c) return;
            Send(Key(input.Value, up: false));
            _keys.Add(input.Value);
            return;
        }
        if (input.Kind == LanEvent.Ping) return;
        Point point = ScreenPoint(_area, input.X, input.Y);
        if (!OutsideManager(NativeInput.WindowFromPoint(point)))
        {
            Release();
            return;
        }
        var bounds = SystemInformation.VirtualScreen;
        var move = new Input
        {
            Mouse = new MouseInput
            {
                X = Normalize(point.X - bounds.Left, bounds.Width),
                Y = Normalize(point.Y - bounds.Top, bounds.Height),
                Flags = 0x8000 | 0x4000 | 1 // ABSOLUTE | VIRTUALDESK | MOVE
            }
        };
        switch (input.Kind)
        {
            case LanEvent.Move:
                Send(move);
                break;
            case LanEvent.Down when !_buttons.Contains(input.Value):
                Send(move, Button(input.Value, false));
                _buttons.Add(input.Value);
                break;
            case LanEvent.Up when _buttons.Remove(input.Value):
                Send(move, Button(input.Value, true));
                break;
            case LanEvent.Wheel or LanEvent.HorizontalWheel:
                Send(move, new Input { Mouse = new MouseInput {
                    Data = input.Value, Flags = input.Kind == LanEvent.Wheel ? 0x800u : 0x1000u } });
                break;
        }
    }

    internal void Release()
    {
        foreach (int key in _keys.Reverse()) TryRelease(Key(key, true));
        foreach (int button in _buttons) TryRelease(Button(button, true));
        _keys.Clear();
        _buttons.Clear();
    }

    private static void TryRelease(Input input) => SendInput(1, [input], Marshal.SizeOf<Input>());

    // Never let remote input approve a request, change permissions or dismiss the stop control.
    private static bool OutsideManager(nint window)
    {
        uint process = DesktopWindows.GetProcessId(window);
        return window != 0 && process != 0 && process != Environment.ProcessId;
    }

    private static void Send(params Input[] inputs)
    {
        if (SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<Input>()) != inputs.Length)
            throw new InvalidOperationException("Windows が操作を許可しなかったため、共有を終了しました。");
    }

    private static Input Button(int number, bool up) => new()
    {
        Mouse = new MouseInput { Flags = (number switch { 0 => 2u, 1 => 32u, _ => 8u }) << (up ? 1 : 0) }
    };

    private static Input Key(int scan, bool up) => new()
    {
        Type = 1,
        Keyboard = new KeyboardInput { Scan = (ushort)(scan & 0xff),
            Flags = 8u | (up ? 2u : 0u) | ((scan & 0xff00) != 0 ? 1u : 0u) }
    };

    [StructLayout(LayoutKind.Sequential)]
    private struct Input
    {
        internal uint Type;
        internal Union Value;
        internal MouseInput Mouse { set => Value.Mouse = value; }
        internal KeyboardInput Keyboard { set => Value.Keyboard = value; }
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct Union
    {
        [FieldOffset(0)] internal MouseInput Mouse;
        [FieldOffset(0)] internal KeyboardInput Keyboard;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MouseInput
    {
        internal int X, Y, Data;
        internal uint Flags, Time;
        internal nuint Extra;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KeyboardInput
    {
        internal ushort Key, Scan;
        internal uint Flags, Time;
        internal nuint Extra;
    }

    internal static bool IsInteractiveDesktop()
    {
        if (!SessionIsActive() || !DefaultDesktop(GetThreadDesktop(GetCurrentThreadId()))) return false;
        nint desktop = OpenInputDesktop(0, false, 1); // DESKTOP_READOBJECTS
        if (desktop == 0) return false;
        try { return DefaultDesktop(desktop); }
        finally { CloseDesktop(desktop); }
    }

    private static bool DefaultDesktop(nint desktop)
    {
        var name = new StringBuilder(128);
        return desktop != 0 && GetUserObjectInformationW(desktop, 2, name, name.Capacity * 2, out _) &&
            string.Equals(name.ToString(), "Default", StringComparison.OrdinalIgnoreCase);
    }

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("user32.dll")]
    private static extern nint GetThreadDesktop(uint thread);

    // A disconnected session can still expose the desktop that will receive input on reconnect.
    private static bool SessionIsActive()
    {
        if (!WTSQuerySessionInformationW(0, uint.MaxValue, 8, out var value, out var size)) return false;
        try { return size >= 4 && value != 0 && Marshal.ReadInt32(value) == 0; } // WTSActive
        finally { WTSFreeMemory(value); }
    }

    [DllImport("wtsapi32.dll", ExactSpelling = true)]
    private static extern bool WTSQuerySessionInformationW(nint server, uint session, int info, out nint value, out int size);

    [DllImport("wtsapi32.dll")]
    private static extern void WTSFreeMemory(nint value);

    [DllImport("user32.dll")]
    private static extern nint OpenInputDesktop(uint flags, bool inherit, uint access);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool GetUserObjectInformationW(nint desktop, int index, StringBuilder value, int length, out int size);

    [DllImport("user32.dll")]
    private static extern bool CloseDesktop(nint desktop);

    [DllImport("user32.dll")]
    private static extern uint SendInput(uint count, Input[] inputs, int size);
}
