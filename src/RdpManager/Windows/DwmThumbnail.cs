using System.Runtime.InteropServices;

namespace RdpManager.Windows;

public sealed class DwmThumbnail : IDisposable
{
    private const uint DestinationRectangle = 0x01;
    private const uint Visible = 0x08;
    private const uint SourceClientAreaOnly = 0x10;

    private readonly nint _sourceWindow;
    private nint _thumbnail;
    private Rectangle _appearance;

    private DwmThumbnail(nint thumbnail, nint sourceWindow)
    {
        _thumbnail = thumbnail;
        _sourceWindow = sourceWindow;
    }

    public static DwmThumbnail? Attach(nint destination, nint source)
    {
        if (destination == 0 || source == 0 || destination == source)
        {
            return null;
        }

        return DwmRegisterThumbnail(destination, source, out var thumbnail) == 0 && thumbnail != 0
            ? new DwmThumbnail(thumbnail, source)
            : null;
    }

    // The rectangle is expressed relative to the top-level destination's client area.
    public bool Update(Rectangle rectangle)
    {
        if (_thumbnail == 0)
        {
            return false;
        }

        if (!GetClientRect(_sourceWindow, out var source))
        {
            Hide();
            return false;
        }

        var box = FitDestination(rectangle, new Size(source.Right, source.Bottom));
        if (box.IsEmpty)
        {
            Hide();
            return false;
        }

        if (box == _appearance)
        {
            return true;
        }

        var properties = new ThumbnailProperties
        {
            Flags = DestinationRectangle | Visible | SourceClientAreaOnly,
            Destination = new NativeRectangle(box),
            IsVisible = 1,
            ClientAreaOnly = 1
        };
        if (DwmUpdateThumbnailProperties(_thumbnail, in properties) != 0)
        {
            Hide();
            return false;
        }

        _appearance = box;
        return true;
    }

    public bool Hide()
    {
        if (_thumbnail == 0)
        {
            return false;
        }

        if (_appearance.IsEmpty)
        {
            return true;
        }

        var properties = new ThumbnailProperties { Flags = Visible };
        if (DwmUpdateThumbnailProperties(_thumbnail, in properties) != 0)
        {
            return false;
        }

        _appearance = Rectangle.Empty;
        return true;
    }

    public void Dispose()
    {
        if (_thumbnail != 0)
        {
            DwmUnregisterThumbnail(_thumbnail);
            _thumbnail = 0;
        }
    }

    internal static Rectangle FitDestination(Rectangle bounds, Size source)
    {
        if (bounds.Width <= 0 || bounds.Height <= 0 || source.Width <= 0 || source.Height <= 0 ||
            (long)bounds.X + bounds.Width > int.MaxValue || (long)bounds.Y + bounds.Height > int.MaxValue)
        {
            return Rectangle.Empty;
        }

        var scale = Math.Min((double)bounds.Width / source.Width, (double)bounds.Height / source.Height);
        var width = Math.Clamp((int)Math.Round(source.Width * scale), 1, bounds.Width);
        var height = Math.Clamp((int)Math.Round(source.Height * scale), 1, bounds.Height);
        var left = bounds.X + (bounds.Width - width) / 2;
        var top = bounds.Y + (bounds.Height - height) / 2;
        return new Rectangle(left, top, width, height);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ThumbnailProperties
    {
        internal uint Flags;
        internal NativeRectangle Destination;
        internal NativeRectangle Source;
        internal byte Opacity;
        internal int IsVisible;
        internal int ClientAreaOnly;
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmRegisterThumbnail(nint destination, nint source, out nint thumbnail);

    [DllImport("dwmapi.dll")]
    private static extern int DwmUpdateThumbnailProperties(nint thumbnail, in ThumbnailProperties properties);

    [DllImport("dwmapi.dll")]
    private static extern int DwmUnregisterThumbnail(nint thumbnail);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetClientRect(nint handle, out NativeRectangle rectangle);
}
