using RdpManager.Core;
using RdpManager.RemoteDesktop;
using RdpManager.Windows;

namespace RdpManager;

internal sealed partial class SessionWindow
{
    internal void RefreshResolutionChoices()
    {
        _resolution.RefreshChoices();
        foreach (var field in _monitorResolutions)
            field.RefreshChoices();
        foreach (var bar in _monitorBars.Values)
            foreach (var field in bar.Fields)
                field.RefreshChoices();
    }

    internal async void EditSettings()
    {
        if (!_settings.Enabled)
            return;
        SessionOptions options = CurrentOptions;
        Func<Task<RemoteAudioSnapshot>>? loadRemoteOutput = HasConnection && _view is { } view &&
            options.Speaker.Id == AudioChoice.RemotePlayback.Id ? view.ListRemoteAudioAsync : null;
        var currentDisplay = new SessionDisplaySettings(_scaleToFit, _scaleUp, options.ShortcutsToRemote, options.ReleaseFocusWithAltCtrl);
        using var editor = new SessionOptionsEditor($"{_profile.Name}　{_profile.Host}　{_profile.UserName}", options,
            loadRemoteOutput, currentDisplay, _screenshots, _resolution.Presets, UsesDualMonitor);
        if (await SettingsWindow.ShowAsync(_presentation.FindForm() ?? this, editor, (_settings as ToolbarButton)?.CommandAnchor ?? _settings) != DialogResult.OK || _closing || IsDisposed)
            return;
        if (CurrentOptions != options)
        {
            ReportError("接続設定が別の操作で変更されました。設定を開き直してください。");
            return;
        }
        var changed = editor.Result with { ShrinkToFit = editor.Display.Shrink, EnlargeToFit = editor.Display.Enlarge,
            ShortcutsToRemote = editor.Display.ShortcutsToRemote, ReleaseFocusWithAltCtrl = editor.Display.ReleaseFocusWithAltCtrl };
        bool fixedResolution = changed.Width != options.Width || changed.Height != options.Height;
        if (changed != options || editor.SaveDefault)
            ChangeSettings(changed, editor.SaveDefault, fixedResolution);
    }

    private SessionOptions CurrentOptions => HasConnection ? _working ?? _request.Options : _request.Options;

    internal void ChangeSettings(SessionOptions options, bool save, bool fixedResolution = false)
    {
        if (!_settings.Enabled)
            return;
        var change = _request with { Options = options, SaveDefault = save, MatchWindow = false,
            ResolutionOnly = IsResolutionOnlyChange(CurrentOptions, options), FixedResolution = fixedResolution };
        try
        {
            RdpView.ValidateAudioDevices(options);
        }
        catch (Exception ex) when (Expected(ex))
        {
            ReportError(ex.Message);
            _audio.Sync(HasConnection);
            return;
        }

        if (UsesDualMonitor)
        {
            var current = CurrentOptions;
            if (HasConnection && current.Width == options.Width && current.Height == options.Height &&
                current.Microphone.Id == options.Microphone.Id && current.Speaker.Id == options.Speaker.Id)
                FinishSettings(change);
            else
            {
                _backup = current;
                Reconnect(change);
            }
            return;
        }

        if (!HasConnection || _working is not SessionOptions previous)
        {
            Start(change);
            return;
        }
        bool sameRouting = previous.Microphone.Id == options.Microphone.Id && previous.Speaker.Id == options.Speaker.Id;
        if (options.ShortcutsToRemote != previous.ShortcutsToRemote)
        {
            _backup = previous;
            Reconnect(change);
            return;
        }
        if (sameRouting && previous.Width == options.Width && previous.Height == options.Height)
        {
            if (string.Equals(previous.RemoteSpeaker?.Id, options.RemoteSpeaker?.Id, StringComparison.OrdinalIgnoreCase))
                FinishSettings(change);
            else
                _ = CompleteSettingsAsync(change, previous);
            return;
        }
        _backup = previous;
        if (!sameRouting || !TryRequestDesktopResize(change))
            Reconnect(change);
    }

    private bool TryRequestDesktopResize(SettingsRequest change)
    {
        _resizePending = change;
        if (_view?.TryResize(change.Options.Width, change.Options.Height) != true)
        {
            _resizePending = null;
            return false;
        }
        if (_resizePending is not null)
        {
            SetStatus("解像度を変更中");
            _resizeTimer.Start();
        }
        return true;
    }

    private void ResizeTimedOut()
    {
        _resizeTimer.Stop();
        if (_resizePending is not SettingsRequest pending)
            return;
        _resizePending = null;
        if (pending.MatchWindow)
            EndAutomaticResize();
        else
            Reconnect(pending);
    }

    private void SelectFixedResolution(ResolutionPreset preset)
    {
        ChangeSettings(CurrentOptions with { Width = preset.Width, Height = preset.Height }, false, fixedResolution: true);
    }

    internal void SetAutomaticResolution(bool enabled, bool remember = false)
    {
        if (_automaticResolution == enabled || UsesDualMonitor)
            return;
        _rememberAutomaticWhenApplied = enabled && remember;
        if (enabled && _fitWindow)
            ToggleFitWindow();
        _automaticResolution = enabled;
        if (enabled)
            ReportError("");
        _resolution.ShowCurrent(new ResolutionPreset(_desktopSize.Width, _desktopSize.Height), enabled);
        UpdateWindowTools();
        LayoutDesktop();
        ScheduleAutomaticResize();
    }

    private bool CanMatchWindow => _automaticResolution && HasConnection && _settings.Enabled && !_resolution.Input.DroppedDown &&
        !_toolbar.IsMenuOpen && _surface.Visible &&
        _surface.FindForm()?.WindowState != FormWindowState.Minimized && _surface.ClientSize is { Width: > 0, Height: > 0 };

    private void ScheduleAutomaticResize()
    {
        if (_closing || Disposing || IsDisposed)
            return;
        _automaticResizeTimer.Stop();
        if (CanMatchWindow)
            _automaticResizeTimer.Start();
    }

    private void ApplyAutomaticResolution()
    {
        _automaticResizeTimer.Stop();
        if (!CanMatchWindow)
            return;
        Size target = GetAutomaticResolution(_surface.ClientSize);
        if (target == _desktopSize)
        {
            RememberAutomaticIfApplied();
            return;
        }
        var options = CurrentOptions with { Width = target.Width, Height = target.Height };
        if (!TryRequestDesktopResize(_request with { Options = options, SaveDefault = false, MatchWindow = true }))
            EndAutomaticResize();
    }

    private static Size GetAutomaticResolution(Size viewport) => new(
        Math.Clamp(viewport.Width, SessionOptions.MinDimension, SessionOptions.MaxDimension) & ~1,
        Math.Clamp(viewport.Height, SessionOptions.MinDimension, SessionOptions.MaxDimension));

    private void EndAutomaticResize()
    {
        _working = CurrentOptions with { Width = _desktopSize.Width, Height = _desktopSize.Height };
        _request = _request with { Options = _working, SaveDefault = false, MatchWindow = false };
        SetAutomaticResolution(false);
        SetStatus("接続中", "接続先が動的な解像度変更に応じなかったため、自動を解除しました。");
    }

    private async Task CompleteSettingsAsync(SettingsRequest request, SessionOptions? previous)
    {
        RdpView? view = _view;
        if (view is null || !HasConnection || _closing)
            return;
        if (request.Options.RemoteSpeaker is AudioChoice speaker)
        {
            SetStatus("再生機器を切り替え中");
            try
            {
                RemoteAudioSnapshot snapshot = await view.SelectRemoteAudioAsync(speaker.Id);
                if (!string.Equals(snapshot.DefaultId, speaker.Id, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("接続先が再生機器の変更を確認できませんでした。");
            }
            catch (Exception ex) when (Expected(ex) || ex is TimeoutException or OperationCanceledException or IOException)
            {
                if (view == _view && HasConnection && !_closing)
                {
                    _working = request.Options with { RemoteSpeaker = previous?.RemoteSpeaker };
                    _request = request with { Options = _working, SaveDefault = false };
                    SetDisplayScaling(_working.ShrinkToFit, _working.EnlargeToFit);
                    SetStatus("接続中", ex.Message);
                }
                return;
            }
        }
        if (view != _view || !HasConnection || _closing)
            return;
        FinishSettings(request);
        _ = StartAutomaticRecordingAsync();
    }

    private void FinishSettings(SettingsRequest request)
    {
        SessionOptions previous = _working ?? request.Options;
        bool fixedResolution = request.FixedResolution || request.MonitorChange is not null;
        _working = request.Options;
        if (fixedResolution && _automaticResolution)
            SetAutomaticResolution(false);
        if (request.FullScreenDestinations is { } destinations)
            SetFullScreenDestinations(destinations);
        _request = request with { SaveDefault = false, MatchWindow = false, FullScreenDestinations = null,
            MonitorChange = null, ResolutionOnly = false, FixedResolution = false, RememberLayout = false };
        SetDisplayScaling(request.Options.ShrinkToFit, request.Options.EnlargeToFit);
        SetStatus("接続中");
        if (request.MatchWindow)
            RememberAutomaticIfApplied();
        else
        {
            MonitorSelection? monitors = request.RememberLayout && request.MonitorLayout is { } layout
                ? CurrentMonitorSelection(layout) : null;
            if (previous != request.Options || monitors is not null || fixedResolution)
                RememberApplied(previous, request.Options, monitors, fixedResolution ? false : null);
        }
        SaveIfRequested(request);
    }

    private void RememberAutomaticIfApplied()
    {
        if (!_rememberAutomaticWhenApplied) return;
        _rememberAutomaticWhenApplied = false;
        RememberApplied(CurrentOptions, CurrentOptions, null, true);
    }

    private MonitorSelection CurrentMonitorSelection(EmbeddedMonitorLayout layout)
    {
        var monitors = ResolveFullScreenDestinations(DesktopMonitorMap.Read());
        return layout.WithDestinations(monitors.Select(monitor => monitor.DeviceName).ToArray(), keepEmbeddedSingle: UsesDualMonitor) with
        {
            Positions = monitors.Select(monitor => monitor.Position).ToArray()
        };
    }

    private void RememberApplied(SessionOptions before, SessionOptions after, MonitorSelection? monitors = null, bool? automatic = null)
    {
        if (!HasConnection) return;
        if (monitors is not null) _appliedMonitorSelection = monitors;
        if (_rememberApplied?.Invoke(before, after, monitors, automatic) == false)
            ReportError("直前の接続方法を保存できませんでした。");
    }

    private void SaveIfRequested(SettingsRequest request)
    {
        if (request.SaveDefault && !_saveDefaults(_profile.Id, request.Options))
            ReportError("設定を次回の既定値として保存できませんでした。");
    }

    internal static bool IsResolutionOnlyChange(SessionOptions current, SessionOptions selected) =>
        (current.Width != selected.Width || current.Height != selected.Height) &&
        (current with { Width = selected.Width, Height = selected.Height, LockAspectRatio = selected.LockAspectRatio }) == selected;

    internal static string? DescribeSettingsChanges(SessionOptions current, SessionOptions selected)
    {
        var changes = new List<string>();
        if (current.Microphone.Id != selected.Microphone.Id)
            changes.Add($"マイク　{AudioLabel(current.Microphone, "録音しない")} → {AudioLabel(selected.Microphone, "録音しない")}");
        if (current.Speaker.Id != selected.Speaker.Id)
            changes.Add($"スピーカー　{AudioLabel(current.Speaker, "再生しない")} → {AudioLabel(selected.Speaker, "再生しない")}");
        if (!string.Equals(current.RemoteSpeaker?.Id, selected.RemoteSpeaker?.Id, StringComparison.OrdinalIgnoreCase))
            changes.Add($"接続先の再生機器　{current.RemoteSpeaker?.Name ?? "指定なし"} → {selected.RemoteSpeaker?.Name ?? "指定なし"}");
        if (current.Width != selected.Width || current.Height != selected.Height)
            changes.Add($"解像度　{current.Width} × {current.Height} → {selected.Width} × {selected.Height}");
        AddSwitch("キーを接続先へ", current.ShortcutsToRemote, selected.ShortcutsToRemote);
        AddSwitch("Alt+Ctrl でフォーカスを解除", current.ReleaseFocusWithAltCtrl, selected.ReleaseFocusWithAltCtrl);
        AddSwitch("縮小表示", current.ShrinkToFit, selected.ShrinkToFit);
        AddSwitch("拡大表示", current.EnlargeToFit, selected.EnlargeToFit);
        return changes.Count > 0 ? string.Join("\n", changes) : null;

        void AddSwitch(string name, bool before, bool after)
        {
            if (before != after)
                changes.Add($"{name}　{(before ? "オン" : "オフ")} → {(after ? "オン" : "オフ")}");
        }

        static string AudioLabel(AudioChoice choice, string disabled) =>
            choice.Id == AudioChoice.Disabled.Id ? disabled : choice.Name;
    }
}
