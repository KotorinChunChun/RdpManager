using System.ComponentModel;
using System.Net;
using RdpManager.Core;
using RdpManager.Windows;

namespace RdpManager;

internal sealed partial class MainForm
{
    private (SessionWindow? Managed, SessionTile? External) GetSelectedConnection(ConnectionEntry? entry)
    {
        var managed = entry?.Session?.Managed;
        if (managed is null && entry?.Profile is { } profile)
            managed = FindManaged(profile);
        if (managed is { HasConnection: true } or { IsAutomaticReconnectPending: true } or { IsAwaitingCredentials: true })
            return (managed, null);
        if (entry?.Session is { Managed: null, IsAlive: true } external)
            return (null, external);
        return (null, entry?.Profile is { } target ? FindExternal(target) : null);
    }

    private async Task RunConnectionCommand(bool reconnect)
    {
        if (SelectedEntry() is not { } entry)
            return;
        var (managed, external) = GetSelectedConnection(entry);
        if (managed is not null)
        {
            if (reconnect && managed.IsAwaitingCredentials)
            {
                ActivateSession(managed);
                managed.ReconnectFromMenu();
            }
            else if (reconnect && entry.Profile is { } saved && saved.Monitors.UsesStandardFullScreen)
                await OpenManagedAsync(saved, reconnect: true);
            else if (reconnect)
                managed.ReconnectFromMenu();
            else
                managed.RequestDisconnect(this);
        }
        else if (external is not null)
        {
            if (reconnect && entry.Profile is { } profile)
                await OpenManagedAsync(profile, external: external, reconnect: true, confirmExternal: true);
            else if (!reconnect && NoticeDialog.ConfirmDisconnect(this, external.Caption))
                await CloseExternalAsync(external);
        }
        else if (!reconnect)
            await ActivateEntryAsync(entry);
    }

    private void Diagnose(Profile profile)
    {
        string failure;
        try
        {
            var entry = _history.LatestFailure(profile.Id);
            failure = entry is null ? "失敗の履歴なし" : $"{entry.When.ToLocalTime():yyyy/MM/dd HH:mm}　{entry.Action}　{entry.Detail}";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            failure = "接続履歴を読み込めません。";
        }
        using var dialog = new ConnectionDiagnosticsDialog(profile, owner => ShowHistory(profile, owner),
            detail => RecordHistory(profile.Id, "接続診断", detail), failure);
        dialog.ShowDialog(this);
    }

    private void RecordHistory(Guid id, string action, string detail)
    {
        try
        {
            _history.Add(new(id, DateTimeOffset.UtcNow, action, detail[..Math.Min(640, detail.Length)]));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            ShowFailure($"接続履歴を保存できません。{ex.Message}");
        }
    }

    private void ShowHistory(Profile profile, Form? owner = null)
    {
        try
        {
            using var dialog = new ConnectionHistoryDialog(profile, _history.ForProfile(profile.Id));
            dialog.ShowDialog(owner ?? ActiveForm ?? this);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            using var notice = new NoticeDialog("接続履歴を読み込めません。");
            notice.ShowDialog(owner ?? ActiveForm ?? this);
        }
    }

    private async Task WakeAndConnectAsync(Profile profile)
    {
        if (FindManaged(profile) is { } active)
        {
            ActivateSession(active);
            return;
        }
        using var dialog = new WakeConnectionDialog(profile, (action, detail) => RecordHistory(profile.Id, action, detail));
        if (dialog.ShowDialog(this) == DialogResult.OK && !_closing)
            await OpenManagedAsync(profile);
    }

    private Task ActivateEntryAsync(ConnectionEntry entry)
    {
        if (entry.Session is { IsAlive: true } session)
        {
            ActivateTile(session);
            return Task.CompletedTask;
        }
        return entry.Profile is { } profile ? OpenManagedAsync(profile) : Task.CompletedTask;
    }

    private async Task OpenManagedAsync(Profile profile, SessionOptions? initialOptions = null, bool saveDefault = false,
        SessionTile? external = null, bool reconnect = false, bool confirmExternal = false, string? monitorChange = null)
    {
        if (_closing || _exitInProgress)
            return;
        var endpoint = Endpoint(profile);
        bool useStandard = profile.Monitors.UsesStandardFullScreen;
        if (_launchingOfficial.ContainsKey(endpoint))
        {
            _status.Text = "公式RDPの起動を待っています。";
            return;
        }
        if (external is null && (reconnect ? _active.GetValueOrDefault(profile.Id) : FindManaged(profile)) is { } active)
        {
            if (active.IsAwaitingCredentials)
            {
                ActivateSession(active);
                if (reconnect)
                    active.ReconnectFromMenu();
                return;
            }
            bool failed = active.Status is "切断済み" or "接続できません";
            bool sameClient = !useStandard && active.Target.Monitors.Matches(profile.Monitors);
            if (sameClient || (!reconnect && !failed))
            {
                ActivateSession(active);
                if (reconnect || failed)
                    active.ReconnectFromMenu();
                return;
            }
            string display = monitorChange ?? $"モニター　{FullScreenDestinationEditor.Describe(profile.Monitors)}";
            if (!failed && (_global.ConfirmReconnect || monitorChange is not null) &&
                !NoticeDialog.ConfirmReconnect(ActiveForm ?? this, profile.Name, display))
                return;
        }
        if (external is null && !reconnect && FindExternal(profile) is { } attached)
        {
            ActivateTile(attached);
            return;
        }
        if (!_opening.Add(endpoint))
            return;
        try
        {
            if (confirmExternal && external is { IsAlive: true } && (_global.ConfirmReconnect || monitorChange is not null))
            {
                string operation = monitorChange ?? (useStandard
                    ? $"モニター　{FullScreenDestinationEditor.Describe(profile.Monitors)}\n標準RDPの全画面で開きます。"
                    : "Windows 標準の RDP から RdpManager の接続に切り替えます。");
                if (initialOptions is not null && SessionWindow.DescribeSettingsChanges(profile.Options, initialOptions) is { } changes)
                    operation += $"\n\n登録設定からの変更\n{changes}";
                if (!NoticeDialog.ConfirmReconnect(ActiveForm ?? this, profile.Name, operation))
                    return;
            }
            if (!useStandard && profile.UserName.Length == 0)
            {
                if (_active.TryGetValue(profile.Id, out var previous))
                {
                    profile = profile with { UserName = previous.Target.UserName };
                }
                else
                {
                    Profile? registeredAtOpen = _profiles.Find(p => p.Id == profile.Id);
                    using var editor = new AccountEditor(profile, allowSave: registeredAtOpen is not null);
                    if (editor.ShowDialog(this) != DialogResult.OK)
                        return;
                    profile = profile with { UserName = editor.UserName };
                    if (editor.SaveAccount)
                    {
                        if (_profiles.Find(p => p.Id == profile.Id) is not { } registered ||
                            Endpoint(registered) != endpoint || registered.UserName != registeredAtOpen?.UserName)
                        {
                            ShowFailure("アカウントを保存できません。接続先の登録が変更されました。");
                            return;
                        }
                        if (!SaveProfile(registered with { UserName = profile.UserName }))
                            return;
                    }
                }
            }
            if (external is not null && (_active.Values.Any(w => Endpoint(w.Target) == endpoint) ||
                _tiles.Any(t => t != external && t.Managed is null && t.IsAlive &&
                    _profiles.Any(p => p.Id == t.ProfileId && Endpoint(p) == endpoint))))
            {
                using var notice = new NoticeDialog("同じPCへの別の接続が開いています。再接続するには、その接続を先に閉じてください。");
                notice.ShowDialog(this);
                return;
            }
            Profile launchProfile = useStandard ? EffectiveConnection(profile).Profile : profile;
            if (useStandard && initialOptions is not null)
                launchProfile = launchProfile with { Options = initialOptions };
            using var official = useStandard ? new OfficialRdpLaunch(_store.DataDirectory, launchProfile) : null;
            foreach (var tile in _tiles.Where(tile => tile.Managed is null &&
                         (tile == external || _profiles.Any(item => item.Id == tile.ProfileId && Endpoint(item) == endpoint))).ToArray())
            {
                if (!await CloseExternalAsync(tile) || _closing || _exitInProgress || IsDisposed)
                    return;
            }
            if (!CloseManagedAt(endpoint))
                return;
            if (official is not null)
                StartOfficial(launchProfile, official);
            else
                ShowManaged(profile, initialOptions, saveDefault);
        }
        catch (Exception ex) when (useStandard &&
            ex is IOException or UnauthorizedAccessException or InvalidDataException or Win32Exception or InvalidOperationException)
        {
            using var notice = new NoticeDialog($"公式RDPを開けません。{ex.Message}");
            notice.ShowDialog(this);
        }
        finally
        {
            _opening.Remove(endpoint);
        }
    }

    private static (string Host, int Port) Endpoint(Profile profile) =>
        (IPAddress.TryParse(profile.Host, out var address) ? address.ToString() : profile.Host.ToUpperInvariant(), profile.Port);

    private bool CloseManagedAt((string Host, int Port) endpoint)
    {
        foreach (var previous in _active.Values.Where(window => Endpoint(window.Target) == endpoint).ToArray())
        {
            previous.DisconnectAndClose();
            if (!previous.IsDisposed)
            {
                ShowFailure($"「{previous.ProfileName}」の切断を確認できません。");
                return false;
            }
        }
        return true;
    }

    private SessionWindow? FindManaged(Profile profile) => _active.GetValueOrDefault(profile.Id) ??
        _active.Values.FirstOrDefault(window => Endpoint(window.Target) == Endpoint(profile));

    private void ShowManaged(Profile profile, SessionOptions? options, bool saveDefault)
    {
        var effective = EffectiveConnection(profile);
        var window = new SessionWindow(effective.Profile, options ?? effective.Profile.Options, saveDefault, MarkConnected, SaveDefaults,
            WindowUpdated, _resolutions, window => MoveSessionToHost(window, _sessionTabs), _isTest, _screenshots, () => _tileMenu?.Visible == true,
            () => _global, SetClipboardTarget, current => _clipboardTarget == current,
            (action, detail) => RecordHistory(profile.Id, action, detail), ChooseDetachedClose,
            (session, point) => SeparateSession(session, point), SaveClipboardOverride, SavePinColor,
            _lastRecordings, this, SwitchToStandardFullScreenAsync, _captureHistory, SaveRemoteKeyFavorites) { PrefersTab = true };
        if (options is null && effective.AutomaticResolution)
            window.SetAutomaticResolution(true);
        WatchConnectionMenu(window.DockGrip, window, menu =>
        {
            AddManagedCommands(menu, window);
            if (!window.IsInMainWindow) OrderDetachedMenu(menu);
        });
        window.RemoteInputFocused += _focusRelease.Refresh;
        foreach (Control target in new[] { window, window.DockArea, window.DockGrip, window.DesktopDropArea })
            _tabDrag.WatchTarget(target, (item, _) => MergeWithSession(item, window));
        _active.Add(profile.Id, window);
        WatchAutomaticTabMerge(window);
        window.FormClosed += (_, _) =>
        {
            _active.Remove(profile.Id);
            if (_clipboardTarget == window)
                _clipboardTarget = null;
            if (_active.Count == 0)
                _focusRelease.Dispose();
            RemoveTab(window);
            _tiles.RemoveAll(tile => tile.Managed == window);
            if (!_closing)
            {
                RefreshTiles();
                if (window.DisconnectDetail is string detail)
                    ShowFailure($"「{window.ProfileName}」が切断されました。{detail}");
            }
        };
        _tiles.Add(new SessionTile
        {
            Caption = profile.Name, ProfileId = profile.Id, Handle = window.Handle,
            ProcessId = DesktopWindows.GetProcessId(window.Handle), Managed = window
        });
        ActivateSession(window);
        BeginInvoke(window.StartInitialConnection);
    }

    private Task SwitchToStandardFullScreenAsync(SessionWindow window, MonitorSelection selection)
    {
        var target = window.OfficialProfile with { Monitors = selection };
        return OpenManagedAsync(target, window.OfficialProfile.Options, reconnect: true,
            monitorChange: $"開き方　RdpManager内 → {FullScreenDestinationEditor.Describe(selection)}");
    }

    private void ActivateSession(SessionWindow window)
    {
        if (window.IsDisposed)
            return;
        TabControl? currentHost = FindSessionPage(window)?.Parent as TabControl;
        if (currentHost is null && TryAutomaticallyTab(window))
            return;
        if (!window.PrefersTab || window.IsFullScreen)
        {
            KeepTabPlacement(window.ShowDetached);
            return;
        }
        MoveSessionToHost(window, currentHost ?? _sessionTabs);
    }

    private void SetClipboardTarget(SessionWindow current)
    {
        if (_clipboardTarget == current)
            return;
        _clipboardTarget?.ResetClipboardSync();
        _clipboardTarget = current;
        current.ResetClipboardSync();
    }

    private void MarkConnected(Guid id)
    {
        _focusRelease.Refresh();
        if (_profiles.Find(profile => profile.Id == id) is Profile current)
            SaveProfile(current with { LastConnectedAt = DateTimeOffset.UtcNow }, reportSuccess: false);
    }

    private bool SaveDefaults(Guid id, SessionOptions options)
    {
        return _profiles.Find(profile => profile.Id == id) is Profile current && SaveProfile(current with { Options = options });
    }

    private bool SaveClipboardOverride(Guid id, bool automatic) =>
        _profiles.Find(profile => profile.Id == id) is Profile current &&
        SaveProfile(current with { AutomaticClipboard = automatic });

    private bool SavePinColor(Guid id, int? rgb) =>
        _profiles.Find(profile => profile.Id == id) is Profile current &&
        SaveProfile(current with { FullScreenPinRgb = rgb });

    private void WindowUpdated()
    {
        if (!_closing && !IsDisposed)
            RefreshTiles();
    }

    private void RefreshTiles()
    {
        foreach (var (window, page) in _pages)
        {
            string caption = window.TabCaption;
            if (page.Text != caption)
            {
                page.Text = page.ToolTipText = caption;
                page.Parent?.Invalidate();
                if (page.FindForm() is SessionGroupWindow group)
                    group.RefreshTitle();
            }
        }
        UpdateConnectionBorders();
        RefreshCatalog();
    }

    private void ActivateTile(SessionTile tile)
    {
        if (!tile.IsAlive)
            return;
        if (tile.Managed is { } window)
        {
            ActivateSession(window);
            return;
        }
        if (ShowExternalTab(tile))
            return;
        ShowOriginalWindow(tile);
    }

    private void ShowConnectionInfo(Profile target, SessionWindow? managed = null, SessionTile? external = null)
    {
        var options = target.Options;
        if (managed is { HasConnection: true })
            options = options with { Width = managed.DesktopSize.Width, Height = managed.DesktopSize.Height };
        string account = target.UserName.Length == 0 ? "接続時に入力" : target.UserName;
        string mode = managed?.Status ?? (external is null ? "未接続" : "標準RDPを取り込み中");
        string settings = managed is null ? "登録設定" : "今回の接続設定";
        string route = target.GatewayHost.Length == 0 ? "" : $"\nRD Gateway　{target.GatewayHost}";
        var monitors = managed?.Target.Monitors ?? external?.Monitors ?? target.Monitors;
        string details = $"{target.Name}　（{mode}）\n接続先　{target.Address}{route}\n利用アカウント　{account}\nモニター　{FullScreenDestinationEditor.Describe(monitors)}\n\n{settings}\n{TemplateDetails(options)}";
        using var dialog = new NoticeDialog(details) { Text = WindowTitle.Create("接続情報"), ClientSize = new Size(560, 250) };
        dialog.ShowDialog(ActiveForm ?? this);
    }
}
