using System.ComponentModel;
using RdpManager.Core;
using RdpManager.Windows;

namespace RdpManager;

internal sealed partial class MainForm
{
    private void OpenOfficial(Profile profile)
    {
        if (_closing || _exitInProgress)
            return;
        if (_profiles.Find(item => item.Id == profile.Id) is { } saved)
            profile = profile with { Host = saved.Host, Port = saved.Port, UserName = saved.UserName, GatewayHost = saved.GatewayHost };
        if (SharedView(profile.Id) is not null)
        {
            ShowFailure("LAN 画面共有の通信を終了してから RDP に接続してください。再接続待ちの場合は「待機を終了」を選びます。");
            return;
        }
        if (RejectLocalTarget(profile)) return;
        var endpoint = Endpoint(profile);
        if (_launchingOfficial.ContainsKey(endpoint) || !_opening.Add(endpoint))
            return;
        try
        {
            if (FindExternal(profile) is { } external)
            {
                OpenOriginal(external);
                return;
            }
            if (_tiles.Any(tile => tile.Managed is null && tile.IsAlive &&
                _profiles.Any(item => item.Id == tile.ProfileId && Endpoint(item) == endpoint)))
            {
                ShowFailure("同じPCへの別の標準RDP接続が開いています。その接続を閉じてから開き直してください。");
                return;
            }
            var current = FindManaged(profile)?.ProfileName ?? OtherConnectionAt(profile);
            if (current is not null && !NoticeDialog.Confirm(this, $"「{current}」の現在の接続を切断し、公式RDPで開きますか？"))
                return;

            using var launch = new OfficialRdpLaunch(_store.DataDirectory, profile);
            if (!CloseManagedAt(endpoint, profile.Id))
                return;
            StartOfficial(profile, launch);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or Win32Exception or InvalidOperationException)
        {
            using var notice = new NoticeDialog($"公式RDPを開けません。{ex.Message}");
            notice.ShowDialog(this);
        }
        finally
        {
            _opening.Remove(endpoint);
        }
    }

    private void StartOfficial(Profile profile, OfficialRdpLaunch launch)
    {
        _launchingOfficial.Add(Endpoint(profile), (profile, launch.Start()));
        RecordHistory(profile.Id, "公式RDPを起動", profile.GatewayHost.Length > 0 ? $"RD Gateway　{profile.GatewayHost}" : "");
        UpdateProfileActions();
        _status.Text = "公式RDPを起動しました。";
    }

    private void CollectOfficialWindows()
    {
        if (_launchingOfficial.Count == 0)
            return;
        var windows = DesktopWindows.FindRdpWindows().ToLookup(window => window.ProcessId);
        bool changed = false;
        foreach (var (endpoint, launch) in _launchingOfficial.ToArray())
        {
            if (windows[launch.ProcessId].FirstOrDefault() is ExternalWindow window)
            {
                var tile = _tiles.FirstOrDefault(item => item.Handle == window.Handle && item.ProcessId == window.ProcessId);
                if (tile is null)
                {
                    tile = new SessionTile { Handle = window.Handle, ProcessId = window.ProcessId, Caption = launch.Profile.Name };
                    _tiles.Add(tile);
                }
                tile.ProfileId ??= launch.Profile.Id;
                tile.Monitors = launch.Profile.Monitors;
                // For external mstsc the observable milestone is its RDP session window, not process start.
                if (_profiles.Find(p => p.Id == launch.Profile.Id) is { } current &&
                    SameRegistration(current, launch.Profile) && current.RememberLastConnection &&
                    current.LastMethod != ConnectionMethod.Rdp)
                    SaveProfile(RememberMethod(current, ConnectionMethod.Rdp), reportSuccess: false);
            }
            else if (DesktopWindows.IsRemoteDesktopProcess(launch.ProcessId))
            {
                continue;
            }
            changed |= _launchingOfficial.Remove(endpoint);
        }
        if (changed)
            RefreshTiles();
    }

    private SessionTile? FindExternal(Profile profile) =>
        _tiles.FirstOrDefault(tile => tile.Managed is null && tile.ProfileId == profile.Id && tile.IsAlive);

    private async Task AttachExternalAsync()
    {
        if (_closing || _exitInProgress)
            return;
        IEnumerable<ExternalWindow> Candidates() => DesktopWindows.FindRdpWindows()
            .Where(window => !_tiles.Any(tile => tile.Handle == window.Handle && tile.ProcessId == window.ProcessId))
            .OrderBy(window => window.Title, StringComparer.CurrentCultureIgnoreCase);

        using var picker = new ListPicker<ExternalWindow>("RDP取込", Candidates(), window => window.Title, Candidates);
        if (picker.ShowDialog(this) != DialogResult.OK)
            return;
        foreach (ExternalWindow selected in picker.Selection)
        {
            if (_closing || _exitInProgress || IsDisposed) return;
            if (!DesktopWindows.IsRdpWindow(selected.Handle, selected.ProcessId) ||
                _tiles.Any(tile => tile.Handle == selected.Handle && tile.ProcessId == selected.ProcessId))
                continue;
            var settings = await Task.Run(() => RunningRdpSettings.Read(selected));
            if (!_closing && !_exitInProgress && !IsDisposed)
                await ImportRunningWindowAsync(selected, settings);
        }
    }

    private async Task ImportRunningWindowAsync(ExternalWindow selected, RunningRdpSettings settings)
    {
        bool Available() => DesktopWindows.IsRdpWindow(selected.Handle, selected.ProcessId) &&
            !_tiles.Any(t => t.Handle == selected.Handle && t.ProcessId == selected.ProcessId);
        if (!Available()) return;
        Profile? Match(Profile value) => _profiles.FirstOrDefault(p => Endpoint(p) == Endpoint(value) &&
            p.UserName.Equals(value.UserName, StringComparison.OrdinalIgnoreCase) &&
            p.Name.Equals(value.Name, StringComparison.OrdinalIgnoreCase));

        var seed = settings.Profile with { Group = SelectedGroup ?? "" };
        if (Match(seed) is { } previous)
            seed = seed with { Group = previous.Group, Tags = previous.Tags, Favorite = previous.Favorite,
                WakeMac = previous.WakeMac, WakeBroadcast = previous.WakeBroadcast };
        Profile? saved = null;
        string? SaveImported(Profile value)
        {
            if (!Available()) return "対象のウィンドウが終了したか、すでに取り込まれています。";
            if (Match(value) is { } existing)
            {
                if (!NoticeDialog.Confirm(ActiveForm ?? this, $"「{existing.Name}」は登録済みです。表示中の設定で登録を更新しますか？"))
                    return "既存の登録を残して追加するには、表示名を変更してください。";
                value = value with { Id = existing.Id, LastConnectedAt = existing.LastConnectedAt };
            }
            if (!SaveProfile(value)) return _catalogSaveError ?? "接続先を保存できませんでした。";
            saved = value;
            return null;
        }
        using var editor = new ProfileEditor(seed, save: SaveImported, isNew: true, resolutions: _resolutions,
            importSource: $"{selected.Title}\n{settings.Source}\n再接続には表示した接続先と接続経路を使用します。認証は Windows が行います。");
        if (editor.ShowDialog(this) != DialogResult.OK || saved is null) return;
        if (!Available())
        {
            ShowFailure($"「{saved.Name}」を登録しました。元のウィンドウの状態が変わったため、一覧から接続してください。");
            return;
        }
        var tile = new SessionTile
        {
            Handle = selected.Handle, ProcessId = selected.ProcessId, Caption = saved.Name, ProfileId = saved.Id,
            Monitors = settings.Profile.Monitors
        };
        _tiles.Add(tile);
        RefreshCatalog(saved.Id);
        _status.Text = $"「{saved.Name}」を登録しました。";
        if (editor.ReconnectAfterImport)
            await OpenManagedAsync(saved, external: tile);
    }

    private bool ShowExternalTab(SessionTile tile) =>
        !tile.DetachedByUser && !tile.Monitors.UsesStandardFullScreen &&
        MoveExternalToHost(tile, FindExternalTab(tile)?.Parent as TabControl ?? _sessionTabs);

    private bool MoveExternalToHost(SessionTile tile, TabControl host, TabPage? placement = null)
    {
        if (host.IsDisposed || tile.Managed is not null || tile.Monitors.UsesStandardFullScreen || !_tiles.Contains(tile) ||
            !DesktopWindows.IsRdpWindow(tile.Handle, tile.ProcessId))
            return false;
        ExternalRdpPage? page = FindExternalTab(tile);
        if (page is not null)
        {
            PlacePage(page, host, placement);
            ShowHostedPage(host, page);
            return true;
        }

        page = new ExternalRdpPage(tile);
        page.SetDesktopBackground(Ui.DesktopBackground(_global.DesktopBackgroundRgb));
        _externalPages.Add(tile, page);
        WatchConnectionMenu(page.DockGrip, tile, menu => AddExternalPageCommands(menu, tile));
        WatchPageDrop(page);
        PlacePage(page, host, placement);
        ShowHostedPage(host, page);
        if (!page.TryAttach())
        {
            RemoveSessionTab(page);
            ShowFailure("このRDPウィンドウを結合できません。元のウィンドウを使用します。");
            return false;
        }
        tile.IsHosted = true;
        tile.DetachedByUser = false;
        page.FocusLocally();
        RefreshTiles();
        return true;
    }

    private ExternalRdpPage? FindExternalTab(SessionTile tile) =>
        _externalPages.GetValueOrDefault(tile);

    private bool RestoreExternalTab(SessionTile tile, bool activate = false)
    {
        if (FindExternalTab(tile) is not ExternalRdpPage page)
            return true;
        if (!page.Release())
        {
            using var notice = new NoticeDialog("元のRDPウィンドウに戻せませんでした。標準RDPの状態を確認してください。");
            notice.ShowDialog(this);
            return false;
        }
        bool bringToFront = activate && !page.RestoresMinimized && tile.PlacementBeforeActivation is null;
        tile.IsHosted = false;
        tile.DetachedByUser = true;
        RemoveSessionTab(page);
        RefreshTiles();
        if (bringToFront && tile.IsAlive)
            DesktopWindows.BringVisibleToFront(tile.Handle);
        return true;
    }

    private void ShowOriginalWindow(SessionTile tile)
    {
        if (tile.IsMinimized)
            tile.PlacementBeforeActivation ??= DesktopWindows.GetPlacement(tile.Handle);
        if (!DesktopWindows.Activate(tile.Handle))
            ShowFailure($"「{tile.Caption}」を前面に出せません。タスクバーから選んでください。");
    }

    private void OpenOriginal(SessionTile tile)
    {
        if (tile.IsAlive && RestoreExternalTab(tile))
            ShowOriginalWindow(tile);
    }

    private Profile? ChooseProfile()
    {
        if (_profiles.Count == 0)
        {
            _status.Text = "先に接続先一覧でPCを登録してください。";
            return null;
        }
        using var picker = new ListPicker<Profile>("接続先と利用アカウント", _profiles.OrderBy(profile => profile.Name),
            profile => $"{profile.Name}   {profile.Host}   {profile.UserName}");
        return picker.ShowDialog(this) == DialogResult.OK ? picker.Selected : null;
    }

    private void Associate(SessionTile tile)
    {
        if (ChooseProfile() is not Profile profile)
            return;
        if (!_tiles.Contains(tile) || !tile.IsAlive)
            return;
        if (FindExternal(profile) is SessionTile existing && existing != tile)
        {
            ShowFailure("この接続先には別の公式RDPウィンドウが関連付けられています。");
            return;
        }
        tile.ProfileId = profile.Id;
        tile.Caption = profile.Name;
        if (FindExternalTab(tile) is ExternalRdpPage page)
        {
            page.Text = tile.Caption;
            (page.FindForm() as SessionGroupWindow)?.RefreshTitle();
        }
        RefreshTiles();
    }

    private async Task EditExternalDisplaysAsync(SessionTile tile, Profile profile)
    {
        var opening = tile.Monitors.UsesStandardFullScreen ? tile.Monitors : profile.Monitors;
        using var editor = new FullScreenDestinationEditor(opening, profile.Options, _resolutions) { GatewayConfigured = profile.GatewayHost.Length > 0 };
        if (editor.ShowDialog(this) != DialogResult.OK || _closing)
            return;
        var selected = editor.SelectionResult;
        if (tile.Monitors.UsesStandardFullScreen && selected.Matches(tile.Monitors))
            return;
        var options = profile.Options;
        if (editor.LayoutResult is { } layout)
            options = options with { Width = editor.SelectedResolution.Width, Height = editor.SelectedResolution.Height,
                LockAspectRatio = layout.RatioLocks[0] };
        await OpenManagedAsync(profile with { Monitors = selected }, options, external: tile, reconnect: true,
            confirmExternal: true, monitorChange: $"画面構成　{FullScreenDestinationEditor.Describe(opening)} → {FullScreenDestinationEditor.Describe(selected)}");
    }

    private async void ReopenExternal(SessionTile tile)
    {
        Profile? profile = _profiles.Find(item => item.Id == tile.ProfileId) ?? ChooseProfile();
        if (profile is null)
            return;
        string user = profile.UserName.Length == 0 ? "次の画面で入力" : profile.UserName;
        string detail = profile.Monitors.UsesStandardFullScreen
            ? "現在のRDPを閉じ、指定したモニターで標準RDPを開きます。"
            : "元の公式RDPを閉じてからアプリ管理の接続を開きます。";
        using var editor = new SessionOptionsEditor($"{profile.Name}　{profile.Host}　{user}\n{detail}", profile.Options, resolutions: _resolutions);
        if (editor.ShowDialog(this) == DialogResult.OK)
            await OpenManagedAsync(profile, editor.Result, editor.SaveDefault, tile, confirmExternal: true);
    }

    private async Task<bool> CloseExternalAsync(SessionTile tile)
    {
        if (!RestoreExternalTab(tile))
            return false;
        if (tile.IsAlive)
        {
            DesktopWindows.Activate(tile.Handle);
            if (DesktopWindows.RequestRdpClose(tile.Handle, tile.ProcessId))
            {
                _status.Text = $"「{tile.Caption}」の終了を待っています。標準RDPに切断確認が出た場合は応答してください。";
                long deadline = Environment.TickCount64 + 30000;
                while (tile.IsAlive && !_closing && Environment.TickCount64 < deadline)
                    await Task.Delay(100);
            }
        }
        if (_closing || IsDisposed)
            return false;
        if (tile.IsAlive)
        {
            ShowFailure($"「{tile.Caption}」を閉じられませんでした。公式RDPの画面を確認してください。");
            return false;
        }
        if (_tiles.Remove(tile))
            RefreshTiles();
        return true;
    }

    private void Detach(SessionTile tile)
    {
        bool wasHosted = tile.IsHosted;
        if (wasHosted && !RestoreExternalTab(tile, activate: true))
            return;
        if (!_tiles.Remove(tile))
            return;
        RefreshTiles();
        if (tile.Managed is { } managed && tile.IsAlive)
        {
            if (managed.PrefersTab)
                SeparateSession(managed);
            else
                KeepTabPlacement(managed.ShowDetached);
        }
        else if (tile.IsAlive)
        {
            bool restored = RestoreExternalPlacement(tile);
            if (!wasHosted && tile.PlacementBeforeActivation is null && !tile.IsMinimized)
                DesktopWindows.Activate(tile.Handle);
            if (restored)
                _status.Text = $"「{tile.Caption}」を分離しました。";
            else
                ShowFailure("分離しました。元のウィンドウ位置はタスクバーから調整できます。");
        }
    }

    private static bool RestoreExternalPlacement(SessionTile tile) =>
        tile.PlacementBeforeActivation is not WindowPlacement placement || DesktopWindows.RestorePlacement(tile.Handle, placement);
}
