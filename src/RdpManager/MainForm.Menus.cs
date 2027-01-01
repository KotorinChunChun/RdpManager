using RdpManager.Core;
using RdpManager.Windows;

namespace RdpManager;

internal sealed partial class MainForm
{
    private void ShowSessionPageMenu(TabControl tabs, TabPage page, Point point)
    {
        var menu = NewMenu();
        if (page.Tag is SessionWindow window)
            AddManagedCommands(menu, window);
        else if (page is ExternalRdpPage external)
            AddExternalPageCommands(menu, external.Tile);
        if (menu.Items.Count == 0)
            return;
        ArrangeTabMenu(menu);
        // Keys typed while the desktop has the focus go to the remote PC, and an active IME takes letters.
        // The tabs hold the focus without an IME while the menu is open.
        nint focus = NativeInput.GetFocus();
        tabs.Focus();
        nint handle = tabs.Handle;
        nint ime = NativeInput.ImmAssociateContext(handle, 0);
        menu.Closed += (_, _) =>
        {
            if (tabs.IsDisposed)
                return;
            if (tabs.IsHandleCreated && tabs.Handle == handle)
                NativeInput.ImmAssociateContext(handle, ime);
            if (tabs.Focused && focus != 0)
                NativeInput.FocusInputWindow(focus);
        };
        menu.Show(tabs, point);
    }

    private static readonly (string Name, char Key)[][] TabMenuGroups =
    [
        [("切断", 'D'), ("中止", 'D'), (SessionWindow.StopReconnectCommand, 'D'),
            ("再接続", 'R'), (SessionWindow.CredentialRetryCommand, 'R'), (SessionWindow.CredentialEntryCommand, 'U'),
            ("WebRTC画面共有", 'W'), ("WebRTC画面共有を管理", 'W')],
        [("結合先", 'M'), ("分離", 'T'), ("右側に表示", 'V'), ("左側に表示", 'V'),
            ("メインウィンドウに格納", 'G'), ("一覧から分離", 'Y')],
        [("操作する", 'A'), ("設定", 'S'), ("設定を変えて開き直す", 'S'), ("公式RDPで開く", 'O'),
            ("画面構成・表示先", 'E'), ("接続先を関連付け", 'K')],
        [("ファイル転送の設定", 'F'), ("ファイル転送を中止", 'X'), ("ファイルのドロップコピー", 'C'),
            ("補助プログラムの状態", 'P'), ("RDP通信の圧縮", 'Z'), ("クリップボード", 'B'), ("クリップボードを使えない理由", 'Q')],
        [("接続情報", 'I'), ("接続履歴", 'H'), ("接続診断", 'N'), ("通信ログ", 'L')]
    ];

    private static void ArrangeTabMenu(ContextMenuStrip menu)
    {
        var original = menu.Items.Cast<ToolStripItem>().ToList();
        menu.Items.Clear();
        foreach (var group in TabMenuGroups)
        {
            SeparateMenuItems(menu);
            foreach (var (name, key) in group)
            {
                if (original.Find(item => item.Text == name) is not { } item) continue;
                original.Remove(item);
                item.Text = $"{name}(&{key})";
                menu.Items.Add(item);
            }
        }
        SeparateMenuItems(menu);
        foreach (var item in original)
        {
            if (item is ToolStripSeparator) item.Dispose();
            else menu.Items.Add(item);
        }
        if (menu.Items.Count > 0 && menu.Items[^1] is ToolStripSeparator end) end.Dispose();
    }

    private void WatchConnectionMenu(Button button, object session, Action<ContextMenuStrip> configure)
    {
        _tabDrag.WatchSource(button, _ => session, TearOffSessionTab);
        button.Click += (_, _) =>
        {
            Control anchor = (button as ToolbarButton)?.CommandAnchor ?? button;
            Open(anchor, new Point(0, anchor.Height));
        };
        button.MouseUp += (_, e) =>
        {
            if (e.Button == MouseButtons.Right)
                Open(button, e.Location);
        };

        void Open(Control anchor, Point point)
        {
            var menu = NewMenu();
            configure(menu);
            menu.Show(anchor, point);
        }
    }

    private void ShowEntryMenu(ConnectionEntry entry, Control owner, Point point)
    {
        if (entry.Profile is Profile profile)
        {
            ShowProfileMenu(profile, owner, point, entry.Session);
            return;
        }
        if (entry.Session is not { IsAlive: true } tile)
            return;
        var menu = NewMenu();
        if (tile.Managed is SessionWindow managed)
        {
            AddManagedCommands(menu, managed, transientTile: tile);
        }
        else
        {
            AddExternalCommands(menu, tile);
        }
        if (tile.Managed is null)
            AddExternalClosing(menu, tile);
        menu.Show(owner, owner.PointToClient(point));
    }

    private void AddExternalCommands(ContextMenuStrip menu, SessionTile tile, Profile? profile = null)
    {
        AddHostCommands(menu, tile);
        SeparateMenuItems(menu);
        menu.Items.Add("操作する", null, (_, _) => ActivateTile(tile));
        menu.Items.Add("公式RDPで開く", null, (_, _) => OpenOriginal(tile));
        menu.Items.Add("設定を変えて開き直す", null, (_, _) => ReopenExternal(tile));
        if ((profile ?? _profiles.Find(item => item.Id == tile.ProfileId)) is { } displayTarget)
            menu.Items.Add("画面構成・表示先", null, async (_, _) => await EditExternalDisplaysAsync(tile, displayTarget));
        if (profile is not null)
            menu.Items.Add("再接続", null, async (_, _) => await OpenManagedAsync(profile, external: tile,
                reconnect: true, confirmExternal: true));
        if ((profile ?? _profiles.Find(item => item.Id == tile.ProfileId)) is { } loginTarget)
            menu.Items.Add(SessionWindow.CredentialEntryCommand, null, async (_, _) => await OpenWithNewCredentialsAsync(loginTarget,
                menu.SourceControl?.FindForm()));
        menu.Items.Add("接続先を関連付け", null, (_, _) => Associate(tile));
        if ((profile ?? _profiles.Find(p => p.Id == tile.ProfileId)) is { } target)
        {
            SeparateMenuItems(menu);
            menu.Items.Add("接続情報", null, (_, _) => ShowConnectionInfo(target, external: tile));
            menu.Items.Add("接続履歴", null, (_, _) => ShowHistory(target));
            menu.Items.Add("接続診断", null, (_, _) => Diagnose(target));
            menu.Items.Add("通信ログ", null, (_, _) => ShowNetworkLog(target.Name, [target]));
        }
    }

    private void AddExternalClosing(ContextMenuStrip menu, SessionTile tile)
    {
        SeparateMenuItems(menu);
        menu.Items.Add("一覧から分離", null, (_, _) => Detach(tile));
        menu.Items.Add("切断", null, async (_, _) =>
        {
            if (NoticeDialog.ConfirmDisconnect(menu.SourceControl?.FindForm() ?? this, tile.Caption))
                await CloseExternalAsync(tile);
        });
    }

    private void AddExternalPageCommands(ContextMenuStrip menu, SessionTile tile)
    {
        AddExternalCommands(menu, tile);
        AddExternalClosing(menu, tile);
    }

    private ContextMenuStrip NewMenu()
    {
        _tileMenu?.Dispose();
        _tileMenu = new ContextMenuStrip { Font = Ui.Body };
        return _tileMenu;
    }

    private static void SeparateMenuItems(ContextMenuStrip menu)
    {
        if (menu.Items.Count > 0 && menu.Items[^1] is not ToolStripSeparator)
            menu.Items.Add(new ToolStripSeparator());
    }

    private void AddManagedCommands(ContextMenuStrip menu, SessionWindow window, Profile? profile = null, SessionTile? transientTile = null)
    {
        AddHostCommands(menu, window);
        SeparateMenuItems(menu);
        menu.Items.Add("操作する", null, (_, _) => ActivateSession(window));
        menu.Items.Add("設定", null, (_, _) => { ActivateSession(window); window.EditSettings(); });
        if (window.IsAwaitingCredentials)
        {
            menu.Items.Add(SessionWindow.CredentialRetryCommand, null, async (_, _) => await EnterCredentials());
        }
        else if (!window.IsAutomaticReconnectPending)
        {
            menu.Items.Add("再接続", null, async (_, _) =>
            {
                if ((profile ?? _profiles.Find(item => item.Id == window.ProfileId)) is { } saved)
                    await OpenManagedAsync(saved, reconnect: true);
                else
                {
                    ActivateSession(window);
                    window.ReconnectFromMenu();
                }
            });
        }
        if (!window.IsAwaitingCredentials)
            menu.Items.Add(SessionWindow.CredentialEntryCommand, null, async (_, _) => await EnterCredentials());
        menu.Items.Add("公式RDPで開く", null, (_, _) => OpenOfficial(window.OfficialProfile));

        async Task EnterCredentials()
        {
            if ((profile ?? _profiles.Find(item => item.Id == window.ProfileId)) is { } saved)
                await OpenWithNewCredentialsAsync(saved, menu.SourceControl?.FindForm());
            else
            {
                ActivateSession(window);
                window.ConnectWithNewCredentials();
            }
        }
        if (window.CanShareWebRtc)
        {
            SeparateMenuItems(menu);
            menu.Items.Add(window.IsWebRtcSharing ? "WebRTC画面共有を管理" : "WebRTC画面共有", null, (_, _) =>
            {
                ActivateSession(window);
                window.ShowWebRtcShare();
            });
        }
        if (window.HasConnection)
            menu.Items.Add("ファイル転送の設定", null, (_, _) => { ActivateSession(window); window.ShowTransferSettings(); });
        if (window.HasConnection && !window.UsesDualMonitor)
        {
            menu.Items.Add("ファイルのドロップコピー", null, (_, _) =>
            {
                ActivateSession(window);
                window.ShowFileDropWindow();
            });
            menu.Items.Add("補助プログラムの状態", null, async (_, _) => await window.ShowRemoteHelperStatusAsync());
            menu.Items.Add("RDP通信の圧縮", null, (_, _) =>
            {
                ActivateSession(window);
                window.ShowCompressionSettings();
            });
        }
        if (window.ClipboardUnavailableReason is not null)
        {
            menu.Items.Add("クリップボードを使えない理由", null, (_, _) =>
            {
                ActivateSession(window);
                window.ShowClipboardUnavailableReason();
            });
        }
        if (window.IsTransferringClipboardFile)
            menu.Items.Add("ファイル転送を中止", null, (_, _) => window.CancelClipboardTransfer());
        if (window.CanTransferClipboard)
        {
            var clipboard = new ToolStripMenuItem("クリップボード");
            clipboard.DropDownItems.Add("手元から接続先へ", null, async (_, _) =>
            {
                ActivateSession(window);
                await window.TransferClipboardAsync(toRemote: true);
            });
            clipboard.DropDownItems.Add("接続先から手元へ", null, async (_, _) =>
            {
                ActivateSession(window);
                await window.TransferClipboardAsync(toRemote: false);
            });
            menu.Items.Add(clipboard);
        }
        SeparateMenuItems(menu);
        menu.Items.Add("接続情報", null, (_, _) => ShowConnectionInfo(window.OfficialProfile, window));
        menu.Items.Add("接続履歴", null, (_, _) => ShowHistory(profile ?? window.Target, menu.SourceControl?.FindForm()));
        menu.Items.Add("接続診断", null, (_, _) => Diagnose(profile ?? window.Target));
        menu.Items.Add("通信ログ", null, (_, _) =>
        {
            Profile target = profile ?? window.Target;
            ShowNetworkLog(target.Name, [target]);
        });
        if (profile is null)
            AddManagedClosing(menu, window, transientTile);
    }

    private static void OrderDetachedMenu(ContextMenuStrip menu)
    {
        var original = menu.Items.Cast<ToolStripItem>().ToList();
        menu.Items.Clear();
        Move("結合先", "メインウィンドウに格納");
        SeparateMenuItems(menu);
        Move("再接続", SessionWindow.CredentialRetryCommand, SessionWindow.CredentialEntryCommand, "WebRTC画面共有", "WebRTC画面共有を管理", "切断", SessionWindow.StopReconnectCommand);
        SeparateMenuItems(menu);
        foreach (var item in original)
        {
            if (item is ToolStripSeparator) { SeparateMenuItems(menu); item.Dispose(); }
            else if (item.Text == "操作する") item.Dispose();
            else menu.Items.Add(item);
        }
        if (menu.Items.Count > 0 && menu.Items[^1] is ToolStripSeparator end) end.Dispose();

        void Move(params string[] names)
        {
            foreach (string name in names)
            {
                var item = original.FirstOrDefault(candidate => candidate.Text == name);
                if (item is null) continue;
                original.Remove(item);
                menu.Items.Add(item);
            }
        }
    }

    private void AddManagedClosing(ContextMenuStrip menu, SessionWindow window, SessionTile? transientTile = null)
    {
        SeparateMenuItems(menu);
        if (!window.IsInMainWindow)
            menu.Items.Add("メインウィンドウに格納", null, (_, _) => window.HidePresentation());
        if (transientTile is not null)
            menu.Items.Add("一覧から分離", null, (_, _) => Detach(transientTile));
        menu.Items.Add(window.IsAwaitingCredentials ? "中止" :
            window.IsAutomaticReconnectPending ? SessionWindow.StopReconnectCommand : "切断",
            null, (_, _) => window.RequestDisconnect(menu.SourceControl?.FindForm() ?? this));
    }

    private void AddHostCommands(ContextMenuStrip menu, object item)
    {
        if (item is SessionTile external && external.Monitors.UsesStandardFullScreen)
            return;
        var current = FindSessionPage(item)?.Parent as TabControl;
        if (current is not null)
            menu.Items.Add("分離", null, (_, _) => SeparateSession(item));
        var destinations = new ToolStripMenuItem("結合先");
        destinations.DropDownItems.Add("新規ウィンドウ", null, (_, _) =>
        {
            var group = CreateFloatingGroup();
            if (!MoveSessionToHost(item, group.Tabs))
                CloseEmptyHost(group.Tabs);
        });
        if (current != _sessionTabs)
            destinations.DropDownItems.Add("メインウィンドウ", null, (_, _) => MoveSessionToHost(item, _sessionTabs));
        foreach (var group in _floatingGroups.Where(group => !group.Panes.ContainsHost(current) && group.Panes.Count > 0))
            destinations.DropDownItems.Add(group.GroupName, null, (_, _) => MoveSessionToHost(item, group.Panes.ActiveTabs));
        foreach (var window in _active.Values.Where(window => window != item && !window.IsDisposed && !_pages.ContainsKey(window)))
            destinations.DropDownItems.Add(window.ProfileName, null, (_, _) => MergeWithSession(item, window));
        foreach (var tile in _tiles.Where(tile => tile != item && tile.Managed is null && tile.IsAlive &&
            !tile.Monitors.UsesStandardFullScreen && !_externalPages.ContainsKey(tile)))
            destinations.DropDownItems.Add(tile.Caption, null, (_, _) => MergeWithSession(item, tile));
        menu.Items.Add(destinations);
        if (current?.Parent?.Parent is SessionPanes panes && panes.Count > 1)
        {
            bool onRight = current == panes.RightTabs;
            menu.Items.Add(onRight ? "左側に表示" : "右側に表示", null, (_, _) =>
                MoveSessionToHost(item, onRight ? panes.LeftTabs : panes.RightTabs));
        }
    }

    private void ShowProfileMenu(Profile profile, Control owner, Point point, SessionTile? selectedSession = null)
    {
        var menu = NewMenu();
        var managed = selectedSession is { IsAlive: true } ? selectedSession.Managed : FindManaged(profile);
        var external = selectedSession is { IsAlive: true, Managed: null } ? selectedSession : FindExternal(profile);
        if (SharedView(profile.Id) is { } shared)
        {
            if (shared.WaitingForReconnect)
            {
                menu.Items.Add("再接続", null, (_, _) => shared.RequestReconnect());
                menu.Items.Add("待機を終了", null, (_, _) => shared.EndReturn());
            }
            else
            {
                menu.Items.Add("共有画面を表示", null, (_, _) => { if (!shared.IsDisposed) Present(shared); });
                menu.Items.Add("共有を切断", null, (_, _) => shared.DisconnectSharing()).Enabled = !shared.Leaving;
            }
            menu.Items.Add("接続履歴", null, (_, _) => ShowHistory(profile));
        }
        else if (managed is SessionWindow window)
            AddManagedCommands(menu, window, profile);
        else if (external is not null)
        {
            AddExternalCommands(menu, external, profile);
        }
        else
        {
            menu.Items.Add("接続", null, async (_, _) => await ChooseConnectionAsync(profile));
            menu.Items.Add(SessionWindow.CredentialEntryCommand, null, async (_, _) => await OpenWithNewCredentialsAsync(profile, owner.FindForm()));
            if (profile.WakeMac.Length > 0 && profile.GatewayHost.Length == 0)
                menu.Items.Add("起動して接続", null, async (_, _) => await WakeAndConnectAsync(profile));
            menu.Items.Add("公式RDPで開く", null, (_, _) => OpenOfficial(EffectiveConnection(profile).Profile)).Enabled = !_launchingOfficial.ContainsKey(Endpoint(profile));
            SeparateMenuItems(menu);
            menu.Items.Add("接続情報", null, (_, _) => ShowConnectionInfo(profile));
            menu.Items.Add("接続履歴", null, (_, _) => ShowHistory(profile));
            menu.Items.Add("接続診断", null, (_, _) => Diagnose(profile));
            menu.Items.Add("通信ログ", null, (_, _) => ShowNetworkLog(profile.Name, [profile]));
        }
        SeparateMenuItems(menu);
        menu.Items.Add("撮影履歴", null, async (_, _) =>
        {
            try
            {
                using var dialog = new CaptureHistoryDialog(profile.Name, _captureHistory.Load(profile.Id));
                await SettingsWindow.ShowAsync(this, dialog);
            }
            catch (Exception ex) when (Recording.RecordingSegment.Expected(ex)) { ShowFailure(ex.Message); }
        });
        menu.Items.Add(SessionWindow.OpenLastRecordingLabel, null, (_, _) =>
        {
            try { Windows.ExplorerSelection.OpenRecordingFolder(_lastRecordings, profile.Id); }
            catch (Exception ex) when (Recording.RecordingSegment.Expected(ex))
            {
                ShowFailure($"録画ファイルを開けません。{ex.Message}");
            }
        }).Enabled = _lastRecordings.ExistingFolder(profile.Id) is not null;
        SeparateMenuItems(menu);
        if (owner == _catalog)
            AddBatchCommands(menu, SelectedCatalogEntries());
        if (owner != _catalog || _catalog.SelectedRows.Count < 2)
            AddBatchPickerCommands(menu, profile);
        AddGroupMoveCommand(menu, owner, profile);
        menu.Items.Add("編集", null, (_, _) => EditProfile(profile));
        menu.Items.Add("一括編集", null, (_, _) =>
        {
            HashSet<Guid> targets = owner == _catalog ? SelectedCatalogProfileIds() : [];
            targets.Add(profile.Id);
            EditProfiles(targets);
        }).Enabled = _loadError is null && _profiles.Count > 1;
        menu.Items.Add("複製", null, (_, _) => DuplicateProfile(profile));
        AddProfileClipboardCommands(menu, owner, profile);
        menu.Items.Add(profile.Favorite ? "お気に入りから外す" : "お気に入りに追加", null,
            (_, _) => SaveProfile(profile with { Favorite = !profile.Favorite }));
        if (managed is not null)
            AddManagedClosing(menu, managed);
        else if (external is not null)
            AddExternalClosing(menu, external);
        SeparateMenuItems(menu);
        menu.Items.Add("削除", null, async (_, _) => await DeleteProfileAsync(profile));
        menu.Show(owner, owner.PointToClient(point));
    }
}
