using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace RdpManager.Windows;

internal static class SessionCapture
{
    private const uint PreviousWindow = 3;
    private const uint ExtendedFrameBounds = 9;
    private const uint Cloaked = 14;

    internal static Bitmap Capture(Control view) => Capture(view, out _);

    internal static Bitmap Capture(Control view, out (nint Window, Rectangle Area) viewport, bool sharing = false)
    {
        viewport = GetUnobstructedViewport(view, sharing);
        var image = new Bitmap(viewport.Area.Width, viewport.Area.Height, PixelFormat.Format24bppRgb);
        try
        {
            using var graphics = Graphics.FromImage(image);
            graphics.CopyFromScreen(viewport.Area.Location, Point.Empty, viewport.Area.Size);
            if (GetUnobstructedViewport(view, sharing) != viewport)
                throw new InvalidOperationException("撮影中にリモート画面の位置が変わりました。");
            return image;
        }
        catch (ExternalException ex)
        {
            image.Dispose();
            throw new InvalidOperationException("リモート画面を撮影できませんでした。", ex);
        }
        catch
        {
            image.Dispose();
            throw;
        }
    }

    internal static string SavePng(Bitmap image, string connectionName, string directory)
    {
        Directory.CreateDirectory(directory);

        var invalid = Path.GetInvalidFileNameChars();
        var name = new string(connectionName.Select(ch => invalid.Contains(ch) ? '_' : ch).ToArray()).Trim(' ', '.');
        if (name.Length > 64)
            name = name[..(char.IsHighSurrogate(name[63]) ? 63 : 64)].TrimEnd(' ', '.');
        if (name.Length == 0)
            name = "RDP";
        var id = Guid.NewGuid().ToString("N");
        var destination = Path.Combine(directory, $"{name}_{DateTime.Now:yyyyMMdd-HHmmss-fff}_{id[..8]}.png");
        var temporary = Path.Combine(directory, $".{id}.tmp");
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                image.Save(stream, ImageFormat.Png);
            File.Move(temporary, destination);
            return destination;
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    internal static (nint Window, Rectangle Area) GetUnobstructedViewport(Control view, bool sharing = false, bool allowMultipleMonitors = false)
    {
        var host = view.FindForm();
        while (host is { TopLevel: false })
            host = host.Parent?.FindForm();
        if (host is null || !host.IsHandleCreated || !view.IsHandleCreated || !view.Visible ||
            host.WindowState == FormWindowState.Minimized || GetForegroundWindow() != host.Handle)
        {
            throw new InvalidOperationException("リモート画面を前面に表示してから撮影してください。");
        }

        var area = view.RectangleToScreen(view.ClientRectangle);
        bool onScreen = allowMultipleMonitors
            ? Screen.AllScreens.Any(screen => screen.Bounds.IntersectsWith(area))
            : Screen.FromRectangle(area).Bounds.Contains(area);
        if (area.Width <= 0 || area.Height <= 0 || !onScreen ||
            !host.RectangleToScreen(host.ClientRectangle).Contains(area))
        {
            throw new InvalidOperationException("リモート画面全体がモニターに収まる位置で撮影してください。");
        }
        for (var parent = view.Parent; parent is not null && parent != host; parent = parent.Parent)
        {
            if (!parent.RectangleToScreen(parent.ClientRectangle).Contains(area))
                throw new InvalidOperationException("リモート画面全体を表示してから撮影してください。");
        }
        // A view on several monitors shares its received frames, so a notice over it never reaches the viewer.
        if (sharing && HasOverlappingControls(view, host, area, ignoreNotices: allowMultipleMonitors))
            throw new InvalidOperationException("リモート画面に重なっている操作パネルを閉じてください。");
        if (IsObstructed(host.Handle, area))
            throw new InvalidOperationException("リモート画面に重なるウィンドウを閉じてから撮影してください。");
        return (host.Handle, area);
    }

    private static bool HasOverlappingControls(Control view, Form host, Rectangle area, bool ignoreNotices)
    {
        for (Control node = view; node != host && node.Parent is Control parent; node = parent)
        {
            int front = parent.Controls.GetChildIndex(node);
            for (int i = 0; i < front; i++)
            {
                Control over = parent.Controls[i];
                if (over.Visible && !(ignoreNotices && over is SessionNotices.Notice) && area.IntersectsWith(parent.RectangleToScreen(over.Bounds)))
                    return true;
            }
        }
        return false;
    }

    private static bool IsObstructed(nint host, Rectangle area)
    {
        var seen = new HashSet<nint> { host };
        for (nint window = GetWindow(host, PreviousWindow); window != 0; window = GetWindow(window, PreviousWindow))
        {
            if (!seen.Add(window))
                return true;
            if (!IsWindowVisible(window) || IsIconic(window) ||
                (GetDwmCloak(window, Cloaked, out int cloak, sizeof(int)) == 0 && cloak != 0))
            {
                continue;
            }

            if (GetDwmBounds(window, ExtendedFrameBounds, out var rect, Marshal.SizeOf<NativeRectangle>()) != 0 &&
                !GetWindowRect(window, out rect))
            {
                return true;
            }
            if (area.IntersectsWith(Rectangle.FromLTRB(rect.Left, rect.Top, rect.Right, rect.Bottom)))
                return true;
        }
        return false;
    }

    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern nint GetWindow(nint window, uint command);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(nint window);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsIconic(nint window);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(nint window, out NativeRectangle rect);

    [DllImport("dwmapi.dll", EntryPoint = "DwmGetWindowAttribute")]
    private static extern int GetDwmBounds(nint window, uint attribute, out NativeRectangle value, int size);

    [DllImport("dwmapi.dll", EntryPoint = "DwmGetWindowAttribute")]
    private static extern int GetDwmCloak(nint window, uint attribute, out int value, int size);
}
