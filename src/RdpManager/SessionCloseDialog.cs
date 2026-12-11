namespace RdpManager;

internal sealed class SessionCloseDialog : Form
{
    internal SessionCloseDialog(string name)
    {
        Text = WindowTitle.Create("接続を格納または切断");
        Font = Ui.Body;
        BackColor = Ui.Canvas;
        ClientSize = new Size(600, 156);
        StartPosition = FormStartPosition.CenterParent;
        AutoScaleMode = AutoScaleMode.Dpi;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        ShowInTaskbar = false;
        MaximizeBox = MinimizeBox = false;
        var layout = Ui.Vertical(SizeType.Percent, SizeType.AutoSize);
        layout.Padding = new Padding(15);
        layout.Controls.Add(new Label { Dock = DockStyle.Fill, Text = $"{name}\n接続を格納するか、切断するかを選んでください。\nシャットダウンはされません。" }, 0, 0);
        var store = Ui.Button("メインウィンドウに格納", primary: true);
        store.AutoSize = true;
        store.DialogResult = DialogResult.Yes;
        var disconnect = Ui.Button("切断");
        disconnect.DialogResult = DialogResult.No;
        var cancel = Ui.Button("キャンセル");
        cancel.DialogResult = DialogResult.Cancel;
        layout.Controls.Add(Ui.Row(store, disconnect, cancel), 0, 1);
        Controls.Add(layout);
        CancelButton = cancel;
        AcceptButton = store;
    }
}
