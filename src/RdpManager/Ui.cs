namespace RdpManager;

internal static class Ui
{
    // WinForms still uses the handle after Closed, so disposing there throws or blocks Close().
    internal static void DisposeAfterClose(ToolStripDropDown menu) => menu.Closed += (_, _) =>
        SynchronizationContext.Current?.Post(_ => menu.Dispose(), null);

    internal static readonly Color Ink = Color.FromArgb(21, 36, 59);
    internal static readonly Color Muted = Color.FromArgb(83, 101, 129);
    internal static readonly Color Canvas = Color.FromArgb(239, 243, 249);
    internal static readonly Color Line = Color.FromArgb(216, 225, 238);
    internal static readonly Color Accent = Color.FromArgb(37, 80, 196);
    internal static readonly Color Sidebar = Color.FromArgb(24, 42, 76);
    internal static readonly Color SidebarInk = Color.FromArgb(224, 234, 250);
    internal static readonly Font Body = new("Yu Gothic UI", 10.5f);
    internal static readonly Font CompactBody = new("Yu Gothic UI", 9f);
    internal static readonly Font Bold = new("Yu Gothic UI", 10.5f, FontStyle.Bold);
    internal static readonly Font Heading = new("Yu Gothic UI", 17, FontStyle.Bold);
    internal static readonly Icon AppIcon = LoadAppIcon();

    internal static Color DesktopBackground(int? rgb) =>
        rgb is int value ? Color.FromArgb(unchecked((int)0xFF000000) | value) : Sidebar;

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
    private readonly Control? _placementAnchor;
    private readonly Rectangle? _workingArea;
    private readonly FlowLayoutPanel _actions;
    private readonly ToolTip _hints = new();

    protected override void OnLoad(EventArgs e)
    {
        base.OnLoad(e);
        DialogPlacement.Move(this, Owner, _placementAnchor, _workingArea);
    }

    internal NoticeDialog(string message, bool confirm = false, string confirmText = "続ける", Rectangle? workingArea = null,
        string? alternative = null, bool allowConfirmation = true, bool defaultToCancel = false, Control? anchor = null)
    {
        _placementAnchor = anchor;
        _workingArea = workingArea;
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
        var label = new Label { Text = message, Dock = DockStyle.Fill, UseMnemonic = false };
        var ok = Ui.Button(confirm ? confirmText : "閉じる", primary: true);
        ok.DialogResult = DialogResult.OK;
        ok.Click += (_, _) => { if (!Modal) Close(); };
        ok.Enabled = allowConfirmation;
        var cancel = Ui.Button("キャンセル");
        cancel.DialogResult = DialogResult.Cancel;
        cancel.Click += (_, _) => { if (!Modal) Close(); };
        var actions = _actions = confirm ? Ui.Row(ok, cancel) : Ui.Row(ok);
        if (alternative is not null)
        {
            var alternate = Ui.Button(alternative);
            alternate.DialogResult = DialogResult.Yes;
            actions.Controls.Add(alternate);
            actions.Controls.SetChildIndex(alternate, 1);
        }
        content.Controls.Add(actions, 0, 1);
        if (workingArea is Rectangle area)
        {
            int width = Math.Clamp(area.Width - 48, 400, 560);
            int chrome = content.Padding.Vertical + ok.GetPreferredSize(Size.Empty).Height + 8;
            int available = Math.Max(120, area.Height - chrome - 70);
            int textWidth = width - content.Padding.Horizontal;
            int height = MeasureMessage(textWidth);
            ClientSize = new Size(width, Math.Max(168, Math.Min(height, available) + chrome));
            if (height > available)
            {
                var scroll = new Panel { Dock = DockStyle.Fill, AutoScroll = true, Margin = Padding.Empty };
                label.Dock = DockStyle.Top;
                label.Height = MeasureMessage(textWidth - SystemInformation.VerticalScrollBarWidth);
                scroll.Controls.Add(label);
                content.Controls.Add(scroll, 0, 0);
            }
            else
                content.Controls.Add(label, 0, 0);

            int MeasureMessage(int columns) => TextRenderer.MeasureText(message, label.Font,
                new Size(columns, int.MaxValue), TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix).Height;
        }
        else
            content.Controls.Add(label, 0, 0);
        Controls.Add(content);
        AcceptButton = defaultToCancel ? cancel : ok;
        CancelButton = confirm ? cancel : ok;
        if (defaultToCancel)
            ActiveControl = cancel;
    }

    // Adds a button that runs without closing the dialog.
    internal Button AddAction(string text, string description, Action action)
    {
        var button = Ui.Button(text);
        button.AccessibleDescription = description;
        _hints.SetToolTip(button, description);
        button.Click += (_, _) => action();
        _actions.Controls.Add(button);
        return button;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
            _hints.Dispose();
        base.Dispose(disposing);
    }

    internal static bool Confirm(IWin32Window owner, string message)
    {
        using var dialog = new NoticeDialog(message, true);
        return dialog.ShowDialog(owner) == DialogResult.OK;
    }

    internal static bool ConfirmDisconnect(IWin32Window owner, string name)
    {
        using var dialog = new NoticeDialog($"接続先「{name}」を切断しますか？\nシャットダウンはされません。", true, "切断");
        dialog.ActiveControl = (Control?)dialog.AcceptButton;
        return dialog.ShowDialog(owner) == DialogResult.OK;
    }

    internal static bool ConfirmReconnect(IWin32Window owner, string name, string? operation = null, Control? anchor = null)
    {
        string question = "現在の接続をいったん切断して再接続しますか？";
        string message = operation is null ? $"接続先「{name}」\n\n{question}" :
            $"接続先「{name}」\n\n{operation}\n\n{question}";
        using var dialog = new NoticeDialog(message, true, "再接続", (anchor is { IsDisposed: false, IsHandleCreated: true }
            ? Screen.FromControl(anchor) : Screen.FromHandle(owner.Handle)).WorkingArea, anchor: anchor);
        dialog.ActiveControl = (Control?)dialog.AcceptButton;
        return dialog.ShowDialog(owner) == DialogResult.OK;
    }
}
