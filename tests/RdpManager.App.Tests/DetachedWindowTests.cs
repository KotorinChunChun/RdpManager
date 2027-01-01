using System.Reflection;
using RdpManager;
using RdpManager.Windows;

internal static partial class Program
{
    private static void VerifyDetachedWindows()
    {
        var left = new WindowMonitor("DISPLAY2", new(-1920, -180, 1920, 1080), new(-1920, -150, 1920, 1050), "monitor-A");
        var right = new WindowMonitor("DISPLAY1", new(0, 0, 1600, 900), new(0, 0, 1600, 860), "monitor-B");
        var back = left with { Name = "DISPLAY8", Bounds = new(-1280, 0, 1280, 720), WorkArea = new(-1280, 0, 1280, 680) };
        Require(left.Find([right with { Name = left.Name }], 2) is null &&
            left.Find([right with { Name = left.Name }, back], 2) == back, "Reused DISPLAY number replaced the missing device.");
        var remote = left with { DevicePath = null };
        var renamed = remote with { Name = "DISPLAY42" };
        Require(remote.Find([right with { Name = left.Name }], 2) is null &&
            remote.Find([right, renamed], 2) == renamed, "Renumbered virtual monitor was not resolved by geometry.");
        Require(left.MapWindow(new(-1850, -100, 900, 600), back) == new Rectangle(-1210, 50, 900, 600) &&
            left.MapWindow(new(-1810, -50, 1700, 950), back) == back.WorkArea, "Negative origin or taskbar offset was lost.");
        Console.WriteLine("PASS Monitor path, reused names, virtual display renumbering, negative origin and work area");

        var current = WindowMonitor.Read().First(m => m.Bounds.Contains(Point.Empty));
        var original = current with { DevicePath = "original" };
        var other = current with { DevicePath = "fallback" };
        WindowMonitor[] displays = [original, left];
        using var host = new Form();
        using var recovery = new DetachedWindowRecovery(host, () => displays);
        using var normal = new Form { StartPosition = FormStartPosition.Manual, ShowInTaskbar = false };
        using var moved = new Form { StartPosition = FormStartPosition.Manual, ShowInTaskbar = false };
        using var mini = new Form { StartPosition = FormStartPosition.Manual, ShowInTaskbar = false };
        using var group = new SessionGroupWindow(true) { StartPosition = FormStartPosition.Manual };
        using var full = new SessionGroupWindow(true) { StartPosition = FormStartPosition.Manual };
        group.Tabs.TabPages.Add("First");
        group.Tabs.TabPages.Add("Second");
        group.Tabs.SelectedIndex = 1;
        full.Tabs.TabPages.Add("Full");
        foreach (var form in new Form[] { normal, moved, mini, group, full })
        {
            recovery.Watch(form);
            form.Show();
            form.Bounds = new Rectangle(current.WorkArea.Left + 12, current.WorkArea.Top + 18, 840, 495);
        }
        var saved = normal.Bounds;
        var small = new Rectangle(saved.X + 108, saved.Y + 39, 480, 340);
        group.WindowState = FormWindowState.Maximized;
        full.EnterFullScreen(current.Bounds);
        Application.DoEvents();
        var originalGroup = group.WorkspaceBounds;
        var originalFull = full.WorkspaceBounds;
        recovery.Reconcile();
        mini.WindowState = FormWindowState.Minimized;
        displays = [other];
        // Some Windows moves precede WM_DISPLAYCHANGE and others arrive afterwards.
        normal.Bounds = small;
        // A driver can report the unplug after our regular move timer has fired.
        recovery.Reconcile();
        recovery.TopologyChanged();
        group.WindowState = FormWindowState.Normal;
        group.Location = small.Location;
        full.Bounds = small;
        moved.Bounds = small;
        recovery.Reconcile();
        Require(normal.Bounds == small && group.WindowState == FormWindowState.Normal &&
            mini.WindowState == FormWindowState.Minimized, "A missing monitor was replaced or activated.");
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        typeof(Form).GetMethod("OnResizeBegin", flags)!.Invoke(normal, [EventArgs.Empty]);
        normal.Left += 11;
        normal.Bounds = small;
        typeof(Form).GetMethod("OnResizeEnd", flags)!.Invoke(normal, [EventArgs.Empty]);
        typeof(Form).GetMethod("OnResizeBegin", flags)!.Invoke(moved, [EventArgs.Empty]);
        moved.Left += 10;
        recovery.Reconcile();
        typeof(Form).GetMethod("OnResizeEnd", flags)!.Invoke(moved, [EventArgs.Empty]);
        var manual = moved.Bounds;
        normal.Top += 12;
        recovery.Reconcile();
        displays = [original with { Name = "DISPLAY21" }, left];
        recovery.TopologyChanged();
        recovery.Reconcile();
        Application.DoEvents();
        Require(normal.Bounds == saved && moved.Bounds == manual && mini.WindowState == FormWindowState.Minimized,
            $"Restoration failed. Requested={saved}, actual={normal.Bounds}, manual={manual}/{moved.Bounds}, minimized={mini.WindowState}.");
        Require(group.WindowState == FormWindowState.Maximized && group.WorkspaceBounds == originalGroup &&
            group.Tabs.TabCount == 2 && group.Tabs.SelectedIndex == 1 && group.Panes.Width >= group.ClientSize.Width - 4 &&
            group.Panes.Height >= group.ClientSize.Height - 8, $"Group lost placement or selected tab: {group.WindowState} {group.WorkspaceBounds}/{originalGroup}.");
        Require(full.IsFullScreen && full.Bounds == current.Bounds && full.WorkspaceBounds == originalFull,
            "Full-screen host did not return to the display bounds.");
        Console.WriteLine($"PASS Detached bounds {saved} restored, manual override {manual}, minimized kept, group {group.WindowState}, panes {group.Panes.Size}, full screen {full.Bounds}");
        mini.WindowState = FormWindowState.Normal;
        mini.Bounds = small;
        recovery.Reconcile();
        Require(mini.Bounds == saved, "Deferred restoration was lost while minimized.");
        group.WindowState = FormWindowState.Normal;
        full.LeaveFullScreen();
        Require(group.Bounds == originalGroup && full.Bounds == originalFull, "Ordinary restore bounds changed.");
        recovery.TopologyChanged(true);
        normal.Bounds = small;
        recovery.Reconcile();
        Require(normal.Bounds == small, "A window moved while the session was locked.");
        recovery.TopologyChanged(false);
        recovery.Reconcile();
        Require(normal.Bounds == saved && group.WindowState == FormWindowState.Normal && group.Bounds == originalGroup, $"Unlock restored the wrong window state: {normal.Bounds} vs {saved}, group {group.WindowState} {group.Bounds} vs {originalGroup}.");
        normal.Hide();
        recovery.TopologyChanged();
        normal.Bounds = small;
        normal.Show();
        recovery.Reconcile();
        Require(normal.Bounds == small, "A new tear-off inherited a stale placement.");
        moved.Dispose();
        recovery.TopologyChanged();
        recovery.Reconcile();
        Console.WriteLine("PASS Unlock, delayed unminimize, fresh tear-off, disposal and restored window bounds");
    }
}
