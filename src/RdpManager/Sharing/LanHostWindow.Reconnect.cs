namespace RdpManager.Sharing;

internal sealed partial class LanHostWindow
{
    private readonly Button _returnSettings = Ui.Button("再接続設定…");
    private LanReconnectDialog? _policyDialog;

    private static string ModeCaption(LanReturnMode mode) => mode switch
    {
        LanReturnMode.View => "無人承認・閲覧",
        LanReturnMode.Control => "無人承認・操作可",
        _ => "毎回確認"
    };

    private void UpdateReturnButton(LanSession session)
    {
        _returnSettings.Visible = session.SupportsReconnect &&
            (Sharing || session.ReturnState == LanReturnState.Waiting);
        _returnSettings.Enabled = !session.Paused;
        _returnSettings.Text = session.ReturnMode switch
        {
            LanReturnMode.Control => "自動・操作可…",
            LanReturnMode.View => "自動・閲覧…",
            _ => "再接続設定…"
        };
        _returnSettings.AccessibleName = "再接続設定";
        _help.SetToolTip(_returnSettings, $"{PeerLabel}\n再接続　{ModeCaption(session.ReturnMode)}");
    }

    private void EditReturnPolicy()
    {
        if (_session is not { SupportsReconnect: true, Paused: false } session ||
            _peer is null || _policyDialog is not null || _desktop?.State != LanSurfaceState.Ready) return;
        var state = session.ReturnState;
        if (state is not (LanReturnState.Live or LanReturnState.Waiting)) return;
        using var dialog = new LanReconnectDialog(PeerLabel, session.ReturnMode, session.MayAutoControl, LanAdminHost.IsElevated);
        _policyDialog = dialog;
        try
        {
            if (session.IsLive) Pause(session, true);
            if (dialog.ShowDialog(this) == DialogResult.OK && !IsDisposed &&
                _session == session && session.ReturnState == state && _desktop?.State == LanSurfaceState.Ready &&
                session.SetReturnMode(dialog.Mode))
            {
                UpdateReturnButton(session);
                if (state == LanReturnState.Waiting) ShowWaitingForReturn(session);
                else UpdateSharedState();
            }
        }
        finally
        {
            // The next freshly captured image, never closing the settings page alone, resumes control.
            _policyDialog = null;
        }
    }

    private void ShowWaitingForReturn(LanSession session)
    {
        RefreshPeers();
        _status.ForeColor = Ui.Accent;
        _status.Text = $"再接続待ち　{PeerLabel}　{ModeCaption(session.ReturnMode)}\n画面の送信と操作は停止中です。受付を停止すると再度の照合が必要です。";
        _stop.Text = _stop.AccessibleName = _peers.Count > 1 ? "すべての受付を停止" : "受付を停止";
        _help.SetToolTip(_stop, "すべての端末の再接続と無人承認の設定を解除します。");
        RefreshPosition();
    }

    private void OnHostReturnChanged(LanSession session)
    {
        if (IsDisposed || _lifetime?.IsCancellationRequested != false) return;
        if (session.ReturnState == LanReturnState.Requesting && !SelectRequester(session)) return;
        if (_session != session) return;
        UpdateReturnButton(session);
        switch (session.ReturnState)
        {
            case LanReturnState.Waiting:
                if (!Sharing && _policyDialog is not null) return;
                _policyDialog?.Close();
                Sharing = false;
                _control.Visible = _approval.Visible = false;
                UnregisterStop();
                RestoreHostWindow();
                SetSharingTopMost(false);
                ShowWaitingForReturn(session);
                Changed?.Invoke();
                break;
            case LanReturnState.Requesting:
                if (_desktop?.State != LanSurfaceState.Ready || !Visible || !Listening)
                {
                    session.AnswerReconnect(LanPermission.Denied);
                    return;
                }
                if (session.AutomaticPermission is { } automatic)
                {
                    session.AnswerReconnect(automatic);
                    return;
                }
                _status.Text = "再接続の申請　60秒以内に確認してください。";
                _request.Text = $"確認済み　{PeerLabel}\n同じ画面の共有を再開しますか？";
                _compare = _checked.Visible = false;
                _checked.Checked = false;
                _approval.Visible = true;
                UpdatePermissionButtons();
                _stop.Focus();
                SetSharingTopMost(true);
                RefreshPosition();
                break;
            case LanReturnState.Live:
                _approval.Visible = false;
                if (Sharing) UpdateSharedState();
                break;
            case LanReturnState.Refused:
                _approval.Visible = false;
                _status.Text = "再接続を許可しませんでした。";
                break;
        }
    }
}
