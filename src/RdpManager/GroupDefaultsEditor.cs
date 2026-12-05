using RdpManager.Core;

namespace RdpManager;

internal sealed class GroupDefaultsEditor : EditorForm
{
    private static readonly AudioChoice[] Microphones = [AudioChoice.Disabled, AudioChoice.Default];
    private static readonly AudioChoice[] Speakers = [AudioChoice.Disabled, AudioChoice.Default, AudioChoice.RemotePlayback];
    private readonly AspectResolutionFields _resolution;
    private readonly CheckBox _auto = new() { Text = "自動", AutoSize = true };
    private readonly ComboBox _microphone = new() { DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly ComboBox _speaker = new() { DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly ComboBox _clipboard = new() { DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly CheckBox _shrink = new() { Text = "縮小表示", AutoSize = true };
    private readonly CheckBox _enlarge = new() { Text = "拡大表示", AutoSize = true };
    private readonly Action<GroupConnectionDefaults> _save;

    internal GroupDefaultsEditor(string group, GroupConnectionDefaults defaults, Action<GroupConnectionDefaults> save)
        : base("グループの共通設定")
    {
        _save = save;
        AddField("グループ", Ui.Label(group));
        _resolution = new(new(defaults.Options.Width, defaults.Options.Height), defaults.Options.LockAspectRatio);
        _auto.Checked = defaults.AutomaticResolution;
        var dimensions = Ui.Row(_resolution.Width, Ui.Label("×"), _resolution.Height, _resolution.Lock);
        _auto.CheckedChanged += (_, _) => dimensions.Enabled = !_auto.Checked;
        dimensions.Enabled = !_auto.Checked;
        AddField("解像度", _auto);
        AddField("幅 × 高さ", dimensions);
        AddChoices(_microphone, Microphones, defaults.Options.Microphone, "マイク");
        AddChoices(_speaker, Speakers, defaults.Options.Speaker, "スピーカー");
        foreach (ClipboardMode mode in Enum.GetValues<ClipboardMode>())
            _clipboard.Items.Add(SessionWindow.DescribeClipboardMode(mode));
        _clipboard.SelectedIndex = (int)defaults.Clipboard;
        AddField("クリップボード", _clipboard);
        _shrink.Checked = defaults.Options.ShrinkToFit;
        _enlarge.Checked = defaults.Options.EnlargeToFit;
        AddField("表示", Ui.Row(_shrink, _enlarge));
    }

    private void AddChoices(ComboBox box, AudioChoice[] choices, AudioChoice current, string label)
    {
        box.Items.AddRange(choices.Select(choice => choice.Name).ToArray());
        int index = Array.FindIndex(choices, choice => choice.Id == current.Id);
        box.SelectedIndex = index < 0 ? 1 : index;
        AddField(label, box);
    }

    protected override void ReadValues()
    {
        var size = _resolution.Size;
        _save(new(new SessionOptions(size.Width, size.Height, Microphones[_microphone.SelectedIndex], Speakers[_speaker.SelectedIndex])
        {
            LockAspectRatio = _resolution.Lock.Checked,
            ShrinkToFit = _shrink.Checked,
            EnlargeToFit = _enlarge.Checked
        }, _auto.Checked, (ClipboardMode)_clipboard.SelectedIndex));
    }
}
