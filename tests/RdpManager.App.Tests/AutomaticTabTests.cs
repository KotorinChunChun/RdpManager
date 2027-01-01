using System.Reflection;
using RdpManager;
using RdpManager.Core;
using RdpManager.Windows;

internal static partial class Program
{
    private static void VerifyAutomaticTabIntegration(string directory, bool requireForeground = false)
    {
        const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Instance;
        var store = new ProfileStore(Path.Combine(directory, "automatic-tabs", "profiles.json"));
        Profile[] profiles = [
            new() { Name = "Maximized QA", Host = "maximized.invalid" },
            new() { Name = "Independent QA", Host = "independent.invalid" },
            new() { Name = "New QA", Host = "new.invalid" }
        ];
        store.Save(profiles);
        new GlobalPreferenceStore(Path.Combine(store.DataDirectory, "application-settings.json"))
            .Save(new GlobalPreferences(FullScreenOnMaximize: false));
        using var manager = new MainForm(store, isTest: true);
        manager.Show();
        var active = (Dictionary<Guid, SessionWindow>)typeof(MainForm).GetField("_active", flags)!.GetValue(manager)!;
        var show = typeof(MainForm).GetMethod("ShowManaged", flags)!;
        var separate = typeof(MainForm).GetMethod("SeparateSession", flags)!;
        var activate = typeof(MainForm).GetMethod("ActivateSession", flags)!;
        var move = typeof(MainForm).GetMethod("MoveSessionToHost", flags)!;
        var merge = typeof(MainForm).GetMethod("MergeWithSession", flags)!;
        var pages = (Dictionary<SessionWindow, TabPage>)typeof(MainForm).GetField("_pages", flags)!.GetValue(manager)!;
        var groups = (List<SessionGroupWindow>)typeof(MainForm).GetField("_floatingGroups", flags)!.GetValue(manager)!;
        var tabs = ControlOf<SessionPanes>(manager).LeftTabs;

        SessionWindow ShowSession(Profile profile)
        {
            show.Invoke(manager, [profile, profile.Options, false]);
            var session = active[profile.Id];
            typeof(SessionWindow).GetField("_initialStarted", flags)!.SetValue(session, true);
            return session;
        }

        try
        {
            var receiver = ShowSession(profiles[0]);
            var incoming = ShowSession(profiles[1]);
            Application.DoEvents();
            var connected = typeof(SessionWindow).GetProperty("HasConnection", flags)!;
            connected.SetValue(incoming, true);
            var tab = tabs.GetTabRect(tabs.SelectedIndex);
            var point = new Point(tab.Left + tab.Width / 2, tab.Top + tab.Height / 2);
            var area = Screen.FromPoint(tabs.PointToScreen(point)).WorkingArea;
            typeof(Control).GetMethod("OnMouseDoubleClick", flags)!.Invoke(tabs,
                [new MouseEventArgs(MouseButtons.Left, 2, point.X, point.Y, 0)]);
            Application.DoEvents();
            connected.SetValue(incoming, false);
            var saved = store.Load().Single(p => p.Id == incoming.ProfileId);
            Require(saved.LastWindowDetached == true && incoming.Visible && area.Contains(incoming.Bounds),
                $"Double click did not remember or contain detached window {incoming.Bounds} in {area}.");
            var left = new Rectangle(-1280, -100, 1280, 680);
            Require(SessionWindow.CenteredBounds(left, new Size(1920, 1080)) == left, "Wrong screen for large window.");
            incoming.DisconnectAndClose();
            incoming = ShowSession(saved with { RememberLastConnection = false });
            Require(incoming.IsInMainWindow, "Opt-out still opened a detached window.");
            incoming.DisconnectAndClose();
            incoming = ShowSession(saved);
            Require(incoming.Visible && !pages.ContainsKey(incoming), "Saved placement not restored.");
            Console.WriteLine("PASS Double click, saved detached placement, opt-out and negative coordinates");
            manager.Activate();
            incoming.Activate();
            Application.DoEvents();
            Require(incoming.Visible && !pages.ContainsKey(incoming), "An independent window merged without a maximized target.");

            manager.WindowState = FormWindowState.Maximized;
            connected.SetValue(incoming, true);
            manager.Activate();
            Application.DoEvents();
            if (NativeInput.GetForegroundWindow() == manager.Handle)
            {
                incoming.Activate();
                Application.DoEvents();
                Require(incoming.Visible && !pages.ContainsKey(incoming) && manager.WindowState == FormWindowState.Maximized,
                    "Foreground activation merged a detached window.");
                Console.WriteLine("PASS Foreground activation preserves the detached window");
            }
            else
            {
                Require(!requireForeground, "Windows did not grant foreground activation to the test window.");
                Console.WriteLine("SKIP Native foreground activation (Windows foreground access unavailable)");
            }

            activate.Invoke(manager, [incoming]);
            Application.DoEvents();
            Require(incoming.Visible && !pages.ContainsKey(incoming) && incoming.HasConnection &&
                store.Load().Single(p => p.Id == incoming.ProfileId).LastWindowDetached == true,
                "Selecting an existing connection silently moved it to the maximized manager.");
            incoming.WindowState = FormWindowState.Minimized;
            activate.Invoke(manager, [incoming]);
            Application.DoEvents();
            Require(incoming.Visible && !incoming.PrefersTab && !pages.ContainsKey(incoming),
                "Restoring a minimized session silently merged it.");
            Require((bool)move.Invoke(manager, [incoming, tabs, null])!, "Explicit return to main was refused.");
            connected.SetValue(incoming, false);
            var main = store.Load().Single(p => p.Id == incoming.ProfileId);
            Require(main.LastWindowDetached == false, "Rejoining did not save the main window.");
            incoming.DisconnectAndClose();
            incoming = ShowSession(main);
            Require(incoming.IsInMainWindow, "Saved main tab not restored.");
            Console.WriteLine("PASS Rejoined and reopened in main window");
            Require(tabs.SelectedTab?.Tag == incoming && tabs.Visible && manager.WindowState == FormWindowState.Maximized,
                "Explicitly returned session was not selected in the maximized manager.");
            separate.Invoke(manager, [incoming, null]);
            Application.DoEvents();
            Require(incoming.Visible && !pages.ContainsKey(incoming), "Explicit separation was undone in a maximized manager.");

            manager.WindowState = FormWindowState.Normal;
            separate.Invoke(manager, [receiver, null]);
            var recovery = (DetachedWindowRecovery)typeof(MainForm).GetField("_detachedWindows", flags)!.GetValue(manager)!;
            var sessionSwitch = typeof(DetachedWindowRecovery).GetMethod("SessionChanged", flags)!;
            var displayChange = typeof(DetachedWindowRecovery).GetMethod("DisplayChanged", flags)!;
            var view = (UserControl)typeof(SessionWindow).GetField("_presentation", flags)!.GetValue(receiver)!;
            receiver.Bounds = new Rectangle(area.X + 12, area.Y + 12, 860, 480);
            var restore = receiver.Bounds;
            var handle = view.Handle;
            receiver.WindowState = FormWindowState.Maximized;
            Application.DoEvents();
            recovery.Reconcile();
            sessionSwitch.Invoke(recovery, [manager, new Microsoft.Win32.SessionSwitchEventArgs(Microsoft.Win32.SessionSwitchReason.SessionLock)]);
            receiver.WindowState = FormWindowState.Normal;
            receiver.Left += 42;
            var shifted = receiver.Bounds;
            displayChange.Invoke(recovery, [manager, EventArgs.Empty]);
            recovery.Reconcile();
            Require(receiver.Bounds == shifted, "Display events restored a locked desktop too early.");
            sessionSwitch.Invoke(recovery, [manager, new Microsoft.Win32.SessionSwitchEventArgs(Microsoft.Win32.SessionSwitchReason.SessionUnlock)]);
            var limit = Environment.TickCount64 + 2500;
            while (receiver.WindowState != FormWindowState.Maximized && Environment.TickCount64 < limit)
            {
                Application.DoEvents();
                Thread.Sleep(10);
            }
            receiver.PerformLayout();
            Require(receiver.WindowState == FormWindowState.Maximized && receiver.WorkspaceBounds == restore &&
                view.Handle == handle && view.FindForm() == receiver && view.Width >= receiver.ClientSize.Width - 4 &&
                view.Height >= receiver.ClientSize.Height - 4 && incoming.Visible && !pages.ContainsKey(incoming),
                $"Session restore lost its original placement or presentation: {receiver.WindowState}, {receiver.WorkspaceBounds} / {restore}, view {view.Size}.");
            Console.WriteLine($"PASS Session notification and settle timer restored independent maximized window, bounds {restore}, live view {view.Size} preserved");
            activate.Invoke(manager, [incoming]);
            Require(receiver.WindowState == FormWindowState.Maximized && incoming.Visible && groups.Count == 0,
                "Selecting a detached session over a maximized peer silently merged them.");
            merge.Invoke(manager, [incoming, receiver]);
            var maximized = groups.Single();
            Require(maximized.WindowState == FormWindowState.Maximized && maximized.Tabs.SelectedTab?.Tag == incoming &&
                ReferenceEquals(pages[receiver].Parent, maximized.Tabs), "A maximized detached window did not become a maximized tab host.");
            separate.Invoke(manager, [incoming, null]);
            separate.Invoke(manager, [receiver, null]);
            Require(maximized.IsDisposed, "Separating both sessions left an empty group.");

            // A borderless full-screen detached session needs a new host when it receives tabs.
            typeof(SessionWindow).GetMethod("ToggleFullScreen", flags)!.Invoke(receiver, null);
            Application.DoEvents();
            activate.Invoke(manager, [incoming]);
            Require(receiver.IsFullScreen && incoming.Visible && groups.Count == 0, "Activation over full screen merged windows.");
            recovery.Reconcile();
            var fullBounds = receiver.Bounds;
            recovery.TopologyChanged();
            receiver.Left += 32;
            recovery.Reconcile();
            Require(receiver.IsFullScreen && receiver.Bounds == fullBounds && view.FindForm() == receiver,
                "Display recovery lost an independent full-screen session.");
            merge.Invoke(manager, [incoming, receiver]);
            var group = groups.Single();
            Require(group.IsFullScreen && group.Tabs.TabPages.Cast<TabPage>().Select(page => page.Tag).SequenceEqual([receiver, incoming]) &&
                group.Tabs.SelectedTab?.Tag == incoming && !receiver.Visible && !incoming.Visible,
                "Merging into a full-screen independent session failed to keep both presentations and select the incoming one.");

            recovery.Reconcile();
            recovery.TopologyChanged();
            group.Left += 32;
            recovery.Reconcile();
            Require(group.Bounds == fullBounds && pages[receiver].FindForm() == group && pages[incoming].FindForm() == group,
                "Floating tab group did not keep both sessions during a display change.");
            var opened = ShowSession(profiles[2]);
            Require(group.IsFullScreen && opened.IsInMainWindow && group.Tabs.TabCount == 2,
                "Opening a new connection unexpectedly reused the detached full-screen host.");
            manager.WindowState = FormWindowState.Maximized;
            manager.Activate();
            group.Activate();
            Application.DoEvents();
            Require(!group.IsDisposed && group.Tabs.TabCount == 2 && group.IsFullScreen && opened.IsInMainWindow,
                "Activating a floating group merged its tabs into the main window.");
            Require((bool)move.Invoke(manager, [opened, group.Tabs, null])! && group.Tabs.SelectedTab?.Tag == opened &&
                group.Tabs.TabCount == 3 && ReferenceEquals(pages[opened].Parent, group.Tabs),
                "Explicit move to a floating group failed.");
            Console.WriteLine("PASS Only explicit moves join independent, maximized and full-screen hosts");
        }
        finally
        {
            foreach (var session in active.Values.ToArray())
                session.DisconnectAndClose();
            manager.Close();
        }
    }
}
