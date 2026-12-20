using System.Reflection;
using RdpManager;
using RdpManager.Core;
using RdpManager.Windows;

internal static partial class Program
{
    private static void CheckScreenModes()
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var type = typeof(SessionWindow);
        SessionWindow Create(int x, bool maximize = false)
        {
            var profile = new Profile { Name = "画面検証", Host = "fixture.invalid" };
            var window = new SessionWindow(profile, profile.Options, false, _ => { }, (_, _) => false, () => { },
                preferences: () => new GlobalPreferences(ClipboardMode.Off, maximize));
            type.GetField("_initialStarted", flags)!.SetValue(window, true);
            type.GetProperty("HasConnection", flags)!.SetValue(window, true);
            window.StartPosition = FormStartPosition.Manual;
            window.Bounds = new Rectangle(x, 30, 820, 400);
            window.Show();
            return window;
        }
        object? Invoke(SessionWindow w, string method, params object[] args) =>
            type.GetMethod(method, flags)!.Invoke(w, args);
        Control View(SessionWindow w) => (Control)type.GetField("_presentation", flags)!.GetValue(w)!;
        var one = new DesktopMonitor("a", new(-1280, 0, 1280, 720), false, 1);
        var two = new DesktopMonitor("b", new(0, 0, 1920, 1080), true, 2);
        DesktopMonitor[] assigned = [one, two, one, two];
        var current = SessionWindow.ArrangeOutputs(assigned, [1, 2, 3], one);
        Require(current.Single().Bounds == one.Bounds && current.Single().Sources.SequenceEqual([1, 2, 3]),
            "Selected screens scattered");
        var routed = SessionWindow.ArrangeOutputs(assigned, [1, 2, 3], null);
        Require(routed.Length == 2 && routed[0].Sources.SequenceEqual([1, 3]) && routed[1].Sources.SequenceEqual([2]),
            "Saved assignment lost");
        using var a = Create(0);
        var arrow = (Control)type.GetField("_screenModesButton", flags)!.GetValue(a)!;
        Require(!arrow.Visible, "Unnecessary single screen arrow");
        using var b = Create(250);
        Invoke(a, "RefreshScreenModes");
        Require(arrow.Visible, "Missing neighbor operation");
        var saved = (a.Bounds, b.Bounds);
        Invoke(a, "ToggleFullScreen");
        Require(a.IsFullScreen && View(b).Parent == b, "Single click changed neighbor");
        a.LeaveFullScreen();
        Invoke(a, "ShowScreenModes", arrow);
        var menu = (ContextMenuStrip)type.GetField("_screenModes", flags)!.GetValue(a)!;
        var together = menu.Items.Cast<ToolStripItem>().Single(i => i.Text == "2つのウィンドウを一緒に全画面");
        menu.Close();
        together.PerformClick();
        Require(View(a).FindForm() is SessionWindow.JointDisplay && View(a).FindForm() == View(b).FindForm(),
            "Pair not on same display");
        b.LeaveFullScreen();
        Require(View(a).Parent == a && View(b).Parent == b && saved == (a.Bounds, b.Bounds),
            $"Pair did not restore {saved} to {(a.Bounds,b.Bounds)}");
        using var parent = new Form { ClientSize = new Size(920, 500) };
        var panes = new SessionPanes(new TabControl { Dock = DockStyle.Fill });
        parent.Controls.Add(panes);
        var left = new TabPage { Tag = a };
        var right = new TabPage { Tag = b };
        panes.LeftTabs.TabPages.Add(left);
        panes.RightTabs.TabPages.Add(right);
        panes.RefreshPanes();
        parent.Show();
        panes.SplitterDistance = 350;
        a.MoveToTab(left);
        b.MoveToTab(right);
        Invoke(a, "ToggleFullScreen");
        var expanded = (SplitContainer)View(a).Parent!.Parent!;
        Require(Math.Abs((double)expanded.Panel1.Width / (expanded.Width - expanded.SplitterWidth) -
            350d / (panes.Width - panes.SplitterWidth)) < 0.01, "Split ratio changed");
        a.LeaveFullScreen();
        Require(View(a).Parent == left && View(b).Parent == right && a.HasConnection && b.HasConnection,
            "Split not restored");
        a.MoveToTab(null);
        b.MoveToTab(null);
        using var c = Create(0, true);
        c.WindowState = FormWindowState.Maximized;
        Application.DoEvents();
        Require(c.IsFullScreen, "Opt-in maximize");
        c.LeaveFullScreen();
        Require(c.WindowState == FormWindowState.Normal, "Unexpected maximize loop");
    }
}
