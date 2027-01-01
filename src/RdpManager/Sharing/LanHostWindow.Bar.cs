namespace RdpManager.Sharing;

internal sealed partial class LanHostWindow
{
    private readonly TableLayoutPanel _outer;
    private readonly Label _rights = Ui.Label("");
    private readonly Button _move;
    private int _corner;
    private Point? _beforeShare;

    private void ShowSharedBar()
    {
        _beforeShare = Location;
        _corner = 0;
        SuspendLayout();
        _status.Visible = _rights.Visible = false;
        MinimumSize = _outer.MinimumSize = Size.Empty;
        Padding = new Padding(3);
        _outer.Location = new Point(Padding.Left, Padding.Top);
        _move.Visible = true;
        UpdateSharedState();
        ResumeLayout(true);
        PlaceBar();
    }

    private void RestoreHostWindow()
    {
        if (_beforeShare is not { } before) return;
        _beforeShare = null;
        SuspendLayout();
        _move.Visible = false;
        Text = WindowTitle.Create("このPCを共有");
        _status.Visible = _rights.Visible = true;
        Padding = new Padding(LogicalToDeviceUnits(14));
        _outer.Location = new Point(Padding.Left, Padding.Top);
        _outer.MinimumSize = LogicalToDeviceUnits(new Size(482, 0));
        MinimumSize = LogicalToDeviceUnits(new Size(540, 0));
        Location = before;
        ResumeLayout(true);
        RefreshPosition();
    }

    private void UpdateSharedState()
    {
        if (!Sharing || _session is not { } session || IsDisposed) return;
        bool allowed = session.ControlAllowed;
        UpdateReturnButton(session);
        var state = session.Paused ? "画面待機・一時停止" : session.Blocked ? "入力制限・閲覧のみ" :
            !allowed ? "閲覧のみ" : LanAdminHost.IsElevated ? "管理者操作可" : "操作可";
        Text = $"共有中　{PeerLabel}　{state}";
        _status.Text = $"共有中　{_monitor.SelectedItem}\n{PeerLabel}　{state}";
        _control.Text = allowed ? "操作を取り消す" : "操作を許可";
        _control.Enabled = allowed || !session.Paused;
        var stop = _peers.Count > 1 ? "全停止" : "停止";
        _stop.Text = _hotkey ? $"{stop} (Ctrl+Alt+F12)" : _peers.Count > 1 ? "すべて停止" : "共有を停止";
        _stop.AccessibleName = _peers.Count > 1 ? "共有とすべての受付を停止" :
            _requests ? "共有と受付を停止" : "共有を停止";
        _help.SetToolTip(_stop, $"{_status.Text}\n{_stop.AccessibleName}");
        PlaceBar();
    }

    internal static Point BarLocation(Rectangle work, Size size, int corner)
    {
        int gap = Math.Clamp(Math.Min(work.Width - size.Width, work.Height - size.Height) / 2, 0, 8);
        return new Point(corner is 0 or 3 ? Math.Max(work.Left, work.Right - size.Width - gap) : work.Left + gap,
            corner is 0 or 1 ? Math.Max(work.Top, work.Bottom - size.Height - gap) : work.Top + gap);
    }

    private void MoveSharedBar()
    {
        if (!Sharing || _session?.Paused != false) return;
        _corner = (_corner + 1) % 4;
        PlaceBar();
    }

    private void PlaceBar()
    {
        if (Sharing && _screen is { } screen && !IsDisposed)
            Location = BarLocation(screen.WorkingArea, Size, _corner);
    }
}
