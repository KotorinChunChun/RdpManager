namespace RdpManager;

internal sealed class SessionTabDrag
{
    private const string Format = "RdpManager.SessionTab";
    private object? _dragged;

    internal void WatchSource(Control source, Func<Point, object?> hitTest, Action<object, Point>? tearOff = null)
    {
        object? pending = null;
        Point origin = Point.Empty;
        source.MouseDown += (_, e) =>
        {
            pending = e.Button == MouseButtons.Left ? hitTest(e.Location) : null;
            origin = e.Location;
        };
        source.MouseUp += (_, _) => pending = null;
        source.MouseMove += (_, e) =>
        {
            if (pending is not object item || e.Button != MouseButtons.Left || !ExceededThreshold(origin, e.Location))
                return;
            pending = null;
            Start(source, item, tearOff);
        };
    }

    internal void WatchTarget(Control target, Action<object, Point> drop)
    {
        target.AllowDrop = true;
        void Check(object? sender, DragEventArgs e)
        {
            if (Accepts(e))
                e.Effect = DragDropEffects.Move;
        }
        target.DragEnter += Check;
        target.DragOver += Check;
        target.DragDrop += (_, e) =>
        {
            if (Accepts(e) && _dragged is object item)
                drop(item, new Point(e.X, e.Y));
        };
    }

    internal void Start(Control source, object item, Action<object, Point>? tearOff = null)
    {
        if (_dragged is not null)
            return;
        var data = new DataObject();
        data.SetData(Format, autoConvert: false, "tab");
        bool cancelled = false;
        void TrackCancellation(object? sender, QueryContinueDragEventArgs e)
        {
            if (e.EscapePressed)
                cancelled = true;
        }
        _dragged = item;
        source.Capture = false;
        source.QueryContinueDrag += TrackCancellation;
        DragDropEffects result;
        try
        {
            result = source.DoDragDrop(data, DragDropEffects.Move);
        }
        finally
        {
            source.QueryContinueDrag -= TrackCancellation;
            _dragged = null;
        }
        if (!cancelled && result == DragDropEffects.None && (Control.MouseButtons & MouseButtons.Left) == 0)
            tearOff?.Invoke(item, Cursor.Position);
    }

    internal static bool ExceededThreshold(Point origin, Point current)
    {
        Size threshold = SystemInformation.DragSize;
        return Math.Abs(current.X - origin.X) >= (threshold.Width + 1) / 2 ||
            Math.Abs(current.Y - origin.Y) >= (threshold.Height + 1) / 2;
    }

    private bool Accepts(DragEventArgs e) => _dragged is not null &&
        (e.AllowedEffect & DragDropEffects.Move) != 0 && e.Data?.GetDataPresent(Format, autoConvert: false) == true;
}
