using RdpManager.Core;
using RdpManager.RemoteDesktop;

namespace RdpManager.Recording;

internal static class CompositeCapture
{
    internal static Size Validate(IReadOnlyList<Rectangle> monitors, RecordingFormat format, int? sideLimit = null, long? pixelLimit = null)
    {
        if (monitors.Count == 0)
            throw new InvalidDataException("合成する画面がありません。");
        long width = monitors.Max(screen => (long)screen.X + screen.Width) - monitors.Min(screen => (long)screen.X);
        long height = monitors.Max(screen => (long)screen.Y + screen.Height) - monitors.Min(screen => (long)screen.Y);
        int maxSide = sideLimit ?? (format == RecordingFormat.Gif ? ushort.MaxValue : int.MaxValue);
        long maxPixels = pixelLimit ?? Array.MaxLength / 4;
        if (width < 1 || height < 1 || width > maxSide || height > maxSide)
            throw new InvalidDataException($"全画面の{format}録画は {width} × {height} を要求しています。各辺の上限は {maxSide:N0} ピクセルです。画面別録画を選べます。");
        if (width > maxPixels / height)
            throw new InvalidDataException($"全画面の{format}録画は {width} × {height} を要求しています。外接面積の上限は {maxPixels:N0} 画素です。画面別録画を選べます。");
        return new Size((int)width, (int)height);
    }

    internal static Bitmap Snapshot(DualMonitorView view, bool pointer)
    {
        Bitmap image = view.CopyRecordingFrame(-1, pointer);
        try
        {
            using Graphics graphics = Graphics.FromImage(image);
            using Region gaps = new(new Rectangle(Point.Empty, image.Size));
            for (int index = 0; index < view.MonitorLayout.Monitors.Length; index++)
                gaps.Exclude(view.MonitorLayout.Source(index));
            graphics.FillRegion(Brushes.Black, gaps);
            return image;
        }
        catch
        {
            image.Dispose();
            throw;
        }
    }
}
