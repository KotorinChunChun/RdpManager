using System.ComponentModel;
using System.Runtime.InteropServices;

internal sealed class NativeRdpFixture : IDisposable
{
    private const string ClassName = "TscShellContainerClass";
    private static readonly WindowProcedure Procedure = DefWindowProc;
    private readonly nint _module = GetModuleHandle(null);

    internal NativeRdpFixture()
    {
        var windowClass = new WindowClass
        {
            Procedure = Marshal.GetFunctionPointerForDelegate(Procedure),
            Instance = _module,
            Name = ClassName
        };
        if (RegisterClass(ref windowClass) == 0)
            throw new Win32Exception();
        Handle = CreateWindowEx(0, ClassName, "標準RDPのウィンドウ検証", 0x10CF0000, 120, 120, 560, 390, 0, 0, _module, 0);
        if (Handle == 0)
        {
            var error = new Win32Exception();
            UnregisterClass(ClassName, _module);
            throw error;
        }
    }

    internal nint Handle { get; }
    internal nint Parent => GetParent(Handle);

    public void Dispose()
    {
        DestroyWindow(Handle);
        UnregisterClass(ClassName, _module);
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WindowClass
    {
        internal uint Style;
        internal nint Procedure;
        internal int ClassExtra, WindowExtra;
        internal nint Instance, Icon, Cursor, Background;
        internal string? Menu, Name;
    }

    private delegate nint WindowProcedure(nint window, uint message, nint first, nint second);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern nint GetModuleHandle(string? name);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint DefWindowProc(nint window, uint message, nint first, nint second);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ushort RegisterClass(ref WindowClass windowClass);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint CreateWindowEx(uint extended, string name, string caption, uint style,
        int x, int y, int width, int height, nint parent, nint menu, nint instance, nint parameter);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool UnregisterClass(string name, nint instance);

    [DllImport("user32.dll")]
    private static extern bool DestroyWindow(nint window);

    [DllImport("user32.dll")]
    private static extern nint GetParent(nint window);
}
