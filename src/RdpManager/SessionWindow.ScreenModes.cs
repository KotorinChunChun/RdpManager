using RdpManager.Windows;

namespace RdpManager;

internal sealed partial class SessionWindow
{
    private bool _assignedOutputs;
    private readonly ContextMenuStrip _screenModes = new();
    private readonly ToolbarButton _screenModesButton;
    private JointDisplay? _joint;
    internal event Action<Form>? JointDisplayOpened;
    private bool _maximizePending;
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    internal bool RestoringPlacement { get; set; }

    private void CheckMaximize(object? sender, EventArgs args)
    {
        if (RestoringPlacement || _maximizePending || !Visible || _fullScreen || _joint != null || _tabHost != null ||
            WindowState != FormWindowState.Maximized || !_preferences().FullScreenOnMaximize) return;
        _maximizePending = true;
        BeginInvoke(() =>
        {
            _maximizePending = false;
            if (_closing || !Visible || _tabHost != null || _fullScreen || _joint != null ||
                WindowState != FormWindowState.Maximized) return;
            WindowState = FormWindowState.Normal;
            ToggleFullScreen();
        });
    }

    private SessionWindow? Neighbor()
    {
        if (_tabHost != null || _fullScreen || _joint != null || !Visible || !HasConnection) return null;
        var here = Screen.FromControl(this);
        var others = Application.OpenForms.OfType<SessionWindow>().Where(other =>
            other != this && other.Visible && other.HasConnection && other._joint == null &&
            !other._fullScreen && other._tabHost == null && other.WindowState != FormWindowState.Minimized &&
            Screen.FromControl(other).DeviceName == here.DeviceName).Take(2).ToArray();
        return others.Length == 1 ? others[0] : null;
    }

    private bool CanUseAssignment()
    {
        var monitors = DesktopMonitorMap.Read();
        if (monitors.Length < 2) return false;
        var anchor = _fullScreenAnchor ?? Screen.FromControl(_presentation).DeviceName;
        return ResolveFullScreenDestinations(monitors).Where((_, i) =>
            _selectedRemoteScreens == null || _selectedRemoteScreens.Contains(i)).Any(m => m.DeviceName != anchor);
    }

    private static void RefreshNeighbors()
    {
        foreach (var window in Application.OpenForms.OfType<SessionWindow>().ToArray())
            if (window.Visible && !window.IsDisposed && window._tabHost == null)
                window.RefreshScreenModes();
    }

    private void RefreshScreenModes()
    {
        _toolbar.SetAvailable(_joint == null && (RemoteMonitorCount > 1 || Neighbor() != null ||
            (_profile.Monitors.Layout != null || _fullScreenDestinations != null) && CanUseAssignment()), _screenModesButton);
    }

    private void ShowScreenModes(Control anchor)
    {
        while (_screenModes.Items.Count > 0) _screenModes.Items[0].Dispose();
        void Mode(string label, bool assigned) =>
            _screenModes.Items.Add(new ToolStripMenuItem(label, null, (_, _) => ChooseScreenMode(assigned))
                { Checked = _fullScreen && _assignedOutputs == assigned });
        Mode("現在の配置で全画面", false);
        if (CanUseAssignment()) Mode("指定モニターで全画面", true);
        if (RemoteMonitorCount > 1 && _fullScreenDestinationButton.Enabled)
            _screenModes.Items.Add("画面構成・表示先", null, (_, _) => EditFullScreenDestination(anchor));
        if (Neighbor() is { } other)
            _screenModes.Items.Add("2つのウィンドウを一緒に全画面", null, (_, _) =>
            {
                if (Neighbor() == other) ShowTogether(other);
            });
        _screenModes.Show(anchor, new Point(0, anchor.Height));
    }

    private void ChooseScreenMode(bool assigned)
    {
        _assignedOutputs = assigned;
        _singleOutputMonitor = null;
        if (!_fullScreen) ToggleFullScreen();
        else
        {
            UpdateFullScreenOutputs();
            LayoutDesktop();
            LocateDetailRow();
        }
    }

    private bool ExpandSplit()
    {
        if (_tabHost?.Parent?.Parent?.Parent is not SessionPanes panes ||
            panes.Panel1Collapsed || panes.Panel2Collapsed ||
            panes.LeftTabs.SelectedTab?.Tag is not SessionWindow left ||
            panes.RightTabs.SelectedTab?.Tag is not SessionWindow right ||
            left._joint != null || right._joint != null || left._fullScreen || right._fullScreen) return false;
        ShowJoint(left, right, Orientation.Vertical, panes.Panel1.Width, panes.Panel2.Width);
        return true;
    }

    private void ShowTogether(SessionWindow other)
    {
        int dx = Left + Right - other.Left - other.Right;
        int dy = Top + Bottom - other.Top - other.Bottom;
        bool horizontal = Math.Abs(dx) >= Math.Abs(dy);
        var (first, second) = (horizontal ? dx : dy) <= 0 ? (this, other) : (other, this);
        ShowJoint(first, second, horizontal ? Orientation.Vertical : Orientation.Horizontal,
            horizontal ? first.Width : first.Height, horizontal ? second.Width : second.Height);
    }

    // Borrow only the two live presentations. Their tab owners, connection requests
    // and saved monitor mappings never move to this temporary window.
    private void ShowJoint(SessionWindow first, SessionWindow second, Orientation orientation, int a, int b)
    {
        var bounds = Screen.FromControl(_presentation).Bounds;
        var host = new JointDisplay { Text = WindowTitle.Create("2つの接続を全画面表示"), StartPosition = FormStartPosition.Manual,
            FormBorderStyle = FormBorderStyle.None, Bounds = bounds };
        var split = new SplitContainer { Orientation = orientation, Dock = DockStyle.Fill };
        host.Controls.Add(split);
        void Attach(SessionWindow session, Control panel)
        {
            session._joint = host;
            panel.Controls.Add(session._presentation);
            session.UpdateWindowTools();
        }
        void Restore(SessionWindow session)
        {
            session._joint = null;
            if (session.IsDisposed || session._presentation.IsDisposed) return;
            (session._tabHost ?? session).Controls.Add(session._presentation);
            session.UpdateWindowTools();
            session.LayoutDesktop();
        }
        host.FormClosing += (_, _) =>
        {
            Restore(first);
            Restore(second);
        };
        try
        {
            Attach(first, split.Panel1);
            Attach(second, split.Panel2);
            host.Show();
            host.Bounds = bounds;
            JointDisplayOpened?.Invoke(host);
            int extent = (orientation == Orientation.Vertical ? split.Width : split.Height) - split.SplitterWidth;
            split.SplitterDistance = Math.Clamp((int)Math.Round((double)extent * a / Math.Max(1, a + b)),
                split.Panel1MinSize, extent - split.Panel2MinSize);
            FocusLocally();
        }
        catch
        {
            Restore(first);
            Restore(second);
            host.Dispose();
            throw;
        }
    }

    internal sealed class JointDisplay : Form { }
}
