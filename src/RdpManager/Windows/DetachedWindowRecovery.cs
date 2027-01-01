using Microsoft.Win32;

namespace RdpManager.Windows;

// Track visible detached and full-screen hosts. A tab by itself has no window placement.
internal sealed class DetachedWindowRecovery(Control owner, Func<WindowMonitor[]>? readMonitors = null) : IDisposable
{
    private sealed record Placement(WindowMonitor Display, WindowMonitor[] Monitors, WindowMonitor NormalDisplay,
        Rectangle Normal, bool Maximized, bool FullScreen);
    private sealed class Entry
    {
        internal Placement? Saved;
        internal bool Pending;
        internal Rectangle? DragStart;
    }

    private readonly Dictionary<Form, Entry> _windows = [];
    private readonly System.Windows.Forms.Timer _settle = new() { Interval = 500 };
    private readonly Func<WindowMonitor[]> _read = readMonitors ?? WindowMonitor.Read;
    private bool _paused, _disposed;
    private int _monitorReadRetries;
    internal bool Applying { get; private set; }

    internal void Watch(Form form)
    {
        if (!_windows.TryAdd(form, new Entry())) return;
        if (_windows.Count == 1)
        {
            _settle.Tick += Settle;
            SystemEvents.DisplaySettingsChanging += DisplayChanged;
            SystemEvents.DisplaySettingsChanged += DisplayChanged;
            SystemEvents.SessionSwitch += SessionChanged;
            SystemEvents.PowerModeChanged += PowerChanged;
        }
        if (form is SessionWindow session) session.JointDisplayOpened += Watch;
        form.VisibleChanged += VisibilityChanged;
        form.Move += Changed;
        form.Resize += Changed;
        form.ResizeBegin += MoveStarted;
        form.ResizeEnd += MoveFinished;
        form.Disposed += Forget;
        if (form.Visible) VisibilityChanged(form, EventArgs.Empty);
    }

    private void Forget(object? sender, EventArgs e)
    {
        if (sender is not Form form || !_windows.Remove(form)) return;
        if (form is SessionWindow session) session.JointDisplayOpened -= Watch;
        form.VisibleChanged -= VisibilityChanged;
        form.Move -= Changed;
        form.Resize -= Changed;
        form.ResizeBegin -= MoveStarted;
        form.ResizeEnd -= MoveFinished;
        form.Disposed -= Forget;
        if (_windows.Count != 0) return;
        _settle.Stop();
        _paused = false;
        _settle.Tick -= Settle;
        SystemEvents.DisplaySettingsChanging -= DisplayChanged;
        SystemEvents.DisplaySettingsChanged -= DisplayChanged;
        SystemEvents.SessionSwitch -= SessionChanged;
        SystemEvents.PowerModeChanged -= PowerChanged;
    }

    private static bool VisibleHost(Form form) => form.Visible && !form.IsDisposed &&
        form is not SessionWindow { PrefersTab: true, IsFullScreen: false };

    private static bool FullScreen(Form form) => form is SessionWindow { IsFullScreen: true }
        or SessionGroupWindow { IsFullScreen: true } or SessionWindow.JointDisplay;

    private static Rectangle NormalBounds(Form form) => form switch
    {
        SessionWindow session => session.WorkspaceBounds,
        SessionGroupWindow group => group.WorkspaceBounds,
        _ => form.WindowState == FormWindowState.Normal ? form.Bounds : form.RestoreBounds
    };

    private static void Remember(Form form, Entry entry, WindowMonitor[] monitors)
    {
        if (!VisibleHost(form) || form.WindowState == FormWindowState.Minimized ||
            WindowMonitor.Containing(monitors, form.Bounds) is not { } display) return;
        Rectangle normal = NormalBounds(form);
        if (normal.Width < 1 || normal.Height < 1) return;
        bool fullScreen = FullScreen(form);
        // The return window can be on a different display from the full-screen outputs.
        // Keep its original size while the desktop is temporarily smaller.
        var normalDisplay = WindowMonitor.Containing(monitors, normal) ?? display;
        if (fullScreen && entry.Saved is { FullScreen: true } saved)
        {
            normal = saved.Normal;
            normal.Offset(normalDisplay.WorkArea.Left - saved.NormalDisplay.WorkArea.Left,
                normalDisplay.WorkArea.Top - saved.NormalDisplay.WorkArea.Top);
        }
        entry.Saved = new(display, monitors, normalDisplay, normal,
            form.WindowState == FormWindowState.Maximized, fullScreen);
        entry.Pending = false;
    }

    private void VisibilityChanged(object? sender, EventArgs e)
    {
        var form = (Form)sender!;
        var entry = _windows[form];
        // A return to a tab ends this placement. A later tear-off is a new choice.
        if (!VisibleHost(form))
        {
            entry.Saved = null;
            entry.Pending = false;
            entry.DragStart = null;
        }
        else if (!_paused)
        {
            Remember(form, entry, _read());
            Schedule();
        }
    }

    private void Changed(object? sender, EventArgs e)
    {
        if (Applying || _paused || sender is not Form form || !VisibleHost(form)) return;
        var entry = _windows[form];
        // A late DPI adjustment may move the borderless host after the display event.
        if (entry.Saved is { FullScreen: true } && FullScreen(form)) entry.Pending = true;
        // Do not lose an explicit maximize/restore followed immediately by lock.
        // Only commit it now if the display itself has not changed.
        if (!entry.Pending && entry.DragStart is null && entry.Saved is { } saved &&
            form.WindowState != FormWindowState.Minimized &&
            (saved.Maximized != (form.WindowState == FormWindowState.Maximized) || saved.FullScreen != FullScreen(form)))
        {
            var displays = _read();
            if (displays.Length == saved.Monitors.Length && WindowMonitor.Containing(displays, form.Bounds) == saved.Display)
                Remember(form, entry, displays);
        }
        Schedule();
    }

    private void MoveStarted(object? sender, EventArgs e)
    {
        var form = (Form)sender!;
        _windows[form].DragStart = form.Bounds;
    }

    private void MoveFinished(object? sender, EventArgs e)
    {
        var form = (Form)sender!;
        var entry = _windows[form];
        var start = entry.DragStart;
        entry.DragStart = null;
        // A completed drag wins. A cancelled drag must keep the pending return.
        if (!_paused && !Applying && start != form.Bounds) Remember(form, entry, _read());
        Schedule();
    }

    private void DisplayChanged(object? sender, EventArgs args) => Notify(null);
    private void PowerChanged(object sender, PowerModeChangedEventArgs args)
    {
        if (args.Mode == PowerModes.Resume) Notify(null);
    }

    private void SessionChanged(object sender, SessionSwitchEventArgs args)
    {
        switch (args.Reason)
        {
            case SessionSwitchReason.SessionLock:
            case SessionSwitchReason.ConsoleDisconnect:
            case SessionSwitchReason.RemoteDisconnect:
                Notify(true);
                break;
            case SessionSwitchReason.SessionUnlock:
            case SessionSwitchReason.ConsoleConnect:
            case SessionSwitchReason.RemoteConnect:
                Notify(false);
                break;
        }
    }

    private void Notify(bool? paused)
    {
        if (_disposed || !owner.IsHandleCreated) return;
        if (!owner.InvokeRequired) { TopologyChanged(paused); return; }
        try { owner.BeginInvoke(() => TopologyChanged(paused)); }
        catch (InvalidOperationException) when (_disposed || !owner.IsHandleCreated) { }
    }

    internal void TopologyChanged(bool? paused = null)
    {
        if (_disposed) return;
        _paused = paused ?? _paused;
        _monitorReadRetries = 4;
        foreach (var entry in _windows.Values)
            entry.Pending = entry.Saved is not null;
        Schedule();
    }

    private void Schedule()
    {
        _settle.Stop();
        if (!_paused) _settle.Start();
    }

    private void Settle(object? sender, EventArgs args) => Reconcile();

    internal void Reconcile()
    {
        _settle.Stop();
        if (_paused || _disposed || Applying) return;
        var monitors = _read();
        if (monitors.Length == 0)
        {
            // A hot plug can temporarily report zero screens with no later notification.
            if (_monitorReadRetries > 0)
            {
                _monitorReadRetries--;
                Schedule();
            }
            return;
        }
        _monitorReadRetries = 0;
        Applying = true;
        try
        {
            foreach (var (form, entry) in _windows.ToArray())
            {
                if (entry.DragStart is not null || !VisibleHost(form) || form.WindowState == FormWindowState.Minimized) continue;
                // A display driver can move the windows before broadcasting the change.
                // Never turn that temporary destination into the new preferred display.
                if (entry.Saved is { } previous && (previous.Monitors.Length != monitors.Length ||
                    !monitors.Contains(previous.Display) || previous.FullScreen && !previous.Monitors.SequenceEqual(monitors)))
                    entry.Pending = true;
                if (entry.Pending && entry.Saved is { } saved && saved.FullScreen == FullScreen(form))
                {
                    if (saved.FullScreen)
                    {
                        if (!ReflowFullScreen(form, saved, monitors)) continue;
                    }
                    else
                    {
                        if (saved.Display.Find(monitors, saved.Monitors.Length) is not { } display) continue;
                        Restore(form, saved.Display.MapWindow(saved.Normal, display), saved.Maximized, display);
                    }
                }
                Remember(form, entry, monitors);
            }
        }
        finally { Applying = false; }
    }

    private static bool ReflowFullScreen(Form form, Placement saved, WindowMonitor[] monitors)
    {
        // Cover a remaining monitor now. Keep the old identities while an output is missing.
        var change = new FullScreenDisplayChange(saved.Monitors, monitors);
        var display = change.Follow(saved.Display.Name);
        var home = change.Follow(saved.NormalDisplay.Name);
        var target = display ?? WindowMonitor.Containing(monitors, form.Bounds)
            ?? monitors.FirstOrDefault(m => m.Bounds.Contains(Point.Empty)) ?? monitors[0];
        var normal = saved.NormalDisplay.MapWindow(saved.Normal, home ?? target);
        bool resolved = display != null && home != null;
        if (form is SessionWindow session)
            return session.RestoreFullScreen(change, normal, resolved);
        if (form is SessionGroupWindow group) group.RestoreFullScreen(target.Bounds, normal);
        else form.Bounds = target.Bounds;
        return resolved;
    }

    private static void Restore(Form form, Rectangle normal, bool maximize, WindowMonitor display)
    {
        if (NormalBounds(form) == normal && (form.WindowState == FormWindowState.Maximized) == maximize &&
            display.Bounds.Contains(form.Left + form.Width / 2, form.Top + form.Height / 2)) return;
        var session = form as SessionWindow;
        if (session != null) session.RestoringPlacement = true;
        try
        {
            if (form.WindowState != FormWindowState.Normal) form.WindowState = FormWindowState.Normal;
            form.Bounds = normal;
            if (maximize) form.WindowState = FormWindowState.Maximized;
        }
        finally { if (session != null) session.RestoringPlacement = false; }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        foreach (var form in _windows.Keys.ToArray()) Forget(form, EventArgs.Empty);
        _settle.Dispose();
    }
}
