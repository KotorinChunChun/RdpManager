using System.Reflection;
using RdpManager;
using RdpManager.Core;
using RdpManager.Windows;

internal static partial class Program
{
    private static void VerifyFullScreenRecovery()
    {
        const BindingFlags hidden = BindingFlags.Instance | BindingFlags.NonPublic;
        var type = typeof(SessionWindow);
        var primary = WindowMonitor.Read().Single(m => m.Bounds.Contains(Point.Empty)) with { DevicePath = "panel-a" };
        var other = new WindowMonitor("panel-b", new(0, 0, 1080, 768), new(0, 0, 1080, 728), "panel-b");
        var moved = primary with { Name = "renumbered", Bounds = new(-1180, -80, 1180, 760), WorkArea = new(-1180, -80, 1180, 720) };
        WindowMonitor[] displays = [primary];
        using var host = new Form { StartPosition = FormStartPosition.Manual, Bounds = new(40, 30, 860, 460) };
        host.Show();
        using var recovery = new DetachedWindowRecovery(host, () => displays);
        void Change(params WindowMonitor[] next)
        {
            displays = next;
            recovery.TopologyChanged();
            recovery.Reconcile();
        }
        SessionWindow Create(int x)
        {
            var profile = new Profile { Name = "画面変更", Host = "fixture.invalid" };
            var window = new SessionWindow(profile, profile.Options, false, _ => { }, (_, _) => false, () => { },
                preferences: () => new GlobalPreferences(ClipboardMode.Off, false))
                { StartPosition = FormStartPosition.Manual, Bounds = new(x, 25, 825, 430) };
            type.GetField("_initialStarted", hidden)!.SetValue(window, true);
            type.GetProperty("HasConnection", hidden)!.SetValue(window, true);
            recovery.Watch(window);
            window.Show();
            return window;
        }
        void Enter(SessionWindow window) => type.GetMethod("ToggleFullScreen", hidden)!.Invoke(window, null);
        Control Presentation(SessionWindow window) => (Control)type.GetField("_presentation", hidden)!.GetValue(window)!;
        void Check(SessionWindow window, WindowMonitor screen, string label)
        {
            var view = Presentation(window);
            var bar = type.GetField("_fullScreenBar", hidden)!.GetValue(window)!;
            var area = (Rectangle)bar.GetType().GetProperty("Viewport", hidden)!.GetValue(bar)!;
            var content = window.DesktopDropArea;
            Require(window.IsFullScreen && window.HasConnection && window.Bounds == screen.Bounds &&
                view.RectangleToScreen(view.ClientRectangle) == screen.Bounds &&
                view.RectangleToScreen(area) == screen.Bounds && content.Width == screen.Bounds.Width &&
                content.Height >= screen.Bounds.Height - 100,
                $"{label}: display {screen.Bounds}, form {window.Bounds}, view {view.Bounds}, toolbar {area}, surface {content.Size}.");
            Console.WriteLine($"PASS {label} {window.Bounds}, surface {content.Size}");
        }

        using var a = Create(25);
        using var b = Create(200);
        var original = a.Bounds;
        using var tab = new Panel { Dock = DockStyle.Fill };
        host.Controls.Add(tab);
        a.PrefersTab = true;
        a.MoveToTab(tab);
        Enter(a);
        recovery.Reconcile();
        Check(a, primary, "tab entered");
        var resized = primary with { Bounds = new(0, 0, 1120, 700), WorkArea = new(0, 0, 1120, 660) };
        Change(resized);
        Check(a, resized, "tab after resolution change");
        Change(other, moved);
        Check(a, moved, "tab after position and name change");
        Change(other);
        Check(a, other, "tab while target unplugged");
        Change(primary);
        Check(a, primary, "tab after target recovered");
        a.LeaveFullScreen();
        Require(!a.Visible && Presentation(a).Parent == tab && a.HasConnection, "Tab owner not restored.");
        a.PrefersTab = false;
        a.MoveToTab(null);
        a.Show();
        a.Bounds = original;
        recovery.Reconcile();
        Enter(a);
        recovery.Reconcile();
        Change(other, moved);
        Check(a, moved, "detached on negative coordinates");
        Change(primary);
        a.LeaveFullScreen();
        Require(a.Bounds == original, $"Detached exit lost original window {a.Bounds} vs {original}.");

        using var group = new SessionGroupWindow(true) { StartPosition = FormStartPosition.Manual, Bounds = original };
        group.Tabs.TabPages.Add("One");
        group.Tabs.TabPages.Add("Two");
        group.Tabs.SelectedIndex = 1;
        recovery.Watch(group);
        group.Show();
        group.EnterFullScreen(primary.Bounds);
        recovery.Reconcile();
        Change(other, moved);
        Require(group.IsFullScreen && group.Bounds == moved.Bounds && group.Panes.Size == moved.Bounds.Size &&
            group.Tabs.SelectedIndex == 1, $"Group full screen misaligned {group.Bounds}, panes {group.Panes.Size}.");
        Change(primary);
        group.LeaveFullScreen();
        Require(group.Bounds == original, "Group exit lost original window.");
        Console.WriteLine("PASS Group full screen, selection and original placement");

        var before = (a.Bounds, b.Bounds);
        type.GetMethod("ShowTogether", hidden)!.Invoke(a, [b]);
        var joint = (SessionWindow.JointDisplay)Presentation(a).FindForm()!;
        var split = (SplitContainer)joint.Controls[0];
        double Ratio() => split.Panel1.Width / (double)(split.Width - split.SplitterWidth);
        var initial = Ratio();
        recovery.Reconcile();
        Change(other, moved);
        Require(joint.Bounds == moved.Bounds && split.Bounds == joint.ClientRectangle && Math.Abs(Ratio() - initial) < .01 &&
            Presentation(b).FindForm() == joint && Presentation(a).FindForm() == joint,
            $"Joint display misaligned {joint.Bounds}, split {split.Bounds}, ratio {Ratio()} vs {initial}.");
        Change(primary);
        a.LeaveFullScreen();
        Require((a.Bounds, b.Bounds) == before && a.HasConnection && b.HasConnection &&
            Presentation(a).Parent == a && Presentation(b).Parent == b, "Joint exit lost a window or connection.");
        Console.WriteLine("PASS Joint full screen reflow, split ratio and both original windows");

        // An RDP desktop can replace all DISPLAY numbers and resize all outputs at once.
        // Only the relative layout is then available to identify the second monitor.
        var local = primary with { DevicePath = null };
        var oldLeft = new WindowMonitor("old-left", new(-1050, 24, 1050, 735), new(-1050, 24, 1050, 695), null);
        var remote = new WindowMonitor("new-left", new(-945, 30, 945, 704), new(-945, 30, 945, 664), null);
        Change(local, oldLeft);
        group.EnterFullScreen(oldLeft.Bounds);
        recovery.Reconcile();
        group.Bounds = local.Bounds; // Windows has parked it on the primary display before notifying the app.
        Change(remote, new WindowMonitor("new-primary", new(0, 0, 1100, 760), new(0, 0, 1100, 720), null));
        Require(group.Bounds == remote.Bounds,
            $"Renumbering and resizing both virtual displays lost the left one: {group.Bounds} vs {remote.Bounds}.");
        Console.WriteLine($"PASS Renumbered and resized virtual outputs {group.Bounds}");
    }
}
