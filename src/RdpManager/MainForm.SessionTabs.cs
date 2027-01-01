using RdpManager.Core;
using RdpManager.Windows;
using TabItemState = System.Windows.Forms.VisualStyles.TabItemState;

namespace RdpManager;

internal sealed partial class MainForm
{
    private static void FocusSelectedTab(TabControl tabs)
    {
        if (tabs.SelectedTab is ExternalRdpPage external)
            external.FocusLocally();
        else
            (tabs.SelectedTab?.Tag as SessionWindow)?.FocusLocally();
    }

    private void WatchSessionTabs(TabControl tabs)
    {
        tabs.DrawMode = TabDrawMode.OwnerDrawFixed;
        tabs.ShowToolTips = true;
        tabs.DrawItem += (_, e) => DrawSessionTab(tabs, e);
        tabs.Deselecting += (_, e) => (e.TabPage?.Tag as SessionWindow)?.CachePreview();
        tabs.SelectedIndexChanged += (_, _) =>
        {
            FocusSelectedTab(tabs);
            if (_showingTabs && tabs == _mainPanes.ActiveTabs)
                SynchronizeSelection(SelectedEntry());
            else
                UpdateProfileActions();
        };
        _tabDrag.WatchSource(tabs, point => TabAt(tabs, point)?.Tag, TearOffSessionTab);
        tabs.MouseDoubleClick += (_, e) =>
        {
            if (e.Button == MouseButtons.Left && TabAt(tabs, e.Location) is { Tag: { } item } page)
            {
                var click = tabs.PointToScreen(e.Location);
                BeginInvoke(() =>
                {
                    if (!_closing && !_exitInProgress && page.Parent == tabs)
                        DetachSession(item, null, Screen.FromPoint(click));
                });
            }
        };
        tabs.MouseUp += (_, e) =>
        {
            if (e.Button == MouseButtons.Right && TabAt(tabs, e.Location) is TabPage page)
                ShowSessionPageMenu(tabs, page, e.Location);
        };
        tabs.KeyDown += (_, e) =>
        {
            if (e.KeyData is not (Keys.Apps or (Keys.Shift | Keys.F10)) || tabs.SelectedTab is not { } page)
                return;
            Point point = tabs.GetTabRect(tabs.SelectedIndex).Location;
            ShowSessionPageMenu(tabs, page, point);
            e.Handled = true;
            e.SuppressKeyPress = true;
        };
    }

    private static void DrawSessionTab(TabControl tabs, DrawItemEventArgs e)
    {
        if (e.Index < 0 || e.Index >= tabs.TabCount)
            return;
        TabPage page = tabs.TabPages[e.Index];
        bool failed = page.Tag is SessionWindow { HasConnectionFailure: true };
        bool restarting = page.Tag is SessionWindow { IsRestarting: true };
        bool selected = (e.State & DrawItemState.Selected) != 0;
        if (TabRenderer.IsSupported)
            TabRenderer.DrawTabItem(e.Graphics, e.Bounds, selected ? TabItemState.Selected : TabItemState.Normal);
        else
            e.DrawBackground();
        var labelBounds = Rectangle.Inflate(e.Bounds, -2, -2);
        bool highContrast = SystemInformation.HighContrast;
        if (failed || restarting || selected)
        {
            Color background = highContrast ? (selected ? SystemColors.Highlight : SystemColors.Window) :
                failed ? (selected ? Color.FromArgb(255, 185, 185) : Color.MistyRose) :
                restarting ? (selected ? Color.FromArgb(255, 206, 108) : Color.FromArgb(255, 233, 174)) :
                Color.FromArgb(218, 231, 255);
            using var brush = new SolidBrush(background);
            e.Graphics.FillRectangle(brush, labelBounds);
        }
        Color foreground = highContrast ? (selected ? SystemColors.HighlightText : SystemColors.WindowText) :
            failed ? Color.DarkRed : Ui.Ink;
        TextRenderer.DrawText(e.Graphics, page.Text, tabs.Font, labelBounds, foreground,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix |
            TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis | TextFormatFlags.PreserveGraphicsClipping);
        e.DrawFocusRectangle();
    }

    private void SeparateSession(object item, Point? position = null) => DetachSession(item, position, null);

    private void DetachSession(object item, Point? position, Screen? destination)
    {
        if (item is SessionWindow { IsDisposed: false } window)
        {
            window.PrefersTab = false;
            KeepTabPlacement(() =>
            {
                window.MoveToTab(null);
                RemoveTab(window);
                window.ShowDetached();
                if (destination is not null)
                    window.PlaceInside(destination.WorkingArea);
                else if (position is Point point)
                    window.PlaceAt(point);
            });
            RememberWindowPlacement(window);
            RefreshTiles();
        }
        else if (item is SessionTile external)
        {
            if (RestoreExternalTab(external, activate: true) && destination is not null &&
                DesktopWindows.GetPlacement(external.Handle) is { } placement)
            {
                var native = placement.Native;
                var rect = native.NormalPosition;
                var area = destination.WorkingArea;
                var bounds = SessionWindow.CenteredBounds(area, new Size(rect.Right - rect.Left, rect.Bottom - rect.Top));
                // WINDOWPLACEMENT uses workspace coordinates, excluding docked toolbars.
                bounds.Offset(destination.Bounds.Left - area.Left, destination.Bounds.Top - area.Top);
                native.NormalPosition = new NativeRectangle(bounds);
                DesktopWindows.RestorePlacement(external.Handle, new WindowPlacement(external.Handle, placement.ProcessId, native));
            }
        }
    }

    private void ChooseDetachedClose(SessionWindow window)
    {
        using var dialog = new SessionCloseDialog(window.ProfileName);
        var choice = dialog.ShowDialog(window.PlacementOwner);
        if (choice is not (DialogResult.Yes or DialogResult.No))
            return;
        BeginInvoke(() =>
        {
            if (_closing || window.IsDisposed)
                return;
            if (choice == DialogResult.Yes)
                MoveSessionToHost(window, _sessionTabs);
            else if (TransferGuard.Ask(window.PlacementOwner, [window], "切断") != false)
                window.DisconnectAndClose();
        });
    }

    private void ChooseDetachedGroupClose(SessionGroupWindow group)
    {
        using var dialog = new SessionCloseDialog(group.GroupName);
        var choice = dialog.ShowDialog(group);
        if (choice is DialogResult.Yes or DialogResult.No)
            BeginInvoke(async () => await CloseDetachedGroupAsync(group, choice == DialogResult.Yes));
    }

    private async Task CloseDetachedGroupAsync(SessionGroupWindow group, bool store)
    {
        if (_closing || group.IsDisposed)
            return;
        var sessions = group.Tabs.TabPages.Cast<TabPage>().Concat(group.Panes.RightTabs.TabPages.Cast<TabPage>())
            .Select(page => page.Tag).OfType<object>().ToArray();
        if (!store && TransferGuard.Ask(group, sessions.OfType<SessionWindow>(), "切断", "このウィンドウ内のすべての接続を切断します。") == false)
            return;
        foreach (object item in sessions)
        {
            if (_closing)
                return;
            if (store)
            {
                if (!MoveSessionToHost(item, _sessionTabs))
                    return;
            }
            else if (item is SessionWindow window)
                window.DisconnectAndClose();
            else if (item is SessionTile tile && !await CloseExternalAsync(tile))
            {
                if (!_closing && tile.IsAlive && FindExternalTab(tile) is null)
                    MoveExternalToHost(tile, _sessionTabs);
                return;
            }
        }
        if (!group.IsDisposed)
            CloseEmptyHost(group.Tabs);
    }

    private void RemoveTab(SessionWindow window)
    {
        if (!_pages.Remove(window, out var page))
            return;
        RemoveSessionTab(page);
    }

    private void RemoveSessionTab(TabPage page)
    {
        var host = page.Parent as TabControl;
        if (page is ExternalRdpPage external)
            _externalPages.Remove(external.Tile);
        host?.TabPages.Remove(page);
        page.Dispose();
        if (host is not null)
            CloseEmptyHost(host);
    }

    private static TabPage? TabAt(TabControl tabs, Point point)
    {
        for (int i = 0; i < tabs.TabCount; i++)
        {
            if (tabs.GetTabRect(i).Contains(point))
                return tabs.TabPages[i];
        }
        return null;
    }

    private void DropSessionTab(object item, Point position)
    {
        var right = _mainPanes.RightTabs;
        DropOnHost(right.Visible && right.RectangleToScreen(right.ClientRectangle).Contains(position) ? right : _sessionTabs,
            item, position);
    }

    private void DropOnHost(TabControl host, object item, Point position)
    {
        TabPage? placement = host.Visible ? TabAt(host, host.PointToClient(position)) : null;
        MoveSessionToHost(item, host, placement);
    }

    private TabPage? FindSessionPage(object item) => item switch
    {
        SessionWindow window => _pages.GetValueOrDefault(window),
        SessionTile tile => FindExternalTab(tile),
        _ => null
    };

    private bool MoveSessionToHost(object item, TabControl host, TabPage? placement = null) => KeepTabPlacement(() =>
    {
        if (host.IsDisposed)
            return false;
        if (item is SessionWindow { IsDisposed: false } managed)
        {
            managed.LeaveFullScreen();
            managed.PrefersTab = true;
            if (!_pages.TryGetValue(managed, out var page))
            {
                page = new TabPage(managed.TabCaption) { Tag = managed, Padding = Padding.Empty, ToolTipText = managed.TabCaption };
                _pages.Add(managed, page);
                WatchPageDrop(page);
                PlacePage(page, host, placement);
                managed.MoveToTab(page);
            }
            else
            {
                PlacePage(page, host, placement);
                managed.RefreshPlacementTools();
            }
            ShowHostedPage(host, page);
            RememberWindowPlacement(managed);
            RefreshTiles();
            return true;
        }
        return item is SessionTile external && MoveExternalToHost(external, host, placement);
    });

    private void WatchPageDrop(TabPage page)
    {
        _tabDrag.WatchTarget(page, (item, point) =>
        {
            if (page.Parent is TabControl host)
                DropOnHost(host, item, point);
        });
    }

    private void PlacePage(TabPage page, TabControl host, TabPage? placement)
    {
        var previous = page.Parent as TabControl;
        if (previous == host && (placement is null || placement == page))
            return;
        int index = placement is null ? host.TabCount : host.TabPages.IndexOf(placement);
        previous?.TabPages.Remove(page);
        host.TabPages.Insert(Math.Clamp(index, 0, host.TabCount), page);
        if (previous is not null && previous != host)
            CloseEmptyHost(previous);
    }

    private void ShowHostedPage(TabControl host, TabPage page)
    {
        (host.Parent?.Parent as SessionPanes)?.SelectPane(host);
        host.SelectedTab = page;
        if (_mainPanes.ContainsHost(host))
        {
            ShowManager();
            ShowTabs();
        }
        else if (host.FindForm() is SessionGroupWindow group)
        {
            KeepTabPlacement(() =>
            {
                if (!group.Visible)
                    group.Show();
                if (group.WindowState == FormWindowState.Minimized)
                    group.WindowState = FormWindowState.Normal;
                group.RefreshTitle();
                DesktopWindows.Activate(group.Handle);
            });
            FocusSelectedTab(host);
        }
    }

    private void CloseEmptyHost(TabControl host)
    {
        if (host.Parent?.Parent is not SessionPanes panes)
            return;
        panes.RefreshPanes();
        if (panes.Count != 0)
        {
            (panes.FindForm() as SessionGroupWindow)?.RefreshTitle();
            return;
        }
        if (panes == _mainPanes)
        {
            if (_showingTabs && !_closing)
                SetView(_browseView);
        }
        else if (host.FindForm() is SessionGroupWindow group)
        {
            _floatingGroups.Remove(group);
            group.Dispose();
        }
    }

    private void TearOffSessionTab(object item, Point position)
    {
        if (FindSessionPage(item)?.FindForm() is not Form owner || owner.Bounds.Contains(position))
            return;
        SeparateSession(item, position);
    }

    private SessionGroupWindow CreateFloatingGroup(Rectangle? bounds = null)
    {
        var group = new SessionGroupWindow(_isTest, ChooseDetachedGroupClose);
        if (bounds is Rectangle placement && !placement.IsEmpty)
        {
            group.StartPosition = FormStartPosition.Manual;
            group.Bounds = placement;
        }
        _floatingGroups.Add(group);
        _detachedWindows.Watch(group);
        WatchSessionTabs(group.Tabs);
        WatchSessionTabs(group.Panes.RightTabs);
        _tabDrag.WatchTarget(group, (item, point) => DropOnHost(group.Panes.ActiveTabs, item, point));
        _tabDrag.WatchTarget(group.Tabs, (item, point) => DropOnHost(group.Tabs, item, point));
        _tabDrag.WatchTarget(group.Panes.RightTabs, (item, point) => DropOnHost(group.Panes.RightTabs, item, point));
        group.Activated += (_, _) =>
        {
            if (!_detachedWindows.Applying) FocusSelectedTab(group.Panes.ActiveTabs);
        };
        return group;
    }

    private void MergeWithSession(object item, object target)
    {
        if (item == target)
            return;
        if (FindSessionPage(target)?.Parent is TabControl existing)
        {
            MoveSessionToHost(item, existing);
            return;
        }
        Rectangle? bounds = target switch
        {
            SessionWindow { IsDisposed: false } window => window.WorkspaceBounds,
            SessionTile tile when DesktopWindows.GetPlacement(tile.Handle) is { } placement => ToRectangle(placement.Native.NormalPosition),
            _ => null
        };
        var group = CreateFloatingGroup(bounds);
        if (target is SessionWindow { IsFullScreen: true } receiver)
            group.EnterFullScreen(Screen.FromControl(receiver).Bounds);
        else if (target is SessionWindow { WindowState: FormWindowState.Maximized })
            group.WindowState = FormWindowState.Maximized;
        if (!MoveSessionToHost(target, group.Tabs))
        {
            CloseEmptyHost(group.Tabs);
            return;
        }
        if (!MoveSessionToHost(item, group.Tabs))
            SeparateSession(target);
    }

    private static Rectangle ToRectangle(NativeRectangle bounds) => Rectangle.FromLTRB(bounds.Left, bounds.Top, bounds.Right, bounds.Bottom);
}
