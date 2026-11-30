using System.Drawing.Drawing2D;

namespace RdpManager;

internal sealed class FullScreenBar : IDisposable
{
    private readonly Control _presentation;
    private readonly Control _toolbar;
    private readonly Func<bool> _popupOpen;
    private readonly Panel _bar = new() { Visible = false, BackColor = Ui.Canvas };
    private readonly Panel _middle = new();
    private readonly PinButton _pin = new();
    private readonly Label _connectionName = new()
    {
        Font = Ui.Bold, BackColor = Ui.Sidebar, ForeColor = Color.White,
        TextAlign = ContentAlignment.MiddleLeft, AutoEllipsis = true, UseMnemonic = false,
        AccessibleName = "全画面の接続先名"
    };
    private readonly Button? _exit;
    private readonly ToolTip _hint = new();
    private readonly System.Windows.Forms.Timer _clock = new() { Interval = 40 };
    private Point? _press;
    private int _pressLeft;
    private bool _dragged;
    private double? _relativeLeft;
    private long? _hoverStarted;
    private long? _outsideSince;
    private bool _expanded;
    private bool _positioning;

    internal int ReservedHeight { get; private set; }
    internal event Action<int>? ReservedHeightChanged;

    internal FullScreenBar(Control presentation, Control toolbar, string connectionName, Action leave,
        Func<bool>? popupOpen = null, Action<Point>? dragToWindow = null, bool exitInToolbar = false)
    {
        _presentation = presentation;
        _toolbar = toolbar;
        _popupOpen = popupOpen ?? (() => false);
        _connectionName.Text = connectionName;
        _hint.SetToolTip(_connectionName, connectionName);
        if (!exitInToolbar)
            _exit = new ToolbarButton("全画面解除", ToolbarIcon.Restore, _hint, (_, _) => leave());
        _hint.SetToolTip(_pin, "クリックで固定・解除。左右へ移動し、下へドラッグすると全画面を解除します。");
        _pin.Click += (_, _) =>
        {
            if (_dragged)
                return;
            _pin.Pinned = !_pin.Pinned;
            _expanded = true;
            _outsideSince = null;
            Position();
        };
        foreach (Control header in new Control[] { _pin, _connectionName })
        {
            header.MouseDown += (_, e) =>
            {
                if (e.Button != MouseButtons.Left)
                    return;
                _press = header.PointToScreen(e.Location);
                _pressLeft = _bar.Left;
                _dragged = false;
                header.Capture = true;
            };
            header.MouseMove += (_, e) =>
            {
                if (_press is not Point origin || !header.Capture)
                    return;
                Point pointer = header.PointToScreen(e.Location);
                if (dragToWindow is not null && pointer.Y - origin.Y >= _presentation.LogicalToDeviceUnits(85))
                {
                    _dragged = true;
                    _press = null;
                    header.Capture = false;
                    dragToWindow(pointer);
                    return;
                }
                int delta = pointer.X - origin.X;
                if (_dragged || Math.Abs(delta) >= SystemInformation.DragSize.Width / 2)
                {
                    _dragged = true;
                    MovePin(_pressLeft + delta);
                }
            };
            header.MouseUp += (_, e) =>
            {
                if (e.Button != MouseButtons.Left)
                    return;
                if (header == _connectionName && _press.HasValue && !_dragged && header.ClientRectangle.Contains(e.Location))
                {
                    _expanded = true;
                    _outsideSince = null;
                    Position();
                }
                _press = null;
                header.Capture = false;
                if (_dragged && header.IsHandleCreated)
                    header.BeginInvoke(() => _dragged = false);
            };
        }
        _bar.Controls.AddRange([_pin, _connectionName, _middle]);
        if (_exit is not null)
            _bar.Controls.Add(_exit);
        _presentation.Controls.Add(_bar);
        _presentation.ClientSizeChanged += (_, _) => Position();
        _toolbar.Layout += (_, _) =>
        {
            if (_expanded && _toolbar.Parent == _middle)
                Position();
        };
        _clock.Tick += (_, _) =>
        {
            if (_presentation.FindForm() == Form.ActiveForm)
                UpdatePointer(_presentation.PointToClient(Cursor.Position), Environment.TickCount64);
            else
                UpdatePointer(new Point(-1, -1), Environment.TickCount64);
        };
    }

    internal void Enter()
    {
        _middle.Controls.Add(_toolbar);
        _bar.BringToFront();
        _pin.Pinned = false;
        Hide();
        Position();
        _clock.Start();
    }

    internal void SetConnectionName(string name)
    {
        _connectionName.Text = name;
        _hint.SetToolTip(_connectionName, name);
        Position();
    }

    internal void Exit()
    {
        _clock.Stop();
        _pin.Pinned = false;
        _press = null;
        _dragged = false;
        Hide();
    }

    internal void UpdatePointer(Point pointer, long time)
    {
        if (_pin.Pinned || _pin.Capture || _connectionName.Capture || _popupOpen())
        {
            _outsideSince = null;
            return;
        }
        bool onHeader = _bar.Visible && new Rectangle(_bar.Left, _bar.Top, _connectionName.Right, _pin.Height).Contains(pointer);
        bool onEdge = pointer.X >= 0 && pointer.X < _presentation.ClientSize.Width &&
            pointer.Y >= 0 && pointer.Y < _presentation.LogicalToDeviceUnits(5);
        if (!onEdge && !(_bar.Visible && _bar.Bounds.Contains(pointer)))
        {
            _outsideSince ??= time;
            if (!_expanded || time - _outsideSince.Value >= 1000)
                Hide();
            return;
        }
        _outsideSince = null;
        _bar.Visible = true;
        if ((onHeader || (onEdge && pointer.X >= _bar.Left && pointer.X < _bar.Left + _connectionName.Right)) && !_expanded)
        {
            _hoverStarted ??= time;
            if (time - _hoverStarted.Value >= 1000)
                _expanded = true;
        }
        else
        {
            _hoverStarted = null;
        }
        Position();
    }

    internal void MovePin(int left)
    {
        int width = _presentation.ClientSize.Width;
        if (width > 0)
        {
            _relativeLeft = (double)Math.Clamp(left, 0, width) / width;
            Position();
        }
    }

    internal void HideUnpinnedForCapture()
    {
        if (!_pin.Pinned)
            Hide();
    }

    private void Position()
    {
        if (_positioning)
            return;
        _positioning = true;
        try { PositionControls(); }
        finally { _positioning = false; }
    }

    private void PositionControls()
    {
        int available = _presentation.ClientSize.Width;
        if (available <= 0 || _toolbar.Parent != _middle)
            return;
        int pinWidth = Math.Min(available, _presentation.LogicalToDeviceUnits(44));
        Size exitSize = _exit?.GetPreferredSize(Size.Empty) ?? Size.Empty;
        int exitWidth = _exit is null ? 0 : exitSize.Width + _presentation.LogicalToDeviceUnits(10);
        int minimumToolbarWidth = _presentation.LogicalToDeviceUnits(235);
        int nameWidth = TextRenderer.MeasureText(_connectionName.Text, _connectionName.Font, Size.Empty,
            TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix).Width + _presentation.LogicalToDeviceUnits(14);
        nameWidth = Math.Min(nameWidth, Math.Min(_presentation.LogicalToDeviceUnits(240),
            Math.Max(0, available - pinWidth - exitWidth - minimumToolbarWidth)));
        int headerWidth = pinWidth + nameWidth;
        int minimumWidth = Math.Min(available, headerWidth + exitWidth + minimumToolbarWidth);
        int preferredWidth = headerWidth + exitWidth + _toolbar.GetPreferredSize(new Size(int.MaxValue, 0)).Width;
        int left = Math.Clamp(_relativeLeft is double ratio ? (int)Math.Round(ratio * available) :
            Math.Max(0, (available - preferredWidth) / 2), 0, available - minimumWidth);
        int width = _expanded ? Math.Min(available - left, preferredWidth) : headerWidth;
        int middleWidth = Math.Max(1, width - headerWidth - exitWidth);
        int height = _expanded ? Math.Max(pinWidth, _toolbar.GetPreferredSize(new Size(middleWidth, 0)).Height) : pinWidth;

        _bar.SuspendLayout();
        _bar.SetBounds(left, 0, width, height);
        _pin.SetBounds(0, 0, pinWidth, pinWidth);
        _connectionName.SetBounds(pinWidth, 0, nameWidth, pinWidth);
        _middle.SetBounds(headerWidth, 0, middleWidth, height);
        if (_exit is not null)
        {
            _exit.SetBounds(width - exitWidth, Math.Max(0, (pinWidth - exitSize.Height) / 2), exitSize.Width, exitSize.Height);
            _exit.Visible = _expanded;
        }
        _middle.Visible = _expanded;
        _bar.ResumeLayout();
        SetReservation(_pin.Pinned ? height : 0);
    }

    private void Hide()
    {
        _hoverStarted = null;
        _outsideSince = null;
        _expanded = false;
        _bar.Visible = false;
        Position();
        SetReservation(0);
    }

    private void SetReservation(int height)
    {
        if (ReservedHeight == height)
            return;
        ReservedHeight = height;
        ReservedHeightChanged?.Invoke(height);
    }

    public void Dispose()
    {
        _clock.Dispose();
        _hint.Dispose();
    }

    private sealed class PinButton : Button
    {
        private bool _pinned;

        internal PinButton()
        {
            FlatStyle = FlatStyle.Flat;
            FlatAppearance.BorderSize = 0;
            UseVisualStyleBackColor = false;
            ForeColor = Color.White;
            AccessibleName = "全画面バーのピン留め";
            AccessibleDescription = "クリックで固定・解除。左右にドラッグして移動。";
            Pinned = false;
        }

        [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
        internal bool Pinned
        {
            get => _pinned;
            set
            {
                _pinned = value;
                BackColor = value ? Ui.Accent : Ui.Sidebar;
                Invalidate();
            }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            Graphics g = e.Graphics;
            GraphicsState state = g.Save();
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TranslateTransform(Width / 2f, Height / 2f);
            g.ScaleTransform(DeviceDpi / 96f, DeviceDpi / 96f);
            if (!Pinned)
                g.RotateTransform(-36);
            using var line = new Pen(ForeColor, 1.7f) { LineJoin = LineJoin.Round, EndCap = LineCap.Round };
            Point[] head = [new(-6, -8), new(6, -8), new(4, -5), new(4, 0),
                new(7, 3), new(-7, 3), new(-4, 0), new(-4, -5)];
            g.DrawPolygon(line, head);
            g.DrawLine(line, 0, 3, 0, 10);
            g.Restore(state);
        }
    }
}
