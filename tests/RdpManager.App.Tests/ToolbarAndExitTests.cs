using System.Reflection;
using RdpManager;
using RdpManager.Core;

internal static partial class Program
{
    private static void VerifySessionFullScreenToolbar()
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var profile = new Profile { Name = "全画面バー配置", Host = "fixture.invalid" };
        using var window = new SessionWindow(profile, profile.Options, false, _ => { }, (_, _) => false, () => { });
        typeof(SessionWindow).GetField("_initialStarted", flags)!.SetValue(window, true);
        window.Show();
        var toolbar = ControlOf<SessionToolRow>(window);
        var resolution = ControlOf<ResolutionComboBox>(toolbar, field => field.AccessibleName == "解像度");
        var bar = (FullScreenBar)typeof(SessionWindow).GetField("_fullScreenBar", flags)!.GetValue(window)!;
        var pin = (Control)typeof(FullScreenBar).GetField("_pin", flags)!.GetValue(bar)!;
        var name = (Control)typeof(FullScreenBar).GetField("_connectionName", flags)!.GetValue(bar)!;
        int wanted = toolbar.ExpandedWidth;
        int wide = wanted + window.LogicalToDeviceUnits(300);
        int middle = wanted + window.LogicalToDeviceUnits(160);
        bar.Enter();
        bar.SetDesktopTopMargin(500);
        bar.SetViewport(new Rectangle(0, 0, wide, 500));
        bar.MovePin(0);
        AssertRow();
        Require(Controls().All(control => control.Left >= name.Right), "The left pin did not put all tools on the right.");
        bar.MovePin(wide);
        AssertRow();
        Require(Controls().All(control => control.Right <= pin.Left), "The right pin did not put all tools on the left.");

        bar.SetViewport(new Rectangle(0, 0, middle, 500));
        bar.MovePin(middle / 2);
        AssertRow();
        var foldedResolution = ButtonNamed(toolbar, "解像度");
        var activeResolution = resolution.Visible ? (Control)resolution : foldedResolution;
        Require(Math.Abs(pin.Left - middle / 2) <= 2 && Controls().Any(control => control.Right <= pin.Left) &&
            Controls().Any(control => control.Left >= name.Right) && activeResolution.Visible &&
            resolution.Width == window.LogicalToDeviceUnits(180),
            $"The centered pin moved, lost a side or lost resolution. Pin {pin.Bounds}, viewport {middle}, row {toolbar.Size}.");

        bar.MovePin(0);
        bar.SetViewport(new Rectangle(0, 0, window.LogicalToDeviceUnits(380), 500));
        AssertRow();
        Require(ButtonNamed(toolbar, "その他").Visible, "The narrow full-screen bar did not expose its overflow menu.");
        bar.SetViewport(new Rectangle(0, 0, wide, 500));
        AssertRow();
        Require(pin.Left == 0, "The temporary centered pin replaced the stored location.");
        bar.Exit();

        Control[] Controls() => toolbar.Controls.Cast<Control>().Where(control => control.Visible).ToArray();

        void AssertRow()
        {
            Rectangle header = Rectangle.Union(pin.Bounds, name.Bounds);
            Require(pin.Visible && Controls().Length > 0 &&
                Controls().All(control => toolbar.ClientRectangle.Contains(control.Bounds) && !header.IntersectsWith(control.Bounds)),
                "The one-row full-screen toolbar clipped or overlaid at least one control.");
        }
    }

    private static void VerifySessionToolbarOverflow()
    {
        var profile = new Profile { Name = "表示試験", Host = "layout.invalid" };
        using var window = new SessionWindow(profile, profile.Options, false, _ => { }, (_, _) => false, () => { })
        {
            MinimumSize = Size.Empty,
            ClientSize = new Size(1100, 500)
        };
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        typeof(SessionWindow).GetField("_initialStarted", flags)!.SetValue(window, true);
        window.Show();
        var toolbar = ControlOf<SessionToolRow>(window);
        var more = ButtonNamed(toolbar, "その他");
        var resolution = ControlOf<ComboBox>(toolbar, combo => combo.AccessibleName == "解像度");
        var disconnect = ButtonNamed(toolbar, "切断");
        var settings = ButtonNamed(toolbar, "設定");
        var full = ButtonNamed(toolbar, "全画面");
        var camera = ButtonNamed(toolbar, "スクリーンショット");
        var shrink = ButtonNamed(toolbar, "縮小表示");
        var menu = (ContextMenuStrip)typeof(SessionToolRow).GetField("_menu", flags)!.GetValue(toolbar)!;
        var change = typeof(SessionWindow).GetMethod("DisplayChanged", flags)!;
        Require(resolution.Visible && camera.Visible && !more.Visible, "The full-width toolbar used overflow.");
        AssertFit();

        window.ClientSize = new Size(540, 500);
        var folded = ButtonNamed(toolbar, "解像度");
        Require(more.Visible && full.Visible && disconnect.Visible && settings.Visible && folded.Visible && !resolution.Visible,
            "The narrow toolbar did not prioritize the resolution menu and window commands.");
        int toolHeight = toolbar.Height;
        change.Invoke(window, [5120, 2160]);
        Require(resolution.Text == "5120 × 2160" && toolbar.Height == toolHeight,
            "A changed remote resolution altered the toolbar row or was not displayed.");
        AssertFit();
        bool shrinkWasOn = shrink.AccessibleDescription == "オン";
        more.PerformClick();
        var shrinkItem = menu.Items.OfType<ToolStripMenuItem>().SingleOrDefault(item => item.Text == "縮小表示");
        Require(menu.Visible && (shrink.Visible || shrinkItem?.Checked == shrinkWasOn),
            "The scaling toggle was lost or its checkbox did not mirror the setting.");
        if (shrinkItem is not null) shrinkItem.PerformClick();
        else { menu.Close(); shrink.PerformClick(); }
        Require((shrink.AccessibleDescription == "オン") != shrinkWasOn, "The scaling toggle did not run.");

        window.ClientSize = new Size(245, 500);
        AssertFit();
        Require(more.Visible && full.Visible && disconnect.Visible && folded.Visible && !resolution.Visible,
            "At a smaller width, the dedicated resolution menu was not retained on the toolbar.");
        more.PerformClick();
        Require(menu.Items.OfType<ToolStripMenuItem>().All(item => item.Text?.StartsWith("解像度", StringComparison.Ordinal) != true),
            "The resolution menu was duplicated in Other.");
        menu.Close();
        folded.PerformClick();
        var picker = (ContextMenuStrip)typeof(SessionWindow).GetField("_monitorResolutionMenu", flags)!.GetValue(window)!;
        var resolutions = picker.Items.OfType<ToolStripMenuItem>().Single(item => item.Text == "解像度（5120 × 2160）");
        Require(resolutions.DropDownItems.OfType<ToolStripMenuItem>().Any(item => item.Text == "21:9"),
            "The resolution submenu did not retain the grouped choices.");
        resolutions.DropDownItems.OfType<ToolStripMenuItem>().Single(item => item.Text == "自動").PerformClick();
        picker.Close();
        Require(resolution.Text == "自動", "Selecting a resolution from the dedicated menu did not update the dropdown.");

        var keys = ButtonNamed(toolbar, "キー送信");
        keys.Enabled = true;
        Require(!keys.Visible, "The narrow layout should move the key menu out of the toolbar.");
        more.PerformClick();
        menu.Items.OfType<ToolStripMenuItem>().Single(item => item.Text == "キー送信").PerformClick();
        var keyMenu = (ContextMenuStrip)typeof(SessionWindow).GetField("_keyMenu", flags)!.GetValue(window)!;
        Require(keyMenu.Visible && keyMenu.SourceControl == more, "The overflow command did not open its menu at a visible anchor.");
        keyMenu.Close();

        window.ClientSize = new Size(1100, 500);
        AssertFit();
        Require(resolution.Visible && camera.Visible && !more.Visible && resolution.Text == "自動",
            "Expanding the toolbar did not restore commands and preserve the selection.");
        window.Scale(new SizeF(1.25f, 1.25f));
        window.ClientSize = new Size(675, 625);
        Require(more.Visible && full.Visible && disconnect.Visible && settings.Visible,
            "Scaled commands lost the overflow or main commands at a narrow width.");
        AssertFit();
        window.Scale(new SizeF(1.2f, 1.2f));
        window.ClientSize = new Size(810, 750);
        AssertFit();

        void AssertFit()
        {
            Require(!toolbar.AutoScroll && !toolbar.HorizontalScroll.Visible && !toolbar.VerticalScroll.Visible,
                "The session toolbar shows scrollbars.");
            Rectangle[] visible = toolbar.Controls.Cast<Control>().Where(control => control.Visible)
                .Select(control => control.Bounds).OrderBy(bounds => bounds.Left).ToArray();
            Require(visible.Length > 0 && visible.All(toolbar.ClientRectangle.Contains) &&
                visible.Zip(visible.Skip(1), (a, b) => a.Right <= b.Left).All(fits => fits),
                $"Visible toolbar controls clip or overlap at {toolbar.ClientSize}.");
        }
    }

    private static void VerifyApplicationExit(string directory)
    {
        var store = new ProfileStore(Path.Combine(directory, "exit-profiles.json"));
        using var manager = new MainForm(store);
        manager.Show();
        using var connected = CreateSession("接続中の端末", "接続中", true);
        using var reconnecting = CreateSession("再接続を待つ端末", "自動再接続待ち", false);
        using var failed = CreateSession("切断済みの端末", "切断済み", false);
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var active = (Dictionary<Guid, SessionWindow>)typeof(MainForm).GetField("_active", flags)!.GetValue(manager)!;
        foreach (var session in new[] { connected, reconnecting, failed })
            active.Add(session.ProfileId, session);

        UseModal<NoticeDialog>(manager.Close, dialog =>
        {
            string message = ControlOf<Label>(dialog).Text;
            Require(message.Contains("接続中の端末（接続中）", StringComparison.Ordinal) &&
                message.Contains("再接続を待つ端末（自動再接続待ち）", StringComparison.Ordinal) &&
                !message.Contains("切断済みの端末", StringComparison.Ordinal),
                "Exit confirmation did not list only connections and pending reconnects.");
            var cancel = ButtonNamed(dialog, "キャンセル");
            Require(dialog.AcceptButton == cancel, "Exit confirmation did not default to cancellation.");
            cancel.PerformClick();
        });
        Require(manager.Visible && !manager.IsDisposed && connected.HasConnection && !reconnecting.IsDisposed,
            "Cancelling exit hid the manager or ended a session.");

        ButtonNamed(manager, "タスクトレイに格納").PerformClick();
        var tray = (NotifyIcon)typeof(MainForm).GetField("_trayIcon", flags)!.GetValue(manager)!;
        Require(!manager.Visible && tray.Visible && connected.Visible && connected.HasConnection,
            "Hiding the manager hid the separate window or disconnected it.");
        UseModal<NoticeDialog>(() => { tray.ContextMenuStrip!.Items[^1].PerformClick(); Application.DoEvents(); },
            dialog => ButtonNamed(dialog, "キャンセル").PerformClick());
        Require(manager.Visible && !tray.Visible && connected.HasConnection && !reconnecting.IsDisposed,
            "Cancelling tray exit did not restore the manager and keep sessions.");
        UseModal<NoticeDialog>(manager.Close, dialog => ButtonNamed(dialog, "切断して終了").PerformClick());
        Require(manager.IsDisposed && connected.IsDisposed && reconnecting.IsDisposed && failed.IsDisposed,
            "Confirming exit left the manager or a session open.");

        using var cli = new MainForm(store);
        cli.Show();
        using var live = CreateSession("CLI", "接続中", true);
        ((Dictionary<Guid, SessionWindow>)typeof(MainForm).GetField("_active", flags)!.GetValue(cli)!).Add(live.ProfileId, live);
        Require(cli.ManagementStopBlockReason() != null && cli.DisconnectExitBlockReason() == null, "stop protection");
        cli.RequestDisconnectExit();
        Require(cli.IsDisposed && live.IsDisposed, "CLI did not close live session");
        using var empty = new MainForm(store);
        empty.Show();
        empty.Close();
        Require(empty.IsDisposed, "Closing without connections did not exit immediately.");

        static SessionWindow CreateSession(string name, string status, bool connected)
        {
            var profile = new Profile { Name = name, Host = "exit.invalid" };
            var session = new SessionWindow(profile, profile.Options, false, _ => { }, (_, _) => false, () => { });
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
            typeof(SessionWindow).GetField("_initialStarted", flags)!.SetValue(session, true);
            typeof(SessionWindow).GetProperty(nameof(SessionWindow.HasConnection), flags)!.SetValue(session, connected);
            typeof(SessionWindow).GetMethod("SetStatus", flags)!.Invoke(session, [status, null, false]);
            session.Show();
            return session;
        }
    }
}
