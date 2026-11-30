using System.Runtime.InteropServices;

namespace RdpManager.Windows;

public sealed class GlobalHotKey : IDisposable
{
    public const int WmHotKey = 0x0312;
    private const uint Alt = 0x0001;
    private const uint Control = 0x0002;
    private const uint Shift = 0x0004;
    private const uint NoRepeat = 0x4000;

    private nint _window;
    private readonly int _id;

    private GlobalHotKey(nint window, int id)
    {
        _window = window;
        _id = id;
    }

    public static GlobalHotKey? TryRegister(nint window, int id, Keys key, bool shift = false)
    {
        var modifiers = Alt | Control | NoRepeat;
        if (shift)
        {
            modifiers |= Shift;
        }

        return window != 0 && RegisterHotKey(window, id, modifiers, (uint)(key & Keys.KeyCode))
            ? new GlobalHotKey(window, id)
            : null;
    }

    public void Dispose()
    {
        if (_window != 0)
        {
            UnregisterHotKey(_window, _id);
            _window = 0;
        }
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RegisterHotKey(nint window, int id, uint modifiers, uint virtualKey);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnregisterHotKey(nint window, int id);
}
