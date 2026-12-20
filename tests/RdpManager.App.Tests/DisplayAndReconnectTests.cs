using System.Reflection;
using RdpManager;
using RdpManager.Core;
using RdpManager.RemoteDesktop;

internal static partial class Program
{
    private static void VerifyUserDisconnectIsNotFailure(MainForm manager)
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var show = typeof(MainForm).GetMethod("ShowManaged", flags)!;
        var disconnect = typeof(SessionWindow).GetMethod("Disconnected", flags)!;
        var loginState = typeof(SessionWindow).GetProperty(nameof(SessionWindow.HasConnection), flags)!;
        var active = (Dictionary<Guid, SessionWindow>)typeof(MainForm).GetField("_active", flags)!.GetValue(manager)!;
        var history = (ConnectionHistoryStore)typeof(MainForm).GetField("_history", flags)!.GetValue(manager)!;
        var notice = ControlOf<Label>(manager, label => label.AccessibleName == "失敗通知");
        foreach (var (code, expected) in new[] { (11, "接続先で切断"), (12, "接続先からサインアウト"), (5, "") })
        {
            var profile = new Profile { Name = "切断の試験", Host = "fixture.invalid" };
            show.Invoke(manager, [profile, profile.Options, false]);
            using SessionWindow window = active[profile.Id];
            typeof(SessionWindow).GetField("_initialStarted", flags)!.SetValue(window, true);
            loginState.SetValue(window, true);
            disconnect.Invoke(window, [new RdpDisconnectInfo(2, code, "内部エラーが発生しました。")]);
            if (expected.Length > 0)
            {
                Require(window.IsDisposed && !active.ContainsKey(profile.Id), "A normal disconnect left its tab open.");
                Require(!notice.Visible && history.ForProfile(profile.Id).Single().Detail == $"{expected}（RDP 2/{code}）",
                    "A normal disconnect showed a failure or its history was misleading.");
            }
            else
            {
                Require(notice.Visible && !window.IsDisposed && window.HasConnectionFailure &&
                    window.TabCaption.EndsWith("（接続失敗）", StringComparison.Ordinal),
                    "An unexpected disconnect did not keep a failure notification and red tab.");
                ButtonNamed(manager, "通知を閉じる").PerformClick();
                window.DisconnectAndClose();
            }
        }
        var dns = new Profile { Name = "名前解決試験", Host = "unknown.invalid" };
        show.Invoke(manager, [dns, dns.Options, false]);
        using SessionWindow failed = active[dns.Id];
        typeof(SessionWindow).GetField("_initialStarted", flags)!.SetValue(failed, true);
        disconnect.Invoke(failed, [new RdpDisconnectInfo(260, 0, null)]);
        var pages = (Dictionary<SessionWindow, TabPage>)typeof(MainForm).GetField("_pages", flags)!.GetValue(manager)!;
        var page = pages[failed];
        var tabs = (TabControl)page.Parent!;
        using var pixels = new Bitmap(200, 32);
        using var canvas = Graphics.FromImage(pixels);
        typeof(MainForm).GetMethod("DrawSessionTab", BindingFlags.Static | BindingFlags.NonPublic)!
            .Invoke(null, [tabs, new DrawItemEventArgs(canvas, tabs.Font, new Rectangle(Point.Empty, pixels.Size),
                tabs.TabPages.IndexOf(page), DrawItemState.Selected)]);
        Require(failed.HasConnectionFailure && page.ToolTipText.Contains("接続先の名前解決に失敗（RDP 260/0）") &&
            (SystemInformation.HighContrast || pixels.GetPixel(4, 4) == Color.FromArgb(255, 185, 185)),
            "An RDP 260 failure did not keep a red tab and a readable reason.");
        Size initialSize = manager.Size;
        Size initialMinimum = manager.MinimumSize;
        try
        {
            manager.MinimumSize = Size.Empty;
            manager.Size = new Size(520, initialSize.Height);
            Application.DoEvents();

            var message = ControlOf<Label>(page, label => label.AccessibleName == "接続状態のメッセージ");
            var retry = ControlOf<Button>(page, button => button.Text == "再接続");
            Rectangle messageBounds = message.RectangleToScreen(message.ClientRectangle);
            Rectangle retryBounds = retry.RectangleToScreen(retry.ClientRectangle);
            Require(retry.Visible && retry.Enabled && retry.Width >= 76 && retry.Height >= 34 &&
                messageBounds.Width >= 160 && messageBounds.Right <= retryBounds.Left &&
                messageBounds.Top < retryBounds.Bottom && retryBounds.Top < messageBounds.Bottom &&
                page.RectangleToScreen(page.ClientRectangle).Contains(retryBounds),
                $"The inline retry is obscured in a narrow tab. Message: {messageBounds}. Retry: {retryBounds}.");

            int started = history.ForProfile(dns.Id).Count(entry => entry.Action == "接続を開始");
            retry.PerformClick();
            Require(history.ForProfile(dns.Id).Count(entry => entry.Action == "接続を開始") == started + 1 &&
                pages[failed] == page, "Clicking the inline retry did not start one connection in the same tab.");
        }
        finally
        {
            manager.MinimumSize = initialMinimum;
            manager.Size = initialSize;
        }
        failed.DisconnectAndClose();
        ButtonNamed(manager, "通知を閉じる").PerformClick();
    }

    private static void VerifyServerRestartTab(MainForm manager)
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var profile = new Profile { Name = "再起動の試験", Host = "fixture.invalid", UserName = @"fixture\user" };
        var active = (Dictionary<Guid, SessionWindow>)typeof(MainForm).GetField("_active", flags)!.GetValue(manager)!;
        var pages = (Dictionary<SessionWindow, TabPage>)typeof(MainForm).GetField("_pages", flags)!.GetValue(manager)!;
        typeof(MainForm).GetMethod("ShowManaged", flags)!.Invoke(manager, [profile, profile.Options, false]);
        using SessionWindow window = active[profile.Id];
        typeof(SessionWindow).GetField("_initialStarted", flags)!.SetValue(window, true);
        var connection = typeof(SessionWindow).GetProperty(nameof(SessionWindow.HasConnection), flags)!;
        var disconnect = typeof(SessionWindow).GetMethod("Disconnected", flags)!;
        var deadline = typeof(SessionWindow).GetField("_restartDeadline", flags)!;
        var preferences = typeof(MainForm).GetField("_global", flags)!;
        var oldPreferences = (GlobalPreferences)preferences.GetValue(manager)!;
        var reboot = new RdpDisconnectInfo(3, 0x1a, null);
        try
        {
            preferences.SetValue(manager, oldPreferences with { AutoReconnect = false });
            connection.SetValue(window, true);
            long observedAt = Environment.TickCount64;
            disconnect.Invoke(window, [reboot]);
            long expiresAt = (long)deadline.GetValue(window)!;
            TabPage page = pages[window];
            var tabs = (TabControl)page.Parent!;
            Require(expiresAt >= observedAt + 300000 && expiresAt <= Environment.TickCount64 + 300000 &&
                window.IsRestarting && page.Text == $"{profile.Name}（再起動中…）",
                "The reboot signal did not start a five-minute wait in the existing tab.");
            using (var image = new Bitmap(200, 32))
            using (var graphics = Graphics.FromImage(image))
            {
                var draw = typeof(MainForm).GetMethod("DrawSessionTab", BindingFlags.Static | BindingFlags.NonPublic)!;
                var bounds = new Rectangle(Point.Empty, image.Size);
                draw.Invoke(null, [tabs, new DrawItemEventArgs(graphics, tabs.Font, bounds, tabs.TabPages.IndexOf(page),
                    DrawItemState.Selected)]);
                Require(tabs.DrawMode == TabDrawMode.OwnerDrawFixed && image.GetPixel(4, 4).ToArgb() == Color.FromArgb(255, 206, 108).ToArgb(),
                    "The restarting tab is not drawn in the waiting color.");
            }
            preferences.SetValue(manager, oldPreferences with { AutoReconnect = true });
            var retrySchedule = typeof(SessionWindow).GetField("_retryAt", flags)!;
            var attempt = typeof(SessionWindow).GetField("_retryAttempt", flags)!;
            var fatalError = typeof(SessionWindow).GetField("_fatalError", flags)!;

            attempt.SetValue(window, 1);
            VerifyRetryScheduled(() => disconnect.Invoke(window, [new RdpDisconnectInfo(3, 25, null)]), 5000);
            attempt.SetValue(window, 2);
            fatalError.SetValue(window, "模擬のRDPクライアントエラー");
            VerifyRetryScheduled(() => disconnect.Invoke(window, [new RdpDisconnectInfo(0, 0, null)]), 10000);

            fatalError.SetValue(window, null);
            attempt.SetValue(window, 4);
            VerifyRetryScheduled(() => disconnect.Invoke(window, [new RdpDisconnectInfo(516, 0, null)]), 10000);
            VerifyRetryScheduled(() => typeof(SessionWindow).GetMethod("HandleConnectionStartFailure", flags)!
                .Invoke(window, [new InvalidOperationException("模擬の接続開始エラー")]), 10000);

            void VerifyRetryScheduled(Action fail, int delay)
            {
                retrySchedule.SetValue(window, long.MaxValue);
                long failedAt = Environment.TickCount64;
                fail();
                long retryAt = (long)retrySchedule.GetValue(window)!;
                Require(retryAt >= failedAt + delay && retryAt <= Environment.TickCount64 + delay &&
                    (long)deadline.GetValue(window)! == expiresAt && window.IsRestarting &&
                    pages[window] == page && !window.IsDisposed,
                    "A failed attempt during reboot did not schedule another retry under the original deadline.");
            }

            disconnect.Invoke(window, [reboot]);
            Require((long)deadline.GetValue(window)! == expiresAt, "Repeated reboot notifications extended the wait.");
            typeof(SessionWindow).GetMethod("LoginCompleted", flags)!.Invoke(window, null);
            Require(!window.IsRestarting && pages[window] == page && page.Text == profile.Name,
                "Successful login did not restore the same tab.");
            using (var image = new Bitmap(200, 32))
            using (var graphics = Graphics.FromImage(image))
            {
                var bounds = new Rectangle(Point.Empty, image.Size);
                typeof(MainForm).GetMethod("DrawSessionTab", BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null,
                    [tabs, new DrawItemEventArgs(graphics, tabs.Font, bounds, tabs.TabPages.IndexOf(page),
                        DrawItemState.Selected, Color.White, Color.White)]);
                Require(image.GetPixel(4, 4).ToArgb() == Color.FromArgb(218, 231, 255).ToArgb() &&
                    Enumerable.Range(30, 140).Any(x => Enumerable.Range(5, 22).Any(y => image.GetPixel(x, y).R < 75)),
                    "The selected tab does not render a contrasting background and readable text.");
            }
            preferences.SetValue(manager, oldPreferences with { AutoReconnect = true });
            disconnect.Invoke(window, [reboot]);
            var locked = new RdpDisconnectInfo(RdpDisconnectInfo.LockedNtStatus, 0, null);
            Require(locked.AccountLocked && !new RdpDisconnectInfo(0, 0, "locked").AccountLocked, "Ambiguous lock");
            disconnect.Invoke(window, [locked]);
            disconnect.Invoke(window, [new RdpDisconnectInfo(0, 0, null)]);
            Require(!window.IsAwaitingCredentials && !window.IsRestarting && pages[window] == page &&
                page.Text.Contains("ロック") && ButtonNamed(page, "今すぐ再接続").Visible, "Lock UI");
            window.ReserveRetry(10);
            window.ReserveRetry(2);
            var due = typeof(SessionWindow).GetField("_reservation", flags)!;
            Require((long)due.GetValue(window)! - Environment.TickCount64 is > 110000 and <= 120000, "Duplicate timer");
            window.ReserveRetry(null);
            Require(due.GetValue(window) == null, "Reservation not cancelled");
            typeof(SessionWindow).GetField("_accountLocked", flags)!.SetValue(window, false);
            disconnect.Invoke(window, [reboot]);
            Console.WriteLine("PASS account lock, retained tab, replacement, cancellation, ambiguous failure");
            var denied = new RdpDisconnectInfo(2055, 0, "模擬の認証拒否", LogonUnconfirmed: true);
            disconnect.Invoke(window, [denied]);
            var timer = (System.Windows.Forms.Timer)typeof(SessionWindow).GetField("_networkRetryTimer", flags)!.GetValue(window)!;
            long retryAt = (long)typeof(SessionWindow).GetField("_retryAt", flags)!.GetValue(window)!;
            Require(window.IsAwaitingCredentials && !window.IsRestarting && !window.IsDisposed &&
                !timer.Enabled && retryAt == long.MaxValue && (long)deadline.GetValue(window)! == 0 &&
                pages[window] == page && page.Text.Contains("資格情報待ち", StringComparison.Ordinal) &&
                ButtonNamed(page, SessionWindow.CredentialRetryCommand).Visible,
                "Authentication rejection did not keep the original tab and stop automatic retries.");
            var tick = typeof(SessionWindow).GetMethod("TickNetworkRetry", flags)!;
            deadline.SetValue(window, Environment.TickCount64 - 1);
            tick.Invoke(window, null);
            Require(window.IsAwaitingCredentials && pages[window] == page, "Credential wait expired with the previous deadline.");
            var retryCredentials = ControlOf<Button>(page, button => button.Text == SessionWindow.CredentialRetryCommand);
            Require(retryCredentials.Visible && ControlOf<Button>(page, button => button.Text == "中止").Visible,
                "The authentication error does not offer inline credential entry and cancellation.");
            UseModal<DualMonitorPasswordDialog>(retryCredentials.PerformClick, dialog =>
            {
                Require(Children(dialog).OfType<TextBox>().Single(box => !box.UseSystemPasswordChar).Text == profile.UserName &&
                    Children(dialog).OfType<TextBox>().Count(box => box.UseSystemPasswordChar) == 1,
                    "The ActiveX retry prompt did not show the user and mask the password.");
                ((Button)dialog.CancelButton!).PerformClick();
            });
            Require(window.IsAwaitingCredentials && pages[window] == page, "Cancelling ActiveX credentials lost the tab.");
            disconnect.Invoke(window, [denied]);
            Require(window.IsAwaitingCredentials && pages[window] == page, "A second refusal destroyed the tab.");
            typeof(SessionWindow).GetMethod("LoginCompleted", flags)!.Invoke(window, null);
            Require(!window.IsAwaitingCredentials && window.HasConnection && pages[window] == page,
                "New credentials did not restore the same tab.");
            preferences.SetValue(manager, oldPreferences with { AutoReconnect = false });
            disconnect.Invoke(window, [reboot]);
            disconnect.Invoke(window, [new RdpDisconnectInfo(516, 0, null)]);
            deadline.SetValue(window, Environment.TickCount64 - 1);
            tick.Invoke(window, null);
            Require(window.IsDisposed && !pages.ContainsKey(window) && !active.ContainsKey(profile.Id),
                "The expired network-only reboot tab was not removed.");
        }
        finally
        {
            if (!window.IsDisposed)
                window.DisconnectAndClose();
            preferences.SetValue(manager, oldPreferences);
        }
    }

    private static void VerifyDisplayTogglesAndReconnect()
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var events = new List<string>();
        using var window = NewWindow();
        var shrink = ButtonNamed(window, "縮小表示");
        var enlarge = ButtonNamed(window, "拡大表示");
        Require(shrink.Visible && enlarge.Visible && enlarge.Left > shrink.Left &&
            enlarge.Left - shrink.Right < 20, "Display toggles are not adjacent.");
        Require(shrink.AccessibleDescription == "オン" && enlarge.AccessibleDescription == "オフ",
            "Display toggles do not read the profile options.");
        shrink.PerformClick();
        enlarge.PerformClick();
        Require(!window.OfficialProfile.Options.ShrinkToFit && window.OfficialProfile.Options.EnlargeToFit,
            "Toggling did not update the current display options.");

        var connected = typeof(SessionWindow).GetProperty(nameof(SessionWindow.HasConnection), flags)!;
        var disconnected = typeof(SessionWindow).GetMethod("Disconnected", flags)!;
        var timer = (System.Windows.Forms.Timer)typeof(SessionWindow).GetField("_networkRetryTimer", flags)!.GetValue(window)!;
        connected.SetValue(window, true);
        disconnected.Invoke(window, [new RdpDisconnectInfo(1028, 0, null)]);
        Require(timer.Enabled && window.Status == "自動再接続待ち" && !window.IsDisposed && events.Contains("通信断"),
            "The established tab was not retained during network loss.");
        using (var other = NewWindow())
        {
            connected.SetValue(other, true);
            disconnected.Invoke(other, [new RdpDisconnectInfo(1028, 0, null)]);
            Require(!other.IsAutomaticReconnectPending && other.ConnectionFailureText.Contains("同じ接続先"),
                "Duplicate retry for the same destination");
            other.DisconnectAndClose();
        }
        ButtonNamed(window, SessionWindow.StopReconnectCommand).PerformClick();
        Require(window.IsDisposed && !timer.Enabled && events.Contains("自動再接続を中止"),
            "The session toolbar did not cancel the pending retry.");

        using var failed = NewWindow();
        connected.SetValue(failed, true);
        disconnected.Invoke(failed, [new RdpDisconnectInfo(2055, 0, null)]);
        var failedTimer = (System.Windows.Forms.Timer)typeof(SessionWindow).GetField("_networkRetryTimer", flags)!.GetValue(failed)!;
        Require(failed.IsAwaitingCredentials && !failedTimer.Enabled && !failed.IsDisposed,
            "Authentication rejection did not keep the tab available for user input.");
        failed.DisconnectAndClose();

        SessionWindow NewWindow()
        {
            var profile = new Profile { Name = "試験PC", Host = "fixture.invalid" };
            var window = new SessionWindow(profile, profile.Options, false, _ => { }, (_, _) => false, () => { },
                recordHistory: (action, _) => events.Add(action));
            typeof(SessionWindow).GetField("_initialStarted", flags)!.SetValue(window, true);
            window.Show();
            return window;
        }
    }

    private static void VerifyStopReconnectFromManager(MainForm manager)
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var profiles = (List<Profile>)typeof(MainForm).GetField("_profiles", flags)!.GetValue(manager)!;
        Profile profile = profiles[0];
        var active = (Dictionary<Guid, SessionWindow>)typeof(MainForm).GetField("_active", flags)!.GetValue(manager)!;
        var pages = (Dictionary<SessionWindow, TabPage>)typeof(MainForm).GetField("_pages", flags)!.GetValue(manager)!;
        var sidebar = ControlOf<SplitContainer>(manager, control => control.AccessibleName == "左ペインの幅").Panel1;
        var show = typeof(MainForm).GetMethod("ShowManaged", flags)!;
        var connected = typeof(SessionWindow).GetProperty(nameof(SessionWindow.HasConnection), flags)!;
        var disconnected = typeof(SessionWindow).GetMethod("Disconnected", flags)!;
        show.Invoke(manager, [profile, profile.Options, false]);
        using SessionWindow window = active[profile.Id];
        try
        {
            typeof(SessionWindow).GetField("_initialStarted", flags)!.SetValue(window, true);
            connected.SetValue(window, true);
            typeof(MainForm).GetMethod("SeparateSession", flags)!.Invoke(manager, [window, null]);
            typeof(SessionWindow).GetMethod("RefreshPlacementTools", flags)!.Invoke(window, null);
            UseModal<SessionCloseDialog>(ButtonNamed(window, "格納または切断").PerformClick,
                dialog => ButtonNamed(dialog, "メインウィンドウに格納").PerformClick());
            Application.DoEvents();
            Require(window.IsInMainWindow && window.HasConnection && pages.ContainsKey(window),
                "Storing a detached connection in the main window lost its session.");
            disconnected.Invoke(window, [new RdpDisconnectInfo(1028, 0, null)]);
            Require(pages[window].Text.EndsWith("（再接続待ち…）", StringComparison.Ordinal) &&
                ButtonNamed(sidebar, SessionWindow.StopReconnectCommand).Enabled && !ButtonNamed(sidebar, "再接続").Enabled,
                "The tab and sidebar do not identify the pending retry.");
            SelectView(manager, "リスト");
            Require(ButtonNamed(sidebar, SessionWindow.StopReconnectCommand).Enabled, "The list does not offer retry cancellation.");
            SelectView(manager, "サムネ");
            Require(ButtonNamed(sidebar, SessionWindow.StopReconnectCommand).Enabled, "The thumbnail view does not offer retry cancellation.");
            var board = ControlOf<TileBoard>(manager);
            typeof(MainForm).GetMethod("ShowEntryMenu", flags)!.Invoke(manager,
                [board.Selection, board, board.PointToScreen(new Point(10, 10))]);
            var menu = (ContextMenuStrip)typeof(MainForm).GetField("_tileMenu", flags)!.GetValue(manager)!;
            Require(menu.Items.OfType<ToolStripMenuItem>().Any(item => item.Text == SessionWindow.StopReconnectCommand) &&
                !menu.Items.OfType<ToolStripMenuItem>().Any(item => item.Text is "再接続" or "切断"),
                "The context menu offers the wrong actions during automatic reconnect.");
            menu.Close();
            ButtonNamed(sidebar, SessionWindow.StopReconnectCommand).PerformClick();
            Require(window.IsDisposed && !active.ContainsKey(profile.Id) && !pages.ContainsKey(window) &&
                ButtonNamed(sidebar, "接続").Enabled, "Stopping the retry did not free the tab and restore Connect.");
        }
        finally
        {
            if (!window.IsDisposed)
                window.DisconnectAndClose();
            SelectView(manager, "リスト");
        }
    }
}
