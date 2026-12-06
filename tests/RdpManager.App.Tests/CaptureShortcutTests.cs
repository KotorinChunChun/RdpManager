using System.Reflection;
using RdpManager;
using RdpManager.Core;
using RdpManager.RemoteDesktop;

internal static partial class Program
{
    private static void VerifyCaptureShortcutMenu(MainForm manager)
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        string[] labels =
        [
            "接続先のアクティブウィンドウをコピー（Alt+PrintScreen）",
            "接続先で範囲を切り取る（Win+Shift+S）"
        ];
        var cases = new MonitorSelection[]
        {
            new(MonitorMode.Single),
            new(MonitorMode.EmbeddedDual, Layout: new MonitorLayoutPreference(
                [new(0, 0, new(800, 600))], [Screen.PrimaryScreen!.DeviceName])),
            new(MonitorMode.EmbeddedDual)
        };
        TabControl mainTabs = Children(manager).OfType<SessionPanes>().First().LeftTabs;
        using var group = new SessionGroupWindow(isTest: true) { ClientSize = new Size(1450, 730) };
        group.Show();
        manager.Size = new Size(1500, 760);
        foreach (var selection in cases)
        {
            var profile = new Profile { Name = "撮影キーの試験", Host = "fixture.invalid", Monitors = selection };
            using var session = new SessionWindow(profile, profile.Options, false, _ => { }, (_, _) => false, () => { });
            typeof(SessionWindow).GetField("_initialStarted", flags)!.SetValue(session, true);
            typeof(SessionWindow).GetProperty(nameof(SessionWindow.HasConnection), flags)!.SetValue(session, true);
            typeof(SessionWindow).GetMethod("SetStatus", flags)!.Invoke(session, ["接続中", null, false]);
            var button = (ToolbarButton)typeof(SessionWindow).GetField("_keyButton", flags)!.GetValue(session)!;
            var menu = (ContextMenuStrip)typeof(SessionWindow).GetField("_keyMenu", flags)!.GetValue(session)!;

            using var mainPage = new TabPage(profile.Name);
            mainTabs.TabPages.Add(mainPage);
            mainTabs.SelectedTab = mainPage;
            session.MoveToTab(mainPage);
            Check("main tab", manager);
            session.MoveToTab(null);
            session.ShowDetached();
            session.Width = 1320;
            Check("detached window", session);

            using var groupPage = new TabPage(profile.Name);
            group.Tabs.TabPages.Add(groupPage);
            group.Tabs.SelectedTab = groupPage;
            session.MoveToTab(groupPage);
            Check("detached tab group", group);

            typeof(SessionWindow).GetMethod("ToggleFullScreen", flags)!.Invoke(session, null);
            Require(session.IsFullScreen && button.FindForm() == session && button.Enabled,
                "The first full-screen output did not contain the keyboard menu.");
            CheckItems();
            session.LeaveFullScreen();
            session.DisconnectAndClose();

            void Check(string presentation, Form expected)
            {
                Require(button.FindForm() == expected && button.Enabled,
                    $"The capture menu was not on the connected session toolbar in {presentation}.");
                CheckItems();
            }

            void CheckItems()
            {
                var matching = menu.Items.OfType<ToolStripMenuItem>().Where(item => labels.Contains(item.Text));
                Require(matching.Select(item => item.Text).SequenceEqual(labels) && matching.All(item => item.Enabled),
                    "The shared menu did not expose both capture commands.");
            }
        }
    }
}
