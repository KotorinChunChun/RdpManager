namespace RdpManager;

internal sealed class SessionPanes : SplitContainer
{
    internal TabControl LeftTabs { get; }
    internal TabControl RightTabs { get; } = new() { Dock = DockStyle.Fill, AccessibleName = "右側の接続タブ" };
    internal TabControl ActiveTabs { get; private set; }
    internal bool ContainsHost(TabControl? host) => host == LeftTabs || host == RightTabs;
    internal int Count => LeftTabs.TabCount + RightTabs.TabCount;

    internal SessionPanes(TabControl leftTabs)
    {
        Dock = DockStyle.Fill;
        Panel2Collapsed = true;
        LeftTabs = leftTabs;
        ActiveTabs = leftTabs;
        Panel1.Controls.Add(leftTabs);
        Panel2.Controls.Add(RightTabs);
        leftTabs.Enter += (_, _) => ActiveTabs = leftTabs;
        RightTabs.Enter += (_, _) => ActiveTabs = RightTabs;
    }

    internal void RefreshPanes()
    {
        bool showBoth = LeftTabs.TabCount > 0 && RightTabs.TabCount > 0;
        bool wasSplit = !Panel1Collapsed && !Panel2Collapsed;
        if (RightTabs.TabCount > 0)
            Panel2Collapsed = false;
        Panel1Collapsed = LeftTabs.TabCount == 0 && RightTabs.TabCount > 0;
        if (RightTabs.TabCount == 0)
            Panel2Collapsed = true;
        if (showBoth && !wasSplit && Width > Panel1MinSize + Panel2MinSize + SplitterWidth)
            SplitterDistance = (Width - SplitterWidth) / 2;
        if (ActiveTabs.TabCount == 0)
            ActiveTabs = RightTabs.TabCount == 0 ? LeftTabs : RightTabs;
    }

    internal void SelectPane(TabControl host)
    {
        ActiveTabs = host;
        RefreshPanes();
    }

    internal void CachePreviews()
    {
        (LeftTabs.SelectedTab?.Tag as SessionWindow)?.CachePreview();
        (RightTabs.SelectedTab?.Tag as SessionWindow)?.CachePreview();
    }
}
