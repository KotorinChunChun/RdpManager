namespace RdpManager.Sharing;

// The publisher alone can change the policy of the already verified channel.
// A new connection (even from the same IP) starts with Ask again.
internal sealed class LanReconnectDialog : Form
{
    private readonly RadioButton _ask = Choice("毎回確認する（無人承認オフ）");
    private readonly RadioButton _view = Choice("無人承認　閲覧のみ");
    private readonly RadioButton _control = Choice("無人承認　操作も許可");
    internal LanReturnMode Mode => _view.Checked ? LanReturnMode.View :
        _control.Enabled && _control.Checked ? LanReturnMode.Control : LanReturnMode.Ask;

    private static RadioButton Choice(string label) => new()
    {
        AutoSize = true, Text = label, Font = Ui.Bold, Margin = new Padding(0, 7, 0, 3)
    };

    internal LanReconnectDialog(string peer, LanReturnMode mode, bool mayAutoControl, bool elevated)
    {
        Text = WindowTitle.Create("再接続設定");
        Icon = Ui.AppIcon;
        Font = Ui.Body;
        BackColor = Ui.Canvas;
        ForeColor = Ui.Ink;
        AutoScaleMode = AutoScaleMode.Dpi;
        StartPosition = FormStartPosition.CenterParent;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MinimizeBox = MaximizeBox = ShowInTaskbar = false;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        Padding = new Padding(16);
        var heading = Ui.Label($"確認済み　{peer}");
        heading.Font = Ui.Bold;
        var note = Ui.Label("この相手から再接続の申請が届いたときの動作です。\n受付を停止するか通信が終わると、設定は消えます。");
        note.Margin = new Padding(0, 7, 0, 7);
        _control.Enabled = mayAutoControl;
        _control.Checked = mayAutoControl && mode == LanReturnMode.Control;
        _view.Checked = mode == LanReturnMode.View;
        _ask.Checked = !_control.Checked && !_view.Checked;
        var warning = Ui.Label(!mayAutoControl
            ? "操作の自動許可には、先に共有中に操作を許可してください。"
            : elevated ? "操作を自動で許可すると、管理者アプリも操作できます。\nUAC の確認は引き続きこの PC で行います。"
            : "操作を自動で許可すると、その都度の確認なしに\n画面の閲覧とマウス・キーボード操作ができます。");
        warning.ForeColor = Color.Firebrick;
        warning.Margin = new Padding(0, 4, 0, 14);
        var cancel = Ui.Button("キャンセル");
        cancel.DialogResult = DialogResult.Cancel;
        var apply = Ui.Button("この相手に適用", primary: true);
        apply.DialogResult = DialogResult.OK;
        var row = Ui.Row(apply, cancel);
        row.AutoSizeMode = AutoSizeMode.GrowAndShrink;
        row.Dock = DockStyle.None;
        row.Anchor = AnchorStyles.Right;
        var stack = Ui.Vertical(Enumerable.Repeat(SizeType.AutoSize, 7).ToArray());
        stack.AutoSize = true;
        stack.AutoSizeMode = AutoSizeMode.GrowAndShrink;
        stack.Dock = DockStyle.None;
        stack.Location = new Point(Padding.Left, Padding.Top);
        Control[] lines = [heading, note, _ask, _view, _control, warning, row];
        for (int i = 0; i < lines.Length; ++i) stack.Controls.Add(lines[i], 0, i);
        Controls.Add(stack);
        AcceptButton = CancelButton = cancel;
        ActiveControl = cancel;
    }
}
