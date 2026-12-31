using RdpManager.Core;

namespace RdpManager.Sharing;

internal sealed class LanConnectionDialog : Form
{
    private readonly RadioButton _rdp = Option("リモート デスクトップ（RDP）");
    private readonly RadioButton _request = Option("LAN 画面共有　接続を申請");
    private readonly RadioButton _invite = Option("LAN 画面共有　招待コードで接続");
    private readonly ComboBox _transport = LanRtcExchange.ProtocolPicker();
    private readonly Label _requestHint = Hint("");
    private readonly Label _signIn = Ui.Label("サインイン状態を確認中…　確認中でも接続できます。");
    private readonly CancellationTokenSource _probe = new();
    private readonly TextBox _code = new()
    {
        PlaceholderText = "共有元の招待コードを貼り付け",
        AccessibleName = "招待コード", Dock = DockStyle.Fill, MaxLength = LanRtcCode.Limit,
        Margin = new Padding(24, 5, 0, 0)
    };
    private readonly Label _feedback = Ui.Label("");
    private readonly Button _open;
    private readonly ToolTip _help = new();

    internal ConnectionMethod Method => _request.Checked ? ConnectionMethod.LanRequest :
        _invite.Checked ? ConnectionMethod.LanInvite : ConnectionMethod.Rdp;
    internal LanInvitation? Invitation { get; private set; }
    internal bool WebRtc => _transport.SelectedIndex == 0;
    internal LanRtcCode? RtcInvitation { get; private set; }

    internal LanConnectionDialog(Profile profile)
    {
        Text = WindowTitle.Create("接続方式");
        Icon = Ui.AppIcon;
        Font = Ui.Body;
        ForeColor = Ui.Ink;
        BackColor = Ui.Canvas;
        AutoScaleMode = AutoScaleMode.Dpi;
        StartPosition = FormStartPosition.CenterParent;
        ShowInTaskbar = false;
        MinimizeBox = MaximizeBox = false;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        ClientSize = new Size(524, 462);
        var name = Ui.Label(profile.Name == profile.Host ? profile.Name : $"{profile.Name}　{profile.Host}");
        name.Font = Ui.Bold;
        name.UseMnemonic = false;
        name.AutoEllipsis = true;
        name.AutoSize = false;
        name.Dock = DockStyle.Fill;
        name.Height = 28;
        _help.SetToolTip(name, profile.Name + "　" + profile.Host);
        var cancel = Ui.Button("キャンセル");
        cancel.DialogResult = DialogResult.Cancel;
        _open = Ui.Button("接続", (_, _) => Confirm(), true);
        AcceptButton = _open;
        CancelButton = cancel;
        var layout = Ui.Vertical(SizeType.AutoSize, SizeType.AutoSize, SizeType.AutoSize,
            SizeType.AutoSize, SizeType.AutoSize, SizeType.AutoSize, SizeType.AutoSize, SizeType.AutoSize,
            SizeType.AutoSize, SizeType.Percent, SizeType.AutoSize);
        layout.Padding = new Padding(18, 14, 18, 14);
        var heading = Ui.Vertical(SizeType.AutoSize, SizeType.AutoSize);
        heading.AutoSize = true;
        heading.Margin = new Padding(0, 0, 0, 3);
        _signIn.AccessibleName = "接続先のサインイン状態";
        _signIn.MaximumSize = new Size(478, 0);
        _signIn.Margin = new Padding(0, 2, 0, 2);
        _signIn.ForeColor = Ui.Muted;
        _signIn.UseMnemonic = false;
        heading.Controls.Add(name, 0, 0);
        heading.Controls.Add(_signIn, 0, 1);
        layout.Controls.Add(heading, 0, 0);
        Shown += async (_, _) =>
        {
            var cancel = _probe.Token;
            var result = await LanSignInProbe.CheckAsync(profile, cancel);
            if (!cancel.IsCancellationRequested && !IsDisposed && Visible)
                ShowSignInStatus(result);
        };
        layout.Controls.Add(_rdp, 0, 1);
        layout.Controls.Add(Hint("登録した RDP 設定で接続します。相手の画面がロックされる場合があります。"), 0, 2);
        layout.Controls.Add(_request, 0, 3);
        layout.Controls.Add(_requestHint, 0, 4);
        layout.Controls.Add(_invite, 0, 5);
        layout.Controls.Add(Hint("相手に発行してもらった、5分間有効の使い切りコードを入力します。"), 0, 6);
        layout.Controls.Add(_transport, 0, 7);
        layout.Controls.Add(_code, 0, 8);
        _feedback.Margin = new Padding(0, 8, 0, 4);
        _feedback.ForeColor = Color.Firebrick;
        _feedback.AutoSize = false;
        _feedback.Dock = DockStyle.Fill;
        _feedback.TextAlign = ContentAlignment.MiddleLeft;
        layout.Controls.Add(_feedback, 0, 9);
        var actions = Ui.Row(_open, cancel);
        actions.Dock = DockStyle.None;
        actions.Anchor = AnchorStyles.Right;
        layout.Controls.Add(actions, 0, 10);
        Controls.Add(layout);
        _transport.SelectedIndexChanged += (_, _) => { _code.Clear(); UpdateChoice(); };
        _code.TextChanged += (_, _) => UpdateChoice();
        foreach (var option in new[] { _rdp, _request, _invite })
            option.CheckedChanged += (_, _) => UpdateChoice();
        var initial = (profile.RememberLastConnection ? profile.LastMethod : ConnectionMethod.Rdp) switch
        {
            ConnectionMethod.LanInvite => _invite,
            ConnectionMethod.LanRequest => _request,
            _ => _rdp
        };
        initial.Checked = true;
        ActiveControl = _invite.Checked ? _code : initial;
    }

    private static RadioButton Option(string text) => new()
    {
        AutoSize = true, Text = text, Font = Ui.Bold, Margin = new Padding(0, 10, 0, 1)
    };

    private static Label Hint(string text) => new()
    {
        AutoSize = true, ForeColor = Ui.Muted, Font = Ui.CompactBody, Text = text,
        Margin = new Padding(24, 1, 0, 3), MaximumSize = new Size(460, 0)
    };

    internal void ShowSignInStatus(LanSignIn result)
    {
        _signIn.ForeColor = result is LanSignIn.Active or LanSignIn.ExistingConnection ? Ui.Accent : Ui.Muted;
        _signIn.Text = LanSignInProbe.Describe(result);
        // An answer may arrive after the operator started entering a code. Don't
        // switch radio buttons, erase the code, change focus, or connect for them.
    }

    private void UpdateChoice()
    {
        _transport.Visible = _transport.Enabled = !_rdp.Checked;
        _requestHint.Text = WebRtc
            ? "申請コードを相手に渡し、返ってきた応答コードを入力します。"
            : "相手の「このPCを共有」で受付中のとき、確認番号を照合して接続します。";
        _feedback.ForeColor = Ui.Muted;
        _feedback.Text = _rdp.Checked ? "" : "LAN 画面共有はサインインを維持します。操作には相手の許可が必要です。";
        _code.Visible = _code.Enabled = _invite.Checked;
        _open.Enabled = !_invite.Checked || !string.IsNullOrWhiteSpace(_code.Text);
        _open.Text = _request.Checked ? WebRtc ? "申請コードを作成" : "申請する" : _invite.Checked && WebRtc ? "応答を作成" : "接続";
    }

    private void Confirm()
    {
        if (_invite.Checked)
        {
            try
            {
                if (WebRtc) RtcInvitation = LanRtcCode.Read(_code.Text, LanSignal.Invite);
                else Invitation = LanInvitation.Parse(_code.Text);
            }
            catch (FormatException ex)
            {
                _feedback.ForeColor = Color.Firebrick;
                _feedback.Text = ex.Message;
                _code.SelectAll();
                _code.Focus();
                return;
            }
        }
        DialogResult = DialogResult.OK;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            if (!_probe.IsCancellationRequested) { _probe.Cancel(); _probe.Dispose(); }
            Invitation = null;
            RtcInvitation = null;
            _help.Dispose();
        }
        base.Dispose(disposing);
    }
}
