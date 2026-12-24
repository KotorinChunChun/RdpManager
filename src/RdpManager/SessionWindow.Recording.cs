using RdpManager.Core;
using RdpManager.Recording;
using RdpManager.RemoteDesktop;
using RdpManager.Windows;

namespace RdpManager;

internal sealed partial class SessionWindow
{
    private readonly System.Windows.Forms.Timer _recordingTimer = new() { Interval = 15 };
    private readonly ToolbarButton _recordButton;
    private readonly ToolbarButton _recordMenuButton;
    private readonly ContextMenuStrip _recordMenu = new() { Font = Ui.Body };
    private readonly LastRecordingStore? _lastRecordings;
    private readonly CaptureHistoryStore? _captureHistory;
    private readonly Control? _noticeHost;
    private bool _autoRecordingEvaluated;
    private bool _recordingStoppedManually;
    private RecordingPreference? _manualRecordingOptions;

    internal const string OpenLastRecordingLabel = "録画フォルダを開く";

    internal static string RecordingScreenLimitReason =>
        $"リモート画面が{VirtualMonitorLimits.MaximumRecordingCount + 1}枚以上の接続では録画を使えません。" +
        "画面ごとに動画エンコーダーを起動して無圧縮の画像を渡すため、画面数に比例して負荷が増え、録画が欠けるおそれがあります。" +
        $"録画するときは、画面構成を{VirtualMonitorLimits.MaximumRecordingCount}枚以下にしてください。";

    private bool RecordingBlockedByScreenCount =>
        _dualView is { } view && view.MonitorLayout.Monitors.Length > VirtualMonitorLimits.MaximumRecordingCount;

    private void ShowRecordingMenu(Control anchor)
    {
        while (_recordMenu.Items.Count > 0) _recordMenu.Items[0].Dispose();
        var start = _recordMenu.Items.Add("録画設定から開始…", null, async (_, _) => await OpenRecordingEditorAsync(anchor));
        start.Enabled = HasConnection && _dualView is not null && _recording is null && _recordingSave is null && !_openingRecording &&
            !RecordingBlockedByScreenCount;
        if (RecordingBlockedByScreenCount)
            start.ToolTipText = RecordingScreenLimitReason;
        _recordMenu.Items.Add(new ToolStripSeparator());
        _recordMenu.Items.Add(OpenLastRecordingLabel, null, (_, _) =>
        {
            try { ExplorerSelection.OpenRecordingFolder(_lastRecordings, ProfileId); }
            catch (Exception ex) when (RecordingSegment.Expected(ex))
            {
                ReportError($"録画ファイルを開けません。{ex.Message}");
            }
        }).Enabled = _lastRecordings?.ExistingFolder(ProfileId) is not null;
        _recordMenu.Show(anchor, new Point(0, anchor.Height));
    }

    private async Task StartAutomaticRecordingAsync()
    {
        if (_profile.AutoRecording is not { } options || _recordingStoppedManually ||
            _autoRecordingEvaluated || _recording is not null || _openingRecording)
            return;
        _autoRecordingEvaluated = true;
        if (_dualView is not { HasRecordingFrame: true } view)
        {
            ReportError($"「{ProfileName}」の自動録画を開始できません。「画面構成・表示先」で接続エンジンにIronRDPを選んでください。");
            return;
        }
        if (RecordingBlockedByScreenCount)
        {
            ReportError($"「{ProfileName}」の自動録画を開始できません。{RecordingScreenLimitReason}");
            return;
        }

        _openingRecording = true;
        SyncRecordingCommand();
        try
        {
            string? ffmpeg = options.Format == RecordingFormat.Mp4 ? FfmpegRecording.Find() : null;
            if (options.Microphone is string microphone &&
                !(await FfmpegRecording.MicrophonesAsync(ffmpeg!)).Contains(microphone, StringComparer.Ordinal))
                throw new InvalidOperationException($"録音機器「{microphone}」が見つかりません。");
            if (options.RemoteAudio)
            {
                long deadline = Environment.TickCount64 + 3000;
                while (_dualView == view && view.RecordingAudioAvailability is null && Environment.TickCount64 < deadline)
                    await Task.Delay(100);
                if (_dualView == view && !view.CanRecordRemoteAudio)
                    throw new InvalidOperationException("このRDP接続で録画用の再生音チャンネルを確認できません。");
            }
            var request = new RecordingOptions(options.Directory, options.Format, options.Fps, options.Pointer,
                options.Microphone, options.RemoteAudio, ffmpeg, options.ScreenMask, options.CombineScreens, options.Title, options.ScreenIds);
            await CheckCompositeAsync(request, view);
            if (!_closing && !IsDisposed && HasConnection && _dualView == view && !_recordingStoppedManually)
                StartRecording(request);
        }
        catch (Exception ex) when (RecordingSegment.Expected(ex))
        {
            if (!_closing && !IsDisposed && _dualView == view)
                ReportError($"「{ProfileName}」の自動録画を開始できません。{ex.Message}");
        }
        finally
        {
            _openingRecording = false;
            if (!_closing && !IsDisposed)
            {
                SyncRecordingCommand();
                if (_dualView != view && _recording is null && !_recordingStoppedManually)
                {
                    _autoRecordingEvaluated = false;
                    if (HasConnection) _ = StartAutomaticRecordingAsync();
                }
            }
        }
    }

    private Rectangle? CaptureOutputBounds() => _fullScreenOutputs is { Length: > 0 } outputs
        ? (outputs.FirstOrDefault(item => item.Sources.Contains(_selectedRemoteMonitor))
            ?? outputs.FirstOrDefault(item => item.Bounds.Contains(Cursor.Position)) ?? outputs[0]).Bounds
        : null;

    private Rectangle CaptureWorkingArea() => CaptureOutputBounds() is { } bounds
        ? Screen.FromRectangle(bounds).WorkingArea : Screen.FromControl(_presentation).WorkingArea;

    private void RecordingCompleted(SavedRecording recording)
    {
        try
        {
            _lastRecordings?.Save(ProfileId, recording.Part, recording.Files.Select(file => file.Path).ToArray(),
                recording.Started, recording.RecordingId);
            _captureHistory?.Add(ProfileId, recording.Files.Select(file => new CaptureHistoryEntry(file.Path,
                DateTimeOffset.Now, string.IsNullOrWhiteSpace(recording.Title) ? Path.GetFileNameWithoutExtension(file.Path) : recording.Title,
                file.Screen == 0 ? "全画面" : $"画面 {file.Screen}", true, file.PreviewPng)).ToArray());
        }
        finally
        {
            Control dispatcher = _noticeHost ?? this;
            if (!dispatcher.IsDisposed && dispatcher.IsHandleCreated)
            {
                try { dispatcher.BeginInvoke(() => ShowRecordingToast(recording)); }
                catch (InvalidOperationException) { }
            }
        }
    }

    private void ShowRecordingToast(SavedRecording recording)
    {
        if (recording.WorkingArea.IsEmpty) return;
        var items = recording.Files.Select(file =>
        {
            Bitmap? preview = null;
            if (file.PreviewPng is { } png)
            {
                using var stream = new MemoryStream(png);
                using var image = new Bitmap(stream);
                preview = new Bitmap(image);
            }
            return new CaptureToastItem(file.Screen == 0 ? "全画面" : $"画面 {file.Screen}", preview, file.Path);
        }).ToArray();
        CaptureToast.Display(recording.WorkingArea,
            $"「{ProfileName}」の録画を保存しました（区間 {recording.Part}・{recording.Duration:hh\\:mm\\:ss}）\n{Path.GetDirectoryName(recording.Files[0].Path)}",
            items);
    }
    private RecordingSession? _recording;
    private Task<string[]>? _recordingSave;
    private bool _savingComposite;
    private bool _openingRecording;

    private async Task ToggleRecordingAsync(Control anchor)
    {
        if (_recording is not null)
        {
            _recordingStoppedManually = true;
            await StopRecordingAsync();
            return;
        }
        await OpenRecordingEditorAsync(anchor);
    }

    private async Task OpenRecordingEditorAsync(Control? anchor = null)
    {
        if (!HasConnection || _recording is not null || _openingRecording || _recordingSave is not null) return;
        if (!UsesDualMonitor)
        {
            if (_profile.GatewayHost.Length > 0)
                ReportError("録画にはIronRDPが必要です。RD Gatewayでは使用できません。");
            else
            {
                using var notice = new NoticeDialog("録画にはIronRDPへの変更と再接続が必要です。変更後にもう一度録画を開始してください。", true, "画面構成・表示先");
                if (notice.ShowDialog(PlacementOwner) == DialogResult.OK) EditFullScreenDestination(anchor);
            }
            return;
        }
        if (_dualView is not { HasRecordingFrame: true } view)
        {
            ReportError("この接続方式からは元解像度の画素を取得できません。「画面構成・表示先」で接続エンジンにIronRDPを選んでください。");
            return;
        }
        _openingRecording = true;
        SyncRecordingCommand();
        try
        {
            string? ffmpeg = null, encoderIssue = null, microphoneIssue = null;
            string[] microphones = [];
            try { ffmpeg = FfmpegRecording.Find(); }
            catch (InvalidOperationException ex) { encoderIssue = ex.Message; }
            if (ffmpeg is not null)
            {
                try { microphones = await FfmpegRecording.MicrophonesAsync(ffmpeg); }
                catch (IOException ex) { microphoneIssue = ex.Message; }
            }
            if (_closing || !HasConnection || _dualView != view || IsDisposed) return;
            using var editor = new RecordingEditor(ProfileName, view.CanRecordRemoteAudio, ffmpeg, encoderIssue, microphones, microphoneIssue,
                saved: _manualRecordingOptions, monitors: view.MonitorLayout.Monitors, screenIds: view.MonitorLayout.ScreenIds);
            if (await SettingsWindow.ShowAsync(_presentation.FindForm() ?? this, editor, anchor) != DialogResult.OK || editor.Result is not { } options ||
                _closing || !HasConnection || _dualView != view)
                return;
            _manualRecordingOptions = options.ToPreference();
            await CheckCompositeAsync(options, view);
            if (!_closing && !IsDisposed && HasConnection && _dualView == view)
                StartRecording(options);
        }
        catch (Exception ex) when (RecordingSegment.Expected(ex)) { ReportError(ex.Message); }
        finally
        {
            _openingRecording = false;
            if (!IsDisposed && !_closing) SyncRecordingCommand();
        }
    }

    private static async Task CheckCompositeAsync(RecordingOptions options, DualMonitorView view)
    {
        if (!options.CombineScreens) return;
        Size frame = CompositeCapture.Validate(view.MonitorLayout.Monitors, options.Format);
        if (options.Format == RecordingFormat.Mp4)
            await FfmpegRecording.CheckCompositeEncoderAsync(options.Ffmpeg ?? FfmpegRecording.Find(), frame);
    }

    internal string StartRecording(RecordingOptions options)
    {
        if (_recording is not null || !HasConnection || _dualView is not { HasRecordingFrame: true } view)
            throw new InvalidOperationException("この接続から録画を開始できません。");
        if (RecordingBlockedByScreenCount)
            throw new InvalidOperationException(RecordingScreenLimitReason);
        options.ToPreference().Validate();
        if (options.CombineScreens)
            _ = CompositeCapture.Validate(view.MonitorLayout.Monitors, options.Format);
        var screens = options.ResolveScreens(view.MonitorLayout);
        if (screens.Length == 0 || screens.Any(index => index < 0) ||
            (!options.CombineScreens && options.ScreenIds is null && (options.ScreenMask >> view.MonitorLayout.Monitors.Length) != 0))
            throw new InvalidOperationException("指定された録画対象の画面が見つかりません。");
        if (!options.CombineScreens && options.ScreenMask != 0 && options.ScreenIds is null)
            options = options with { ScreenIds = screens.Select(index => view.MonitorLayout.ScreenIds[index]).ToArray() };
        var recording = new RecordingSession(options, RecordingCompleted,
            () => _presentation.Visible && _presentation.FindForm() is { WindowState: not FormWindowState.Minimized }
                ? CaptureWorkingArea() : Rectangle.Empty, CaptureWorkingArea(), _profile);
        _recording = recording;
        _recordingTimer.Start();
        CaptureRecordingTick();
        return recording.Directory;
    }

    private void CaptureRecordingTick()
    {
        if (_recording is not { } recording) return;
        if (HasConnection && _dualView is { } view)
        {
            try { recording.Sample(view); }
            catch (IOException ex)
            {
                _ = StopRecordingAsync(ex.Message);
                return;
            }
        }
        else recording.Pause();
        SyncRecordingCommand();
    }

    private Task<string[]>? BeginRecordingSave()
    {
        _recordingTimer.Stop();
        if (_recording is not { } recording) return _recordingSave;
        _recording = null;
        _savingComposite = recording.IsComposite;
        _recordingSave = recording.FinishAsync();
        return _recordingSave;
    }

    private async Task StopRecordingAsync(string? failure = null)
    {
        if (_recording is not { } recording) return;
        var save = BeginRecordingSave()!;
        SyncRecordingCommand();
        try
        {
            string[] errors = await save;
            if (!_closing && !IsDisposed && (errors.Length > 0 || failure is not null))
                ReportError($"録画の保存先　{recording.Directory}\n" +
                    string.Join("\n", failure is null ? errors : [failure, .. errors]));
        }
        catch (Exception ex) when (RecordingSegment.Expected(ex))
        {
            if (!_closing && !IsDisposed) ReportError($"録画の保存先　{recording.Directory}\n{ex.Message}");
        }
        finally
        {
            if (_recordingSave == save) _recordingSave = null;
            if (!_closing && !IsDisposed) SyncRecordingCommand();
        }
    }

    private void StopRecordingBeforeClose()
    {
        var save = BeginRecordingSave();
        if (save is null) return;
        try
        {
            string[] errors = save.GetAwaiter().GetResult();
            if (errors.Length != 0) RecordSaveFailure(string.Join("\n", errors));
        }
        catch (Exception ex) when (RecordingSegment.Expected(ex)) { RecordSaveFailure(ex.Message); }
        _recordingSave = null;

        void RecordSaveFailure(string message)
        {
            DisconnectDetail ??= $"録画の保存中に問題が発生しました。{message}";
            _recordHistory?.Invoke("録画の保存に失敗", message);
        }
    }

    private void SyncRecordingCommand()
    {
        bool recording = _recording is not null;
        TimeSpan time = _recording?.Elapsed ?? TimeSpan.Zero;
        string clock = !recording ? "" : time.TotalHours >= 1
            ? $"{(int)time.TotalHours}:{time.Minutes:00}:{time.Seconds:00}" : $"{time.Minutes:00}:{time.Seconds:00}";
        string label = recording ? $"{(_recording!.IsPaused ? "録画再開待ち" : "録画を停止")} {clock}" :
            _recordingSave is null ? "録画" : _savingComposite ? "合成録画を保存中" : "録画を保存中";
        foreach (var button in _monitorBars.Values.Select(bar => bar.Record).Prepend(_recordButton))
        {
            button.SetCommand(label, recording ? ToolbarIcon.None : ToolbarIcon.Record, _hint);
            if (button.Text != clock) button.Text = clock;
            if (button.ToggleState != recording)
            {
                button.SetToggle(recording);
                button.FlatAppearance.MouseOverBackColor = recording ? ControlPaint.Dark(Ui.Accent) : Color.Empty;
                button.FlatAppearance.MouseDownBackColor = recording ? ControlPaint.DarkDark(Ui.Accent) : Color.Empty;
            }
            int width = button.LogicalToDeviceUnits(recording ? 80 : 40);
            if (button.Width != width)
            {
                button.Width = width;
                button.Parent?.PerformLayout();
            }
            button.Enabled = recording || HasConnection && !_openingRecording && _recordingSave is null;
            button.SetUnavailable(!recording && RecordingBlockedByScreenCount ? RecordingScreenLimitReason : null, _hint);
        }
        _recordMenuButton.SetUnavailable(!recording && RecordingBlockedByScreenCount ? RecordingScreenLimitReason : null, _hint);
    }
}
