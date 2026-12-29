using RdpManager;
using RdpManager.Core;
using RdpManager.RemoteDesktop;

internal static partial class Program
{
    private static void VerifyEditedEndpoint(string directory)
    {
        var store = new ProfileStore(Path.Combine(directory, "recovery", "profiles.json"));
        var original = new Profile { Name = "DNS", Host = "missing.invalid", UserName = "fixture" };
        store.Save([original]);
        using var manager = new MainForm(store, isTest: true);
        manager.Show();
        var active = (Dictionary<Guid, SessionWindow>)typeof(MainForm).GetField("_active", Hidden)!.GetValue(manager)!;
        typeof(MainForm).GetMethod("ShowManaged", Hidden)!.Invoke(manager, [original, original.Options, false]);
        var session = active[original.Id];
        Poke(session, "_initialStarted", true);
        Application.DoEvents();
        Poke(session, "_backup", original.Options with { Width = 1440 });
        Call(session, "Disconnected", new RdpDisconnectInfo(260, 0, null));
        var edit = Peek<Button>(session, "_editTarget");
        Require(edit.Visible, "Missing edit button on the failed tab.");
        UseModal<ProfileEditor>(edit.PerformClick, editor =>
        {
            var host = ControlOf<TextBox>(editor, box => box.Text == original.Host);
            Require(host.Enabled && !host.ReadOnly, "Registration was locked after a DNS failure.");
            host.Text = "corrected.invalid";
            ((Button)editor.AcceptButton!).PerformClick();
        });
        Require(store.Load().Single().Host == "corrected.invalid" && session.HasConnectionFailure,
            "Editing did not persist or automatically retried.");
        Require(!Peek<Button>(session, "_restoreSettings").Visible, "An obsolete rollback survived a route change.");
        Peek<Button>(session, "_detailRetry").PerformClick();
        var next = active[original.Id];
        Poke(next, "_initialStarted", true);
        Require(session.IsDisposed && next.Target.Host == "corrected.invalid" && active.Count == 1,
            "Retry reused an obsolete address or left duplicate sessions.");
        next.DisconnectAndClose();
    }

    private static void VerifyPendingClientRelease()
    {
        static RdpView Attach(SessionWindow session)
        {
            session.Show();
            var view = new RdpView();
            session.DesktopDropArea.Controls.Add(view);
            view.Configure(session.Target, session.Target.Options);
            Poke(session, "_view", view);
            return view;
        }

        using var first = NoticeWindow();
        using var second = NoticeWindow();
        using var a = Attach(first);
        using var b = Attach(second);
        first.DisconnectAndClose();
        second.DisconnectAndClose();
        int exits = 0;
        bool released = false;
        ActiveXShutdown.ExitWhenReady(() => { exits++; released = a.IsDisposed && b.IsDisposed; });
        Require(first.IsDisposed && second.IsDisposed && exits == 0, "Exit did not wait for ActiveX shutdown.");
        While(() => exits == 0, 3000);
        Require(exits == 1 && released, "Application exited before both ActiveX controls were disposed.");
        ActiveXShutdown.ExitWhenReady(() => exits++);
        Require(exits == 2, "An idle exit should not wait.");
    }

    private static void VerifyRecoveryActions()
    {
        VerifyPendingClientRelease();
        using var window = NoticeWindow();
        int edit = 0, diagnose = 0, log = 0, reroute = 0;
        window.EditTarget += () => edit++;
        window.DiagnoseTarget += () => diagnose++;
        window.OpenNetworkLog += () => log++;
        window.RetryChangedTarget += () => { reroute++; return true; };
        window.Show();
        Button Action(string field) => Peek<Button>(window, field);
        void Fail(int code, int extended = 0) =>
            Call(window, "Disconnected", new RdpDisconnectInfo(code, extended, null));
        Fail(260);
        Require(Action("_editTarget").Visible && Action("_diagnose").Visible && !Action("_networkLog").Visible &&
            !Action("_restoreSettings").Visible, "DNS failure commands are incorrect.");
        Action("_editTarget").PerformClick();
        Action("_diagnose").PerformClick();
        Action("_detailRetry").PerformClick();
        Require(edit == 1 && diagnose == 1 && reroute == 1 && window.HasConnectionFailure,
            "The retry did not consult the edited registration.");
        Poke(window, "_backup", window.Target.Options with { Width = 1440 });
        Fail(516);
        Require(!Action("_editTarget").Visible && Action("_networkLog").Visible && Action("_diagnose").Visible &&
            Action("_restoreSettings").Visible, "Failed settings change did not offer rollback and network log.");
        Action("_networkLog").PerformClick();
        Require(log == 1, "Missing connection-specific log action.");
        foreach (int width in new[] { 440, 1000 })
        {
            window.ClientSize = new Size(width, 500);
            Application.DoEvents();
            var row = Peek<TableLayoutPanel>(window, "_detailRow");
            var commands = Peek<FlowLayoutPanel>(window, "_recoveryButtons");
            Require(row.Parent!.ClientRectangle.Contains(row.Bounds) && row.ClientRectangle.Contains(commands.Bounds)
                && commands.Controls.OfType<Button>().Where(b => b.Visible).All(b => commands.ClientRectangle.Contains(b.Bounds)),
                $"Clipped recovery commands at {width}: {row.Bounds} {commands.Bounds}");
        }
        Fail(2055);
        Require(Action("_detailRetry").Text == SessionWindow.CredentialRetryCommand && !Action("_editTarget").Visible &&
            !Action("_diagnose").Visible && !Action("_networkLog").Visible && !Action("_restoreSettings").Visible,
            "Credential failure was presented as a network failure.");
        Call(window, "AccountLocked");
        Require(Action("_schedule").Visible && !Action("_diagnose").Visible, "Lost lockout actions.");
        window.DisconnectAndClose();

        // A failed ActiveX negotiation must not destroy the host during its callback.
        // A replacement started while the native client settles owns the tab.
        using (var pending = NoticeWindow())
        using (var oldView = new RdpView())
        using (var newView = new RdpView())
        {
            pending.Show();
            Poke(pending, "_view", oldView);
            Call(pending, "ActiveXDisconnected", oldView, 2308);
            Require(!pending.HasConnectionFailure && !oldView.IsDisposed, "ActiveX was disposed inside the failure callback.");
            Call(pending, "ReleaseView", false);
            Poke(pending, "_view", newView);
            Call(pending, "ActiveXDisconnected", newView, 260);
            While(() => !pending.HasConnectionFailure, 2000);
            Require(oldView.IsDisposed && newView.IsDisposed &&
                Peek<RdpDisconnectInfo>(pending, "_lastFailure").Reason == 260, "A stale disconnect replaced the new failure.");
            pending.DisconnectAndClose();
        }

        // Windows can report a logoff while it is still trying to resume a session.
        // Only a completed logon makes this a normal remote sign-out.
        using (var pending = NoticeWindow())
        {
            pending.Show();
            Poke(pending, "_backup", pending.Target.Options with { Width = 1440 });
            Call(pending, "Disconnected", new RdpDisconnectInfo(2, 12, null));
            Require(!pending.IsDisposed && pending.HasConnectionFailure && !pending.IsAutomaticReconnectPending &&
                pending.ConnectionFailureText.Contains("ログオン完了前") && pending.ConnectionFailureText.Contains("2/12") &&
                Peek<Button>(pending, "_detailRetry").Visible && Peek<Button>(pending, "_restoreSettings").Visible,
                "Sign-out before logon removed the recovery tab.");
            pending.DisconnectAndClose();
        }
        using (var connected = NoticeWindow())
        {
            connected.Show();
            typeof(SessionWindow).GetProperty("HasConnection", Hidden)!.SetValue(connected, true);
            Call(connected, "Disconnected", new RdpDisconnectInfo(2, 12, null));
            Require(connected.IsDisposed, "An intentional remote sign-out left a failure tab.");
        }

        foreach (bool restarting in new[] { false, true })
        {
            using var other = NoticeWindow();
            other.Show();
            typeof(SessionWindow).GetProperty("HasConnection", Hidden)!.SetValue(other, true);
            if (restarting)
            {
                Call(other, "Disconnected", new RdpDisconnectInfo(3, 0x1a, null));
                Require(other.IsRestarting, "Missing reboot wait.");
                Call(other, "Disconnected", new RdpDisconnectInfo(516, 0, null));
                Require(other.IsRestarting, "Transient outage stopped the reboot wait.");
            }
            Call(other, "Disconnected", new RdpDisconnectInfo(3, 5, null));
            Require(!other.IsRestarting && !other.IsAutomaticReconnectPending &&
                !Peek<System.Windows.Forms.Timer>(other, "_networkRetryTimer").Enabled &&
                other.ConnectionFailureText.Contains("別の接続"),
                $"Session replacement must end automatic retries, rebootWait={restarting}.");
            other.DisconnectAndClose();
        }
    }
}
