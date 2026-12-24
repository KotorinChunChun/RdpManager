using RdpManager.Windows;

namespace RdpManager;

/// <summary>
/// Short notices drawn over the remote screen. They take no part in the layout and never take the focus,
/// so showing one cannot move, resize or reconnect the session below.
/// </summary>
internal sealed class SessionNotices : IDisposable
{
    internal const int DurationMilliseconds = 10_000;
    private const int Limit = 3;
    private readonly Control _host;
    private readonly Func<Rectangle> _area;
    private readonly List<Notice> _items = [];
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 100 };
    private long _lastTick;
    private bool _capturing;

    internal SessionNotices(Control host, Func<Rectangle> area)
    {
        _host = host;
        _area = area;
        _host.ClientSizeChanged += HostResized;
        _timer.Tick += (_, _) => Advance(Environment.TickCount64, IsHovered);
    }

    internal IReadOnlyList<Control> Items => _items;

    internal void Show(string message, bool error = true)
    {
        if (message.Length == 0 || _host.IsDisposed) return;
        if (_items.Find(item => item.Message == message) is { } same)
        {
            same.Remaining = DurationMilliseconds;
            return;
        }
        if (_items.Count == Limit) Remove(_items[0]);
        var notice = new Notice(_host, message, error) { Visible = !_capturing };
        notice.CloseRequested += () => Remove(notice);
        _items.Add(notice);
        _host.Controls.Add(notice);
        Locate();
        if (_timer.Enabled) return;
        _lastTick = Environment.TickCount64;
        _timer.Start();
    }

    // A notice behind another tab has not been seen yet, so its time does not run.
    internal void Advance(long now, Func<Control, bool> hovered)
    {
        long elapsed = Math.Max(0, now - _lastTick);
        _lastTick = now;
        foreach (var item in _items.ToArray())
            if (item.Visible && !hovered(item) && (item.Remaining -= elapsed) <= 0)
                Remove(item);
    }

    internal void Locate()
    {
        Rectangle area = _area();
        int gap = _host.LogicalToDeviceUnits(6), y = area.Top;
        int width = Math.Max(1, Math.Min(area.Width, _host.LogicalToDeviceUnits(560)));
        foreach (var item in _items)
        {
            item.Fit(width);
            item.Location = new Point(area.Left + (area.Width - item.Width) / 2, y);
            item.BringToFront();
            y = item.Bottom + gap;
        }
    }

    internal void SetCapturing(bool capturing)
    {
        _capturing = capturing;
        foreach (var item in _items) item.Visible = !capturing;
    }

    private void HostResized(object? sender, EventArgs e) => Locate();

    private void Remove(Notice notice)
    {
        if (!_items.Remove(notice)) return;
        _host.Controls.Remove(notice);
        notice.Dispose();
        if (_items.Count == 0) _timer.Stop();
        else Locate();
    }

    private static bool IsHovered(Control item) =>
        item.IsHandleCreated && NativeInput.IsFocusWithin(item.Handle, NativeInput.WindowFromPoint(Cursor.Position));

    public void Dispose()
    {
        _host.ClientSizeChanged -= HostResized;
        _timer.Dispose();
        foreach (var item in _items.ToArray()) Remove(item);
    }

    internal sealed class Notice : Panel
    {
        private readonly Label _text;
        private readonly Label _close;
        private readonly bool _error;
        internal string Message { get; }
        [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
        internal long Remaining { get; set; } = DurationMilliseconds;
        internal event Action? CloseRequested;

        internal Notice(Control host, string message, bool error)
        {
            Message = message;
            _error = error;
            AccessibleName = "接続画面の通知";
            AccessibleRole = AccessibleRole.Alert;
            BackColor = Color.White;
            ForeColor = Ui.Ink;
            _text = new Label { Text = message, UseMnemonic = false };
            _close = new Label
            {
                Text = "×", TextAlign = ContentAlignment.MiddleCenter, Cursor = Cursors.Hand,
                Size = host.LogicalToDeviceUnits(new Size(30, 28)),
                AccessibleName = "通知を閉じる", AccessibleRole = AccessibleRole.PushButton
            };
            _close.Click += (_, _) => CloseRequested?.Invoke();
            Controls.AddRange([_text, _close]);
        }

        internal void Fit(int width)
        {
            int edge = LogicalToDeviceUnits(16), pad = LogicalToDeviceUnits(9);
            int room = Math.Max(1, width - edge - _close.Width - 2 * pad);
            Size text = TextRenderer.MeasureText(Message, _text.Font, new Size(room, int.MaxValue),
                TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix);
            // Label drawing needs slightly more room than the measured text.
            _text.SetBounds(edge, pad, Math.Min(room, text.Width + pad), text.Height);
            Size = new Size(_text.Right + pad + _close.Width, Math.Max(_close.Height, text.Height) + 2 * pad);
            _close.Location = new Point(Width - _close.Width - LogicalToDeviceUnits(4), LogicalToDeviceUnits(5));
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            using var accent = new SolidBrush(_error ? Color.Firebrick : Ui.Accent);
            e.Graphics.FillRectangle(accent, 0, 0, LogicalToDeviceUnits(5), Height);
            ControlPaint.DrawBorder(e.Graphics, ClientRectangle, Ui.Muted, ButtonBorderStyle.Solid);
        }
    }
}

/// <summary>Remembers which copy already produced which warning. Never holds clipboard contents.</summary>
internal sealed class ClipboardWarnings
{
    private const int Limit = 64;
    private readonly List<(bool ToRemote, uint Copy, string Reason)> _shown = [];

    internal bool IsNew(bool toRemote, uint copy, string reason)
    {
        if (_shown.Contains((toRemote, copy, reason))) return false;
        if (_shown.Count == Limit) _shown.RemoveAt(0);
        _shown.Add((toRemote, copy, reason));
        return true;
    }

    // The numbers of remote copies start again with each connection.
    internal void ForgetRemote() => _shown.RemoveAll(item => !item.ToRemote);
}
