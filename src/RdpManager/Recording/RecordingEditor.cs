namespace RdpManager.Recording;

internal sealed class RecordingEditor : EditorForm
{
    private readonly ComboBox _format = new() { DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly ComboBox _fps = new() { DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly TextBox _directory = new()
    {
        Text = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Videos", "RdpManager")
    };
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

    internal RecordingEditor(string connection, bool remoteReady, string? ffmpeg, string? encoderIssue,
        string[] microphones, string? microphoneIssue)
        : base("録画設定", "録画開始", width: 650)
    {
        _ffmpeg = ffmpeg;
        _encoderIssue = encoderIssue;
        _microphoneIssue = microphoneIssue;
        _remoteReady = remoteReady;
        _format.Items.AddRange(["MP4", "GIF", "APNG"]);
        _fps.Items.AddRange([1, 2, 5, 10]);
        _fps.SelectedItem = 5;
        _microphone.Items.AddRange(microphones);
        if (microphones.Length > 0) _microphone.SelectedIndex = 0;
        _remote.Text = $"「{connection}」の再生音を録音";
        _remote.MaximumSize = new Size(420, 0);
        _videoOnly = Ui.Button("映像のみで開始", (_, _) =>
        {
            _recordMicrophone.Checked = _remote.Checked = false;
            ((Button)AcceptButton!).PerformClick();
        });
        AddField("録画する接続", Ui.Label(connection));
        AddField("保存先", _directory);
        AddField("形式", _format);
        AddField("フレームレート", _fps);
        AddField("録画するマイク", _recordMicrophone);
        AddField("入力機器", _microphone);
        AddField("接続先の再生音", _remote);
        AddField("ポインター", _pointer);
        AddField("", _availability);
        AddField("", _videoOnly);
        _format.SelectedIndexChanged += (_, _) => UpdateChoices();
        _recordMicrophone.CheckedChanged += (_, _) => UpdateChoices();
        _remote.CheckedChanged += (_, _) => UpdateChoices();
        _format.SelectedIndex = ffmpeg is null ? (int)RecordingFormat.Apng : (int)RecordingFormat.Mp4;
    }

    private bool IsMp4 => _format.SelectedIndex == (int)RecordingFormat.Mp4;

    private void UpdateChoices()
    {
        _fps.Enabled = !IsMp4;
        _recordMicrophone.Enabled = _remote.Enabled = IsMp4;
        _microphone.Enabled = IsMp4 && _recordMicrophone.Checked && _microphone.Items.Count > 0;
        string[] issues = [.. new[]
        {
            IsMp4 ? _encoderIssue : null,
            IsMp4 && _recordMicrophone.Checked && _microphone.Items.Count == 0
                ? _microphoneIssue ?? "Windowsが利用できる録音機器を返しませんでした。" : null,
            IsMp4 && _remote.Checked && !_remoteReady ? "このRDP接続で録画用の再生音チャンネルを確認できません。" : null
        }.OfType<string>()];
        _availability.Text = IsMp4 ? string.Join("\n", new[] { "30 fps" }.Concat(issues)) : "";
        if (!IsMp4 && _ffmpeg is null)
            _availability.Text = _encoderIssue ?? "";
        _videoOnly.Enabled = IsMp4 && _ffmpeg is not null &&
            (_recordMicrophone.Checked && _microphone.Items.Count == 0 || _remote.Checked && !_remoteReady);
    }

    protected override void ReadValues()
    {
        if (string.IsNullOrWhiteSpace(_directory.Text) || !Path.IsPathFullyQualified(_directory.Text))
            throw new InvalidDataException("録画の保存先を絶対パスで指定してください。");
        var format = (RecordingFormat)_format.SelectedIndex;
        if (IsMp4 && _ffmpeg is null)
            throw new InvalidDataException(_encoderIssue ?? "FFmpegを利用できません。");
        if (IsMp4 && (_recordMicrophone.Checked && _microphone.SelectedItem is null || _remote.Checked && !_remoteReady))
            throw new InvalidDataException("利用できる音源を選ぶか「映像のみで開始」を選んでください。");
        string directory = Path.GetFullPath(_directory.Text);
        Directory.CreateDirectory(directory);
        Result = new RecordingOptions(directory, format, IsMp4 ? 30 : (int)_fps.SelectedItem!, _pointer.Checked,
            IsMp4 && _recordMicrophone.Checked ? (string?)_microphone.SelectedItem : null, IsMp4 && _remote.Checked, _ffmpeg);
    }
}
