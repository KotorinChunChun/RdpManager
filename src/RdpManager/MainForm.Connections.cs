using System.ComponentModel;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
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
        if (entry.Profile is { } shared && SharedView(shared.Id) is { } view)
        {
            if (reconnect) view.RequestReconnect();
            else view.DisconnectSharing();
            return;
        }
        var (managed, external) = GetSelectedConnection(entry);
        if (managed is not null)
        {
            if (reconnect && (entry.Profile ?? _profiles.Find(item => item.Id == managed.ProfileId)) is { } saved)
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

    private ConnectionHistoryEntry? ReadLatestFailure(Guid id, out bool unavailable)
    {
        unavailable = false;
        try
        {
            return _history.LatestFailure(id);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            unavailable = true;
            return null;
        }
    }

    private void Diagnose(Profile profile, Form? owner = null)
    {
        var entry = ReadLatestFailure(profile.Id, out bool unavailable);
        string failure = unavailable ? "接続履歴を読み込めません。" : entry is null ? "失敗の履歴なし" :
            $"{entry.When.ToLocalTime():yyyy/MM/dd HH:mm}　{entry.Action}　{entry.Detail}";
        using var dialog = new ConnectionDiagnosticsDialog(profile, owner => ShowHistory(profile, owner),
            detail => RecordHistory(profile.Id, "接続診断", detail), failure);
        dialog.ShowDialog(owner ?? this);
    }

    private void RecordHistory(Guid id, string action, string detail)
    {
        DateTimeOffset now = DateTimeOffset.Now;
        AppendSessionNetworkLog(id, now, action, detail);
        try
        {
            _history.Add(new(id, now.ToUniversalTime(), action, detail[..Math.Min(640, detail.Length)]));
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
        if (FindManaged(profile) is { } active && MatchesRegistration(active, profile))
        {
            ActivateSession(active);
            return;
        }
        if (RejectLocalTarget(profile)) return;
        using var dialog = new WakeConnectionDialog(profile, (action, detail) => RecordHistory(profile.Id, action, detail));
        if (dialog.ShowDialog(this) == DialogResult.OK && !_closing)
            await OpenManagedAsync(profile);
    }

    private Task ActivateEntryAsync(ConnectionEntry entry)
    {
        if (entry.Session is { IsAlive: true } session &&
            (session.Managed is not { } managed || entry.Profile is not { } registered || MatchesRegistration(managed, registered)))
        {
            ActivateTile(session);
            return Task.CompletedTask;
        }
        return entry.Profile is { } profile ? ChooseConnectionAsync(profile) : Task.CompletedTask;
    }

    private Task OpenManagedAsync(Profile profile, SessionOptions? initialOptions = null, bool saveDefault = false,
        SessionTile? external = null, bool reconnect = false, bool confirmExternal = false, string? monitorChange = null) =>
        OpenConnectionAsync(profile, initialOptions, saveDefault, external, reconnect, confirmExternal, monitorChange);

    private Task OpenWithNewCredentialsAsync(Profile profile, Form? owner = null) =>
        OpenConnectionAsync(profile, external: FindExternal(profile), reconnect: true, confirmExternal: true,
            manual: true, owner: owner);

    private async Task OpenConnectionAsync(Profile profile, SessionOptions? initialOptions = null, bool saveDefault = false,
        SessionTile? external = null, bool reconnect = false, bool confirmExternal = false, string? monitorChange = null,
        bool manual = false, Form? owner = null)
    {
        if (_closing || _exitInProgress)
            return;
        if (SharedView(profile.Id) is not null)
        {
            ShowFailure("LAN 画面共有の通信を終了してから RDP に接続してください。再接続待ちの場合は「待機を終了」を選びます。");
            return;
        }
        owner ??= ActiveForm ?? this;
        if (_profiles.Find(item => item.Id == profile.Id) is { } saved)
            profile = profile with { Host = saved.Host, Port = saved.Port, UserName = saved.UserName, GatewayHost = saved.GatewayHost };
        if (RejectLocalTarget(profile)) return;
        Profile registration = profile;
        var endpoint = Endpoint(profile);
        bool useStandard = profile.Monitors.UsesStandardFullScreen;
        if (_launchingOfficial.ContainsKey(endpoint))
        {
            _status.Text = "公式RDPの起動を待っています。";
            return;
        }
        if (external is null && FindManaged(profile) is { } active)
        {
            bool sameRegistration = MatchesRegistration(active, profile);
            bool failed = active.Status is "切断済み" or "接続できません";
            bool sameClient = !useStandard && active.Target.Monitors.Matches(profile.Monitors);
            if (sameRegistration && (sameClient || (!reconnect && !failed)))
            {
                ActivateSession(active);
                if (manual)
                    active.ConnectWithNewCredentials();
                else if (reconnect || failed)
                    active.ReconnectFromMenu();
                return;
            }
            string display = !sameRegistration ? "登録した接続先・経路・アカウントで接続し直します。" :
                monitorChange ?? $"モニター　{FullScreenDestinationEditor.Describe(profile.Monitors)}";
            if (!failed && (!sameRegistration || _global.ConfirmReconnect || monitorChange is not null) &&
                !NoticeDialog.ConfirmReconnect(owner, profile.Name, display))
                return;
        }
        if (external is null && !reconnect && FindExternal(profile) is { } attached)
        {
            ActivateTile(attached);
            return;
        }
        if (!_opening.Add(endpoint))
            return;
        (string Account, byte[] Password)? entered = null;
        try
        {
            if (confirmExternal && external is { IsAlive: true } && (_global.ConfirmReconnect || monitorChange is not null))
            {
                string operation = monitorChange ?? (useStandard
                    ? $"モニター　{FullScreenDestinationEditor.Describe(profile.Monitors)}\n標準RDPの全画面で開きます。"
                    : "Windows 標準の RDP から RdpManager の接続に切り替えます。");
                if (initialOptions is not null && SessionWindow.DescribeSettingsChanges(profile.Options, initialOptions) is { } changes)
                    operation += $"\n\n登録設定からの変更\n{changes}";
                if (manual)
                    operation += "\nユーザー名とパスワードを入力し直します。";
                if (!NoticeDialog.ConfirmReconnect(owner, profile.Name, operation))
                    return;
            }
            if (external is null && OtherConnectionAt(profile) is { } other &&
                !NoticeDialog.ConfirmReconnect(owner, profile.Name, $"同じPCへの「{other}」の接続を閉じてから接続します。"))
                return;
            if (manual && !useStandard)
            {
                entered = SessionWindow.PromptForConnectionCredentials(owner, profile);
                if (entered is null)
                    return;
            }
            else if (!useStandard && profile.UserName.Length == 0)
            {
                Profile? registeredAtOpen = _profiles.Find(p => p.Id == profile.Id);
                using var editor = new AccountEditor(profile, allowSave: registeredAtOpen is not null);
                if (editor.ShowDialog(owner) != DialogResult.OK)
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
                    registration = registration with { UserName = profile.UserName };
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
            if (_closing || _exitInProgress)
                return;
            if (_profiles.Find(item => item.Id == registration.Id) is { } current && !SameRegistration(current, registration))
            {
                ShowFailure("接続先の登録が変更されました。接続操作をやり直してください。");
                return;
            }
            Profile launchProfile = useStandard ? EffectiveConnection(profile).Profile : profile;
            if (useStandard && initialOptions is not null)
                launchProfile = launchProfile with { Options = initialOptions };
            using var official = useStandard ? new OfficialRdpLaunch(_store.DataDirectory, launchProfile, manual) : null;
            foreach (var tile in _tiles.Where(tile => tile.Managed is null &&
                         (tile == external || _profiles.Any(item => item.Id == tile.ProfileId && Endpoint(item) == endpoint))).ToArray())
            {
                if (!await CloseExternalAsync(tile) || _closing || _exitInProgress || IsDisposed)
                    return;
            }
            if (!CloseManagedAt(endpoint, profile.Id))
                return;
            if (official is not null)
                StartOfficial(launchProfile, official);
            else if (entered is null && SameRegistration(profile, registration))
                ShowManaged(profile, initialOptions, saveDefault);
            else
                ShowManagedConnection(profile, initialOptions, saveDefault, registration, entered);
        }
        catch (Exception ex) when (useStandard &&
            ex is IOException or UnauthorizedAccessException or InvalidDataException or Win32Exception or InvalidOperationException)
        {
            using var notice = new NoticeDialog($"公式RDPを開けません。{ex.Message}");
            notice.ShowDialog(this);
        }
        finally
        {
            if (entered is { } credentials)
                CryptographicOperations.ZeroMemory(credentials.Password);
            _opening.Remove(endpoint);
        }
    }

    private static (string Host, int Port) Endpoint(Profile profile) =>
        (IPAddress.TryParse(profile.Host, out var address) ? address.ToString() : profile.Host.ToUpperInvariant(), profile.Port);

    private string? OtherConnectionAt(Profile profile)
    {
        var endpoint = Endpoint(profile);
        return _active.Values.FirstOrDefault(window => window.ProfileId != profile.Id && Endpoint(window.Target) == endpoint)?.ProfileName ??
            _tiles.FirstOrDefault(tile => tile.Managed is null && tile.IsAlive && tile.ProfileId != profile.Id &&
                _profiles.Any(item => item.Id == tile.ProfileId && Endpoint(item) == endpoint))?.Caption;
    }

    private bool CloseManagedAt((string Host, int Port) endpoint, Guid? profileId = null)
    {
        var previousSessions = _active.Values.Where(window => window.ProfileId == profileId || Endpoint(window.Target) == endpoint).ToArray();
        if (TransferGuard.Ask(this, previousSessions, "再接続") == false) return false;
        foreach (var previous in previousSessions)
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

    private SessionWindow? FindManaged(Profile profile) => _active.GetValueOrDefault(profile.Id);

    private static bool MatchesRegistration(SessionWindow window, Profile profile) =>
        SameRegistration(window.Registration ?? window.Target, profile);

    private static bool SameRegistration(Profile previous, Profile current) =>
        previous.Id == current.Id && Endpoint(previous) == Endpoint(current) &&
        string.Equals(previous.UserName, current.UserName, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(previous.GatewayHost, current.GatewayHost, StringComparison.OrdinalIgnoreCase);

    private void ShowManaged(Profile profile, SessionOptions? options, bool saveDefault) =>
        ShowManagedConnection(profile, options, saveDefault, profile, null);

    private void AttachRecoveryActions(SessionWindow window)
    {
        Profile? Current() => _profiles.Find(p => p.Id == window.ProfileId);
        window.DiagnoseTarget += () => Diagnose(Current() ?? window.Target, window.PlacementOwner);
        window.OpenNetworkLog += () => ShowNetworkLogFor(window.PlacementOwner, window.ProfileName, [Current() ?? window.Target]);
        if (Current() is null) return;
        window.EditTarget += () =>
        {
            if (Current() is { } saved && window.CanEditFailedTarget)
                OpenProfileEditor(saved, window);
        };
        window.RetryChangedTarget += () =>
        {
            if (Current() is not { } saved) return true;
            if (MatchesRegistration(window, saved)) return false;
            // Do not reuse the failed tab's old hostname or credentials after editing.
            _ = OpenManagedAsync(saved, reconnect: true);
            return true;
        };
    }

    private void ShowManagedConnection(Profile profile, SessionOptions? options, bool saveDefault, Profile registration,
        (string Account, byte[] Password)? credentials)
    {
        var effective = EffectiveConnection(profile);
        var window = new SessionWindow(effective.Profile, options ?? effective.Profile.Options, saveDefault, MarkConnected, SaveDefaults,
            WindowUpdated, _resolutions, window => MoveSessionToHost(window, _sessionTabs), _isTest, _screenshots, () => _tileMenu?.Visible == true,
            () => _global, SetClipboardTarget, current => _clipboardTarget == current && _clipboardTargetActive,
            (action, detail) => RecordHistory(profile.Id, action, detail), ChooseDetachedClose,
            (session, point) => SeparateSession(session, point), SaveClipboardOverride, SavePinColor,
            _lastRecordings, this, SwitchToStandardFullScreenAsync, _captureHistory, SaveRemoteKeyFavorites,
            (previous, applied, monitors, automatic) => RememberAppliedConnection(registration, previous, applied, monitors, automatic))
            { PrefersTab = true, Registration = registration };
        _detachedWindows.Watch(window);
        AttachRecoveryActions(window);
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
        window.FormClosed += (_, _) =>
        {
            _active.Remove(profile.Id);
            if (_clipboardTarget == window)
            {
                _clipboardSelection++;
                _clipboardTarget = null;
                _clipboardHandoff = null;
                _clipboardTargetActive = false;
            }
            if (_active.Count == 0 && _lanViewers.Count == 0)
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
        if (registration.RememberLastConnection && registration.LastWindowDetached is bool detached)
        {
            window.PrefersTab = !detached;
            if (detached)
                KeepTabPlacement(window.ShowDetached);
            else
                MoveSessionToHost(window, _sessionTabs);
        }
        else
            ActivateSession(window);
        if (credentials is { } supplied)
            window.StartInitialWithCredentials(supplied);
        else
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
        if (!window.PrefersTab || window.IsFullScreen)
        {
            KeepTabPlacement(window.ShowDetached);
            return;
        }
        MoveSessionToHost(window, currentHost ?? _sessionTabs);
    }

    private async void SetClipboardTarget(SessionWindow current, bool remoteInput)
    {
        if (_keepTabPlacement || _detachedWindows.Applying || _closing || !current.HasConnection)
            return;
        if (_clipboardTarget == current)
        {
            if (remoteInput)
            {
                if (_clipboardTargetActive) current.ResumeClipboardSync();
            }
            else
            {
                _clipboardSelection++;
                _clipboardTargetActive = true;
                _clipboardHandoff = null;
            }
            return;
        }

        var previous = _clipboardTarget;
        Task? pending = _clipboardHandoff;
        bool forward = remoteInput && current.AutomaticClipboardEnabled &&
            (pending is not null || _clipboardTargetActive &&
                previous is { HasConnection: true, AutomaticClipboardEnabled: true });
        int selection = ++_clipboardSelection;
        _clipboardTarget = current;
        _clipboardTargetActive = !forward;
        _clipboardHandoff = forward
            ? pending ?? previous!.DeactivateClipboardSyncAsync(CanFinishHandoff)
            : null;
        if (_clipboardHandoff is { } handoff)
            await handoff;
        else if (previous is not null)
            await previous.DeactivateClipboardSyncAsync(null);

        if (_clipboardSelection != selection || _clipboardTarget != current)
            return;
        _clipboardHandoff = null;
        _clipboardTargetActive = true;
        if (remoteInput && !_closing && !current.IsDisposed && current.CanUseClipboardPresentation)
            current.ResumeClipboardSync(forward);

        bool CanFinishHandoff() => !_closing && !_clipboardTargetActive &&
            _clipboardTarget is { IsDisposed: false, CanUseClipboardPresentation: true, AutomaticClipboardEnabled: true };
    }

    private void MarkConnected(Guid id)
    {
        _focusRelease.Refresh();
        if (_profiles.Find(profile => profile.Id == id) is Profile current)
        {
            if (_active.TryGetValue(id, out var window))
            {
                current = WithWindowPlacement(current, window);
                if (MatchesRegistration(window, current)) current = RememberMethod(current, ConnectionMethod.Rdp);
            }
            SaveProfile(current with { LastConnectedAt = DateTimeOffset.UtcNow }, reportSuccess: false);
        }
    }

    private static Profile WithWindowPlacement(Profile current, SessionWindow window)
    {
        if (!current.RememberLastConnection || window.Registration is not { } registration ||
            !SameRegistration(registration, current) || current.LastWindowDetached == !window.IsInMainWindow)
            return current;
        return current with { LastWindowDetached = !window.IsInMainWindow };
    }

    private void RememberWindowPlacement(SessionWindow window)
    {
        if (!window.HasConnection || _closing || _exitInProgress ||
            _profiles.Find(p => p.Id == window.ProfileId) is not { } current) return;
        var updated = WithWindowPlacement(current, window);
        if (!ReferenceEquals(current, updated)) SaveProfile(updated, reportSuccess: false);
    }

    private bool SaveDefaults(Guid id, SessionOptions options)
    {
        return _profiles.Find(profile => profile.Id == id) is Profile current && SaveProfile(current with { Options = options });
    }

    private bool RememberAppliedConnection(Profile registration, SessionOptions before, SessionOptions applied,
        MonitorSelection? selection, bool? automatic)
    {
        Profile? current = _profiles.Find(profile => profile.Id == registration.Id);
        if (current is null || !current.RememberLastConnection || !SameRegistration(registration, current))
            return true;

        var options = current.Options;
        var inherited = current.InheritFromGroup;
        bool sizeChanged = automatic == false || before.Width != applied.Width || before.Height != applied.Height ||
            before.LockAspectRatio != applied.LockAspectRatio;
        if (sizeChanged)
            options = options with { Width = applied.Width, Height = applied.Height, LockAspectRatio = applied.LockAspectRatio };
        if (sizeChanged || automatic.HasValue)
            inherited &= ~InheritedSettings.Resolution;
        if (before.Microphone != applied.Microphone)
        {
            options = options with { Microphone = applied.Microphone };
            inherited &= ~InheritedSettings.Microphone;
        }
        if (before.Speaker != applied.Speaker || before.RemoteSpeaker != applied.RemoteSpeaker)
        {
            options = options with { Speaker = applied.Speaker, RemoteSpeaker = applied.RemoteSpeaker };
            inherited &= ~InheritedSettings.Speaker;
        }
        if (before.ShrinkToFit != applied.ShrinkToFit || before.EnlargeToFit != applied.EnlargeToFit)
        {
            options = options with { ShrinkToFit = applied.ShrinkToFit, EnlargeToFit = applied.EnlargeToFit };
            inherited &= ~InheritedSettings.Scaling;
        }
        var monitors = selection ?? current.Monitors;
        if (sizeChanged && selection is null && monitors is { Mode: MonitorMode.Single, Layout: { } layout })
        {
            var screen = layout.Screens[0] with { Resolution = new(options.Width, options.Height), LockAspectRatio = options.LockAspectRatio };
            monitors = monitors with { Layout = layout with { Screens = [screen] } };
        }
        var updated = current with { Options = options, Monitors = monitors,
            InheritFromGroup = inherited, AutomaticResolution = automatic ?? current.AutomaticResolution };
        return (updated with { Monitors = current.Monitors }) == current && monitors.Matches(current.Monitors) ||
            SaveProfile(updated, reportSuccess: false);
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
                page.Text = caption;
                page.ToolTipText = window.HasConnectionFailure ? window.ConnectionFailureText : caption;
                page.Parent?.Invalidate();
                if (window.HasConnectionFailure)
                    ShowFailure($"「{window.ProfileName}」{window.ConnectionFailureText}");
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
        Profile registered = managed is null || managed.UsesDualMonitor ? target :
            _profiles.Find(item => item.Id == managed.ProfileId) ?? managed.Registration ?? target;
        string account = registered.UserName.Length == 0 ? "接続時に入力" : registered.UserName;
        string accounts = $"登録アカウント　{account}";
        if (managed?.RequestedRdpAccount is { } requested)
            accounts += $"\n今回RDPに指定したアカウント　{requested}";
        string mode = managed?.Status ?? (external is null ? "未接続" : "標準RDPを取り込み中");
        string settings = managed is null ? "登録設定" : "今回の接続設定";
        string route = target.GatewayHost.Length == 0 ? "" : $"\nRD Gateway　{target.GatewayHost}";
        var monitors = managed?.Target.Monitors ?? external?.Monitors ?? target.Monitors;
        string details = $"{target.Name}　（{mode}）\n接続先　{target.Address}{route}\n{accounts}\nモニター　{FullScreenDestinationEditor.Describe(monitors)}\n\n{settings}\n{TemplateDetails(options)}";
        Form owner = ActiveForm ?? this;
        using var dialog = new NoticeDialog(details, workingArea: Screen.FromControl(owner).WorkingArea)
            { Text = WindowTitle.Create("接続情報") };
        string transport = managed is null ? external is null ? "未接続" : "Windows標準RDP（mstsc）を取り込み" :
            managed.UsesDualMonitor ? "RdpManager内の複数画面・録画対応（IronRDP接続部品）" :
            managed.HasConnection ? "アプリ内1画面（Windows RDPコントロール）" : "アプリ内（未接続）";
        Button? copy = null;
        copy = dialog.AddAction("AI用にコピー",
            "不具合の相談用に、接続方式・設定・切断理由・手元の環境をコピーします。アドレスやアカウントは種別のみをコピーします。", () =>
            {
                var latest = ReadLatestFailure(registered.Id, out bool unavailable);
                string text = AiDiagnosticReport.Create(new(target, mode, transport,
                    managed is { HasConnection: true } ? managed.DesktopSize : null, monitors, options,
                    managed?.DisconnectDetail, latest, unavailable));
                try
                {
                    _profileClipboard.Write(text);
                    copy!.Text = "コピーしました";
                }
                catch (ExternalException ex)
                {
                    ShowFailure($"クリップボードにコピーできません。{ex.Message}");
                }
            });
        dialog.ShowDialog(owner);
    }
}
