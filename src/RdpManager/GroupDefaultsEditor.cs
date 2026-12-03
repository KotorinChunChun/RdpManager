using RdpManager.Core;

namespace RdpManager;

internal sealed class GroupDefaultsEditor : EditorForm
{
    private static readonly AudioChoice[] Microphones = [AudioChoice.Disabled, AudioChoice.Default];
    private static readonly AudioChoice[] Speakers = [AudioChoice.Disabled, AudioChoice.Default, AudioChoice.RemotePlayback];
    private readonly TextBox _resolution = new();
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
        _resolution.Text = new ResolutionPreset(defaults.Options.Width, defaults.Options.Height).ToString();
        _auto.Checked = defaults.AutomaticResolution;
        _auto.CheckedChanged += (_, _) => _resolution.Enabled = !_auto.Checked;
        _resolution.Enabled = !_auto.Checked;
        AddField("解像度", Ui.Row(_resolution, _auto));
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
        if (!ResolutionPreset.TryParse(_resolution.Text, out var size))
            throw new InvalidDataException("解像度を幅×高さの形式で入力してください。");
        _save(new(new SessionOptions(size.Width, size.Height, Microphones[_microphone.SelectedIndex], Speakers[_speaker.SelectedIndex])
        {
            ShrinkToFit = _shrink.Checked,
            EnlargeToFit = _enlarge.Checked
        }, _auto.Checked, (ClipboardMode)_clipboard.SelectedIndex));
    }
}
