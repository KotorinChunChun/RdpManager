namespace RdpManager;

internal sealed class SessionPanes : SplitContainer
{
    internal TabControl LeftTabs { get; }
    internal TabControl RightTabs { get; } = new SessionTabs { Dock = DockStyle.Fill, AccessibleName = "右側の接続タブ" };
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    internal bool HideSingleTabHeader { get; set; }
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

    protected override void OnLayout(LayoutEventArgs e)
    {
        try
        {
            base.OnLayout(e);
        }
        catch (System.Runtime.InteropServices.ExternalException)
        {
            Invalidate();
        }
    }

    internal void RefreshPanes()
    {
        bool hideHeader = HideSingleTabHeader && Count == 1;
        if (LeftTabs is SessionTabs left) left.SetHeaderHidden(hideHeader);
        if (RightTabs is SessionTabs right) right.SetHeaderHidden(hideHeader);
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

internal sealed class SessionTabs : TabControl
{
    private const int AdjustTabRectangle = 0x1328;
    internal bool HeaderHidden { get; private set; }

    public override Rectangle DisplayRectangle => HeaderHidden ? ClientRectangle : base.DisplayRectangle;

    internal void SetHeaderHidden(bool hidden)
    {
        if (HeaderHidden == hidden)
            return;

        HeaderHidden = hidden;
        if (SelectedTab is { } page)
            page.Bounds = DisplayRectangle;
        PerformLayout();
        Invalidate();
    }

    protected override void WndProc(ref Message message)
    {
        // Let the selected page cover the whole native tab control when its header is hidden.
        if (HeaderHidden && message.Msg == AdjustTabRectangle)
        {
            message.Result = 0;
            return;
        }
        base.WndProc(ref message);
    }
}
