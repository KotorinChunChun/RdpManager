using System.Runtime.InteropServices;
using RdpManager.Core;
using RdpManager.Recording;
using RdpManager.RemoteDesktop;
using RdpManager.Windows;

namespace RdpManager;

internal sealed partial class SessionWindow
{
    private CompressionSettingsWindow? _compressionSettings;

    internal bool CanUseClipboardPresentation => HasConnection && _presentation.Visible;

    internal bool AutomaticClipboardEnabled => PreferredClipboardMode != ClipboardMode.Off &&
        !RdpView.LocalClipboardIsDisabled() &&
        IsAutomatic(_view?.ClipboardMode ?? _dualView?.NativeClipboard?.Mode ?? ClipboardMode.Off);

    internal async Task DeactivateClipboardSyncAsync(Func<bool>? handoffCurrent)
    {
        // Dedicated offers belong only to the chosen peer. Revoke before the next clipboard sync.
        if (_transferWindow is { IsDisposed: false }) _transferWindow.StopTransfer();
        if (_view is { ClipboardMode: ClipboardMode.AutomaticText } view && handoffCurrent is not null)
            await _textClipboard.DeactivateForHandoffAsync(view, handoffCurrent);
        else
            _textClipboard.Reset();
        if (_view is { ClipboardMode: ClipboardMode.AutomaticAll } standard && handoffCurrent is not null)
            await standard.FinishClipboardHandoffAsync(handoffCurrent);
        else
            _view?.SetAutomaticClipboardActive(false);
        if (_dualView?.NativeClipboard is not { } native) return;
        if (handoffCurrent is null)
            native.Deactivate();
        else
            await native.DeactivateForHandoffAsync(handoffCurrent);
    }

    internal void ResumeClipboardSync(bool forward = false)
    {
        if (!AutomaticClipboardEnabled)
            return;

        if (forward)
        {
            _textClipboard.Reset(forward: true);
            _dualView?.NativeClipboard?.Activate();
        }

        _view?.SetAutomaticClipboardActive(true, forward);
        if (forward && (_dualView?.NativeClipboard is not null || _view?.ClipboardMode == ClipboardMode.AutomaticText))
            _ = SyncClipboardAsync();
    }

    internal void ShowCompressionSettings()
    {
        if (!HasConnection)
            return;
        if (_compressionSettings is { IsDisposed: false } open)
        {
            open.Activate();
            return;
        }
        var window = new CompressionSettingsWindow(ProfileName, action =>
            HasConnection && _view is { } view ? view.RemoteCompressionAsync(action) :
                throw new InvalidOperationException("RDPの接続状態を確認してください。"));
        _compressionSettings = window;
        window.FormClosed += (_, _) => _compressionSettings = null;
        window.Show(_presentation.FindForm() ?? this);
    }

    internal void ShowFileDropWindow()
    {
        if (!HasConnection || _view is not { } view)
            return;
        if (_fileDrop is { IsDisposed: false } open)
        {
            open.Activate();
            return;
        }
        try
        {
            var window = new FileDropWindow(ProfileName, view);
            _fileDrop = window;
            window.FormClosed += (_, _) => _fileDrop = null;
            window.Show(_presentation.FindForm() ?? this);
        }
        catch (Exception ex) when (Expected(ex) || ex is IOException)
        {
            ReportError($"ファイルの受け渡しを開けません。{ex.Message}");
        }
    }

    internal async Task ShowRemoteHelperStatusAsync()
    {
        if (!HasConnection || _view is not { } view)
            return;
        var status = await view.CheckRemoteHelperAsync();
        if (!IsDisposed && _view == view)
        {
            using var dialog = new NoticeDialog($"{status.Summary}\n\n{status.Details}")
            { Text = WindowTitle.Create("補助プログラムの状態"), ClientSize = new Size(570, 230) };
            dialog.ShowDialog(_presentation.FindForm() ?? this);
        }
    }

    private void AcceptFileDrop(object? sender, DragEventArgs e)
    {
        if (HasConnection && (e.AllowedEffect & DragDropEffects.Copy) != 0 &&
            e.Data?.GetDataPresent(DataFormats.FileDrop) == true)
            e.Effect = DragDropEffects.Copy;
    }

    internal async Task TransferClipboardAsync(bool toRemote)
    {
        if (!CanTransferClipboard)
            return;
        _selectClipboardTarget?.Invoke(this, false);
        if (_dualView?.NativeClipboard is { } native)
        {
            await SyncNativeClipboardAsync(native, toRemote);
            return;
        }
        if (_view is not { } view)
            return;
        try
        {
            if (view.ClipboardMode == ClipboardMode.ManualText ||
                (!view.CanUseNativeManualClipboard() && !view.EnableNativeManualClipboard()))
                await _textClipboard.TransferAsync(view, toRemote, () => IsClipboardTarget(view));
            else if (!view.TransferClipboard(toRemote))
            {
                ReportError("同期できるクリップボード項目がないか、接続先で転送が許可されていません。");
                return;
            }
        }
        catch (Exception ex) when (Expected(ex) || ex is ExternalException or ArgumentException)
        {
            if (IsClipboardTarget(view))
                ReportError($"クリップボードを同期できません。{ex.Message}");
        }
    }

    internal static ClipboardMode ResolveClipboardMode(ClipboardMode global, bool? automatic, bool native = false) => (global, automatic) switch
    {
        (ClipboardMode.Off, _) => ClipboardMode.Off,
        (ClipboardMode.AutomaticText, false) => ClipboardMode.ManualText,
        (ClipboardMode.ManualText, false) => ClipboardMode.ManualText,
        (_, false) => ClipboardMode.Manual,
        (ClipboardMode.Manual, true) when native => ClipboardMode.AutomaticAll,
        (ClipboardMode.Manual or ClipboardMode.ManualText, true) => ClipboardMode.AutomaticText,
        _ => global
    };

    private ClipboardMode PreferredClipboardMode => _preferences().Clipboard == ClipboardMode.Off
        ? ClipboardMode.Off : ResolveClipboardMode(_profile.Clipboard ?? _preferences().Clipboard, _clipboardOverride, UsesDualMonitor);

    private static bool IsAutomatic(ClipboardMode mode) => mode is ClipboardMode.AutomaticText or ClipboardMode.AutomaticAll;

    private void ToggleClipboard()
    {
        if (!_clipboardToggle.Enabled)
            return;
        ClipboardMode current = _view?.ClipboardMode ?? _dualView?.NativeClipboard?.Mode ?? PreferredClipboardMode;
        bool automatic = !IsAutomatic(current);
        ClipboardMode selected = ResolveClipboardMode(_profile.Clipboard ?? _preferences().Clipboard, automatic, UsesDualMonitor);
        bool SaveChoice()
        {
            if (_profile.Clipboard is null && _saveClipboardOverride?.Invoke(ProfileId, automatic) == false)
            {
                ReportError("接続先のクリップボード設定を保存できませんでした。");
                return false;
            }
            _clipboardOverride = automatic;
            return true;
        }
        if (HasConnection && _dualView?.NativeClipboard is { Ready: true } native)
        {
            if (SaveChoice())
            {
                native.SetMode(selected);
                UpdateClipboardTools(busy: false);
            }
            return;
        }
        if (HasConnection)
            Reconnect(_request with { Options = CurrentOptions, SaveDefault = false, MatchWindow = false }, SaveChoice,
                $"クリップボード　{DescribeClipboardMode(current)} → {DescribeClipboardMode(selected)}");
        else if (SaveChoice())
            UpdateClipboardTools(busy: false);
    }

    internal static string DescribeClipboardMode(ClipboardMode mode) => mode switch
    {
        ClipboardMode.AutomaticText => "常時双方向同期（テキストのみ）",
        ClipboardMode.AutomaticAll => "常時双方向同期（テキスト・画像・ファイル）",
        ClipboardMode.ManualText => "ボタンで同期（テキストのみ）",
        ClipboardMode.Manual => "ボタンで同期",
        _ => "同期しない"
    };

    private void UpdateClipboardTools(bool busy)
    {
        ClipboardMode preferred = PreferredClipboardMode;
        ClipboardMode mode = preferred == ClipboardMode.Off ? preferred :
            _view?.ClipboardMode ?? _dualView?.NativeClipboard?.Mode ?? preferred;
        bool ready = !UsesDualMonitor || _dualView?.NativeClipboard?.Ready == true;
        _clipboardToggle.SetToggle(IsAutomatic(mode));
        _clipboardToggle.Enabled = !busy && mode != ClipboardMode.Off && (!HasConnection || ready);
        var warning = ClipboardUnavailableReason;
        if (warning is not null)
            _clipboardToggle.AccessibleDescription = warning;
        // Turning the sync off is a choice, not a failure.
        if (warning is not null && preferred != ClipboardMode.Off)
        {
            _clipboardToggle.BackColor = Color.DarkRed;
            _clipboardToggle.ForeColor = Color.White;
        }
        UpdateClipboardHint();
        _toolbar.SetAvailable(mode is ClipboardMode.Manual or ClipboardMode.ManualText, _clipboardSend);
        _toolbar.SetAvailable(mode is ClipboardMode.Manual or ClipboardMode.ManualText ||
            mode == ClipboardMode.AutomaticAll && UsesDualMonitor, _clipboardReceive);
        _clipboardSend.Enabled = _clipboardReceive.Enabled = !busy && CanTransferClipboard;
    }

    internal string? ClipboardUnavailableReason => !HasConnection ? null :
        PreferredClipboardMode == ClipboardMode.Off ? "接続先の設定または共通設定で同期が禁止されています。" :
        RdpView.LocalClipboardIsDisabled() ? "手元のWindowsで転送が禁止されています。" :
        !UsesDualMonitor ? _view?.SyncWarning :
        _dualView?.NativeClipboard is { Ready: true } ? null :
        _dualView?.ClipboardUnavailableReason ?? "接続先がクリップボード転送を開始していません。";

    internal void ShowClipboardUnavailableReason()
    {
        if (ClipboardUnavailableReason is { } reason)
            _notices.Show(reason, error: false);
    }

    private bool IsClipboardTarget(RdpView view) =>
        HasConnection && _view == view && _presentation.Visible && _isClipboardTarget?.Invoke(this) != false &&
        PreferredClipboardMode != ClipboardMode.Off && !RdpView.LocalClipboardIsDisabled();

    private void RecoverClipboardFocus()
    {
        if (_view is not { } view || !HasConnection || !_presentation.Visible ||
            !AutomaticClipboardEnabled) return;
        if (IsClipboardTarget(view)) view.SetAutomaticClipboardActive(true);
        else if (NativeInput.GetForegroundWindow() == PlacementOwner.Handle &&
                 HasRemoteFocus(NativeInput.FocusedWindow)) ActivateClipboardInput();
    }

    private async Task SyncClipboardAsync()
    {
        RecoverClipboardFocus();
        if (_dualView?.NativeClipboard is { } native)
        {
            await SyncNativeClipboardAsync(native);
            return;
        }
        if (_view is { ClipboardMode: ClipboardMode.AutomaticAll } standard && IsClipboardTarget(standard))
        {
            standard.SyncAutomaticClipboard();
            WarnStandardClipboard(standard.CopyWarning);
            if (_clipboardToggle.AccessibleDescription != (ClipboardUnavailableReason ?? "オン"))
                UpdateClipboardTools(false);
            return;
        }
        if (_view is not { ClipboardMode: ClipboardMode.AutomaticText } view || !IsClipboardTarget(view))
        {
            _textClipboard.Reset();
            return;
        }
        try
        {
            await _textClipboard.TickAsync(view, () => IsClipboardTarget(view));
        }
        catch (Exception ex) when (Expected(ex) || ex is ExternalException or ArgumentException)
        {
            if (IsClipboardTarget(view))
                WarnClipboard(_textClipboard.FailedCopy, $"テキストを同期できません。{ex.Message}");
        }
    }

    private async Task SyncNativeClipboardAsync(DualMonitorClipboard clipboard, bool? toRemote = null)
    {
        bool IsCurrent() => HasConnection && _dualView?.NativeClipboard == clipboard &&
            _presentation.Visible && _isClipboardTarget?.Invoke(this) != false &&
            PreferredClipboardMode != ClipboardMode.Off && !RdpView.LocalClipboardIsDisabled();
        try
        {
            if (toRemote is bool direction)
                await clipboard.TransferAsync(direction, IsCurrent);
            else
                await clipboard.TickAsync(IsCurrent);
        }
        catch (Exception ex) when (Expected(ex) || ex is IOException or ExternalException)
        {
            if (!IsCurrent()) return;
            string reason = $"クリップボードを同期できません。{ex.Message}";
            // A command always answers. Only the automatic sync repeats itself for the same copy.
            if (toRemote is null) WarnClipboard(clipboard.FailedCopy, reason);
            else ReportError(reason);
        }
    }

    private readonly ClipboardWarnings _clipboardWarnings = new();
    private string? _standardClipboardWarning;

    private void WarnClipboard((bool ToRemote, uint Copy) source, string reason)
    {
        if (_clipboardWarnings.IsNew(source.ToRemote, source.Copy, reason)) ReportError(reason);
    }

    // ActiveX retries every tick and often succeeds on the second, so only a repeated failure is worth a notice.
    private void WarnStandardClipboard(string? warning)
    {
        if (warning is not null && warning == _standardClipboardWarning)
            WarnClipboard((true, RdpView.GetClipboardSequenceNumber()), $"クリップボードを同期できません。{warning}");
        _standardClipboardWarning = warning;
    }

    private void ClipboardTransferFailed(DualMonitorClipboard clipboard, string reason)
    {
        if (_transfer is { } shown && (shown.ToRemote, shown.Copy) == clipboard.FailedCopy) EndClipboardTransfer();
        WarnClipboard(clipboard.FailedCopy, reason);
    }

    private const int TransferIdleMilliseconds = 5000;
    private readonly ContextMenuStrip _clipboardMenu = new() { Font = Ui.Body };
    private readonly System.Windows.Forms.Timer _transferTimer = new() { Interval = 120 };
    private DualMonitorClipboard.TransferProgress? _transfer;
    private RdpManager.FileTransfer.TransferActivity? _transferRun;
    private long _transferSeen;
    private long _transferHintShown;

    internal bool IsTransferringClipboardFile => _transfer is not null;

    private void ConfigureClipboardTransfer()
    {
        _clipboardToggle.ContextMenuStrip = _clipboardMenu;
        _clipboardMenu.Opening += (_, e) =>
        {
            while (_clipboardMenu.Items.Count > 0) _clipboardMenu.Items[0].Dispose();
            if (_transferRun is { } run)
                _clipboardMenu.Items.Add("転送を中止", null, (_, _) => CancelClipboardTransfer(run));
            if (_transfer is null && HasConnection) AppendTransferCommands();
            e.Cancel = _clipboardMenu.Items.Count == 0;
        };
        _clipboardToggle.MouseEnter += (_, _) => UpdateClipboardHint();
        _transferTimer.Tick += (_, _) => TickClipboardTransfer();
    }

    private void ShowClipboardProgress(DualMonitorClipboard.TransferProgress? progress)
    {
        if (progress is null)
        {
            EndClipboardTransfer();
            return;
        }
        // The cancel command of an open menu must not stop the transfer that follows.
        if (_transfer is not { } shown || (shown.ToRemote, shown.Copy) != (progress.ToRemote, progress.Copy))
            _transferRun = new RdpManager.FileTransfer.TransferActivity("", false);
        _transferRun!.Detail = DescribeTransfer(progress);
        _transfer = progress;
        _transferSeen = Environment.TickCount64;
        _clipboardToggle.SetTransfer(progress.ToRemote);
        _transferTimer.Start();
    }

    private void EndClipboardTransfer()
    {
        _transferTimer.Stop();
        if (_transfer is null) return;
        _transfer = null;
        _transferRun = null;
        _clipboardMenu.Close();
        if (IsDisposed || Disposing) return;
        _clipboardToggle.SetTransfer(null);
        UpdateClipboardHint();
    }

    private void TickClipboardTransfer()
    {
        long now = Environment.TickCount64;
        // Receiving is driven by the application that pastes. It may simply stop reading.
        if (_transfer is { ToRemote: false } && now - _transferSeen >= TransferIdleMilliseconds &&
            _dualView?.NativeClipboard?.IsReadingRemoteFile != true)
        {
            EndClipboardTransfer();
            return;
        }
        _clipboardToggle.AdvanceTransfer();
        if (now - _transferHintShown >= 500 && _clipboardToggle.IsHandleCreated &&
            NativeInput.WindowFromPoint(Cursor.Position) == _clipboardToggle.Handle)
            UpdateClipboardHint();
    }

    private void UpdateClipboardHint()
    {
        _transferHintShown = Environment.TickCount64;
        _clipboardHint.SetToolTip(_clipboardToggle, _transfer is { } transfer ? DescribeTransfer(transfer) :
            ClipboardUnavailableReason ?? "クリップボードの常時双方向同期");
    }

    internal static string DescribeTransfer(DualMonitorClipboard.TransferProgress progress)
    {
        string amount = $"{progress.Bytes / 1048576d:N1} MiB";
        if (progress.Total != 0)
            amount += $" / {progress.Total / 1048576d:N1} MiB（{Math.Min(100, progress.Bytes * 100d / progress.Total):0}%）";
        return $"{(progress.ToRemote ? "接続先へ送信中" : "接続先から受信中")}\n{progress.File}\n{amount}";
    }

    internal void CancelClipboardTransfer() => CancelClipboardTransfer(_transferRun);

    private void CancelClipboardTransfer(object? run)
    {
        if (run is null || run != _transferRun) return;
        _dualView?.NativeClipboard?.CancelTransfer();
        EndClipboardTransfer();
    }

    private void SyncCaptureCommand()
    {
        bool enabled = HasConnection && !_takingScreenshot;
        _captureButton.Enabled = enabled;
        foreach (var bar in _monitorBars.Values)
            bar.Capture.Enabled = enabled;
    }

    private async Task SaveScreenshotAsync(Control? origin = null)
    {
        RdpView? view = _view;
        DualMonitorView? dual = _dualView;
        if (!HasConnection || (view is null && dual is null) || _takingScreenshot)
            return;
        try
        {
            Rectangle area = origin is null ? CaptureWorkingArea() : Screen.FromControl(origin).WorkingArea;
            _takingScreenshot = true;
            _hint.Hide(origin ?? _captureButton);
            SyncCaptureCommand();
            if (_fullScreen)
                SetMonitorBarsCapturing(true);
            _notices.SetCapturing(true);
            LayoutDesktop();
            await Task.Delay(180);
            if (view == _view && dual == _dualView && HasConnection)
            {
                using Bitmap image = dual?.CopyDisplayedFrame() ?? CaptureToast.WithoutToasts(() =>
                {
                    var capture = SessionCapture.Capture(view!, out var viewport);
                    area = Screen.FromRectangle(viewport.Area).WorkingArea;
                    return capture;
                });
                string? path = null;
                var results = new List<string>();
                try
                {
                    Clipboard.SetImage(image);
                    results.Add("クリップボードにコピーしました。");
                }
                catch (ExternalException ex) { results.Add($"クリップボードにコピーできません。{ex.Message}"); }
                try
                {
                    if (_screenshots?.Folder() is { Length: > 0 } folder)
                    {
                        path = SessionCapture.SavePng(image, _profile.Name, folder);
                        results.Add($"PNGを保存しました。{Path.GetFileName(path)}");
                    }
                }
                catch (Exception ex) when (Expected(ex) || ex is IOException or ExternalException)
                {
                    results.Add($"PNGを保存できません。{ex.Message}");
                }
                if (path is not null)
                {
                    try
                    {
                        _captureHistory?.Add(ProfileId, [new CaptureHistoryEntry(path, DateTimeOffset.Now,
                            Path.GetFileNameWithoutExtension(path), dual?.DisplayedScreenLabel ?? "画面 1",
                            false, RecordingSegment.CreatePreview(image))]);
                    }
                    catch (Exception ex) when (RecordingSegment.Expected(ex))
                    {
                        results.Add($"撮影履歴に追加できません。{ex.Message}");
                    }
                }
                var snapshot = new Bitmap(image);
                CaptureToast.Display(area, string.Join("\n", results),
                    new CaptureToastItem("スクリーンショット", snapshot, path, snapshot));
            }
        }
        catch (Exception ex) when (Expected(ex) || ex is IOException or ExternalException)
        {
            if (!IsDisposed)
                ReportError($"スクリーンショットを保存できません。{ex.Message}");
        }
        finally
        {
            _takingScreenshot = false;
            if (!IsDisposed)
            {
                LayoutDesktop();
                SetMonitorBarsCapturing(false);
                _notices.SetCapturing(false);
                SyncCaptureCommand();
            }
        }
    }

    private void AddShortcut(string label, RemoteShortcut shortcut) =>
        _keyMenu.Items.Add(label, null, (_, _) => SendShortcut(label, shortcut, null));

    private void SendShortcut(string label, RemoteShortcut? shortcut, KeyboardScan[]? chord)
    {
        if (!HasConnection || !_keyButton.Enabled || _presentation.FindForm() is not Form host)
            return;
        RdpView? view = _view;
        DualMonitorView? embedded = _dualView;
        // ToolStrip restores focus when its popup closes. Give the RDP control focus afterwards.
        host.BeginInvoke(() =>
        {
            if (view != _view || embedded != _dualView || !HasConnection || !_keyButton.Enabled ||
                NativeInput.GetForegroundWindow() != host.Handle)
                return;
            try
            {
                if (embedded is not null)
                {
                    embedded.Focus();
                    if (shortcut is { } builtin) embedded.SendShortcut(builtin);
                    else embedded.SendShortcut(chord!);
                }
                else if (view is not null)
                {
                    view.Focus();
                    if (shortcut is { } builtin) view.SendShortcut(builtin, host.Handle);
                    else view.SendShortcut(chord!, host.Handle);
                }
            }
            catch (Exception ex) when (Expected(ex))
            {
                ReportError($"キーを送信できません。{label}。{ex.Message}");
            }
        });
    }
}
