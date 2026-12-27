using System.Reflection;
using RdpManager;
using RdpManager.Core;
using RdpManager.RemoteDesktop;

internal static partial class Program
{
    private const BindingFlags Hidden = BindingFlags.Instance | BindingFlags.NonPublic;
    private static T Peek<T>(SessionWindow window, string field) =>
        (T)typeof(SessionWindow).GetField(field, Hidden)!.GetValue(window)!;
    private static void Poke(SessionWindow window, string field, object? value) =>
        typeof(SessionWindow).GetField(field, Hidden)!.SetValue(window, value);
    private static object? Call(SessionWindow window, string method, params object?[] args) =>
        typeof(SessionWindow).GetMethod(method, Hidden, args.Select(arg => arg?.GetType() ?? typeof(string)).ToArray())!
            .Invoke(window, args);
    private static string[] NoticeTexts(SessionWindow window) =>
        Peek<SessionNotices>(window, "_notices").Items.Select(NoticeText).ToArray();
    private static string NoticeText(Control notice) =>
        ControlOf<Label>(notice, label => label.AccessibleName != "通知を閉じる").Text;
    private static void Click(Control control) =>
        typeof(Control).GetMethod("OnClick", Hidden)!.Invoke(control, [EventArgs.Empty]);

    private static SessionWindow NoticeWindow()
    {
        var profile = new Profile { Name = "通知の検証", Host = "fixture.invalid" };
        var window = new SessionWindow(profile, profile.Options, false, _ => { }, (_, _) => false, () => { },
            preferences: () => new GlobalPreferences(ClipboardMode.AutomaticAll, FullScreenOnMaximize: false))
            { StartPosition = FormStartPosition.Manual, Bounds = new Rectangle(20, 20, 900, 500) };
        Poke(window, "_initialStarted", true);
        return window;
    }

    private static void VerifySessionNotices()
    {
        using var form = new Form { ClientSize = new Size(700, 400), ShowInTaskbar = false };
        var host = new Panel { Dock = DockStyle.Fill };
        form.Controls.Add(host);
        form.Show();
        using var notices = new SessionNotices(host, () => new Rectangle(8, 8, 684, 380));
        bool hovering = false;
        bool Hovered(Control _) => hovering;
        long start = Environment.TickCount64;
        notices.Show("警告A");
        notices.Advance(start + 6000, Hovered);
        notices.Show("警告B");
        Require(notices.Items.Count == 2 && !notices.Items[0].Bounds.IntersectsWith(notices.Items[1].Bounds) &&
            notices.Items.All(item => host.ClientRectangle.Contains(item.Bounds) && item.Width > 80 && item.Height > 20),
            "Two notices were not both readable.");
        // The remaining time stops under the pointer and continues afterwards.
        hovering = true;
        notices.Advance(start + 60_000, Hovered);
        hovering = false;
        notices.Advance(start + 63_500, Hovered);
        Require(notices.Items.Count == 2, "Hovering did not hold the remaining time.");
        notices.Advance(start + 64_200, Hovered);
        Require(notices.Items.Count == 1 && NoticeText(notices.Items[0]) == "警告B", "Expiry removed the wrong notice.");
        notices.Advance(start + 70_100, Hovered);
        Require(notices.Items.Count == 0, "A notice stayed longer than ten seconds.");

        long later = Environment.TickCount64;
        notices.Show("警告C");
        notices.SetCapturing(true);
        Require(!notices.Items[0].Visible, "A notice stayed in front of a screenshot.");
        notices.Advance(later + 50_000, Hovered);
        notices.SetCapturing(false);
        Require(notices.Items.Count == 1 && notices.Items[0].Visible, "A notice did not return after a screenshot.");
        Click(ControlOf<Label>(notices.Items[0], label => label.AccessibleName == "通知を閉じる"));
        Require(notices.Items.Count == 0, "The close mark did not remove the notice at once.");
        for (int index = 0; index < 5; index++) notices.Show($"警告{index}");
        notices.Show("警告4");
        notices.Show("");
        Require(notices.Items.Select(NoticeText).SequenceEqual(["警告2", "警告3", "警告4"]), "Notices piled up or repeated.");
        notices.Show(string.Concat(Enumerable.Repeat("長い警告の文章。", 40)));
        Require(notices.Items[^1].Width <= 684 && notices.Items[^1].Height > 60, "A long notice was not wrapped.");

        var seen = new ClipboardWarnings();
        Require(seen.IsNew(true, 5, "a") && !seen.IsNew(true, 5, "a") && seen.IsNew(true, 5, "b") &&
            seen.IsNew(false, 5, "a") && seen.IsNew(true, 6, "a") && !seen.IsNew(true, 5, "a"),
            "Warnings were not separated by copy, direction and reason.");
        seen.ForgetRemote();
        Require(seen.IsNew(false, 5, "a") && !seen.IsNew(true, 6, "a"), "A new connection kept or lost the wrong copies.");
    }

    private static void VerifyNoticesKeepDesktop()
    {
        using var window = NoticeWindow();
        using var tab = new Form { ClientSize = new Size(860, 520), StartPosition = FormStartPosition.Manual };
        window.ShowDetached();
        var view = new RdpView();
        window.DesktopDropArea.Controls.Add(view);
        view.Configure(window.Target, window.Target.Options);
        Poke(window, "_view", view);
        Poke(window, "_smartSizingApplied", true);
        Call(window, "LoginCompleted");
        int layouts = 0, desktopSizes = 0;
        view.SizeChanged += (_, _) => layouts++;
        view.LocationChanged += (_, _) => layouts++;
        window.DesktopDropArea.ClientSizeChanged += (_, _) => desktopSizes++;
        var fit = ButtonNamed(window, "原寸表示（1:1）");

        Check("window");
        fit.PerformClick();
        Application.DoEvents();
        Check("1:1 window");
        fit.PerformClick();
        window.MoveToTab(tab);
        tab.Show();
        Application.DoEvents();
        Check("tab");
        window.SetAutomaticResolution(true);
        Peek<System.Windows.Forms.Timer>(window, "_automaticResizeTimer").Stop();
        Check("automatic resolution");
        window.SetAutomaticResolution(false);
        Call(window, "ToggleFullScreen");
        Application.DoEvents();
        Check("full screen");
        window.LeaveFullScreen();
        window.MoveToTab(null);
        Poke(window, "_view", null);
        window.DisconnectAndClose();

        void Check(string mode)
        {
            Control presentation = Peek<Control>(window, "_presentation");
            var owner = presentation.FindForm()!;
            var resize = Peek<System.Windows.Forms.Timer>(window, "_automaticResizeTimer");
            object? pending = Peek<object?>(window, "_resizePending");
            var before = (view.Bounds, window.DesktopDropArea.Bounds, owner.Bounds, window.DesktopSize, owner.ActiveControl, window.Status);
            layouts = desktopSizes = 0;
            bool scheduled = resize.Enabled;
            var notices = Peek<SessionNotices>(window, "_notices");
            var clipboard = Peek<ToolbarButton>(window, "_clipboardToggle");

            // Only a capture of the screen has to wait until the notice is gone.
            var overlaps = typeof(RdpManager.Windows.SessionCapture).GetMethod("HasOverlappingControls", BindingFlags.Static | BindingFlags.NonPublic)!;
            bool Overlaps(bool ignoreNotices) => (bool)overlaps.Invoke(null, [view, owner, view.RectangleToScreen(view.ClientRectangle), ignoreNotices])!;
            bool covered = Overlaps(false);
            Call(window, "ReportError", $"表示の試験　{mode}");
            Same("notice shown");
            var notice = notices.Items.Single();
            Rectangle bounds = notice.RectangleToScreen(notice.ClientRectangle);
            Require(notice.Visible && owner.RectangleToScreen(owner.ClientRectangle).Contains(bounds) &&
                window.DesktopDropArea.RectangleToScreen(window.DesktopDropArea.ClientRectangle).IntersectsWith(bounds) &&
                presentation.Controls.GetChildIndex(notice) == 0, $"The notice was not over the remote screen in {mode}: {bounds}.");
            bool over = view.RectangleToScreen(view.ClientRectangle).IntersectsWith(bounds);
            Require(Overlaps(false) == (covered || over) && Overlaps(true) == covered && (over || mode == "full screen"),
                $"Sharing did not treat the notice as expected in {mode}: {bounds}, {view.RectangleToScreen(view.ClientRectangle)}, {covered}.");
            for (ulong step = 1; step <= 3; step++)
            {
                Call(window, "ShowClipboardProgress", new DualMonitorClipboard.TransferProgress(step * 1048576, 8 * 1048576, "fixture.bin", true, Copy: 1));
                Application.DoEvents();
            }
            Same("progress shown");
            Require(clipboard.TransferToRemote == true, $"The icon did not show the transfer in {mode}.");
            typeof(SessionWindow).GetMethod("ShowClipboardProgress", Hidden)!.Invoke(window, [null]);
            Call(window, "ShowState", "自動再接続まで 5 秒", false);
            Application.DoEvents();
            Same("state shown");
            var state = Peek<Control>(window, "_detailRow");
            Require(state.Visible && state.Width > 300 && state.Height > 20 && !state.Bounds.IntersectsWith(notices.Items.Single().Bounds),
                $"The state and the notice covered each other in {mode}: {state.Bounds}, {notices.Items.Single().Bounds}.");
            Call(window, "ShowState", "", true);
            Click(ControlOf<Label>(notices.Items.Single(), label => label.AccessibleName == "通知を閉じる"));
            Application.DoEvents();
            Same("all cleared");

            void Same(string step)
            {
                var after = (view.Bounds, window.DesktopDropArea.Bounds, owner.Bounds, window.DesktopSize, owner.ActiveControl, window.Status);
                Require(before == after && layouts == 0 && desktopSizes == 0 && resize.Enabled == scheduled &&
                    Equals(pending, Peek<object?>(window, "_resizePending")),
                    $"The remote screen changed in {mode} ({step}): {before} -> {after}, {layouts}/{desktopSizes}.");
            }
        }
    }

    private static void VerifyNoticeStates()
    {
        using var window = NoticeWindow();
        window.Show();
        var row = Peek<Control>(window, "_detailRow");
        var text = ControlOf<Label>(row, label => label.AccessibleName == "接続状態のメッセージ");
        var notices = Peek<SessionNotices>(window, "_notices");
        void Connect() => typeof(SessionWindow).GetProperty("HasConnection", Hidden)!.SetValue(window, true);
        void Expire()
        {
            notices.Advance(Environment.TickCount64 + 20_000, _ => false);
            Require(notices.Items.Count == 0, "A short notice did not expire.");
        }
        bool Shows(string button) => Children(row).OfType<Button>().Any(item => item.Text == button && item.Visible);

        Connect();
        Call(window, "Disconnected", new RdpDisconnectInfo(1028, 0, null));
        Require(row.Visible && text.Text.Contains("自動再接続まで") && Shows(SessionWindow.StopReconnectCommand),
            "The pending reconnect did not keep its state and stop command.");
        Call(window, "ReportError", "接続中の警告");
        string state = text.Text;
        Expire();
        Require(row.Visible && text.Text == state && Shows(SessionWindow.StopReconnectCommand), "A notice ended the reconnect state.");
        Call(window, "ToggleFullScreen");
        Require(row.Visible && Shows(SessionWindow.StopReconnectCommand) &&
            row.Parent!.ClientRectangle.Contains(row.Bounds), "The reconnect state was missing in full screen.");
        window.LeaveFullScreen();
        Connect();
        Call(window, "SetStatus", "接続中", null, false);
        Require(!row.Visible && text.Text.Length == 0, "A recovered connection kept the reconnect state.");
        Call(window, "SetStatus", "接続中", "設定を適用できませんでした。", false);
        Require(!row.Visible && NoticeTexts(window).SequenceEqual(["設定を適用できませんでした。"]),
            "A warning of a working connection was shown as a lasting state.");
        Expire();

        Call(window, "Disconnected", new RdpDisconnectInfo(2055, 0, null));
        Require(row.Visible && Shows(SessionWindow.CredentialRetryCommand) && Shows("中止"), "The credential state lost its commands.");
        Call(window, "ReportError", "別の警告");
        Expire();
        Require(row.Visible && text.Text.Contains("資格情報の確認が必要") && Shows(SessionWindow.CredentialRetryCommand) && Shows("中止"),
            "A notice replaced the credential state.");

        Call(window, "AccountLocked");
        Call(window, "ReportError", "さらに別の警告");
        Expire();
        Require(row.Visible && text.Text.Contains("アカウントロック中") && Shows("今すぐ再接続") && Shows("切断") &&
            Shows("10分後に再接続 ▼"), "The locked account lost its commands.");
        window.DisconnectAndClose();
    }

    private static void VerifyClipboardProgress()
    {
        using var window = NoticeWindow();
        window.Show();
        typeof(SessionWindow).GetProperty("HasConnection", Hidden)!.SetValue(window, true);
        var button = Peek<ToolbarButton>(window, "_clipboardToggle");
        var hint = Peek<ToolTip>(window, "_clipboardHint");
        var menu = Peek<ContextMenuStrip>(window, "_clipboardMenu");
        var row = Peek<Control>(window, "_detailRow");
        var update = typeof(SessionWindow).GetMethod("UpdateClipboardHint", Hidden)!;
        void Progress(bool toRemote, uint copy, ulong mib) => Call(window, "ShowClipboardProgress",
            new DualMonitorClipboard.TransferProgress(mib * 1048576, 800 * 1048576, "試験.bin", toRemote, Copy: copy));
        void End() => typeof(SessionWindow).GetMethod("ShowClipboardProgress", Hidden)!.Invoke(window, [null]);
        string Hint() { update.Invoke(window, null); return hint.GetToolTip(button)!; }
        ToolStripItem? Cancel()
        {
            menu.Show(button, Point.Empty);
            return menu.Items.Cast<ToolStripItem>().SingleOrDefault(item => item.Text == "転送を中止");
        }

        string idle = Hint();
        Require(Cancel() is null && menu.Items.OfType<ToolStripMenuItem>().Any(i => i.Text == "ファイル転送の設定…"),
            "Expected transfer settings without a cancel command when idle.");
        ToolStripMenuItem Choices() => menu.Items.OfType<ToolStripMenuItem>().Single(item => item.Text?.StartsWith("転送方式") == true);
        Choices().DropDownItems[(int)FileTransferMode.Zip].PerformClick();
        menu.Close();
        Require(Peek<FileTransferMode?>(window, "_transferOverride") == FileTransferMode.Zip, "Session transfer override ignored.");
        menu.Show(button, Point.Empty);
        Require(Choices().Text!.EndsWith("ZIP 一括"), "Session menu did not show the effective method.");
        Choices().DropDownItems[Choices().DropDownItems.Count - 1].PerformClick();
        menu.Close();
        Require(Peek<FileTransferMode?>(window, "_transferOverride") is null, "Session transfer override persisted.");
        using var plain = Draw();
        Progress(true, 1, 200);
        Require(button.TransferToRemote == true && Hint() == "接続先へ送信中\n試験.bin\n200.0 MiB / 800.0 MiB（25%）" && !row.Visible &&
            NoticeTexts(window).Length == 0, $"Sending was not shown on the icon only: {Hint()}");
        using var up = Draw();
        button.AdvanceTransfer();
        using var moved = Draw();
        Progress(false, 7, 400);
        Require(button.TransferToRemote == false && Hint().StartsWith("接続先から受信中\n", StringComparison.Ordinal) && Hint().Contains("50%"),
            "Receiving was not shown on the icon.");
        using var down = Draw();
        Require(!SamePixels(plain, up) && !SamePixels(up, moved) && !SamePixels(up, down), "The arrow did not move or did not show the direction.");

        // An open menu keeps to the transfer for which it was opened.
        var stale = Cancel()!;
        End();
        Require(button.TransferToRemote is null && !menu.Visible && Hint() == idle, "Completion did not restore the icon.");
        Progress(false, 8, 1);
        typeof(SessionWindow).GetMethod("CancelClipboardTransfer", Hidden, [typeof(object)])!.Invoke(window, [new object()]);
        Require(button.TransferToRemote == false, "The command of an earlier transfer stopped the next one.");
        Cancel()!.PerformClick();
        Require(button.TransferToRemote is null && NoticeTexts(window).Length == 0, "Cancelling did not restore the icon silently.");

        // A failure stops its own transfer and warns once for each copy.
        using var clipboard = new DualMonitorClipboard(ClipboardMode.AutomaticAll, _ => true);
        var failed = typeof(DualMonitorClipboard).GetProperty("FailedCopy", Hidden)!;
        void Fail(bool toRemote, uint copy, string reason)
        {
            failed.SetValue(clipboard, (toRemote, copy));
            Call(window, "ClipboardTransferFailed", clipboard, reason);
        }
        Progress(true, 2, 1);
        Fail(false, 9, "受信の失敗");
        Require(button.TransferToRemote == true && NoticeTexts(window).SequenceEqual(["受信の失敗"]), "A failure stopped another transfer.");
        Fail(true, 2, "送信の失敗");
        Require(button.TransferToRemote is null && NoticeTexts(window).Length == 2, "A failure did not stop its transfer.");
        var notices = Peek<SessionNotices>(window, "_notices");
        foreach (var item in notices.Items.ToArray())
            Click(ControlOf<Label>(item, label => label.AccessibleName == "通知を閉じる"));
        Fail(true, 2, "送信の失敗");
        Require(NoticeTexts(window).Length == 0, "The same warning returned for the same copy.");
        Fail(true, 3, "送信の失敗");
        Require(NoticeTexts(window).Length == 1, "A new copy could not warn again.");
        // Closing a notice or finishing another transfer leaves the rest alone.
        Progress(true, 4, 1);
        Click(ControlOf<Label>(notices.Items[0], label => label.AccessibleName == "通知を閉じる"));
        Require(button.TransferToRemote == true, "Closing a notice stopped the transfer.");
        Fail(true, 3, "別の失敗");
        End();
        Require(NoticeTexts(window).SequenceEqual(["別の失敗"]), "The end of a transfer removed a warning.");

        // An application that stops pasting leaves no moving arrow behind.
        Progress(false, 10, 5);
        Poke(window, "_transferSeen", Environment.TickCount64 - 6000);
        Call(window, "TickClipboardTransfer");
        Require(button.TransferToRemote is null, "The arrow kept moving after the paste stopped reading.");
        Progress(true, 11, 5);
        window.DisconnectAndClose();
        Require(window.IsDisposed && !Peek<System.Windows.Forms.Timer>(window, "_transferTimer").Enabled, "Disconnecting left the animation running.");

        Bitmap Draw()
        {
            var image = new Bitmap(button.Width, button.Height);
            button.DrawToBitmap(image, button.ClientRectangle);
            return image;
        }
        static bool SamePixels(Bitmap a, Bitmap b)
        {
            for (int y = 0; y < a.Height; y++)
                for (int x = 0; x < a.Width; x++)
                    if (a.GetPixel(x, y) != b.GetPixel(x, y)) return false;
            return true;
        }
    }
}
