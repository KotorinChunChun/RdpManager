using RdpManager.Recording;

namespace RdpManager;

internal sealed partial class SessionWindow
{
    private readonly System.Windows.Forms.Timer _recordingTimer = new() { Interval = 15 };
    private readonly ToolbarButton _recordButton;
    private RecordingSession? _recording;
    private Task<string[]>? _recordingSave;
    private bool _openingRecording;

    private async Task ToggleRecordingAsync()
    {
        if (_recording is not null)
        {
            await StopRecordingAsync();
            return;
        }
        if (!HasConnection || _openingRecording || _recordingSave is not null) return;
        if (_dualView is not { HasRecordingFrame: true } view)
        {
            ReportError("この接続方式からは元解像度の画素を取得できません。接続設定で「図から選択（アプリ内）」を選んで接続してください。");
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
            using var editor = new RecordingEditor(ProfileName, view.CanRecordRemoteAudio, ffmpeg, encoderIssue, microphones, microphoneIssue);
            if (editor.ShowDialog(_presentation.FindForm() ?? this) != DialogResult.OK || editor.Result is not { } options ||
                _closing || !HasConnection || _dualView != view)
                return;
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
        var recording = new RecordingSession(options);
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
            if (!_closing && !IsDisposed)
                ReportError(errors.Length > 0 || failure is not null
                    ? $"録画の保存先　{recording.Directory}\n{failure ?? string.Join("\n", errors)}"
                    : $"録画を保存しました。{recording.Directory}", error: errors.Length > 0 || failure is not null);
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
