using System.Security.Cryptography;
using RdpManager.Core;
using RdpManager.RemoteDesktop;
using RdpManager.Windows;

namespace RdpManager;

internal sealed partial class SessionWindow
{
    internal void StartInitialConnection()
    {
        if (!_initialStarted && !_closing && !IsDisposed)
            Start(_request);
    }

    internal void ReconnectFromMenu()
    {
        if (_accountLocked || IsAwaitingCredentials)
            Start(_request);
        else if (_settings.Enabled)
            Reconnect(_request with { Options = CurrentOptions, SaveDefault = false, MatchWindow = false });
    }

    private void RequestToolbarClose()
    {
        if (!_closing && !IsDisposed && CanStoreFromToolbar && _closeDetached is not null)
            _closeDetached(this);
        else
            RequestDisconnect();
    }

    internal void RequestDisconnect(Form? owner = null)
    {
        if (_closing || IsDisposed)
            return;
        if (IsAwaitingCredentials || IsAutomaticReconnectPending ||
            (TransferGuard.Ask(owner ?? _presentation.FindForm() ?? this, [this], "切断", "接続先はシャットダウンされません。") ??
                NoticeDialog.ConfirmDisconnect(owner ?? _presentation.FindForm() ?? this, ProfileName)) &&
            !_closing && !IsDisposed)
            DisconnectAndClose();
    }

    internal void DisconnectAndClose()
    {
        _closeRequested = true;
        Close();
        if (!IsDisposed)
            _closeRequested = false;
    }

    internal static (string Account, byte[] Password)? PromptForConnectionCredentials(Form owner, Profile profile)
    {
        using var dialog = new DualMonitorPasswordDialog(profile, allowSaving: false, editAccount: true);
        return dialog.ShowDialog(owner) == DialogResult.OK ? (dialog.Account, dialog.PasswordBytes) : null;
    }

    internal void ConnectWithNewCredentials()
    {
        var owner = _presentation.FindForm() ?? this;
        const string message = "ユーザー名とパスワードを入力し直します。";
        if (_closing || HasConnection && !(TransferGuard.Ask(owner, [this], "再接続", message) ??
            (!_preferences().ConfirmReconnect || NoticeDialog.ConfirmReconnect(owner, ProfileName, message))))
            return;
        if (PromptForConnectionCredentials(owner, _profile with { UserName = _manualAccount ?? _profile.UserName }) is not { } credentials)
            return;
        try { Start(_request with { Options = CurrentOptions, SaveDefault = false, MatchWindow = false }, manual: credentials); }
        finally { CryptographicOperations.ZeroMemory(credentials.Password); }
    }

    internal void StartInitialWithCredentials((string Account, byte[] Password) credentials)
    {
        if (!_initialStarted)
            Start(_request, manual: credentials);
    }

    private void Start(SettingsRequest request, bool automatic = false, DualConnection? prepared = null,
        (string Account, byte[] Password)? manual = null)
    {
        if (_closing || automatic && (_credentialRecovery || _accountLocked))
            return;
        if (!automatic && manual is null && prepared is null && RetryUpdatedRegistration()) return;
        if (new LocalRdpTarget().Matches(_profile))
        {
            _networkRetryTimer.Stop();
            ReleaseRetry();
            SetStatus("接続できません", LocalRdpTarget.Message);
            return;
        }
        if (_accountLocked && _reservation.HasValue) ReserveRetry(null);
        if (_accountLocked && Retrying.TryGetValue(RetryEndpoint, out var pending) && pending != this)
        {
            SetStatus(LockedStatus, LockNotice + " 同じ接続先で再接続を予約または実行中です。");
            return;
        }
        if (!automatic) ReleaseRetry();
        if (manual is null && (_credentialRecovery || _manualAccount is not null))
        {
            if (automatic)
            {
                WaitForCredentials("この接続で使用した資格情報を入力してください。");
                return;
            }
            if (PromptForConnectionCredentials(_presentation.FindForm() ?? this,
                    _profile with { UserName = _manualAccount ?? _profile.UserName }) is { } credentialsEntered)
            {
                try { Start(request, manual: credentialsEntered); }
                finally { CryptographicOperations.ZeroMemory(credentialsEntered.Password); }
            }
            return;
        }
        _initialStarted = true;
        _networkRetryTimer.Stop();
        bool useEmbedded = UsesEmbeddedMonitor(request);
        Profile target = manual is { } supplied ? _profile with { UserName = supplied.Account } : _profile;
        var credentials = prepared ?? (useEmbedded ? PrepareDualConnection(request, manual) : null);
        if (useEmbedded && credentials is null)
        {
            if (!_closing && IsRestarting)
            {
                _retryAt = long.MaxValue;
                _networkRetryTimer.Start();
            }
            else
                _retryAttempt = 0;
            return;
        }
        _accountLocked = false;
        if (manual is not null)
            _manualAccount = target.UserName;
        if (!automatic)
        {
            _retryAttempt = 0;
            _restartDeadline = 0;
        }
        if ((useEmbedded || request.MonitorChange is not null) && _automaticResolution)
            SetAutomaticResolution(false);
        _request = request;
        UpdateRemoteMonitorCommands();
        _afterDisconnect = null;
        _lastFailure = null;
        _fatalError = null;
        _requestedRdpAccount = null;
        HasConnection = false;
        RefreshNeighbors();
        ReleaseView(keepNativeShare: useEmbedded && _dualView is not null && request.MonitorChange is not null);
        SetDisplayScaling(request.Options.ShrinkToFit, request.Options.EnlargeToFit);
        SetDesktopSize(request.Options.Width, request.Options.Height);
        if (IsRestarting)
        {
            _retryAt = long.MaxValue;
            SetStatus("再起動中", "再接続を試しています。");
            _networkRetryTimer.Start();
        }
        else
            SetStatus(automatic ? "自動再接続中" : "接続処理中",
                automatic ? $"{_retryAttempt} / {RetryDelaysSeconds.Length} 回目" : null);
        _recordHistory?.Invoke(automatic ? "自動再接続" : "接続を開始", automatic ? $"{_retryAttempt} 回目" : "");
        if (credentials is { } dual)
        {
            _ = StartDualConnectionAsync(request, dual);
            return;
        }
        try
        {
            var view = new RdpView
            {
                AccessibleName = "リモート画面", TabStop = false,
                LimitAutomaticClipboardToActiveSession = _selectClipboardTarget is not null
            };
            _view = view;
            view.Enter += (_, _) =>
            {
                view.BeginInvoke(() =>
                {
                    if (_view != view || !HasRemoteFocus(NativeInput.FocusedWindow)) return;
                    ActivateClipboardInput();
                    RemoteInputFocused?.Invoke();
                });
            };
            view.LoginCompleted += (_, _) => { if (_view == view && _pendingDisconnect is null) LoginCompleted(); };
            view.Disconnected += reason => ActiveXDisconnected(view, reason);
            view.FatalError += code =>
            {
                if (_view == view)
                {
                    if (RdpDisconnectInfo.IsLockCode(code)) { Disconnected(new(code, 0, null)); return; }
                    _fatalError = $"RDPクライアントのエラー（{code}）";
                    if (!IsRestarting)
                        ReportError(_fatalError);
                }
            };
            view.RemoteDesktopSizeChanged += (width, height) => { if (_view == view) DisplayChanged(width, height); };
            _surface.Controls.Add(view);
            LayoutDesktop();
            bool smart = ShouldFitDesktop;
            view.ConnectWithPassword(target, request.Options, smart, request.Options.ShortcutsToRemote, PreferredClipboardMode, manual?.Password);
            if (manual is not null || !string.Equals(target.UserName, Registration?.UserName ?? _profile.UserName, StringComparison.OrdinalIgnoreCase))
                _requestedRdpAccount = target.UserName;
            _smartSizingApplied = smart;
            LayoutDesktop();
        }
        catch (Exception ex) when (Expected(ex))
        {
            HandleConnectionStartFailure(ex);
        }
    }

    private void HandleConnectionStartFailure(Exception ex)
    {
        if (RdpDisconnectInfo.IsLockCode(ex.HResult)) { AccountLocked(); return; }
        ReleaseRetry();
        _recordHistory?.Invoke("接続失敗", $"RDPの開始に失敗（0x{ex.HResult:X8}）");
        if (_credentialRecovery)
            WaitForCredentials(ex.Message);
        else if (IsRestarting)
            WaitForReconnect();
        else
        {
            ReleaseView();
            SetStatus("接続できません", ex.Message);
        }
    }

    private void LoginCompleted()
    {
        if (_closing || HasConnection)
            return;
        ReleaseRetry();
        HasConnection = true;
        RefreshNeighbors();
        _layoutBackup = null;
        _backup = null;
        bool recovered = _credentialRecovery;
        _credentialRecovery = false;
        _retryAttempt = 0;
        if (IsRestarting || recovered)
        {
            _restartDeadline = 0;
            _networkRetryTimer.Stop();
            _updated();
        }
        _recordHistory?.Invoke("ログオン成功", "");
        _clipboardTimer.Enabled = _view?.ClipboardMode is ClipboardMode.AutomaticText or ClipboardMode.AutomaticAll || _dualView?.NativeClipboard is not null;
        LayoutDesktop();
        _markConnected(_profile.Id);
        RecoverClipboardFocus();
        _ = CompleteSettingsAsync(_request, _working);
    }

    private void Reconnect(SettingsRequest request, Func<bool>? beforeDisconnect = null, string? change = null)
    {
        bool confirm = request.ResolutionOnly ? _preferences().ConfirmResolutionReconnect :
            request.MonitorChange is not null || _preferences().ConfirmReconnect;
        change ??= request.MonitorChange ?? DescribeSettingsChanges(CurrentOptions, request.Options);
        if (HasConnection)
        {
            var guard = TransferGuard.Ask(_presentation.FindForm() ?? this, [this], "再接続", change);
            if (guard == false || _closing || !HasConnection) return;
            if (guard == true) confirm = false;
        }
        if (_manualAccount is { } account && HasConnection)
        {
            var owner = _presentation.FindForm() ?? this;
            if (confirm && !NoticeDialog.ConfirmReconnect(owner, ProfileName, change))
                return;
            if (PromptForConnectionCredentials(owner, _profile with { UserName = account }) is not { } entered)
                return;
            try
            {
                if (!_closing && HasConnection && beforeDisconnect?.Invoke() != false)
                    Start(request, manual: entered);
            }
            finally { CryptographicOperations.ZeroMemory(entered.Password); }
            return;
        }
        if (UsesDualMonitor)
        {
            var activeView = _dualView;
            if ((!HasConnection || !confirm || NoticeDialog.ConfirmReconnect(
                    _presentation.FindForm() ?? this, ProfileName, change)) &&
                !_closing && _dualView == activeView && beforeDisconnect?.Invoke() != false)
                Start(request);
            return;
        }
        if (!HasConnection || _view is null)
        {
            if (beforeDisconnect?.Invoke() != false)
                Start(request);
            return;
        }
        RdpView view = _view;
        if (confirm && !NoticeDialog.ConfirmReconnect(
            _presentation.FindForm() ?? this, ProfileName, change))
        {
            if (!_closing && HasConnection && _view == view)
            {
                SetDesktopSize(_desktopSize.Width, _desktopSize.Height);
                SetStatus("接続中");
            }
            return;
        }
        if (_closing || !HasConnection || _view != view)
            return;
        if (beforeDisconnect?.Invoke() == false)
            return;
        if (UsesEmbeddedMonitor(request))
        {
            var prepared = PrepareDualConnection(request);
            if (prepared is null)
                return;
            if (_closing || _view != view || !HasConnection)
            {
                System.Security.Cryptography.CryptographicOperations.ZeroMemory(prepared.Password);
                return;
            }
            Start(request, prepared: prepared);
            return;
        }
        StopWebRtcShare();
        _afterDisconnect = request;
        SetStatus("再接続の準備中");
        try
        {
            if (_view.IsConnected)
                _view.Disconnect();
            else
                Start(request);
        }
        catch (Exception ex) when (Expected(ex))
        {
            _afterDisconnect = null;
            SetStatus("接続中", $"再接続を開始できません。{ex.Message}");
        }
    }

    private System.Windows.Forms.Timer? _pendingDisconnect;

    private void ActiveXDisconnected(RdpView view, int reason)
    {
        if (_closing || _view != view) return;
        var info = view.GetDisconnectInfo(reason);
        if (HasConnection || _afterDisconnect is not null || info.AccountLocked)
        {
            Disconnected(info);
            return;
        }
        if (_pendingDisconnect is not null) return;
        _pendingDisconnect = ActiveXShutdown.AfterCallback(() =>
        {
            if (_closing || _view != view) return;
            _pendingDisconnect = null;
            Disconnected(info);
        });
    }

    private void Disconnected(RdpDisconnectInfo info)
    {
        if (_closing)
            return;
        StopWebRtcShare();
        bool wasConnected = HasConnection;
        HasConnection = false;
        RefreshNeighbors();
        _automaticResizeTimer.Stop();
        _resizeTimer.Stop();
        _resizePending = null;
        if (_accountLocked) return;
        ReleaseRetry();
        if (info.AccountLocked) { AccountLocked(); return; }
        // A server logoff before the desktop is available must leave a way to retry.
        // Neither this nor an explicit takeover should start another automatic attempt.
        bool logoffBeforeLogin = !wasConnected && info.RemoteLogoff;
        if (info.ReplacedByAnotherConnection || logoffBeforeLogin)
        {
            _afterDisconnect = null;
            _restartDeadline = 0;
            _networkRetryTimer.Stop();
            _retryAttempt = 0;
            _fatalError = null;
        }
        if (_afterDisconnect is SettingsRequest restart)
        {
            _recordHistory?.Invoke("設定変更で再接続", "");
            Start(restart);
            return;
        }
        _lastFailure = info;
        string detail = info.IsUserDisconnect ? info.Detail : _fatalError ?? info.Detail;
        if (_credentialRecovery && info.IsUserDisconnect)
        {
            WaitForCredentials("再接続を中止しました。");
            return;
        }
        if (logoffBeforeLogin)
            detail = $"ログオン完了前に接続先からサインアウトが通知されました（RDP {info.Reason}/{info.Extended}）。少し待ってから再接続してください。";
        else if (info.IsUserDisconnect)
        {
            _recordHistory?.Invoke("切断", detail);
            _networkRetryTimer.Stop();
            _retryAttempt = 0;
            SetStatus("切断済み", notify: false);
            DisconnectAndClose();
            return;
        }
        _recordHistory?.Invoke(info.AuthenticationRejected ? "認証失敗" : info.Retryable ? "通信断" :
            info.IsServerReboot ? "接続先の再起動" : wasConnected ? "接続中断" : "接続失敗", $"RDP {info.Reason}/{info.Extended}");
        if (_credentialRecovery || info.AuthenticationRejected)
        {
            WaitForCredentials(detail);
            return;
        }
        if (info.IsServerReboot && !IsRestarting)
        {
            _restartDeadline = Environment.TickCount64 + RestartWaitMilliseconds;
            _retryAttempt = 0;
        }
        if (IsRestarting)
        {
            WaitForReconnect();
            return;
        }
        if ((wasConnected || _retryAttempt > 0) && _fatalError is null && info.Retryable &&
            _preferences().AutoReconnect && _retryAttempt < RetryDelaysSeconds.Length)
        {
            WaitForReconnect();
            return;
        }
        if (_retryAttempt > 0)
        {
            _retryAttempt = 0;
            ReleaseView();
            if (_fullScreen) LeaveFullScreen();
            SetStatus("切断済み", $"自動再接続を終了しました。{detail}");
            return;
        }
        ReleaseView();
        if (_fullScreen) LeaveFullScreen();
        SetStatus("切断済み", detail);
    }

    private void WaitForCredentials(string detail)
    {
        ReleaseRetry();
        _credentialRecovery = true;
        _promptForPassword = true;
        _restartDeadline = 0;
        _retryAt = long.MaxValue;
        _retryAttempt = 0;
        _networkRetryTimer.Stop();
        ReleaseView();
        if (_fullScreen)
            LeaveFullScreen();
        SetStatus(CredentialRequired, $"ユーザー名　{_manualAccount ?? _profile.UserName}\n{detail}");
    }

    private void WaitForReconnect()
    {
        ReleaseView();
        if (!ClaimRetry())
        {
            _networkRetryTimer.Stop();
            _restartDeadline = 0;
            _retryAttempt = 0;
            SetStatus("切断済み", "同じ接続先で再接続を予約または実行中です。");
            return;
        }
        int delay = RetryDelaysSeconds[Math.Min(_retryAttempt, RetryDelaysSeconds.Length - 1)];
        _retryAt = Environment.TickCount64 + delay * 1000L;
        _retrySeconds = -1;
        if (IsRestarting)
            SetStatus("再起動中", "接続先の復旧を待っています。");
        else
            SetStatus("自動再接続待ち");
        _networkRetryTimer.Start();
        TickNetworkRetry();
    }

    private void TickNetworkRetry()
    {
        if (_accountLocked)
        {
            if (!_closing && _reservation is long deadline && Environment.TickCount64 >= deadline)
                Start(_request);
            return;
        }
        if (_credentialRecovery)
        {
            _networkRetryTimer.Stop();
            return;
        }
        long now = Environment.TickCount64;
        if (IsRestarting && !_closing)
        {
            if (now >= _restartDeadline)
            {
                ReleaseRetry();
                _networkRetryTimer.Stop();
                _restartDeadline = 0;
                _retryAttempt = 0;
                DisconnectDetail = "再起動後の接続待ちが5分で終了しました。";
                _recordHistory?.Invoke("再起動後の接続待ち終了", DisconnectDetail);
                DisconnectAndClose();
                return;
            }
            if (!_preferences().AutoReconnect || _retryAt == long.MaxValue)
                return;
        }
        if (_closing || !_preferences().AutoReconnect)
        {
            ReleaseRetry();
            _networkRetryTimer.Stop();
            _retryAttempt = 0;
            if (!_closing)
                SetStatus("切断済み", "自動再接続を中止しました。");
            return;
        }
        int seconds = (int)Math.Max(0, (_retryAt - now + 999) / 1000);
        if (seconds == 0)
        {
            _retryAttempt++;
            Start(_request, automatic: true);
        }
        else if (seconds != _retrySeconds)
        {
            _retrySeconds = seconds;
            string attempts = IsRestarting ? "" : $"　{_retryAttempt + 1} / {RetryDelaysSeconds.Length} 回目";
            ShowState($"{(IsRestarting ? "再起動中　" : "")}自動再接続まで {seconds} 秒{attempts}", error: false);
        }
    }
}
