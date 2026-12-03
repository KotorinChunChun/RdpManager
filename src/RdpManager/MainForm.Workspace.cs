using RdpManager.Core;

namespace RdpManager;

internal sealed partial class MainForm
{
    private WorkspaceLayoutStore WorkspaceStore => new(Path.Combine(_store.DataDirectory, "workspace-layout.json"));

    private WorkspaceLayout? CaptureWorkspace()
    {
        var hosts = new List<WorkspaceHost>();
        var captured = new HashSet<Guid>();
        SaveHost(WorkspaceHostKind.Main, _mainPanes, null);
        foreach (var group in _floatingGroups.Where(group => !group.IsDisposed))
            SaveHost(WorkspaceHostKind.Floating, group.Panes, group.WorkspaceBounds);
        foreach (var window in _active.Values.Where(window => !window.IsDisposed &&
            (window.HasConnection || window.HasPendingConnection) && FindSessionPage(window) is null))
        {
            if (captured.Add(window.ProfileId))
                hosts.Add(new(WorkspaceHostKind.Detached, [window.ProfileId], [], 0.5, StoredBounds(window.WorkspaceBounds)));
        }
        foreach (var tile in TrackedExternalSessions().Where(tile => FindExternalTab(tile) is null))
        {
            if (tile.ProfileId is Guid id && _profiles.Any(profile => profile.Id == id) && captured.Add(id))
                hosts.Add(new(WorkspaceHostKind.Main, [id], [], 0.5));
        }
        foreach (var launch in _launchingOfficial.Values)
            if (_profiles.Any(profile => profile.Id == launch.Profile.Id) && captured.Add(launch.Profile.Id))
                hosts.Add(new(WorkspaceHostKind.Main, [launch.Profile.Id], [], 0.5));
        var main = hosts.Where(host => host.Kind == WorkspaceHostKind.Main).ToArray();
        if (main.Length > 1)
        {
            hosts.RemoveAll(host => host.Kind == WorkspaceHostKind.Main);
            hosts.Insert(0, main[0] with { Left = main.SelectMany(host => host.Left).ToArray() });
        }
        return hosts.Count == 0 ? null : new(hosts.ToArray());

        void SaveHost(WorkspaceHostKind kind, SessionPanes panes, Rectangle? bounds)
        {
            var left = TabIds(panes.LeftTabs);
            var right = TabIds(panes.RightTabs);
            if (left.Length + right.Length == 0)
                return;
            double split = panes.Width > panes.SplitterWidth && left.Length != 0 && right.Length != 0
                ? (double)panes.SplitterDistance / (panes.Width - panes.SplitterWidth) : 0.5;
            hosts.Add(new(kind, left, right, Math.Clamp(split, 0, 1), bounds is Rectangle area ? StoredBounds(area) : null));
        }

        Guid[] TabIds(TabControl tabs) => tabs.TabPages.Cast<TabPage>().Select(page => page.Tag switch
        {
            SessionWindow window when window.HasConnection || window.HasPendingConnection => window.ProfileId,
            SessionTile { IsAlive: true, ProfileId: Guid id } => id,
            _ => Guid.Empty
        }).Where(id => id != Guid.Empty && _profiles.Any(profile => profile.Id == id) && captured.Add(id)).ToArray();
    }

    private static WorkspaceWindowBounds StoredBounds(Rectangle bounds) =>
        new(bounds.X, bounds.Y, bounds.Width, bounds.Height);

    private void SaveWorkspace(WorkspaceLayout? layout, bool notify = false)
    {
        if (layout is null)
            return;
        try
        {
            WorkspaceStore.Save(layout);
            if (notify)
                _status.Text = "現在の作業配置を保存しました。";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            ShowFailure($"作業配置を保存できません。{ex.Message}");
        }
    }

    private async Task ShowWorkspaceAsync()
    {
        if (_batchInProgress || _exitInProgress)
            return;
        WorkspaceLayout? saved;
        try { saved = WorkspaceStore.Load(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            ShowFailure($"作業配置を読み込めません。{ex.Message}");
            return;
        }
        WorkspaceLayout? current = CaptureWorkspace();
        if (saved is null)
        {
            if (current is not null && NoticeDialog.Confirm(this, "現在の作業配置を保存しますか？"))
                SaveWorkspace(current, notify: true);
            else if (current is null)
                _status.Text = "保存された作業配置がありません。";
            return;
        }
        var ids = saved.Hosts.SelectMany(host => host.Left.Concat(host.Right)).ToArray();
        var available = _profiles.Where(profile => ids.Contains(profile.Id)).ToDictionary(profile => profile.Id);
        string list = string.Join('\n', ids.Where(available.ContainsKey).Select(id => $"・{available[id].Name}"));
        string missing = ids.Length == available.Count ? "" : $"\n\n現在の一覧にない接続先　{ids.Length - available.Count:N0} 件";
        using var dialog = new NoticeDialog($"前回の作業配置を開きますか？\n\n{list}{missing}", true, "開き直す",
            Screen.FromHandle(Handle).WorkingArea, alternative: current is null ? null : "現在の配置を保存",
            allowConfirmation: available.Count > 0, defaultToCancel: true);
        switch (dialog.ShowDialog(this))
        {
            case DialogResult.Yes: SaveWorkspace(current, notify: true); break;
            case DialogResult.OK: await RestoreWorkspaceAsync(saved, available); break;
        }
    }

    private async Task RestoreWorkspaceAsync(WorkspaceLayout saved, Dictionary<Guid, Profile> available)
    {
        _batchInProgress = true;
        var awaiting = new List<Task<BatchResult>>();
        try
        {
            foreach (WorkspaceHost host in saved.Hosts)
            {
                var group = host.Kind == WorkspaceHostKind.Floating && host.Bounds is { } bounds
                    ? CreateFloatingGroup(VisibleBounds(bounds)) : null;
                SessionPanes panes = group?.Panes ?? _mainPanes;
                int leftIndex = 0;
                int rightIndex = 0;
                foreach (Guid id in host.Left.Concat(host.Right))
                {
                    if (!available.TryGetValue(id, out var profile))
                        continue;
                    ConnectionEntry entry = CatalogEntry(profile);
                    SessionWindow? session = _active.GetValueOrDefault(id);
                    SessionTile? external = CurrentExternal(entry);
                    if (session?.HasConnection != true && session?.HasPendingConnection != true && external is null)
                    {
                        await OpenManagedAsync(profile);
                        session = _active.GetValueOrDefault(id);
                        external = CurrentExternal(entry);
                    }
                    if (IsStandardFullScreenStartingOrOpen(profile))
                        continue;
                    if (session is not null || external is null)
                        awaiting.Add(WaitForBatchConnectionAsync(entry, session));
                    object? item = (object?)session ?? external;
                    if (item is null)
                        continue;
                    if (host.Kind == WorkspaceHostKind.Detached && session is not null)
                    {
                        SeparateSession(session);
                        if (host.Bounds is { } placement)
                            session.Bounds = VisibleBounds(placement);
                    }
                    else if (host.Kind == WorkspaceHostKind.Detached && host.Bounds is { } placement)
                    {
                        var externalWindow = CreateFloatingGroup(VisibleBounds(placement));
                        if (!MoveSessionToHost(item, externalWindow.Tabs))
                            CloseEmptyHost(externalWindow.Tabs);
                    }
                    else if (host.Left.Contains(id))
                        PlaceInOrder(item, panes.LeftTabs, leftIndex++);
                    else
                        PlaceInOrder(item, panes.RightTabs, rightIndex++);
                }
                if (group is not null && panes.Count == 0)
                    CloseEmptyHost(group.Tabs);
                if (!panes.IsDisposed && !panes.Panel1Collapsed && !panes.Panel2Collapsed)
                {
                    int maximum = panes.Width - panes.SplitterWidth - panes.Panel2MinSize;
                    if (maximum >= panes.Panel1MinSize)
                        panes.SplitterDistance = Math.Clamp((int)Math.Round((panes.Width - panes.SplitterWidth) * host.Split),
                            panes.Panel1MinSize, maximum);
                }
            }
            var results = await Task.WhenAll(awaiting);
            string[] failed = results.Where(result => result.Retry).Select(result => $"・{result.Entry.Name}　{result.Status}").ToArray();
            if (failed.Length != 0 && !IsDisposed)
                ShowFailure($"作業配置を開けなかった接続先があります。\n{string.Join('\n', failed)}");
        }
        finally { _batchInProgress = false; }
    }

    private void PlaceInOrder(object item, TabControl host, int index)
    {
        // Adding from another window can change the order; restore the intended position afterwards.
        if (MoveSessionToHost(item, host) && FindSessionPage(item) is { } page)
        {
            var position = host.TabPages.IndexOf(page);
            if (position != index && index < host.TabCount)
            {
                host.TabPages.Remove(page);
                host.TabPages.Insert(Math.Min(index, host.TabCount), page);
                host.SelectedTab = page;
            }
        }
    }

    private static Rectangle VisibleBounds(WorkspaceWindowBounds bounds)
    {
        var previous = new Rectangle(bounds.X, bounds.Y, bounds.Width, bounds.Height);
        Rectangle area = Screen.FromRectangle(previous).WorkingArea;
        int width = Math.Min(bounds.Width, area.Width);
        int height = Math.Min(bounds.Height, area.Height);
        return new Rectangle(Math.Clamp(bounds.X, area.Left, area.Right - width),
            Math.Clamp(bounds.Y, area.Top, area.Bottom - height), width, height);
    }
}
