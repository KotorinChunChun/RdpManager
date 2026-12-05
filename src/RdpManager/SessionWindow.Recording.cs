using RdpManager.Core;
using RdpManager.Recording;
using RdpManager.Windows;

namespace RdpManager;

internal sealed partial class SessionWindow
{
    private readonly System.Windows.Forms.Timer _recordingTimer = new() { Interval = 15 };
    private readonly ToolbarButton _recordButton;
    private readonly ToolbarButton _recordMenuButton;
    private readonly ContextMenuStrip _recordMenu = new() { Font = Ui.Body };
    private readonly LastRecordingStore? _lastRecordings;
    private readonly Control? _noticeHost;
    private bool _autoRecordingEvaluated;
    private bool _recordingStoppedManually;
    private RecordingPreference? _manualRecordingOptions;

    internal const string OpenLastRecordingLabel = "最後の録画を選択して開く";

    private void ShowRecordingMenu(Control anchor)
    {
        while (_recordMenu.Items.Count > 0) _recordMenu.Items[0].Dispose();
        _recordMenu.Items.Add("録画設定から開始…", null, async (_, _) => await OpenRecordingEditorAsync())
            .Enabled = HasConnection && _dualView is not null && _recording is null && _recordingSave is null && !_openingRecording;
        _recordMenu.Items.Add(new ToolStripSeparator());
        string[] files = _lastRecordings?.ExistingFiles(ProfileId) ?? [];
        _recordMenu.Items.Add(OpenLastRecordingLabel, null, (_, _) =>
        {
            try { ExplorerSelection.Open(_lastRecordings?.ExistingFiles(ProfileId) ?? []); }
            catch (Exception ex) when (RecordingSegment.Expected(ex))
            {
                ReportError($"録画ファイルを開けません。{ex.Message}");
            }
        }).Enabled = files.Length > 0;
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
            ReportError($"「{ProfileName}」の自動録画を開始できません。「画面構成・表示先」でアプリ内の複数画面か「1画面で録画対応の接続を使う」を選んでください。");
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
            if (!_closing && !IsDisposed && HasConnection && _dualView == view && !_recordingStoppedManually)
                StartRecording(new RecordingOptions(options.Directory, options.Format, options.Fps, options.Pointer,
                    options.Microphone, options.RemoteAudio, ffmpeg));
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

    private Rectangle CaptureWorkingArea()
    {
        if (_fullScreenOutputs is { Length: > 0 } outputs)
        {
            var output = outputs.FirstOrDefault(item => item.Sources.Contains(_selectedRemoteMonitor))
                ?? outputs.FirstOrDefault(item => item.Bounds.Contains(Cursor.Position)) ?? outputs[0];
            return Screen.FromRectangle(output.Bounds).WorkingArea;
        }
        return Screen.FromControl(_presentation).WorkingArea;
    }

    private void RecordingCompleted(SavedRecording recording)
    {
        try { _lastRecordings?.Save(ProfileId, recording.Part, recording.Files.Select(file => file.Path).ToArray()); }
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
            return new CaptureToastItem($"画面 {file.Screen}", preview, file.Path);
        }).ToArray();
        CaptureToast.Display(recording.WorkingArea,
            $"「{ProfileName}」の録画を保存しました（区間 {recording.Part}・{recording.Duration:hh\\:mm\\:ss}）\n{Path.GetDirectoryName(recording.Files[0].Path)}",
            items);
    }
    private RecordingSession? _recording;
    private Task<string[]>? _recordingSave;
    private bool _openingRecording;

    private async Task ToggleRecordingAsync()
    {
        if (_recording is not null)
        {
            _recordingStoppedManually = true;
            await StopRecordingAsync();
            return;
        }
        if (!HasConnection || _openingRecording || _recordingSave is not null) return;
        var options = _manualRecordingOptions ?? _profile.AutoRecording ??
            new RecordingPreference(RecordingEditor.DefaultDirectory, RecordingFormat.Apng, 5, false);
        if (_dualView is not { HasRecordingFrame: true } view)
        {
            ReportError("この接続方式からは元解像度の画素を取得できません。「画面構成・表示先」でアプリ内の複数画面か「1画面で録画対応の接続を使う」を選んでください。");
            return;
        }
        try
        {
            if (options.RemoteAudio && !view.CanRecordRemoteAudio)
                throw new InvalidOperationException("このRDP接続で録画用の再生音チャンネルを確認できません。");
            string? ffmpeg = options.Format == RecordingFormat.Mp4 ? FfmpegRecording.Find() : null;
            StartRecording(new RecordingOptions(options.Directory, options.Format, options.Fps, options.Pointer,
                options.Microphone, options.RemoteAudio, ffmpeg));
        }
        catch (Exception ex) when (RecordingSegment.Expected(ex))
        {
            ReportError($"録画を開始できません。{ex.Message}");
        }
    }

    private async Task OpenRecordingEditorAsync()
    {
        if (!HasConnection || _recording is not null || _openingRecording || _recordingSave is not null) return;
        if (_dualView is not { HasRecordingFrame: true } view)
        {
            ReportError("この接続方式からは元解像度の画素を取得できません。「画面構成・表示先」でアプリ内の複数画面か「1画面で録画対応の接続を使う」を選んでください。");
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
                saved: _manualRecordingOptions ?? _profile.AutoRecording);
            if (editor.ShowDialog(_presentation.FindForm() ?? this) != DialogResult.OK || editor.Result is not { } options ||
                _closing || !HasConnection || _dualView != view)
                return;
            _manualRecordingOptions = options.ToPreference();
            StartRecording(options);
        }
        catch (Exception ex) when (RecordingSegment.Expected(ex)) { ReportError(ex.Message); }
        finally
        {
            _openingRecording = false;
            if (!IsDisposed && !_closing) SyncRecordingCommand();
        }
    }

    internal string StartRecording(RecordingOptions options)
    {
        if (_recording is not null || !HasConnection || _dualView is not { HasRecordingFrame: true })
            throw new InvalidOperationException("この接続から録画を開始できません。");
        var recording = new RecordingSession(options, RecordingCompleted,
            () => _presentation.Visible && _presentation.FindForm() is { WindowState: not FormWindowState.Minimized }
                ? CaptureWorkingArea() : Rectangle.Empty, CaptureWorkingArea());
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
                ReportError($"録画の保存先　{recording.Directory}\n{failure ?? string.Join("\n", errors)}");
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
        if (_recording is { } recording)
        {
            var time = recording.Elapsed;
            string clock = time.TotalHours >= 1 ? $"{(int)time.TotalHours}:{time.Minutes:00}:{time.Seconds:00}" : $"{time.Minutes:00}:{time.Seconds:00}";
            _recordButton.SetCommand($"{(recording.IsPaused ? "録画再開待ち" : "録画を停止")} {clock}", ToolbarIcon.None, _hint);
            if (_recordButton.Text != clock) _recordButton.Text = clock;
            if (_recordButton.ToggleState != true) _recordButton.SetToggle(true);
        }
        else
        {
            _recordButton.SetCommand(_recordingSave is null ? "録画" : "録画を保存中", ToolbarIcon.Record, _hint);
            _recordButton.Text = "";
            if (_recordButton.ToggleState != false) _recordButton.SetToggle(false);
        }
        int width = _recordButton.LogicalToDeviceUnits(_recording is null ? 40 : 80);
        if (_recordButton.Width != width)
        {
            _recordButton.Width = width;
            _toolbar.PerformLayout();
        }
        _recordButton.Enabled = _recording is not null || HasConnection && !_openingRecording && _recordingSave is null;
    }
}
