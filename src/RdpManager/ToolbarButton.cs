using System.Drawing.Drawing2D;

namespace RdpManager;

internal enum ToolbarIcon
{
    None, Add, Connect, Edit, Templates, Export, Menu, Camera, Keys, Microphone, Speaker,
    Hide, FullScreen, Restore, Disconnect, Reconnect, Undo, Settings, ClipboardSend, ClipboardReceive, Shrink, Enlarge,
    List, Thumbnails, ClipboardSync, StopReconnect, More, MonitorTarget, ScreenResolution, Record, DownArrow, Folder, Tray
}

internal sealed class ToolbarButton : Button
{
    private ToolbarIcon _icon;
    private Control? _commandAnchor;
    internal bool OpensMenu { get; }
    internal bool? ToggleState { get; private set; }
    /// <summary>The running transfer drawn on the clipboard icon: up to the remote PC, down from it.</summary>
    internal bool? TransferToRemote { get; private set; }
    private const int TransferSteps = 6;
    private int _transferStep;
    internal Control CommandAnchor => _commandAnchor ?? this;
    private string? _unavailableReason;

    /// <summary>
    /// Shows the command as unavailable while keeping the button enabled, so that its tooltip can explain why.
    /// Clicks are ignored while a reason is set.
    /// </summary>
    internal void SetUnavailable(string? reason, ToolTip hint)
    {
        if (_unavailableReason == reason)
            return;
        _unavailableReason = reason;
        AccessibleDescription = reason;
        hint.SetToolTip(this, reason is null ? AccessibleName : $"{AccessibleName}（使用不可）\n{reason}");
        AccessibilityNotifyClients(AccessibleEvents.DescriptionChange, -1);
        Invalidate();
    }

    internal bool IsUnavailable => _unavailableReason is not null;

    protected override void OnClick(EventArgs e)
    {
        if (_unavailableReason is null)
            base.OnClick(e);
    }

    internal ToolbarButton(string name, ToolbarIcon icon, ToolTip hint, EventHandler? click = null,
        bool opensMenu = false, bool primary = false)
    {
        _icon = icon;
        OpensMenu = opensMenu;
        AccessibleName = name;
        Size = new Size(opensMenu ? 52 : 40, 34);
        Margin = new Padding(0, 0, 7, 0);
        FlatStyle = FlatStyle.Flat;
        FlatAppearance.BorderColor = primary ? Ui.Accent : Ui.Line;
        BackColor = primary ? Ui.Accent : Color.White;
        ForeColor = primary ? Color.White : CommandColor(icon);
        UseVisualStyleBackColor = false;
        hint.SetToolTip(this, name);
        if (click is not null)
            Click += click;
    }

    internal void SetCommand(string name, ToolbarIcon icon, ToolTip hint)
    {
        if (AccessibleName == name)
            return;
        _icon = icon;
        AccessibleName = name;
        ForeColor = ToggleState == true ? Color.White : CommandColor(icon);
        hint.SetToolTip(this, _unavailableReason is null ? name : $"{name}（使用不可）\n{_unavailableReason}");
        AccessibilityNotifyClients(AccessibleEvents.NameChange, -1);
        Invalidate();
    }

    private static Color CommandColor(ToolbarIcon icon) =>
        icon is ToolbarIcon.Disconnect or ToolbarIcon.StopReconnect ? Color.Firebrick : Ui.Ink;

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        if (_icon == ToolbarIcon.None)
            return;

        var g = e.Graphics;
        GraphicsState state = g.Save();
        g.SmoothingMode = SmoothingMode.AntiAlias;
        float scale = DeviceDpi / 96f;
        bool showArrow = OpensMenu && (_icon != ToolbarIcon.More || ClientSize.Width >= 44 * scale);
        float center = ClientSize.Width / 2f - (showArrow ? 6 * scale : 0);
        g.TranslateTransform(center - 10 * scale, (ClientSize.Height - 20 * scale) / 2f);
        g.ScaleTransform(scale, scale);
        Color color = Enabled && _unavailableReason is null ? ForeColor : SystemColors.GrayText;
        using var pen = new Pen(color, 1.55f) { LineJoin = LineJoin.Round, StartCap = LineCap.Round, EndCap = LineCap.Round };
        using var fill = new SolidBrush(color);
        DrawIcon(g, pen, fill);
        if (showArrow)
        {
            Point[] arrow = [new(26, 8), new(33, 8), new(29, 12)];
            g.FillPolygon(fill, arrow);
        }
        g.Restore(state);
    }

    internal void SetToggle(bool active)
    {
        ToggleState = active;
        BackColor = active ? Ui.Accent : Color.White;
        ForeColor = active ? Color.White : Ui.Ink;
        AccessibleDescription = active ? "オン" : "オフ";
        AccessibilityNotifyClients(AccessibleEvents.StateChange, -1);
        Invalidate();
    }

    internal void SetTransfer(bool? toRemote)
    {
        if (TransferToRemote == toRemote) return;
        TransferToRemote = toRemote;
        _transferStep = 0;
        Invalidate();
    }

    internal void AdvanceTransfer()
    {
        if (TransferToRemote is null) return;
        _transferStep = (_transferStep + 1) % TransferSteps;
        Invalidate();
    }

    internal void InvokeFromMenu(Control anchor)
    {
        if (!Enabled || IsDisposed)
            return;
        _commandAnchor = anchor;
        try
        {
            OnClick(EventArgs.Empty);
        }
        finally
        {
            _commandAnchor = null;
        }
    }

    private void DrawIcon(Graphics g, Pen pen, Brush fill)
    {
        switch (_icon)
        {
            case ToolbarIcon.More:
                for (int x = 3; x <= 15; x += 6)
                    g.FillEllipse(fill, x, 9, 3, 3);
                break;
            case ToolbarIcon.List:
                for (int y = 4; y <= 16; y += 6)
                {
                    g.FillEllipse(fill, 2, y - 1, 2, 2);
                    g.DrawLine(pen, 7, y, 18, y);
                }
                break;
            case ToolbarIcon.Thumbnails:
                g.DrawRectangle(pen, 2, 2, 6, 6);
                g.DrawRectangle(pen, 12, 2, 6, 6);
                g.DrawRectangle(pen, 2, 12, 6, 6);
                g.DrawRectangle(pen, 12, 12, 6, 6);
                break;
            case ToolbarIcon.Add:
                g.DrawLine(pen, 10, 3, 10, 17);
                g.DrawLine(pen, 3, 10, 17, 10);
                break;
            case ToolbarIcon.Connect:
                g.DrawRectangle(pen, 2, 3, 16, 12);
                g.DrawLine(pen, 7, 18, 13, 18);
                g.DrawLine(pen, 10, 15, 10, 18);
                Lines(new(7, 6), new(7, 12), new(13, 9), new(7, 6));
                break;
            case ToolbarIcon.Edit:
                Lines(new(3, 12), new(13, 2), new(18, 7), new(8, 17), new(2, 18), new(3, 12));
                g.DrawLine(pen, 11, 4, 16, 9);
                break;
            case ToolbarIcon.Templates:
                g.DrawRectangle(pen, 2, 4, 14, 14);
                Lines(new(6, 2), new(18, 2), new(18, 15));
                g.DrawLine(pen, 5, 8, 13, 8);
                g.DrawLine(pen, 5, 12, 13, 12);
                break;
            case ToolbarIcon.Folder:
                Lines(new(2, 16), new(2, 4), new(8, 4), new(10, 6), new(17, 6), new(17, 8));
                Lines(new(2, 16), new(5, 9), new(19, 9), new(16, 16), new(2, 16));
                break;
            case ToolbarIcon.Tray:
                Lines(new(4, 12), new(2, 12), new(2, 2), new(18, 2), new(18, 12), new(16, 12));
                g.DrawLine(pen, 10, 7, 10, 15);
                Lines(new(7, 12), new(10, 15), new(13, 12));
                Lines(new(2, 16), new(2, 18), new(18, 18), new(18, 16));
                break;
            case ToolbarIcon.Export:
                Lines(new(2, 12), new(2, 17), new(18, 17), new(18, 12));
                g.DrawLine(pen, 10, 2, 10, 13);
                Lines(new(6, 9), new(10, 13), new(14, 9));
                break;
            case ToolbarIcon.Menu:
                g.DrawLine(pen, 3, 5, 17, 5);
                g.DrawLine(pen, 3, 10, 17, 10);
                g.DrawLine(pen, 3, 15, 17, 15);
                break;
            case ToolbarIcon.DownArrow:
                g.FillPolygon(fill, [new Point(5, 8), new Point(15, 8), new Point(10, 13)]);
                break;
            case ToolbarIcon.Record:
                g.FillEllipse(fill, 5, 5, 10, 10);
                g.DrawEllipse(pen, 1.5f, 1.5f, 17, 17);
                break;
            case ToolbarIcon.Camera:
                Lines(new(1, 6), new(5, 6), new(7, 3), new(13, 3), new(15, 6), new(19, 6),
                    new(19, 17), new(1, 17), new(1, 6));
                g.DrawEllipse(pen, 7, 8, 6, 6);
                break;
            case ToolbarIcon.Keys:
                g.DrawRectangle(pen, 1, 4, 18, 12);
                for (int x = 4; x < 17; x += 4)
                {
                    g.FillRectangle(fill, x, 7, 2, 2);
                    g.FillRectangle(fill, x, 10, 2, 2);
                }
                g.DrawLine(pen, 6, 13, 14, 13);
                break;
            case ToolbarIcon.ClipboardSend:
            case ToolbarIcon.ClipboardReceive:
            case ToolbarIcon.ClipboardSync:
                Lines(new(5, 4), new(2, 4), new(2, 18), new(12, 18), new(12, 15));
                g.DrawRectangle(pen, 5, 2, 5, 4);
                Lines(new(10, 4), new(12, 4), new(12, 7));
                if (_icon == ToolbarIcon.ClipboardSync && TransferToRemote is bool up)
                {
                    using var bold = new Pen(pen.Color, 2.4f)
                        { LineJoin = LineJoin.Round, StartCap = LineCap.Round, EndCap = LineCap.Round };
                    float shift = _transferStep * 4f / (TransferSteps - 1) - 2, y = 12.5f + (up ? -shift : shift);
                    float tip = up ? y - 4 : y + 4;
                    g.DrawLine(bold, 14, y - 4, 14, y + 4);
                    g.DrawLines(bold, [new PointF(10.5f, y), new PointF(14, tip), new PointF(17.5f, y)]);
                    break;
                }
                if (_icon == ToolbarIcon.ClipboardSync)
                {
                    Lines(new(7, 10), new(19, 10), new(16, 7));
                    Lines(new(19, 15), new(7, 15), new(10, 12));
                    break;
                }
                bool send = _icon == ToolbarIcon.ClipboardSend;
                g.DrawLine(pen, 7, 11, 19, 11);
                int head = send ? 19 : 7;
                int shoulder = send ? 15 : 11;
                Lines(new(shoulder, 7), new(head, 11), new(shoulder, 15));
                break;
            case ToolbarIcon.Shrink:
            case ToolbarIcon.Enlarge:
                g.DrawRectangle(pen, 2, 2, 16, 16);
                if (_icon == ToolbarIcon.Shrink)
                {
                    Lines(new(5, 5), new(9, 9), new(6, 9));
                    g.DrawLine(pen, 9, 6, 9, 9);
                    Lines(new(15, 15), new(11, 11), new(14, 11));
                    g.DrawLine(pen, 11, 11, 11, 14);
                }
                else
                {
                    Lines(new(9, 9), new(5, 5), new(5, 8));
                    g.DrawLine(pen, 5, 5, 8, 5);
                    Lines(new(11, 11), new(15, 15), new(15, 12));
                    g.DrawLine(pen, 12, 15, 15, 15);
                }
                break;
            case ToolbarIcon.Microphone:
                g.DrawEllipse(pen, 7, 1, 6, 11);
                g.DrawArc(pen, 4, 4, 12, 11, 0, 180);
                g.DrawLine(pen, 10, 15, 10, 19);
                g.DrawLine(pen, 6, 19, 14, 19);
                break;
            case ToolbarIcon.Speaker:
                Lines(new(1, 7), new(5, 7), new(10, 3), new(10, 17), new(5, 13), new(1, 13), new(1, 7));
                g.DrawArc(pen, 6, 5, 10, 10, -60, 120);
                g.DrawArc(pen, 3, 2, 16, 16, -55, 110);
                break;
            case ToolbarIcon.Hide:
                g.DrawRectangle(pen, 2, 3, 16, 14);
                g.DrawLine(pen, 6, 12, 14, 12);
                break;
            case ToolbarIcon.FullScreen:
                DrawCorners(inward: false);
                break;
            case ToolbarIcon.MonitorTarget:
                g.DrawRectangle(pen, 1, 2, 18, 13);
                g.DrawLine(pen, 10, 15, 10, 19);
                g.DrawLine(pen, 6, 19, 14, 19);
                g.DrawLine(pen, 5, 8, 15, 8);
                Lines(new(12, 5), new(15, 8), new(12, 11));
                break;
            case ToolbarIcon.ScreenResolution:
                g.DrawRectangle(pen, 1, 3, 18, 14);
                g.DrawLine(pen, 6, 13, 14, 7);
                Lines(new(10, 7), new(14, 7), new(14, 11));
                Lines(new(6, 9), new(6, 13), new(10, 13));
                break;
            case ToolbarIcon.Restore:
                DrawCorners(inward: true);
                break;
            case ToolbarIcon.Disconnect:
            case ToolbarIcon.Reconnect:
                DrawLink(_icon == ToolbarIcon.Reconnect);
                break;
            case ToolbarIcon.StopReconnect:
                g.FillRectangle(fill, 5, 5, 10, 10);
                break;
            case ToolbarIcon.Undo:
                Lines(new(7, 3), new(2, 8), new(7, 13));
                g.DrawLine(pen, 2, 8, 12, 8);
                g.DrawArc(pen, 6, 8, 12, 10, -90, 180);
                break;
            case ToolbarIcon.Settings:
                var teeth = new PointF[32];
                for (int i = 0; i < teeth.Length; i++)
                {
                    double angle = (i - 1.5) * 2 * Math.PI / teeth.Length;
                    double radius = i % 4 is 1 or 2 ? 8 : 6;
                    teeth[i] = new PointF((float)(10 + radius * Math.Cos(angle)), (float)(10 + radius * Math.Sin(angle)));
                }
                g.DrawPolygon(pen, teeth);
                g.DrawEllipse(pen, 7, 7, 6, 6);
                break;
        }

        void Lines(params Point[] points) => g.DrawLines(pen, points);

        void DrawLink(bool connected)
        {
            GraphicsState state = g.Save();
            g.TranslateTransform(10, 10);
            g.RotateTransform(-45);
            g.DrawArc(pen, -10, -3, 6, 6, 90, 180);
            g.DrawArc(pen, 4, -3, 6, 6, 270, 180);
            int gap = connected ? 2 : 4;
            g.DrawLine(pen, -7, -3, -gap, -3);
            g.DrawLine(pen, -7, 3, -gap, 3);
            g.DrawLine(pen, gap, -3, 7, -3);
            g.DrawLine(pen, gap, 3, 7, 3);
            if (connected)
                g.DrawLine(pen, -4, 0, 4, 0);
            else
            {
                g.DrawLine(pen, 0, -4, 0, -7);
                g.DrawLine(pen, 0, 4, 0, 7);
            }
            g.Restore(state);
        }

        void DrawCorners(bool inward)
        {
            if (inward)
            {
                Lines(new(2, 7), new(7, 7), new(7, 2));
                Lines(new(13, 2), new(13, 7), new(18, 7));
                Lines(new(2, 13), new(7, 13), new(7, 18));
                Lines(new(13, 18), new(13, 13), new(18, 13));
            }
            else
            {
                Lines(new(2, 7), new(2, 2), new(7, 2));
                Lines(new(13, 2), new(18, 2), new(18, 7));
                Lines(new(2, 13), new(2, 18), new(7, 18));
                Lines(new(13, 18), new(18, 18), new(18, 13));
            }
        }
    }
}
