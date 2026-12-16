using RdpManager.Core;

namespace RdpManager.Recording;

internal sealed class RecordingEditor : EditorForm
{
    private readonly ComboBox _saveMode = new() { DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly TextBox _title = new() { MaxLength = RecordingPreference.TitleMaxLength };
    private readonly IReadOnlyList<Rectangle>? _monitors;
    private readonly IReadOnlyList<Guid>? _screenIds;
    private readonly ComboBox _format = new() { DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly ComboBox _fps = new() { DropDownStyle = ComboBoxStyle.DropDownList };
    internal static string DefaultDirectory
    {
        get
        {
            string videos = Environment.GetFolderPath(Environment.SpecialFolder.MyVideos, Environment.SpecialFolderOption.DoNotVerify);
            return Path.Combine(videos, "RdpManager");
        }
    }
    private readonly TextBox _directory = new() { Text = DefaultDirectory };
    private readonly CheckBox _pointer = new() { Text = "ポインターを含める", AutoSize = true };
    private readonly CheckBox _recordMicrophone = new() { Text = "マイクを録音", AutoSize = true };
    private readonly ComboBox _microphone = new() { DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly CheckBox _remote = new() { AutoSize = true };
    private readonly Label _availability = new() { AutoSize = true, MaximumSize = new Size(410, 0) };
    private readonly string? _ffmpeg;
    private readonly string? _encoderIssue;
    private readonly string? _microphoneIssue;
    private readonly bool _remoteReady;
    private readonly Button _videoOnly;
    internal RecordingOptions? Result { get; private set; }
    internal bool AutoEnabled => _autoEnabled?.Checked == true;
    private readonly CheckBox? _autoEnabled;
    private readonly CheckedListBox? _screens;

    internal RecordingEditor(string connection, bool remoteReady, string? ffmpeg, string? encoderIssue,
        string[] microphones, string? microphoneIssue, bool configureAuto = false, RecordingPreference? saved = null,
        IReadOnlyList<Rectangle>? monitors = null, IReadOnlyList<Guid>? screenIds = null)
        : base(configureAuto ? "自動録画の設定" : "録画設定", configureAuto ? "適用" : "録画開始", width: 650)
    {
        _monitors = monitors;
        _screenIds = screenIds;
        _saveMode.Items.AddRange(["画面ごとに保存", "全画面を1ファイルにまとめる"]);
        _saveMode.SelectedIndex = saved?.CombineScreens == true ? 1 : 0;
        _title.Text = saved?.Title ?? "";
        _ffmpeg = ffmpeg;
        _encoderIssue = encoderIssue;
        _microphoneIssue = microphoneIssue;
        _remoteReady = remoteReady;
        _format.Items.AddRange(["MP4", "GIF", "APNG"]);
        _fps.Items.AddRange([1, 2, 5, 10]);
        _fps.SelectedItem = saved is { Format: not RecordingFormat.Mp4 } ? saved.Fps : 5;
        if (configureAuto && saved?.Microphone is { } savedMic && !microphones.Contains(savedMic, StringComparer.Ordinal))
            microphones = [.. microphones, savedMic];
        _microphone.Items.AddRange(microphones);
        if (microphones.Length > 0) _microphone.SelectedIndex = 0;
        _remote.Text = $"「{connection}」の再生音を録音";
        _remote.MaximumSize = new Size(420, 0);
        _videoOnly = Ui.Button("映像のみで開始", (_, _) =>
        {
            _recordMicrophone.Checked = _remote.Checked = false;
            ((Button)AcceptButton!).PerformClick();
        });
        if (saved is not null)
        {
            _directory.Text = saved.Directory;
            _pointer.Checked = saved.Pointer;
            _recordMicrophone.Checked = saved.Microphone is not null;
            if (saved.Microphone is not null) _microphone.SelectedItem = saved.Microphone;
            _remote.Checked = saved.RemoteAudio;
        }
        _pointer.Checked = saved?.Pointer ?? configureAuto;
        AddField("録画する接続", Ui.Label(connection));
        if (monitors is { Count: > 1 })
        {
            int[]? selected = saved?.ScreenIds is { } selectedIds && screenIds is not null
                ? Enumerable.Range(0, screenIds.Count).Where(index => selectedIds.Contains(screenIds[index])).ToArray()
                : saved is { ScreenMask: not 0 } ? RecordingPreference.SelectedScreens(saved.ScreenMask, monitors.Count) : null;
            _screens = MonitorTargetEditor.ScreenChoices(monitors, selected);
            AddField("録画する画面", _screens);
        }
        if (configureAuto)
        {
            _autoEnabled = new CheckBox { Text = "接続時に自動で録画を開始する", AutoSize = true, Checked = saved is not null };
            AddField("", _autoEnabled);
            AddField("対応する接続方式", Ui.Label("RdpManager内の複数画面、または録画対応の1画面"));
        }
        AddField("録画の保存方式", _saveMode);
        AddField("タイトル", _title);
        AddField("保存先", _directory);
        AddField("形式", _format);
        AddField("フレームレート", _fps);
        AddField("録画するマイク", _recordMicrophone);
        AddField("入力機器", _microphone);
        AddField("接続先の再生音", _remote);
        AddField("ポインター", _pointer);
        AddField("", _availability);
        if (!configureAuto) AddField("", _videoOnly);
        _format.SelectedIndexChanged += (_, _) => UpdateChoices();
        _saveMode.SelectedIndexChanged += (_, _) => UpdateChoices();
        _microphone.SelectedIndexChanged += (_, _) => UpdateChoices();
        _recordMicrophone.CheckedChanged += (_, _) => UpdateChoices();
        _remote.CheckedChanged += (_, _) => UpdateChoices();
        _format.SelectedIndex = (int)(saved?.Format ?? RecordingFormat.Mp4);
        UseScrollableFields();
    }

    private bool CombineScreens => _saveMode.SelectedIndex == 1;
    private bool IsMp4 => _format.SelectedIndex == (int)RecordingFormat.Mp4;

    private void UpdateChoices()
    {
        if (_screens is not null) _screens.Enabled = !CombineScreens;
        _fps.Enabled = !IsMp4;
        _recordMicrophone.Enabled = _remote.Enabled = IsMp4;
        _microphone.Enabled = IsMp4 && _recordMicrophone.Checked && _microphone.Items.Count > 0;
        string[] issues = [.. new[]
        {
            IsMp4 ? _encoderIssue : null,
            IsMp4 && _recordMicrophone.Checked && _microphone.SelectedItem is null
                ? _microphoneIssue ?? "使用する録音機器を選んでください。" : null,
            IsMp4 && _remote.Checked && !_remoteReady ? "このRDP接続で録画用の再生音チャンネルを確認できません。" : null
        }.OfType<string>()];
        _availability.Text = IsMp4 ? string.Join("\n", new[] { "30 fps" }.Concat(issues)) : "";
        if (!IsMp4 && _ffmpeg is null)
            _availability.Text = _encoderIssue ?? "";
        if (CombineScreens && _monitors is { Count: > 0 })
        {
            try
            {
                Size frame = CompositeCapture.Validate(_monitors, (RecordingFormat)_format.SelectedIndex);
                _availability.Text += $"\n合成する外接寸法　{frame.Width} × {frame.Height}";
            }
            catch (InvalidDataException ex) { _availability.Text += $"\n{ex.Message}"; }
        }
        _videoOnly.Enabled = IsMp4 && _ffmpeg is not null &&
            (_recordMicrophone.Checked && _microphone.SelectedItem is null || _remote.Checked && !_remoteReady);
    }

    protected override void ReadValues()
    {
        if (_autoEnabled is { Checked: false }) return;
        if (!CapturePathSafety.IsLocalDrivePath(_directory.Text))
            throw new InvalidDataException("録画の保存先にはローカルドライブ上の絶対パスを指定してください。");
        var format = (RecordingFormat)_format.SelectedIndex;
        if (_autoEnabled is null && IsMp4 && _ffmpeg is null)
            throw new InvalidDataException(_encoderIssue ?? "FFmpegを利用できません。");
        if (IsMp4 && (_recordMicrophone.Checked && _microphone.SelectedItem is null || _remote.Checked && !_remoteReady))
            throw new InvalidDataException("利用できる音源を選ぶか「映像のみで開始」を選んでください。");
        if (!CombineScreens && _screens?.CheckedItems.Count == 0)
            throw new InvalidDataException("録画する画面を1枚以上選んでください。");
        if (CombineScreens && _monitors is { Count: > 0 })
            _ = CompositeCapture.Validate(_monitors, format);
        int mask = CombineScreens || _screens is null || _screens.CheckedItems.Count == _screens.Items.Count ? 0 :
            _screens.CheckedIndices.Cast<int>().Aggregate(0, (value, index) => value | (1 << index));
        string directory = Path.GetFullPath(_directory.Text);
        CapturePathSafety.EnsureNoReparsePoint(directory);
        if (_autoEnabled is null)
        {
            Directory.CreateDirectory(directory);
            CapturePathSafety.EnsureNoReparsePoint(directory);
        }
        Result = new RecordingOptions(directory, format, IsMp4 ? 30 : (int)_fps.SelectedItem!, _pointer.Checked,
            IsMp4 && _recordMicrophone.Checked ? (string?)_microphone.SelectedItem : null, IsMp4 && _remote.Checked, _ffmpeg, mask,
            CombineScreens, string.IsNullOrWhiteSpace(_title.Text) ? null : _title.Text.Trim(),
            mask != 0 && _screenIds is not null ? _screens!.CheckedIndices.Cast<int>().Select(index => _screenIds[index]).ToArray() : null);
    }
}
