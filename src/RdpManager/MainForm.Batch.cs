using RdpManager.Core;

namespace RdpManager;

internal sealed partial class MainForm
{
    private bool _batchInProgress;

    private ConnectionEntry[] SelectedCatalogEntries() => _catalog.SelectedRows.Cast<DataGridViewRow>()
        .Select(row => row.Index).Where(index => index >= 0 && index < _entries.Count)
        .Order().Select(index => _entries[index]).ToArray();

    private ConnectionEntry CatalogEntry(Profile profile) =>
        WithSharingStatus(profile, _tiles.Find(tile => tile.Managed?.ProfileId == profile.Id) ?? FindExternal(profile));

    private void ShowGroupMenu(string? group, Point screenPoint)
    {
        var menu = NewMenu();
        Profile[] profiles = _profiles.Where(profile => MatchesCatalogGroup(profile.Group, group)).ToArray();
        AddBatchCommands(menu, profiles.Select(CatalogEntry).ToArray());
        SeparateMenuItems(menu);
        string name = group is null ? "すべて" : GroupDisplayName(group);
        menu.Items.Add("グループの通信ログ", null, (_, _) => ShowNetworkLog(name, profiles));
        if (group is { Length: > 0 })
            menu.Items.Add("グループの共通設定", null, (_, _) => EditGroupDefaults(group)).Enabled = _globalLoadFailure is null;
        if (menu.Items.Count > 0)
            menu.Show(_groups, _groups.PointToClient(screenPoint));
    }

    private void EditGroupDefaults(string group)
    {
        var defaults = _global.DefaultsFor(group) ??
            new GroupConnectionDefaults(_global.NewConnectionOptions ?? SessionOptions.Default, false, _global.Clipboard);
        using var editor = new GroupDefaultsEditor(group, defaults, value =>
        {
            var groups = new Dictionary<string, GroupConnectionDefaults>(_global.GroupDefaults ?? [], StringComparer.OrdinalIgnoreCase)
            {
                [group] = value
            };
            var next = _global with { GroupDefaults = groups };
            _globalStore.Save(next);
            _global = next;
            RefreshGroups();
            RefreshCatalog();
        });
        editor.ShowDialog(this);
    }

    private (Profile Profile, bool AutomaticResolution) EffectiveConnection(Profile profile) =>
        _global.DefaultsFor(profile.Group)?.Apply(profile) ?? (profile, profile.AutomaticResolution);

    private string CatalogResolution(Profile profile)
    {
        var effective = EffectiveConnection(profile);
        return effective.AutomaticResolution ? "自動" : $"{effective.Profile.Options.Width} × {effective.Profile.Options.Height}";
    }

    private void AddBatchCommands(ToolStrip menu, ConnectionEntry[] targets)
    {
        if (targets.Length < 2)
            return;
        menu.Items.Add($"選択した {targets.Length:N0} 件に接続", null, async (_, _) => await RunBatchAsync(targets, connect: true))
            .Enabled = !_batchInProgress && !_exitInProgress;
        menu.Items.Add($"選択した {targets.Length:N0} 件を切断", null, async (_, _) => await RunBatchAsync(targets, connect: false))
            .Enabled = !_batchInProgress && !_exitInProgress;
    }

    private void AddBatchPickerCommands(ToolStrip menu, Profile selected)
    {
        if (_profiles.Count < 2)
            return;
        var command = new ToolStripMenuItem("複数の接続先を操作") { Enabled = !_batchInProgress && !_exitInProgress };
        command.DropDownItems.Add("接続先を選んで接続", null, async (_, _) => await PickBatchAsync(selected, connect: true));
        command.DropDownItems.Add("接続先を選んで切断", null, async (_, _) => await PickBatchAsync(selected, connect: false));
        menu.Items.Add(command);
    }

    private async Task PickBatchAsync(Profile selected, bool connect)
    {
        var items = _profiles.OrderBy(profile => profile.Id != selected.Id).ThenBy(profile => profile.Name).Select(CatalogEntry);
        using var picker = new ListPicker<ConnectionEntry>(connect ? "接続する端末を選ぶ" : "切断する端末を選ぶ",
            items, entry => $"{entry.Name}　{entry.Status}", multiSelect: true, acceptText: "選択");
        if (picker.ShowDialog(this) == DialogResult.OK)
            await RunBatchAsync(picker.Selection.ToArray(), connect);
    }

    private async Task RunBatchAsync(ConnectionEntry[] targets, bool connect)
    {
        string operation = connect ? "接続" : "切断";
        if (targets.Length == 0 || _batchInProgress || _exitInProgress ||
            !ConfirmTargets($"{operation}する接続先", targets.Select(entry => entry.Name), operation))
            return;
        _batchInProgress = true;
        try
        {
            do
            {
                if (!connect && TransferGuard.Ask(this, targets.Select(entry => entry.Session?.Managed ??
                        (entry.Profile is { } p ? FindManaged(p) : null)).OfType<SessionWindow>(), "切断") == false)
                    return;
                var outcomes = new List<BatchResult>();
                var awaiting = new List<Task<BatchResult>>();
                foreach (ConnectionEntry entry in targets)
                {
                    _status.Text = $"「{entry.Name}」を{operation}しています。";
                    if (entry.Profile is { } shared && SharedView(shared.Id) is { } viewer)
                    {
                        bool idle = viewer.WaitingForReconnect || viewer.Leaving;
                        if (!connect && !idle) viewer.DisconnectSharing();
                        outcomes.Add(new(entry, idle ? "LAN 画面共有は再接続待ちです" :
                            connect ? "LAN 画面共有を使用中" : "画面共有を切断しました", false));
                        continue;
                    }
                    if (connect)
                    {
                        var session = entry.Session?.Managed ?? (entry.Profile is { } profile ? FindManaged(profile) : null);
                        if (session?.HasConnection == true || CurrentExternal(entry) is not null)
                        {
                            string status = session is not null && entry.Profile is { } requested && session.ProfileId != requested.Id
                                ? "同じPCへの別の登録が接続中" : "接続済み";
                            outcomes.Add(new(entry, status, false));
                            continue;
                        }
                        if (entry.Profile is not { } saved || _profiles.Find(profile => profile.Id == saved.Id) is not { } current)
                        {
                            outcomes.Add(new(entry, "接続先が未登録", false));
                            continue;
                        }
                        if (session?.HasPendingConnection != true)
                            await OpenManagedAsync(current);
                        if (IsStandardFullScreenStartingOrOpen(current))
                            outcomes.Add(new(entry, "標準RDPを起動しました", false));
                        else
                            awaiting.Add(WaitForBatchConnectionAsync(entry, FindManaged(current)));
                    }
                    else
                        outcomes.Add(await DisconnectBatchEntryAsync(entry));
                }
                outcomes.AddRange(await Task.WhenAll(awaiting));
                if (IsDisposed)
                    return;
                bool canRetry = outcomes.Any(result => result.Retry);
                string summary = string.Join('\n', outcomes.Select(result => $"・{result.Entry.Name}　{result.Status}"));
                using var report = new NoticeDialog($"{operation}結果\n\n{summary}",
                    workingArea: Screen.FromHandle(Handle).WorkingArea, alternative: canRetry ? "失敗分を再試行" : null);
                if (report.ShowDialog(this) != DialogResult.Yes)
                    return;
                targets = outcomes.Where(result => result.Retry).Select(result => result.Entry).ToArray();
            } while (targets.Length > 0);
        }
        finally
        {
            _batchInProgress = false;
        }
    }

    private bool ConfirmTargets(string title, IEnumerable<string> names, string action)
    {
        string list = string.Join('\n', names.Select(name => $"・{name}"));
        string note = action == "切断" ? "\n\n接続先はシャットダウンされません。" : "";
        using var dialog = new NoticeDialog($"{title}\n\n{list}{note}", confirm: true, confirmText: action,
            workingArea: Screen.FromHandle(Handle).WorkingArea, defaultToCancel: true);
        return dialog.ShowDialog(this) == DialogResult.OK;
    }

    private static async Task<BatchResult> WaitForBatchConnectionAsync(ConnectionEntry entry, SessionWindow? session)
    {
        if (session is null)
            return new(entry, "接続を開始できませんでした", true);
        long deadline = Environment.TickCount64 + 30000;
        while (!session.IsDisposed && !session.HasConnection && session.HasPendingConnection && Environment.TickCount64 < deadline)
            await Task.Delay(150);
        if (session.HasConnection && !session.IsDisposed)
            return new(entry, "接続中", false);
        if (!session.IsDisposed && session.HasPendingConnection)
            return new(entry, "接続結果を待っています", false);
        return new(entry, session.DisconnectDetail ?? "接続できませんでした", true);
    }

    private SessionTile? CurrentExternal(ConnectionEntry entry) =>
        entry.Session is { Managed: null, IsAlive: true } original ? original :
        entry.Profile is { } profile ? FindExternal(profile) : null;

    private bool IsStandardFullScreenStartingOrOpen(Profile profile) =>
        _launchingOfficial.TryGetValue(Endpoint(profile), out var launch) && launch.Profile.Monitors.UsesStandardFullScreen ||
        FindExternal(profile) is { Monitors.UsesStandardFullScreen: true };

    private async Task<BatchResult> DisconnectBatchEntryAsync(ConnectionEntry entry)
    {
        var managed = entry.Session?.Managed ?? (entry.Profile is { } profile ? _active.GetValueOrDefault(profile.Id) : null);
        if (managed is { IsDisposed: false })
        {
            managed.DisconnectAndClose();
            return managed.IsDisposed ? new(entry, "切断済み", false) : new(entry, "切断できませんでした", true);
        }
        if (CurrentExternal(entry) is not { } external)
            return new(entry, "未接続", false);
        return await CloseTrackedExternalAsync(external) ? new(entry, "切断済み", false) : new(entry, "切断できませんでした", true);
    }

    private async Task<bool> CloseTrackedExternalAsync(SessionTile tile)
    {
        var host = FindExternalTab(tile)?.Parent as TabControl;
        if (await CloseExternalAsync(tile))
            return true;
        if (!_closing && !IsDisposed && host is not null && tile.IsAlive && FindExternalTab(tile) is null)
            MoveExternalToHost(tile, host.IsDisposed ? _sessionTabs : host);
        return false;
    }

    private sealed record BatchResult(ConnectionEntry Entry, string Status, bool Retry);
}
