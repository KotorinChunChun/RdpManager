using RdpManager.Windows;

namespace RdpManager;

internal sealed partial class MainForm
{
    private bool _keepTabPlacement;

    private bool CanAutomaticallyTab => !_keepTabPlacement && (_settingsWindow is null or { IsDisposed: true }) && !_closing && !_exitInProgress && !_batchInProgress;

    private void KeepTabPlacement(Action change) => KeepTabPlacement(() =>
    {
        change();
        return true;
    });

    private bool KeepTabPlacement(Func<bool> change)
    {
        bool previous = _keepTabPlacement;
        _keepTabPlacement = true;
        try { return change(); }
        finally { _keepTabPlacement = previous; }
    }

    private bool TryAutomaticallyTab(object item)
    {
        if (!CanAutomaticallyTab)
            return false;
        var origin = Control.FromHandle(NativeInput.GetForegroundWindow()) as Form;
        if (origin != this && origin is not (SessionWindow or SessionGroupWindow))
            origin = this;
        return FindMaximizedWindow(Screen.FromControl(origin), item as Form) is { } target &&
            MergeIntoMaximizedWindow(target, [item], item);
    }

    private void WatchAutomaticTabMerge(Form window)
    {
        bool waitingForRestore = false;
        window.Activated += (_, _) =>
        {
            // The taskbar activates a minimized window before restoring it.
            waitingForRestore = CanAutomaticallyTab && window.WindowState == FormWindowState.Minimized;
            if (!waitingForRestore)
                QueueAutomaticTabMerge(window);
        };
        window.Deactivate += (_, _) => waitingForRestore = false;
        window.Resize += (_, _) =>
        {
            if (!waitingForRestore || window.WindowState == FormWindowState.Minimized)
                return;
            waitingForRestore = false;
            QueueAutomaticTabMerge(window);
        };
    }

    private void QueueAutomaticTabMerge(Form source)
    {
        if (!CanAutomaticallyTab || !CanMergeFrom(source) || !IsHandleCreated)
            return;

        // Reparent only after Windows finishes making the source window active.
        BeginInvoke(() =>
        {
            if (!CanAutomaticallyTab || !CanMergeFrom(source) || !source.IsHandleCreated ||
                NativeInput.GetForegroundWindow() != source.Handle ||
                FindMaximizedWindow(Screen.FromControl(source), source) is not { } target)
                return;

            if (source is SessionWindow session)
                MergeIntoMaximizedWindow(target, [session], session);
            else if (source is SessionGroupWindow group && group.Panes.ActiveTabs.SelectedTab?.Tag is { } selected)
            {
                var items = group.Panes.LeftTabs.TabPages.Cast<TabPage>().Concat(group.Panes.RightTabs.TabPages.Cast<TabPage>())
                    .Select(page => page.Tag).OfType<object>().ToArray();
                MergeIntoMaximizedWindow(target, items, selected);
            }
        });
    }

    private bool CanMergeFrom(Form form) => !form.IsDisposed && form.Visible && form.Enabled &&
        form.WindowState != FormWindowState.Minimized &&
        (form is SessionWindow session && !session.PrefersTab && FindSessionPage(session) is null ||
            form is SessionGroupWindow { Panes.Count: > 0 });

    private Form? FindMaximizedWindow(Screen screen, Form? excluded) =>
        DesktopWindows.FirstWindowInZOrder(form => form != excluded && IsMaximizedWindow(form, screen));

    private bool IsMaximizedWindow(Form window, Screen screen)
    {
        if (!window.Visible || !window.Enabled || window.IsDisposed || window.WindowState == FormWindowState.Minimized)
            return false;
        bool maximized = window switch
        {
            MainForm manager when manager == this => WindowState == FormWindowState.Maximized,
            SessionGroupWindow group when _floatingGroups.Contains(group) && group.Panes.Count > 0 =>
                group.IsFullScreen || group.WindowState == FormWindowState.Maximized,
            SessionWindow session when _active.GetValueOrDefault(session.ProfileId) == session && CanMergeFrom(session) =>
                session.IsFullScreen || session.WindowState == FormWindowState.Maximized,
            _ => false
        };
        return maximized && Screen.FromControl(window).Equals(screen);
    }

    private bool MergeIntoMaximizedWindow(Form target, object[] items, object selected) => KeepTabPlacement(() =>
    {
        TabControl host;
        int first = 0;
        if (target is SessionWindow session)
        {
            bool fullScreen = session.IsFullScreen;
            Rectangle screen = Screen.FromControl(session).Bounds;
            var group = CreateFloatingGroup(session.WorkspaceBounds);
            if (fullScreen)
                group.EnterFullScreen(screen);
            else
                group.WindowState = FormWindowState.Maximized;
            host = group.Tabs;
            group.Show();
            group.Activate();
            if (!MoveSessionToHost(items[0], host))
            {
                CloseEmptyHost(host);
                return false;
            }
            MoveSessionToHost(session, host, FindSessionPage(items[0]));
            first = 1;
        }
        else
        {
            // Transfer foreground ownership while the incoming window is still visible.
            target.Activate();
            host = target is SessionGroupWindow group ? group.Panes.ActiveTabs : _mainPanes.ActiveTabs;
        }

        for (int i = first; i < items.Length; i++)
            MoveSessionToHost(items[i], host);
        if (FindSessionPage(selected) is not { } page || page.Parent != host)
            return false;
        if (host.SelectedTab != page)
            ShowHostedPage(host, page);
        return true;
    });
}
