using System.Reflection;
using RdpManager;
using RdpManager.Core;

internal static partial class Program
{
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
        Require(more.Visible && full.Visible && disconnect.Visible && settings.Visible && resolution.Visible && !camera.Visible,
            "The narrow toolbar did not prioritize resolution and window commands.");
        int toolHeight = toolbar.Height;
        change.Invoke(window, [5120, 2160]);
        Require(resolution.Text == "5120 × 2160" && toolbar.Height == toolHeight,
            "A changed remote resolution altered the toolbar row or was not displayed.");
        AssertFit();
        bool shrinkWasOn = shrink.AccessibleDescription == "オン";
        more.PerformClick();
        var shrinkItem = menu.Items.OfType<ToolStripMenuItem>().Single(item => item.Text == "縮小表示");
        Require(menu.Visible && shrinkItem.Checked == shrinkWasOn, "The overflow menu did not mirror the scaling toggle.");
        shrinkItem.PerformClick();
        Require((shrink.AccessibleDescription == "オン") != shrinkWasOn, "The overflow command did not run the scaling toggle.");

        window.ClientSize = new Size(245, 500);
        AssertFit();
        Require(more.Visible && full.Visible && disconnect.Visible && settings.Visible && !resolution.Visible,
            "At a smaller width, the resolution control did not leave room for the window commands.");
        more.PerformClick();
        var resolutions = menu.Items.OfType<ToolStripMenuItem>().Single(item => item.Text == "解像度（5120 × 2160）");
        Require(resolutions.DropDownItems.OfType<ToolStripMenuItem>().Any(item => item.Text == "21:9"),
            "The resolution submenu did not retain the grouped choices.");
        resolutions.DropDownItems.OfType<ToolStripMenuItem>().Single(item => item.Text == "自動").PerformClick();
        menu.Close();
        Require(resolution.Text == "自動", "Selecting a resolution from overflow did not update the dropdown.");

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

        UseModal<NoticeDialog>(manager.Close, dialog => ButtonNamed(dialog, "切断して終了").PerformClick());
        Require(manager.IsDisposed && connected.IsDisposed && reconnecting.IsDisposed && failed.IsDisposed,
            "Confirming exit left the manager or a session open.");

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
