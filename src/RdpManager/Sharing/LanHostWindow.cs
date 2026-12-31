using System.Net;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace RdpManager.Sharing;

// One attended share. Neither the listener nor its permissions survive closing this window.
internal sealed partial class LanHostWindow : Form
{
    private readonly ComboBox _transport = LanRtcExchange.ProtocolPicker();
    private readonly LanRtcExchange _exchange = new();
    private readonly ComboBox _address = Choice("共有元の LAN アドレス");
    private readonly ComboBox _monitor = Choice("共有するモニター");
    private readonly Label _status = Ui.Label("この PC のサインイン中の画面を共有できます。");
    private readonly TextBox _code = new() { ReadOnly = true, Dock = DockStyle.Fill, AccessibleName = "招待コード" };
    private readonly Label _request = Ui.Label("");
    private readonly CheckBox _checked = new() { AutoSize = true, Text = "相手に確認し、双方の確認番号が一致しました" };
    private readonly TableLayoutPanel _settings;
    private readonly TableLayoutPanel _approval;
    private readonly TableLayoutPanel _invitation;
    private readonly Button _control;
    private readonly Button _stop;
    private readonly Button _allow;
    private readonly Button _view;
    private readonly ToolTip _help = new();
    private readonly System.Windows.Forms.Timer _safety = new() { Interval = 500 };
    private CancellationTokenSource? _lifetime;
    private TaskCompletionSource<LanPermission>? _answer;
    private LanSession? _session;
    private Screen? _screen;
    private LanDesktop? _desktop;
    private bool _requests, _hotkey, _compare;
    private string _stopReason = "";
    private IPAddress? _peer;
    private const int StopHotkey = 1558;

    internal bool Listening => _lifetime is not null;
    internal bool Sharing { get; private set; }
    internal event Action? Changed;

    internal LanHostWindow(bool adminHost = false, bool isTest = false)
    {
        Text = WindowTitle.Create("このPCを共有");
        Icon = Ui.AppIcon;
        Font = Ui.Body;
        ForeColor = Ui.Ink;
        BackColor = Ui.Canvas;
        AutoScaleMode = AutoScaleMode.Dpi;
        StartPosition = FormStartPosition.CenterScreen;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MinimizeBox = MaximizeBox = false;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        Padding = new Padding(14);
        _status.AutoSize = true;
        _status.MaximumSize = new Size(490, 0);
        _status.Font = Ui.Bold;
        _status.Margin = new Padding(0, 0, 0, 7);
        _status.UseMnemonic = false;
        _status.AccessibleName = "共有の状態";
        _request.Font = Ui.Bold;
        _request.Margin = new Padding(0, 4, 0, 5);
        _request.AccessibleName = "申請元と確認番号";

        var receive = Ui.Button("接続申請を受け付ける", async (_, _) => await StartAsync(true), true);
        var issue = Ui.Button("招待コードを発行", async (_, _) => await StartAsync(false));
        var refresh = Ui.Button("再取得", (_, _) => RefreshDevices());
        _help.SetToolTip(receive, "相手の申請を受け付けます。接続ごとに両者の確認番号を照合します。");
        _help.SetToolTip(issue, "信頼する相手にだけ伝える5分間有効の使い切りコードを発行します。");
        _help.SetToolTip(_monitor, "選んだモニターに表示されるウィンドウや通知も共有されます。");
        _help.SetToolTip(_address, "相手の RdpManager に登録された PC 名または IP アドレスと対応するものを選択します。");
        _rights.Text = LanAdminHost.PrivilegeText(LanAdminHost.IsElevated);
        _rights.ForeColor = LanAdminHost.IsElevated ? Color.Firebrick : Ui.Ink;
        _rights.Font = Ui.Bold;
        _rights.AccessibleName = "管理者操作と UAC";
        _settings = Stack(
            Ui.Label("共有するモニター"), _monitor, Ui.Label("LAN アドレス"), _address,
            Ui.Label("画面共有の通信方式"), _transport, Ui.Row(receive, issue, refresh),
            Ui.Label("いずれも、この PC で許可するまで画面は送信されません。"),
            AdminActions(adminHost, isTest));

        var copy = Ui.Button("招待コードをコピー", (_, _) =>
        {
            try { if (_code.Text.Length != 0) { Clipboard.SetText(_code.Text); _code.SelectAll(); _code.Focus(); } }
            catch (ExternalException) { _status.Text = "コピーできません。招待コードを選択してコピーしてください。"; }
        });
        _help.SetToolTip(copy, "クリップボードを上書きします。信頼する相手にのみ伝えてください。");
        _invitation = Stack(_code, Ui.Row(copy), Ui.Label("このコードは1回限りです。信頼する相手にだけ伝えてください。"));

        _allow = Ui.Button("画面と操作を許可", (_, _) => Decide(LanPermission.Control));
        _view = Ui.Button("閲覧のみ許可", (_, _) => Decide(LanPermission.View));
        var deny = Ui.Button("拒否", (_, _) => Decide(LanPermission.Denied));
        _checked.CheckedChanged += (_, _) => UpdatePermissionButtons();
        _approval = Stack(_request, _checked, Ui.Label(LanAdminHost.IsElevated
            ? "操作を許可すると、相手は管理者アプリも操作できます。"
            : "操作を許可すると、相手がマウスとキーボードを使えます。"),
            Ui.Row(deny, _view, _allow));
        _control = Ui.Button("操作を許可", (_, _) =>
        {
            if (!Sharing || _session is null) return;
            _session.Grant(!_session.ControlAllowed);
            UpdateSharedState();
        });
        _help.SetToolTip(_control, "操作を取り消しても画面の閲覧は続きます。");
        _stop = Ui.Button("共有を停止", (_, _) => Stop("共有と受付を停止しました。"), true);
        _stop.BackColor = _stop.FlatAppearance.BorderColor = Color.FromArgb(172, 43, 53);
        _move = Ui.Button("移動", (_, _) => MoveSharedBar());
        _help.SetToolTip(_move, "このモニターの別の隅へ共有バーを移動します。");
        _outer = Stack(_status, _rights, _settings, _invitation, _exchange, _approval, Ui.Row(_stop, _control, _move));
        _outer.Dock = DockStyle.None;
        _outer.Location = new Point(Padding.Left, Padding.Top);
        _outer.MinimumSize = new Size(482, 0);
        MinimumSize = new Size(540, 0);
        Controls.Add(_outer);
        _move.Visible = _control.Visible = _stop.Visible = _invitation.Visible = _approval.Visible = false;
        _safety.Tick += (_, _) => CheckDesktop();
        RefreshDevices();
    }

    private static ComboBox Choice(string name) => new()
    {
        AccessibleName = name, DropDownStyle = ComboBoxStyle.DropDownList, Dock = DockStyle.Fill, Width = 456
    };

    private static TableLayoutPanel Stack(params Control[] items)
    {
        var panel = Ui.Vertical(Enumerable.Repeat(SizeType.AutoSize, items.Length).ToArray());
        panel.AutoSize = true;
        panel.AutoSizeMode = AutoSizeMode.GrowAndShrink;
        panel.Dock = DockStyle.Top;
        for (int i = 0; i < items.Length; ++i)
        {
            items[i].Margin = new Padding(0, 3, 0, 4);
            panel.Controls.Add(items[i], 0, i);
        }
        return panel;
    }

    private sealed record Output(Screen Screen, int Number)
    {
        public override string ToString() =>
            $"モニター {Number}{(Screen.Primary ? "（主）" : "")}　{Screen.Bounds.Width} × {Screen.Bounds.Height}";
    }

    private void RefreshDevices()
    {
        try
        {
            _address.Items.Clear();
            _monitor.Items.Clear();
            _address.Items.AddRange(LanInvitation.Addresses());
            if (_address.Items.Count > 0) _address.SelectedIndex = 0;
            foreach (Screen screen in Screen.AllScreens)
            {
                int index = _monitor.Items.Add(new Output(screen, _monitor.Items.Count + 1));
                if (screen.Primary) _monitor.SelectedIndex = index;
            }
            if (_monitor.SelectedIndex == -1 && _monitor.Items.Count > 0) _monitor.SelectedIndex = 0;
            _status.Text = _address.SelectedIndex < 0 ? "利用できる LAN アドレスがありません。" :
                "この PC のサインイン中の画面を共有できます。";
        }
        catch (System.Net.NetworkInformation.NetworkInformationException)
        {
            _status.Text = "LAN アドレスを取得できません。接続を確認し再取得してください。";
        }
    }

    private static Mutex? ReservePublisher()
    {
        try
        {
            var publisher = new Mutex(false, @"Local\RdpManager.LanPublisher", out bool first);
            if (first) return publisher;
            publisher.Dispose();
        }
        catch (Exception e) when (e is UnauthorizedAccessException or WaitHandleCannotBeOpenedException)
        {
            // An existing elevated instance can deny a standard token access.
        }
        return null;
    }

    private async Task StartAsync(bool requests)
    {
        if (Listening) return;
        if (_address.SelectedItem is not IPAddress address || _monitor.SelectedItem is not Output output)
        {
            _status.Text = "共有するモニターと LAN アドレスを選んでください。";
            return;
        }
        if (!LanDesktop.IsInteractiveDesktop())
        {
            _status.Text = "現在のデスクトップは共有できません。サインイン状態をご確認ください。";
            return;
        }
        // Only one attended publisher per Windows session, including the optional elevated host.
        using var publisher = ReservePublisher();
        if (publisher is null)
        {
            _status.Text = "この PC の別の RdpManager で受付中です。先にその共有を停止してください。";
            return;
        }
        using var lifetime = new CancellationTokenSource();
        _lifetime = lifetime;
        _screen = output.Screen;
        var desktop = _desktop = new LanDesktop(output.Screen);
        _requests = requests;
        _stopReason = "";
        _settings.Visible = false;
        _stop.Visible = true;
        _stop.Enabled = true;
        _stop.Focus();
        _safety.Start();
        Changed?.Invoke();
        string result = "共有を終了しました。";
        try
        {
            SystemEvents.SessionSwitch += SessionChanged;
            SystemEvents.DisplaySettingsChanged += DisplayChanged;
            do
            {
                lifetime.Token.ThrowIfCancellationRequested();
                using var listener = _transport.SelectedIndex == 1 ? new LanListener(address, requests) : null;
                using Stream channel = listener is null
                    ? await OpenRtcAsync(address, requests, lifetime.Token)
                    : await AcceptDirectAsync(listener, output.Number, lifetime.Token);
                using var session = new LanSession(channel);
                lifetime.Token.ThrowIfCancellationRequested();
                _session = session;
                session.BarMoveRequested += MoveSharedBar;
                session.ReleaseInput += desktop.Release;
                var answer = new TaskCompletionSource<LanPermission>(TaskCreationOptions.RunContinuationsAsynchronously);
                _answer = answer;
                ShowRequest(listener is null ? _exchange.Comparison : requests ? listener.Invitation.Verification : null,
                    output.Number);
                try
                {
                    await session.PublishAsync(answer.Task, async token =>
                    {
                        if (!Sharing)
                        {
                            Sharing = true;
                            _approval.Visible = false;
                            _control.Visible = true;
                            _hotkey = RegisterHotKey(Handle, StopHotkey, 0x4003, (uint)Keys.F12);
                            ShowSharedBar();
                            Changed?.Invoke();
                        }
                        return await CaptureAsync(session, desktop, token);
                    }, input => ApplyInput(session, desktop, input), lifetime.Token);
                    result = "共有は許可されませんでした。";
                }
                catch (IOException) when (requests && !lifetime.IsCancellationRequested)
                {
                    // Keep accepting only while the local user has enabled reception.
                    // Each new request gets a fresh certificate, comparison and decision.
                }
                finally { EndViewer(); }
            }
            while (requests);
        }
        catch (Exception ex) when (!lifetime.IsCancellationRequested)
        {
            result = LanMessages.Explain(ex);
        }
        catch (Exception) when (lifetime.IsCancellationRequested) { }
        finally
        {
            SystemEvents.SessionSwitch -= SessionChanged;
            SystemEvents.DisplaySettingsChanged -= DisplayChanged;
            _lifetime = null;
            _screen = null;
            _desktop = null;
            if (!IsDisposed)
            {
                _safety.Stop();
                _code.Clear();
                _settings.Visible = true;
                _invitation.Visible = _stop.Visible = false;
                _status.Text = _stopReason.Length > 0 ? _stopReason : result;
                _status.ForeColor = Ui.Ink;
                RefreshPosition();
                Changed?.Invoke();
            }
        }
    }

    private async Task<Stream> OpenRtcAsync(IPAddress address, bool requests, CancellationToken cancel)
    {
        _status.ForeColor = Ui.Accent;
        _stop.Text = requests ? "受付を停止" : "招待を取り消す";
        var stream = await _exchange.ConnectAsync(this, address, true, !requests, null, text =>
        {
            _status.Text = text;
            RefreshPosition();
        }, cancel);
        _peer = _exchange.Peer;
        return stream;
    }

    private async Task<Stream> AcceptDirectAsync(LanListener listener, int number, CancellationToken cancel)
    {
        ShowWaiting(listener, number);
        var (channel, peer) = await listener.AcceptAsync(cancel);
        _peer = peer;
        return channel;
    }

    private void ShowWaiting(LanListener listener, int number)
    {
        _status.ForeColor = Ui.Accent;
        _stop.Text = _requests ? "受付を停止" : "招待を取り消す";
        _status.Text = _requests
            ? $"モニター {number}　接続申請を受付中\n{listener.Invitation.Endpoint}　画面は共有していません。"
            : $"モニター {number}　招待中　{listener.Expires:HH:mm:ss} まで有効";
        _invitation.Visible = !_requests;
        if (!_requests) _code.Text = listener.Invitation.Code;
        RefreshPosition();
    }

    private void ShowRequest(string? verification, int number)
    {
        _invitation.Visible = false;
        _code.Clear();
        _status.Text = $"モニター {number} の共有申請　60秒以内に確認してください。";
        _compare = verification is not null;
        _request.Text = _compare ? $"相手　{_peer}\n確認番号　{verification}"
            : $"招待コードでの接続　{_peer}\nこの相手に画面を共有しますか？";
        _checked.Checked = false;
        _checked.Visible = _compare;
        _approval.Visible = true;
        UpdatePermissionButtons();
        _stop.Text = "受付を停止";
        SetSharingTopMost(true);
        RefreshPosition();
    }

    private void RefreshPosition()
    {
        if (!IsHandleCreated) return;
        var area = Screen.FromControl(this).WorkingArea;
        Location = new Point(Math.Clamp(Left, area.Left, Math.Max(area.Left, area.Right - Width)),
            Math.Clamp(Top, area.Top, Math.Max(area.Top, area.Bottom - Height)));
    }

    private void UpdatePermissionButtons() =>
        _view.Enabled = _allow.Enabled = _answer is not null && (!_compare || _checked.Checked);

    private void Decide(LanPermission permission)
    {
        if (permission != LanPermission.Denied && _compare && !_checked.Checked) return;
        if (_answer?.TrySetResult(permission) == true)
        {
            _answer = null;
            _approval.Visible = false;
        }
    }

    private void EndViewer()
    {
        _session = null;
        _answer = null;
        _peer = null;
        Sharing = false;
        UnregisterStop();
        if (IsDisposed) return;
        _control.Visible = _approval.Visible = false;
        RestoreHostWindow();
        _request.Text = "";
        SetSharingTopMost(false);
        Changed?.Invoke();
    }

    // Setting Form.TopMost can activate the window. In particular, when the viewer
    // disconnects, leave focus on the app that should receive any pending key-ups.
    private void SetSharingTopMost(bool enabled)
    {
        if (!IsHandleCreated) return;
        const int topMost = -1, notTopMost = -2;
        const uint noSize = 0x0001, noMove = 0x0002, noActivate = 0x0010;
        SetWindowPos(Handle, enabled ? topMost : notTopMost, 0, 0, 0, 0, noSize | noMove | noActivate);
    }

    private void SessionChanged(object sender, SessionSwitchEventArgs e)
    {
        if (e.Reason is SessionSwitchReason.SessionLock or SessionSwitchReason.SessionLogoff or
            SessionSwitchReason.RemoteDisconnect or SessionSwitchReason.ConsoleDisconnect)
            CheckFromEvent(sessionEnded: true);
    }

    private void DisplayChanged(object? sender, EventArgs e) => CheckFromEvent(sessionEnded: false);

    private void CheckFromEvent(bool sessionEnded)
    {
        try
        {
            var lifetime = _lifetime;
            if (IsHandleCreated && !IsDisposed)
                BeginInvoke(() =>
                {
                    if (lifetime != _lifetime) return;
                    if (sessionEnded) Stop("サインイン状態が変わったため、受付と共有を停止しました。");
                    else CheckDesktop();
                });
        }
        catch (InvalidOperationException) { }
    }

    private void CheckDesktop()
    {
        if (!Listening || _desktop is null) return;
        switch (_desktop.State)
        {
            case LanSurfaceState.Ended:
                Stop("サインイン状態またはモニターが変わったため、受付と共有を停止しました。");
                break;
            case LanSurfaceState.Protected when _session is { } session && Sharing:
                Pause(session, true);
                break;
        }
    }

    private void Pause(LanSession session, bool paused)
    {
        if (session.Paused == paused) return;
        session.SetPaused(paused);
        if (Sharing && !IsDisposed) UpdateSharedState();
    }

    private async Task<byte[]> CaptureAsync(LanSession session, LanDesktop desktop, CancellationToken token)
    {
        try
        {
            var frame = await desktop.CaptureAsync(token, session.EnhancedViewer);
            token.ThrowIfCancellationRequested();
            // Recheck on the UI thread: secure desktop may have won a race with the encoder.
            var state = desktop.State;
            if (state == LanSurfaceState.Ended)
                throw new InvalidOperationException("サインイン状態またはモニターが変わったため、共有を終了しました。");
            if (state == LanSurfaceState.Protected) throw new LanSurfacePausedException();
            Pause(session, false);
            return frame;
        }
        catch (LanSurfacePausedException)
        {
            Pause(session, true);
            return [];
        }
    }

    private void ApplyInput(LanSession session, LanDesktop desktop, LanInput input)
    {
        try { desktop.Apply(input); }
        catch (LanSurfacePausedException) { Pause(session, true); }
        catch (LanInputBlockedException)
        {
            // UIPI may block input to a higher integrity process. Preserve the
            // picture and require an explicit new grant instead of auto-elevating.
            session.Grant(false, blocked: true);
            UpdateSharedState();
        }
    }

    private void Stop(string reason)
    {
        if (_lifetime is null || _lifetime.IsCancellationRequested) return;
        _stopReason = reason;
        _stop.Enabled = false;
        _lifetime.Cancel();
        _session?.Dispose();
        _answer?.TrySetResult(LanPermission.Denied);
        UnregisterStop();
    }

    private void UnregisterStop()
    {
        if (_hotkey && IsHandleCreated) UnregisterHotKey(Handle, StopHotkey);
        _hotkey = false;
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == 0x312 && m.WParam == StopHotkey) Stop("共有と受付を停止しました。");
        base.WndProc(ref m);
    }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        if (WindowState == FormWindowState.Minimized) Stop("共有画面を最小化したため停止しました。");
    }

    protected override void OnVisibleChanged(EventArgs e)
    {
        base.OnVisibleChanged(e);
        if (!Visible) Stop("共有画面を閉じたため停止しました。");
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            Stop("");
            _safety.Dispose();
            _help.Dispose();
        }
        base.Dispose(disposing);
    }

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(nint window, nint insertAfter, int x, int y, int width, int height, uint flags);

    [DllImport("user32.dll")]
    private static extern bool RegisterHotKey(nint window, int id, uint modifiers, uint key);

    [DllImport("user32.dll")]
    private static extern bool UnregisterHotKey(nint window, int id);
}
