using RdpManager.FileTransfer;

namespace RdpManager;

internal sealed partial class SessionWindow
{
    internal IEnumerable<TransferActivity> ActiveTransfers()
    {
        if (_transferWindow is { IsDisposed: false, Activity: { } dedicated }) yield return dedicated;
        if (_fileDrop is { IsDisposed: false, Activity: { } drop }) yield return drop;
        if (_transferRun is { } clipboard) yield return clipboard;
    }
}

// Always follow the original operations. A new transfer, a cancelled copy or a
// missing progress notification must never authorize a queued disconnect.
internal sealed class TransferGuard : Form
{
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 250 };
    private readonly Label _note = Ui.Label("");
    private readonly TextBox _details = new()
    {
        ReadOnly = true, Multiline = true, ScrollBars = ScrollBars.Vertical, Dock = DockStyle.Fill,
        TabStop = false, AccessibleName = "転送状況"
    };
    private readonly Button _wait;
    private readonly Button _now;
    private readonly Button _cancel = Ui.Button("キャンセル");
    private readonly SessionWindow[] _targets;
    private readonly (SessionWindow Session, TransferActivity Transfer)[] _initial;
    private readonly string? _changes;
    private bool _waiting;

    // null means that the caller's ordinary confirmation should be used.
    internal static bool? Ask(Form owner, IEnumerable<SessionWindow> sessions, string action, string? changes = null)
    {
        var targets = sessions.Distinct().ToArray();
        if (!targets.Any(s => s.ActiveTransfers().Any())) return null;
        using var dialog = new TransferGuard(targets, action, changes);
        return dialog.ShowDialog(owner) == DialogResult.OK;
    }

    private TransferGuard(SessionWindow[] targets, string action, string? changes)
    {
        _targets = targets;
        _changes = changes;
        _initial = Current();
        Text = WindowTitle.Create("ファイル転送中");
        StartPosition = FormStartPosition.CenterParent;
        Font = Ui.Body;
        AutoScaleMode = AutoScaleMode.Dpi;
        ClientSize = new Size(580, 245);
        BackColor = Ui.Canvas;
        ShowInTaskbar = MinimizeBox = MaximizeBox = false;
        var layout = Ui.Vertical(SizeType.AutoSize, SizeType.Percent, SizeType.AutoSize);
        layout.Padding = new Padding(14);
        _wait = Ui.Button("転送完了後に" + action, (_, _) => { _waiting = true; RefreshState(); }, primary: true);
        _now = Ui.Button("今すぐ" + action, (_, _) => { if (CanProceed()) DialogResult = DialogResult.OK; });
        _cancel.DialogResult = DialogResult.Cancel;
        var buttons = Ui.Row(_wait, _now, _cancel);
        buttons.WrapContents = true;
        layout.Controls.Add(_note, 0, 0);
        layout.Controls.Add(_details, 0, 1);
        layout.Controls.Add(buttons, 0, 2);
        Controls.Add(layout);
        ActiveControl = _cancel;
        CancelButton = AcceptButton = _cancel;
        _timer.Tick += (_, _) => RefreshState();
        RefreshState();
        _timer.Start();
    }

    private (SessionWindow Session, TransferActivity Transfer)[] Current() =>
        _targets.SelectMany(s => s.ActiveTransfers().Select(t => (s, t))).ToArray();

    private bool CanProceed() => _initial.All(x => !x.Session.IsDisposed && x.Session.HasConnection) &&
        !Current().Except(_initial).Any();

    private void RefreshState()
    {
        var active = Current();
        bool failed = !CanProceed() || _initial.Except(active).Any(x => !x.Transfer.Saved);
        bool complete = !failed && active.Length == 0;
        if (_waiting && complete)
        {
            DialogResult = DialogResult.OK;
            return;
        }
        bool canWait = _initial.All(x => x.Transfer.CanWait);
        _wait.Visible = !failed && !complete && !_waiting && canWait;
        _now.Visible = !failed && !_waiting;
        _note.Text = failed ? "転送の完了を確認できないか、対象が変わりました。操作を取り消しました。" :
            complete ? "転送が完了しました。" :
            _waiting ? "保存完了を待っています。キャンセルすると接続と転送を続けます。" :
            canWait ? "今すぐ実行すると転送が中断されます。" :
            "貼り付け先の保存完了を確認できません。今すぐ実行すると転送が中断される場合があります。";
        _note.MaximumSize = new Size(Math.Max(200, ClientSize.Width - 48), 0);
        if (failed) { _timer.Stop(); _cancel.Text = "閉じる"; }
        string text = string.Join("\r\n", _initial.Select(x =>
            $"【{x.Session.ProfileName}】{(x.Transfer.Saved ? "保存完了" : x.Transfer.Detail)}"));
        if (!string.IsNullOrEmpty(_changes)) text += "\r\n\r\n" + _changes;
        text = text.ReplaceLineEndings("\r\n");
        if (_details.Text != text) _details.Text = text;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _timer.Dispose();
        base.Dispose(disposing);
    }
}
