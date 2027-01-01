using RdpManager.Windows;

namespace RdpManager.Sharing;

internal sealed partial class LanViewerWindow
{
    private readonly Button _reconnect = Ui.Button("再接続", primary: true);
    private readonly Button _behind = Ui.Button("RDP を背面で復元");
    private readonly CheckBox _continueBehind = new()
    {
        AutoSize = true, Text = "この共有中は、以後も最小化したら背面で復元",
        Margin = new Padding(0, 10, 0, 0)
    };
    private ExternalWindow? _minimized, _autoBehind;
    private bool _ending, _restoring;
    private readonly Func<bool>? _matchesTarget;
    internal bool WaitingForReconnect => !Finished && _session?.CanReconnect == true;
    internal bool Leaving => !Finished && _session?.ReturnState == LanReturnState.Leaving;

    private Control MakeMessagePanel()
    {
        var center = Ui.Vertical(SizeType.AutoSize, SizeType.AutoSize, SizeType.AutoSize, SizeType.AutoSize);
        center.Dock = DockStyle.None;
        center.Anchor = AnchorStyles.None;
        center.AutoSize = true;
        center.AutoSizeMode = AutoSizeMode.GrowAndShrink;
        center.Margin = Padding.Empty;
        _reconnect.Anchor = _behind.Anchor = _continueBehind.Anchor = AnchorStyles.None;
        _reconnect.Visible = _behind.Visible = _continueBehind.Visible = false;
        _continueBehind.ForeColor = Color.White;
        _reconnect.Click += (_, _) => RequestReconnect();
        _behind.Click += async (_, _) => await RestoreBehindAsync();
        center.Controls.Add(_prompt, 0, 0);
        center.Controls.Add(_reconnect, 0, 1);
        center.Controls.Add(_behind, 0, 2);
        center.Controls.Add(_continueBehind, 0, 3);
        return center;
    }

    internal void RequestReconnect()
    {
        if (!WaitingForReconnect || IsDisposed) return;
        if (_matchesTarget?.Invoke() == false)
        {
            EndReturn();
            return;
        }
        if (!Visible) Show();
        if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
        Activate();
        _session?.RequestReconnect();
    }

    internal void DisconnectSharing()
    {
        if (Leaving) return;
        if (Sharing && _session?.LeaveSharing() == true) return;
        EndReturn();
    }

    internal void EndReturn()
    {
        _ending = true;
        Close();
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        base.OnFormClosing(e);
        if (e.Cancel || _ending || Finished || e.CloseReason != CloseReason.UserClosing) return;
        // The catalog owns the transport even when this viewer is hidden.
        // Closing while awaiting approval must instead withdraw the request.
        if (WaitingForReconnect || Leaving || Sharing && _session?.LeaveSharing() == true)
        {
            e.Cancel = true;
            Hide();
        }
    }

    private void OnViewerReturnChanged()
    {
        if (IsDisposed || _session is not { } session) return;
        if (session.ReturnState == LanReturnState.Live)
        {
            _endButton.Text = "切断";
            _reconnect.Visible = false;
            return;
        }

        Sharing = false;
        _view.Clear();
        _view.Visible = _zoom.Visible = _moveBar.Visible = _pixels.Visible = false;
        ResetRestore();
        _reconnect.Visible = session.CanReconnect;
        _endButton.Enabled = !Leaving;
        _endButton.Text = session.CanReconnect ? "待機を終了" : "閉じる";
        (_state.Text, _prompt.Text) = session.ReturnState switch
        {
            LanReturnState.Leaving => ("切断中", "画面と操作を停止しています。"),
            LanReturnState.Waiting when session.PublisherBusy => ("共有元は使用中です",
                "別の端末が使用中か、共有元が設定中・保護画面です。\nしばらくしてから再接続してください。"),
            LanReturnState.Waiting => ("切断済み　再接続できます",
                "画面と操作は停止しています。\n相手の受付中は、コード不要で再接続できます。\n× で閉じても接続先一覧から再接続できます。"),
            LanReturnState.Requesting => ("再接続の承認待ち（60秒）", "共有元に再接続を申請しました。"),
            _ => ("共有終了", "再接続は許可されませんでした。")
        };
        Changed?.Invoke();
    }

    private void ResetRestore()
    {
        _minimized = _autoBehind = null;
        _behind.Visible = _continueBehind.Visible = _continueBehind.Checked = false;
    }

    private void OfferRestore()
    {
        if (_restoring || _session?.Paused != true || _end.IsCancellationRequested) return;
        _minimized = LanRdpPlacement.Find(_profile, _exchange?.Peer);
        _behind.Visible = _continueBehind.Visible = _minimized is not null;
        if (_minimized is null) return;
        if (_autoBehind == _minimized) _ = RestoreBehindAsync();
        else _continueBehind.Checked = false;
    }

    private async Task RestoreBehindAsync()
    {
        if (_restoring || _minimized is not { } target || _session?.Paused != true) return;
        _restoring = true;
        _behind.Enabled = false;
        _autoBehind = _continueBehind.Checked ? target : null;
        try
        {
            if (await LanRdpPlacement.RestoreAsync(target, _profile, _exchange?.Peer, _end.Token)) return;
            _autoBehind = null;
            if (!IsDisposed && _session?.Paused == true)
                _prompt.Text = "対象の RDP を背面に戻せませんでした。\n手動で元のサイズに戻してください。";
        }
        catch (OperationCanceledException) when (_end.IsCancellationRequested) { }
        finally
        {
            _restoring = false;
            if (!IsDisposed) _behind.Enabled = true;
        }
    }
}
