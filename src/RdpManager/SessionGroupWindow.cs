namespace RdpManager;

internal sealed class SessionGroupWindow : Form
{
    private readonly bool _isTest;
    private readonly Action<SessionGroupWindow>? _closeDetached;
    private readonly Panel _workspace = new() { Dock = DockStyle.Fill };
    private readonly Panel _fullScreenTools = new();
    private readonly FullScreenBar _fullScreenBar;
    private Rectangle _normalBounds;
    private Size _normalMinimum;
    private bool _fullScreen;
    private bool _wasMaximized;
    internal TabControl Tabs { get; } = new SessionTabs { Dock = DockStyle.Fill, AccessibleName = "結合した接続" };
    internal SessionPanes Panes { get; }
    internal bool IsFullScreen => _fullScreen;
    internal Rectangle WorkspaceBounds => _fullScreen ? _normalBounds :
        WindowState == FormWindowState.Normal ? Bounds : RestoreBounds;
    internal string GroupName
    {
        get
        {
            if (Panes.Count == 0)
                return "新規ウィンドウ";
            string names = string.Join(" / ", Tabs.TabPages.Cast<TabPage>()
                .Concat(Panes.RightTabs.TabPages.Cast<TabPage>()).Take(3).Select(page => page.Text));
            return Panes.Count <= 3 ? names : $"{names}（ほか {Panes.Count - 3} 件）";
        }
    }

    internal SessionGroupWindow(bool isTest, Action<SessionGroupWindow>? closeDetached = null)
    {
        _isTest = isTest;
        _closeDetached = closeDetached;
        Icon = Ui.AppIcon;
        Font = Ui.Body;
        BackColor = Ui.Canvas;
        AutoScaleMode = AutoScaleMode.Dpi;
        ClientSize = new Size(1040, 650);
        MinimumSize = new Size(790, 325);
        StartPosition = FormStartPosition.CenterScreen;
        Panes = new SessionPanes(Tabs);
        _workspace.Controls.Add(Panes);
        Controls.Add(_workspace);
        _fullScreenBar = new FullScreenBar(_workspace, _fullScreenTools, "結合した接続", LeaveFullScreen,
            dragToWindow: LeaveFullScreenAt);
        _fullScreenBar.ReservedHeightChanged += height => _workspace.Padding = new Padding(0, height, 0, 0);
        RefreshTitle();
    }

    internal void EnterFullScreen(Rectangle screen)
    {
        if (_fullScreen)
            return;
        _wasMaximized = WindowState == FormWindowState.Maximized;
        _normalBounds = WorkspaceBounds;
        _fullScreen = true;
        _normalMinimum = MinimumSize;
        MinimumSize = Size.Empty;
        WindowState = FormWindowState.Normal;
        FormBorderStyle = FormBorderStyle.None;
        Bounds = screen;
        _fullScreenBar.Enter();
        Panes.HideSingleTabHeader = true;
        Panes.RefreshPanes();
    }

    internal void RestoreFullScreen(Rectangle screen, Rectangle normal)
    {
        _normalBounds = normal;
        Bounds = screen;
    }

    internal void LeaveFullScreen()
    {
        if (!_fullScreen)
            return;
        _fullScreenBar.Exit();
        _fullScreen = false;
        FormBorderStyle = FormBorderStyle.Sizable;
        MinimumSize = _normalMinimum;
        Bounds = _normalBounds;
        if (_wasMaximized) WindowState = FormWindowState.Maximized;
        Panes.HideSingleTabHeader = false;
        Panes.RefreshPanes();
    }

    private void LeaveFullScreenAt(Point pointer)
    {
        LeaveFullScreen();
        Location = SessionWindow.WindowLocationAt(pointer, Size);
        Windows.DesktopWindows.ContinueWindowDrag(this, pointer);
    }

    internal void RefreshTitle()
    {
        string name = GroupName;
        Text = (_isTest ? "［検証用］" : "") + WindowTitle.Create(name);
        _fullScreenBar.SetConnectionName(name);
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (e.CloseReason is CloseReason.UserClosing or CloseReason.TaskManagerClosing)
        {
            e.Cancel = true;
            if (_closeDetached is not null)
                _closeDetached(this);
            else
            {
                LeaveFullScreen();
                Panes.CachePreviews();
                Hide();
            }
        }
        base.OnFormClosing(e);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _fullScreenBar.Dispose();
            _fullScreenTools.Dispose();
        }
        base.Dispose(disposing);
    }
}
