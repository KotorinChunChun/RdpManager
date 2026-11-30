namespace RdpManager;

internal static class Ui
{
    internal static readonly Color Ink = Color.FromArgb(21, 36, 59);
    internal static readonly Color Muted = Color.FromArgb(83, 101, 129);
    internal static readonly Color Canvas = Color.FromArgb(239, 243, 249);
    internal static readonly Color Line = Color.FromArgb(216, 225, 238);
    internal static readonly Color Accent = Color.FromArgb(37, 80, 196);
    internal static readonly Color Sidebar = Color.FromArgb(24, 42, 76);
    internal static readonly Color SidebarInk = Color.FromArgb(224, 234, 250);
    internal static readonly Font Body = new("Yu Gothic UI", 10.5f);
    internal static readonly Font Bold = new("Yu Gothic UI", 10.5f, FontStyle.Bold);
    internal static readonly Font Heading = new("Yu Gothic UI", 17, FontStyle.Bold);
    internal static readonly Icon AppIcon = LoadAppIcon();

    private static Icon LoadAppIcon()
    {
        using Stream stream = typeof(Ui).Assembly.GetManifestResourceStream("RdpManager.RdpManager.ico")!;
        using var icon = new Icon(stream);
        return (Icon)icon.Clone();
    }

    internal static Button Button(string text, EventHandler? click = null, bool primary = false)
    {
        var button = new Button
        {
            AutoSize = true, MinimumSize = new Size(76, 34), Padding = new Padding(6, 1, 6, 1),
            Text = text, BackColor = primary ? Accent : Color.White,
            ForeColor = primary ? Color.White : Ink, FlatStyle = FlatStyle.Flat,
            UseVisualStyleBackColor = false, Font = primary ? Bold : Body,
            Margin = new Padding(0, 0, 7, 0)
        };
        button.FlatAppearance.BorderColor = primary ? Accent : Line;
        if (click is not null)
            button.Click += click;
        return button;
    }

    internal static Button ConnectionMenuButton(ToolTip hint)
    {
        var button = new ToolbarButton("接続メニュー", ToolbarIcon.Menu, hint, opensMenu: true)
        {
            Cursor = Cursors.Hand,
            AccessibleDescription = "クリックで結合先や接続操作を表示。ドラッグで移動。"
        };
        hint.SetToolTip(button, button.AccessibleDescription);
        return button;
    }

    internal static FlowLayoutPanel Row(params Control[] children)
    {
        var row = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill, AutoSize = true, WrapContents = false, Margin = Padding.Empty
        };
        row.Controls.AddRange(children);
        return row;
    }

    internal static Label Label(string text) => new()
    {
        Text = text, AutoSize = true, ForeColor = Ink, Anchor = AnchorStyles.Left,
        Margin = new Padding(0, 0, 10, 0)
    };

    internal static TableLayoutPanel Vertical(params SizeType[] rows)
    {
        var layout = new TableLayoutPanel
        {
            ColumnCount = 1, RowCount = rows.Length, Dock = DockStyle.Fill, Margin = Padding.Empty
        };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        foreach (var row in rows)
            layout.RowStyles.Add(new RowStyle(row, row == SizeType.Percent ? 100 : 0));
        return layout;
    }
}

internal sealed class NoticeDialog : Form
{
    internal NoticeDialog(string message, bool confirm = false, string confirmText = "続ける")
    {
        Text = WindowTitle.Create("確認");
        StartPosition = FormStartPosition.CenterParent;
        Font = Ui.Body;
        ForeColor = Ui.Ink;
        BackColor = Ui.Canvas;
        ClientSize = new Size(480, 168);
        MinimumSize = new Size(400, 182);
        ShowInTaskbar = false;
        MinimizeBox = false;
        MaximizeBox = false;
        var content = Ui.Vertical(SizeType.Percent, SizeType.AutoSize);
        content.Padding = new Padding(16);
        var label = new Label { Text = message, Dock = DockStyle.Fill };
        var ok = Ui.Button(confirm ? confirmText : "閉じる", primary: true);
        ok.DialogResult = DialogResult.OK;
        var cancel = Ui.Button("キャンセル");
        cancel.DialogResult = DialogResult.Cancel;
        content.Controls.Add(label, 0, 0);
        content.Controls.Add(confirm ? Ui.Row(ok, cancel) : Ui.Row(ok), 0, 1);
        Controls.Add(content);
        AcceptButton = ok;
        CancelButton = confirm ? cancel : ok;
    }

    internal static bool Confirm(IWin32Window owner, string message)
    {
        using var dialog = new NoticeDialog(message, true);
        return dialog.ShowDialog(owner) == DialogResult.OK;
    }

    internal static bool ConfirmDisconnect(IWin32Window owner, string name)
    {
        using var dialog = new NoticeDialog($"接続先「{name}」を切断しますか？", true, "切断");
        dialog.AcceptButton = dialog.CancelButton;
        dialog.ActiveControl = (Control?)dialog.CancelButton;
        return dialog.ShowDialog(owner) == DialogResult.OK;
    }

    internal static bool ConfirmReconnect(IWin32Window owner, string name)
    {
        using var dialog = new NoticeDialog($"{name}\n現在の接続を切断して再接続しますか？", true, "再接続");
        dialog.AcceptButton = dialog.CancelButton;
        dialog.ActiveControl = (Control?)dialog.CancelButton;
        return dialog.ShowDialog(owner) == DialogResult.OK;
    }
}
