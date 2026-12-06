using RdpManager;
using RdpManager.Core;

internal static partial class Program
{
    private static void VerifyDisplayPolicy0152()
    {
        Rectangle remoteArea = new(-1920, 0, 1920, 1040);
        Require(DialogPlacement.Center(new Rectangle(-310, 810, 480, 420), remoteArea, new Size(600, 440)) ==
            new Rectangle(-600, 600, 600, 440), "Dialog was not clamped to its owner's monitor.");
        Require(DialogPlacement.Center(new Rectangle(100, 200, 700, 500), new Rectangle(0, 0, 1200, 800),
            new Size(300, 100)) == new Rectangle(300, 400, 300, 100), "Dialog was not centered on its owning window.");

        var original = SessionOptions.Default;
        var resized = original with { Width = 1440, Height = 900 };
        Require(!new GlobalPreferences().ConfirmResolutionReconnect && new GlobalPreferences().ConfirmReconnect &&
            SessionWindow.IsResolutionOnlyChange(original, resized) &&
            !SessionWindow.IsResolutionOnlyChange(original, resized with { Speaker = AudioChoice.Disabled }),
            "Resolution-only reconnects were conflated with general settings.");

        using var hint = new ToolTip();
        using var record = new ToolbarButton("録画", ToolbarIcon.Record, hint);
        record.SetToggle(true);
        record.SetCommand("録画を停止 00:01", ToolbarIcon.None, hint);
        Require(record.ForeColor == Color.White, "Updating the recording clock lost its contrast.");

        using var group = new SessionGroupWindow(isTest: true);
        _ = group.Handle;
        var tabs = (SessionTabs)group.Tabs;
        using var left = new TabPage("第一の接続");
        using var right = new TabPage("第二の接続");
        tabs.TabPages.Add(left);
        group.Panes.RightTabs.TabPages.Add(right);
        group.EnterFullScreen(new Rectangle(0, 0, 1100, 700));
        Require(!tabs.HeaderHidden && tabs.DisplayRectangle.Top > 0, "Split tabs hid the header while two connections remained.");
        group.Panes.RightTabs.TabPages.Remove(right);
        group.Panes.RefreshPanes();
        Require(tabs.HeaderHidden && tabs.DisplayRectangle == tabs.ClientRectangle && left.Bounds.Top == 0 &&
            left.Height > 500, "The remaining full-screen tab did not fill the window.");
        group.Panes.RightTabs.TabPages.Add(right);
        group.Panes.RefreshPanes();
        Require(!tabs.HeaderHidden && tabs.DisplayRectangle.Top > 0, "Recombining tabs did not restore the header.");
        group.Panes.RightTabs.TabPages.Remove(right);
        group.Panes.RefreshPanes();
        group.LeaveFullScreen();
        Require(!tabs.HeaderHidden && tabs.DisplayRectangle.Top > 0, "Leaving full screen did not restore the header.");
    }
}
