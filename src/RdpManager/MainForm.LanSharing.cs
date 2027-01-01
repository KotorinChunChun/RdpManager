using RdpManager.Core;
using RdpManager.Sharing;

namespace RdpManager;

internal sealed partial class MainForm
{
    private readonly Dictionary<Guid, LanViewerWindow> _lanViewers = [];
    private readonly Button _shareDesktop = Ui.Button("このPCを共有");
    private LanHostWindow? _lanHost;

    private void AddShareButton()
    {
        _shareDesktop.Dock = DockStyle.Right;
        _shareDesktop.AccessibleName = "このPCを共有";
        _toolbarHint.SetToolTip(_shareDesktop, "LAN 内の別の RdpManager に、この PC の画面を共有します。");
        _shareDesktop.Click += (_, _) =>
        {
            if (_closing || _exitInProgress) return;
            if (_lanHost is { IsDisposed: false } existing)
            {
                Present(existing);
                return;
            }
            var host = new LanHostWindow(isTest: _isTest);
            _lanHost = host;
            host.Changed += () =>
            {
                if (!_closing && !IsDisposed)
                    _shareDesktop.Text = host.Sharing ? "画面を共有中" : host.Listening ? "共有受付中" : "このPCを共有";
            };
            host.FormClosed += (_, _) =>
            {
                _lanHost = null;
                if (!_closing && !IsDisposed) _shareDesktop.Text = "このPCを共有";
            };
            host.Show();
        };
        _actionRow.Controls.Add(_shareDesktop);
        LanInputTargets.Register(this, _shareDesktop);
    }

    private static void Present(Form window)
    {
        if (!window.Visible) window.Show();
        if (window.WindowState == FormWindowState.Minimized) window.WindowState = FormWindowState.Normal;
        window.Activate();
    }

    private LanViewerWindow? SharedView(Guid id) =>
        _lanViewers.TryGetValue(id, out var view) && !view.Finished && !view.IsDisposed ? view : null;

    private ConnectionEntry WithSharingStatus(Profile profile, SessionTile? session)
    {
        var viewer = SharedView(profile.Id);
        return new ConnectionEntry(profile, session)
        {
            LanConnected = viewer?.Sharing,
            LanReturnWaiting = viewer?.WaitingForReconnect == true || viewer?.Leaving == true
        };
    }

    private bool HasLanActivity => _lanHost?.Listening == true ||
        _lanViewers.Values.Any(v => !v.Finished && !v.IsDisposed);

    private IEnumerable<string> LanExitTargets()
    {
        if (_lanHost?.Listening == true)
            yield return _lanHost.Sharing ? "・このPCの画面共有" : "・このPCの共有受付";
        foreach (var view in _lanViewers.Values.Where(v => !v.Finished && !v.IsDisposed))
            yield return $"・{view.Target.Name}（{(view.Sharing ? "LAN 画面共有中" :
                view.WaitingForReconnect ? "LAN 画面共有の再接続待ち" : "LAN 画面共有の接続待ち")}）";
    }

    private void CloseLanWindows()
    {
        _lanHost?.Dispose();
        _lanHost = null;
        foreach (var viewer in _lanViewers.Values.ToArray()) viewer.Dispose();
        _lanViewers.Clear();
    }

    private async Task ChooseConnectionAsync(Profile profile)
    {
        if (_closing || _exitInProgress) return;
        profile = _profiles.Find(p => p.Id == profile.Id) ?? profile;
        if (SharedView(profile.Id) is { } existing)
        {
            if (existing.WaitingForReconnect) existing.RequestReconnect();
            else Present(existing);
            return;
        }
        if (RejectLocalTarget(profile) || _opening.Contains(Endpoint(profile)) ||
            _launchingOfficial.ContainsKey(Endpoint(profile))) return;
        if (FindManaged(profile) is { } managed && MatchesRegistration(managed, profile) &&
            (managed.HasConnection || managed.HasPendingConnection))
        {
            ActivateSession(managed);
            return;
        }
        ConnectionMethod method;
        LanInvitation? invitation;
        LanRtcCode? rtcInvitation;
        bool webRtc;
        using (var choose = new LanConnectionDialog(profile))
        {
            if (choose.ShowDialog(this) != DialogResult.OK || _closing || _exitInProgress) return;
            method = choose.Method;
            invitation = choose.Invitation;
            webRtc = choose.WebRtc;
            rtcInvitation = choose.RtcInvitation;
        }
        if (_profiles.Find(p => p.Id == profile.Id) is not { } current || !SameRegistration(current, profile))
        {
            ShowFailure("登録が変わりました。接続先を選び直してください。");
            return;
        }
        if (method == ConnectionMethod.Rdp)
        {
            await OpenManagedAsync(current);
            return;
        }
        if (FindManaged(current) is not null || FindExternal(current) is not null ||
            _opening.Contains(Endpoint(current)) || _launchingOfficial.ContainsKey(Endpoint(current)))
        {
            ShowFailure("この接続先の RDP ウィンドウを閉じてから LAN 画面共有を選んでください。");
            return;
        }
        OpenLanViewer(current, invitation, webRtc, rtcInvitation);
    }

    private void OpenLanViewer(Profile target, LanInvitation? invitation, bool webRtc, LanRtcCode? rtcInvitation)
    {
        if (SharedView(target.Id) is { } old) { Present(old); return; }
        if (_lanViewers.Remove(target.Id, out var finished)) finished.Close();
        var method = invitation is null && rtcInvitation is null ? ConnectionMethod.LanRequest : ConnectionMethod.LanInvite;
        var viewer = new LanViewerWindow(target, invitation, webRtc, rtcInvitation,
            () => !_closing && !_exitInProgress &&
                _profiles.Find(item => item.Id == target.Id) is { } registration && SameRegistration(registration, target));
        _lanViewers.Add(target.Id, viewer);
        viewer.PictureEngaged += _focusRelease.Refresh;
        bool started = false;
        void Refresh()
        {
            if (_closing || IsDisposed) return;
            if (viewer.Sharing && !started && !viewer.IsDisposed)
            {
                started = true;
                RecordHistory(target.Id, "LAN 画面共有を開始", method == ConnectionMethod.LanInvite ? "招待" : "申請");
                if (_profiles.Find(item => item.Id == target.Id) is { } current && SameRegistration(current, target))
                    SaveProfile(RememberMethod(current, method) with { LastConnectedAt = DateTimeOffset.UtcNow },
                        reportSuccess: false);
            }
            else if (started && (!viewer.Sharing || viewer.Finished || viewer.IsDisposed))
            {
                started = false;
                RecordHistory(target.Id, "LAN 画面共有を終了", "");
            }
            RefreshCatalog();
            UpdateProfileActions();
            UpdateGroupIndicators();
        }
        viewer.Changed += Refresh;
        viewer.FormClosed += (_, _) =>
        {
            if (_lanViewers.GetValueOrDefault(target.Id) == viewer) _lanViewers.Remove(target.Id);
            viewer.PictureEngaged -= _focusRelease.Refresh;
            if (_active.Count == 0 && _lanViewers.Count == 0) _focusRelease.Dispose();
            if (started && !_closing && !IsDisposed)
            {
                started = false;
                RecordHistory(target.Id, "LAN 画面共有を終了", "");
            }
            if (!_closing && !IsDisposed) { RefreshCatalog(); UpdateGroupIndicators(); }
        };
        viewer.Show();
        Refresh();
    }

    private static Profile RememberMethod(Profile current, ConnectionMethod method) =>
        current.RememberLastConnection && current.LastMethod != method ? current with { LastMethod = method } : current;
}
