namespace RdpManager;

internal sealed partial class MainForm
{
    private const string TrayCommand = "タスクトレイに格納";
    private NotifyIcon? _trayIcon;

    private Control SettingsAndTray(Button settings)
    {
        var row = new TableLayoutPanel
        {
            ColumnCount = 2, RowCount = 1, Dock = DockStyle.Fill, AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink, Margin = Padding.Empty
        };
        row.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        row.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 36));
        settings.MinimumSize = new Size(0, 34);
        settings.Padding = Padding.Empty;
        settings.AutoSize = false;
        settings.Size = new Size(44, 34);
        settings.Dock = DockStyle.Fill;
        settings.Margin = new Padding(1, 1, 1, 0);
        var tray = new ToolbarButton(TrayCommand, ToolbarIcon.Tray, _toolbarHint, (_, _) => SendToTray())
        {
            Size = new Size(34, 34), Dock = DockStyle.Fill, Margin = settings.Margin,
            AccessibleDescription = "接続は維持し、メイン画面だけをタスクトレイに格納します。"
        };
        _toolbarHint.SetToolTip(tray, tray.AccessibleDescription);
        row.Controls.Add(settings, 0, 0);
        row.Controls.Add(tray, 1, 0);
        return row;
    }

    private void SendToTray()
    {
        if (!Visible || !Enabled || _closing || _exitInProgress || IsDisposed) return;
        if (_trayIcon is null)
        {
            var menu = new ContextMenuStrip { Font = Ui.Body };
            menu.Items.Add("メイン画面を表示", null, (_, _) => ShowManager());
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("終了", null, (_, _) =>
            {
                // Show the normal exit/transfer prompts on a visible owner. Let the
                // tray menu finish closing before disposing the icon or the form.
                if (!_closing && !IsDisposed)
                    BeginInvoke(() =>
                    {
                        if (_closing || IsDisposed) return;
                        ShowManager();
                        if (Enabled) Close();
                    });
            });
            _trayIcon = new NotifyIcon { Icon = Ui.AppIcon, Text = Text, ContextMenuStrip = menu };
            _trayIcon.MouseClick += (_, e) =>
            {
                if (e.Button == MouseButtons.Left && !_closing && !IsDisposed) ShowManager();
            };
        }
        _trayIcon.Visible = true;
        // Hiding does not recreate the HWND hosting the connected RDP controls.
        // Independent sessions and the sharing/stop window remain accessible.
        Hide();
    }

    private void DisposeTray()
    {
        if (_trayIcon is not { } icon) return;
        _trayIcon = null;
        icon.Visible = false;
        var menu = icon.ContextMenuStrip;
        icon.ContextMenuStrip = null;
        icon.Dispose();
        menu?.Dispose();
    }
}
