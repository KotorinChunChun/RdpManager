using System.Drawing.Drawing2D;
using RdpManager.Windows;

namespace RdpManager;

internal sealed class FullScreenBar : IDisposable
{
    private const int TransitionDelayMilliseconds = 500;
    private readonly Control _presentation;
    private readonly Control _toolbar;
    private readonly Func<bool> _popupOpen;
    private readonly Panel _bar = new() { Visible = false, BackColor = Ui.Canvas };
    private readonly Panel _middle = new();
    private readonly PinButton _pin = new();
    private readonly HeaderLabel _connectionName = new()
    {
        Font = Ui.Bold, BackColor = Ui.Sidebar, ForeColor = Color.White,
        TextAlign = ContentAlignment.MiddleLeft, AutoEllipsis = true, UseMnemonic = false,
        AccessibleName = "全画面の接続先名"
    };
    private readonly Button? _exit;
    private readonly Func<string>? _sourceName;
    private readonly ContextMenuStrip? _pinMenu;
    private string _targetName;
    private int? _pinRgb;
    private readonly ToolTip _hint = new();
    private readonly System.Windows.Forms.Timer _clock = new() { Interval = 20 };
    private Point? _press;
    private int _pressLeft;
    private bool _dragged;
    private double? _relativeLeft;
    private long? _hoverStarted;
    private long? _outsideSince;
    private bool _expanded;
    private bool _positioning;
    private int _desktopTopMargin;
    private bool _automaticallyVisible;
    private bool _capturing;
    private Rectangle? _viewport;
    private Rectangle Viewport => _viewport ?? _presentation.ClientRectangle;

    internal int ReservedHeight { get; private set; }
    internal event Action<int>? ReservedHeightChanged;

    internal FullScreenBar(Control presentation, Control toolbar, string connectionName, Action leave,
        Func<bool>? popupOpen = null, Action<Point>? dragToWindow = null, bool exitInToolbar = false,
        Func<string>? sourceName = null,
        int? pinRgb = null, Func<int?, bool>? savePinColor = null)
    {
        _presentation = presentation;
        _toolbar = toolbar;
        _popupOpen = popupOpen ?? (() => false);
        _targetName = connectionName;
        _sourceName = sourceName;
        _pinRgb = pinRgb;
        if (savePinColor is not null)
        {
            _pinMenu = new ContextMenuStrip { Font = Ui.Body };
            AddColor("既定色に戻す", null);
            _pinMenu.Items.Add(new ToolStripSeparator());
            AddColor("紺", 0x162747);
            AddColor("青", 0x2255A7);
            AddColor("緑", 0x17664F);
            AddColor("えんじ", 0x823751);
            AddColor("金", 0xF5C35A);
            AddColor("ライトグレー", 0xDDE5EF);
            _pin.ContextMenuStrip = _connectionName.ContextMenuStrip = _pinMenu;
        }
        RefreshHeader();

        void AddColor(string name, int? rgb)
        {
            var item = new ToolStripMenuItem(name);
            if (rgb is int value)
            {
                var swatch = new Bitmap(16, 16);
                using var graphics = Graphics.FromImage(swatch);
                graphics.Clear(Color.FromArgb(value | unchecked((int)0xff000000)));
                item.Image = swatch;
                item.Disposed += (_, _) => swatch.Dispose();
            }
            item.Click += (_, _) =>
            {
                if (savePinColor!(rgb))
                {
                    SetPinColor(rgb);
                }
            };
            _pinMenu!.Items.Add(item);
        }
        if (!exitInToolbar)
            _exit = new ToolbarButton("全画面解除", ToolbarIcon.Restore, _hint, (_, _) => leave());
        _hint.SetToolTip(_pin, "クリックで固定・解除。左右へ移動し、下へドラッグすると全画面を解除します。");
        _pin.Click += (_, _) =>
        {
            if (_dragged)
                return;
            _pin.Pinned = !_pin.Pinned;
            RefreshHeader();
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
                _pressLeft = _bar.Left + _pin.Left;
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
        _presentation.ClientSizeChanged += PresentationResized;
        _toolbar.Layout += ToolbarLayout;
        _clock.Tick += (_, _) =>
        {
            Point pointer = Cursor.Position;
            if (_presentation.FindForm() is { IsHandleCreated: true } host &&
                (host.Handle == NativeInput.GetForegroundWindow() ||
                 NativeInput.IsFocusWithin(host.Handle, NativeInput.WindowFromPoint(pointer))))
                UpdatePointer(_presentation.PointToClient(pointer), Environment.TickCount64);
            else
                UpdatePointer(new Point(-1, -1), Environment.TickCount64);
        };
    }

    private void PresentationResized(object? sender, EventArgs e) => Position();

    private void ToolbarLayout(object? sender, LayoutEventArgs e)
    {
        if (_clock.Enabled && _toolbar.Parent == _middle)
            Position();
    }

    internal void Enter()
    {
        _middle.Controls.Add(_toolbar);
        _bar.BringToFront();
        _pin.Pinned = false;
        RefreshHeader();
        Hide();
        _clock.Start();
        Position();
    }

    internal void SetConnectionName(string name)
    {
        _targetName = name;
        RefreshHeader();
        Position();
    }

    internal void SetPinColor(int? rgb)
    {
        _pinRgb = rgb;
        RefreshHeader();
    }

    internal void RefreshHeader()
    {
        string? source = _sourceName?.Invoke();
        _connectionName.Text = string.IsNullOrEmpty(source) ? _targetName : $"{source}\n→ {_targetName}";
        _hint.SetToolTip(_connectionName, _connectionName.Text);
        Color background = _pinRgb is int rgb ? Color.FromArgb(rgb | unchecked((int)0xff000000)) : Ui.Sidebar;
        Color foreground = background.GetBrightness() >= .60f ? Ui.Ink : Color.White;
        _connectionName.BackColor = background;
        _connectionName.ForeColor = foreground;
        _pin.BackColor = _pinRgb.HasValue || !_pin.Pinned ? background : Ui.Accent;
        _pin.ForeColor = foreground;
        Position();
    }

    internal void Exit()
    {
        _clock.Stop();
        if (_toolbar is SessionToolRow row) row.SetPinGap(null);
        _pin.Pinned = false;
        _press = null;
        _dragged = false;
        Hide();
    }

    internal void UpdatePointer(Point pointer, long time)
    {
        if (_automaticallyVisible || _capturing || _pin.Pinned || _pin.Capture || _connectionName.Capture ||
            (_bar.Visible && (_popupOpen() || _pinMenu?.Visible == true)))
        {
            _outsideSince = null;
            return;
        }
        var header = new Rectangle(_bar.Left + _pin.Left, _bar.Top, _connectionName.Right - _pin.Left, _pin.Height);
        bool onHeader = header.Contains(pointer);
        Rectangle viewport = Viewport;
        bool onEdge = pointer.X >= viewport.Left && pointer.X < viewport.Right &&
            pointer.Y >= viewport.Top && pointer.Y < viewport.Top + _presentation.LogicalToDeviceUnits(12);
        if (!onEdge && !(_bar.Visible && _bar.Bounds.Contains(pointer)))
        {
            _outsideSince ??= time;
            _hoverStarted = null;
            if (_bar.Visible && time - _outsideSince.Value >= TransitionDelayMilliseconds)
                Hide();
            return;
        }
        _outsideSince = null;
        if (!_bar.Visible)
        {
            _bar.Visible = true;
            _bar.BringToFront();
        }
        if (onHeader && !_expanded)
        {
            _hoverStarted ??= time;
            if (time - _hoverStarted.Value >= TransitionDelayMilliseconds)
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
        Rectangle viewport = Viewport;
        int width = viewport.Width;
        if (width > 0)
        {
            _relativeLeft = (double)Math.Clamp(left - viewport.Left, 0, width) / width;
            Position();
        }
    }

    internal void SetViewport(Rectangle? viewport)
    {
        _viewport = viewport;
        Position();
    }

    internal void SetDesktopTopMargin(int height)
    {
        if (_desktopTopMargin == height)
            return;
        _desktopTopMargin = height;
        Position();
    }

    internal void SetCapturing(bool capturing)
    {
        _capturing = capturing;
        if (capturing && !_pin.Pinned)
            Hide();
        else
            Position();
    }

    private void Position()
    {
        if (_positioning)
            return;
        _positioning = true;
        int reservation;
        try { reservation = PositionControls(); }
        finally { _positioning = false; }
        SetReservation(reservation);
    }

    private int PositionControls()
    {
        Rectangle viewport = Viewport;
        int available = viewport.Width;
        if (available <= 0 || _toolbar.Parent != _middle)
            return ReservedHeight;
        int pinWidth = Math.Min(available, _presentation.LogicalToDeviceUnits(44));
        Size exitSize = _exit?.GetPreferredSize(Size.Empty) ?? Size.Empty;
        int exitWidth = _exit is null ? 0 : exitSize.Width + _presentation.LogicalToDeviceUnits(10);
        if (_toolbar is SessionToolRow row)
            return PositionSplitRow(row, viewport, pinWidth);
        int toolbarWidth = _toolbar.GetPreferredSize(new Size(int.MaxValue, 0)).Width;
        int minimumToolbarWidth = _presentation.LogicalToDeviceUnits(235);
        bool toolsOnLeft = _relativeLeft >= 0.5;
        int midpoint = (available + 1) / 2;
        int nameWidth = TextRenderer.MeasureText(_connectionName.Text, _connectionName.Font, Size.Empty,
            TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix).Width + _presentation.LogicalToDeviceUnits(14);
        int spaceBesidePin = Math.Max(0, available - pinWidth - exitWidth);
        int nameAllowance = Math.Max(spaceBesidePin - toolbarWidth,
            Math.Min(_presentation.LogicalToDeviceUnits(80), spaceBesidePin - minimumToolbarWidth));
        if (toolsOnLeft)
            nameAllowance = Math.Min(nameAllowance, available - midpoint - pinWidth);
        nameWidth = Math.Min(nameWidth, Math.Min(_presentation.LogicalToDeviceUnits(240), Math.Max(0, nameAllowance)));
        int headerWidth = pinWidth + nameWidth;
        int toolsWidth = Math.Min(available - headerWidth, toolbarWidth + exitWidth);
        int maxHeaderLeft = available - headerWidth;
        int requestedLeft = _relativeLeft is double ratio
            ? (int)Math.Round(ratio * available) : (available - headerWidth - toolsWidth) / 2;
        int headerLeft = toolsOnLeft
            ? Math.Clamp(requestedLeft, Math.Min(maxHeaderLeft, Math.Max(midpoint, toolsWidth)), maxHeaderLeft)
            : Math.Clamp(requestedLeft, 0, Math.Min(midpoint - 1, maxHeaderLeft - toolsWidth));
        int middleWidth = Math.Max(0, toolsWidth - exitWidth);
        int expandedHeight = Math.Max(pinWidth, _toolbar.GetPreferredSize(new Size(middleWidth, 0)).Height);
        bool automaticallyVisible = _clock.Enabled && !_capturing && _desktopTopMargin >= expandedHeight;
        bool showTools = _expanded || automaticallyVisible;
        int headerOffset = showTools && toolsOnLeft ? toolsWidth : 0;
        int toolsOffset = toolsOnLeft ? 0 : headerWidth;
        int width = headerWidth + (showTools ? toolsWidth : 0);
        int height = showTools ? expandedHeight : pinWidth;

        _bar.SuspendLayout();
        _bar.SetBounds(viewport.X + headerLeft - headerOffset, viewport.Y, width, height);
        _pin.SetBounds(headerOffset, 0, pinWidth, pinWidth);
        _connectionName.SetBounds(headerOffset + pinWidth, 0, nameWidth, pinWidth);
        _middle.SetBounds(toolsOffset, 0, middleWidth, height);
        if (_exit is not null)
        {
            _exit.SetBounds(toolsOffset + middleWidth, Math.Max(0, (pinWidth - exitSize.Height) / 2), exitSize.Width, exitSize.Height);
            _exit.Visible = showTools;
        }
        _middle.Visible = showTools;
        _bar.ResumeLayout();
        if (_automaticallyVisible != automaticallyVisible)
        {
            _automaticallyVisible = automaticallyVisible;
            _hoverStarted = _outsideSince = null;
            if (automaticallyVisible)
            {
                _bar.Visible = true;
                _bar.BringToFront();
            }
            else if (!_expanded)
            {
                _bar.Visible = false;
            }
        }
        return _pin.Pinned ? height : 0;
    }

    private int PositionSplitRow(SessionToolRow row, Rectangle viewport, int pinWidth)
    {
        int maxName = Math.Min(_presentation.LogicalToDeviceUnits(240), Math.Max(0, viewport.Width - pinWidth));
        int nameWidth = Math.Min(maxName, _connectionName.Text.Split('\n').Max(line =>
            TextRenderer.MeasureText(line, _connectionName.Font, Size.Empty,
                TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix).Width) + _presentation.LogicalToDeviceUnits(14));
        int headerWidth = pinWidth + nameWidth;
        int centeredLeft = (viewport.Width - headerWidth) / 2;
        int requested = Math.Clamp(_relativeLeft is double ratio ? (int)Math.Round(ratio * viewport.Width)
            : centeredLeft, 0, viewport.Width - headerWidth);
        int toolsWidth = row.ExpandedWidth;
        bool canUseLeft = requested >= toolsWidth;
        bool canUseRight = viewport.Width - requested - headerWidth >= toolsWidth;
        bool split = !canUseLeft && !canUseRight;
        bool toolsOnLeft = canUseLeft && (requested > centeredLeft || !canUseRight);
        int expandedHeight = Math.Max(pinWidth, row.GetPreferredSize(new Size(viewport.Width, 0)).Height);
        bool automatic = _clock.Enabled && !_capturing && _desktopTopMargin >= expandedHeight;
        bool show = _expanded || automatic;
        int headerLeft = show && split ? centeredLeft : requested;
        int offset = show ? headerLeft : 0;
        _bar.SuspendLayout();
        _bar.SetBounds(viewport.X + (show ? 0 : headerLeft), viewport.Y,
            show ? viewport.Width : headerWidth, show ? expandedHeight : pinWidth);
        _pin.SetBounds(offset, 0, pinWidth, pinWidth);
        _connectionName.SetBounds(offset + pinWidth, 0, nameWidth, pinWidth);
        int gapLeft = split || toolsOnLeft ? headerLeft : 0;
        int gapRight = split || !toolsOnLeft ? headerLeft + headerWidth : viewport.Width;
        row.SetPinGap(Rectangle.FromLTRB(gapLeft, 0, gapRight, expandedHeight), split);
        _middle.SetBounds(0, 0, viewport.Width, expandedHeight);
        _middle.Visible = show;
        _middle.SendToBack();
        _bar.ResumeLayout();
        if (_automaticallyVisible != automatic)
        {
            _automaticallyVisible = automatic;
            _hoverStarted = _outsideSince = null;
            _bar.Visible = show;
            if (show) _bar.BringToFront();
        }
        return _pin.Pinned ? expandedHeight : 0;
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
        _presentation.ClientSizeChanged -= PresentationResized;
        _toolbar.Layout -= ToolbarLayout;
        _clock.Dispose();
        _hint.Dispose();
        _pinMenu?.Dispose();
        _bar.Dispose();
    }

    private sealed class HeaderLabel : Label
    {
        protected override void OnPaint(PaintEventArgs e)
        {
            string[] lines = Text.Split('\n');
            int height = Font.Height;
            int top = (Height - height * lines.Length) / 2;
            foreach (string line in lines)
            {
                TextRenderer.DrawText(e.Graphics, line, Font,
                    new Rectangle(0, top, Width, height), ForeColor,
                    TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
                top += height;
            }
        }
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
