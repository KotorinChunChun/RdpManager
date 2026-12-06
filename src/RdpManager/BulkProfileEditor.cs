using RdpManager.Core;

namespace RdpManager;

internal sealed class BulkProfileEditor : EditorForm
{
    private readonly CheckedListBox _targets = new() { CheckOnClick = true, Height = 124, IntegralHeight = false };
    private readonly TextBox _group = new() { PlaceholderText = "空欄でグループ未設定" };
    private readonly ResolutionComboBox _size = new() { DropDownWidth = 230 };
    private readonly AspectResolutionFields _dimensions = new(new(SessionOptions.Default.Width, SessionOptions.Default.Height), true);
    private readonly ComboBox _mic = Choices("録音しない", "Windowsの既定");
    private readonly ComboBox _speaker = Choices("再生しない", "Windowsの既定", AudioChoice.RemotePlayback.Name);
    private readonly ComboBox _shrink = Choices("オフ", "オン");
    private readonly ComboBox _enlarge = Choices("オフ", "オン");
    private readonly ToolTip _applyHint = new();
    private readonly CheckBox _changeGroup;
    private readonly CheckBox _changeSize;
    private readonly CheckBox _changeMic;
    private readonly CheckBox _changeSpeaker;
    private readonly CheckBox _changeShrink;
    private readonly CheckBox _changeEnlarge;
    private readonly Func<HashSet<Guid>, Func<Profile, Profile>, string?> _save;

    internal BulkProfileEditor(IReadOnlyList<Profile> profiles, HashSet<Guid> selected,
        IReadOnlyList<ResolutionPreset> resolutions, Func<HashSet<Guid>, Func<Profile, Profile>, string?> save,
        IReadOnlyList<string>? groupOrder = null, IReadOnlyDictionary<ResolutionPreset, string>? labels = null,
        IReadOnlyList<ResolutionPreset>? allChoices = null)
        : base("接続先の一括編集")
    {
        _save = save;
        foreach (var profile in profiles)
            _targets.Items.Add(new Target(profile.Id, $"{profile.Name}　{profile.Address}"), selected.Contains(profile.Id));
        AddField("対象の接続先", _targets);
        _size.SetChoices(resolutions, groupOrder: groupOrder, labels: labels, allChoices: allChoices);
        _size.Text = new ResolutionPreset(SessionOptions.Default.Width, SessionOptions.Default.Height).ToString();
        _changeGroup = AddOption("グループ", _group);
        _changeSize = AddOption("解像度", _size);
        var dimensions = Ui.Row(_dimensions.Width, Ui.Label("×"), _dimensions.Height, _dimensions.Lock);
        dimensions.Enabled = false;
        _changeSize.CheckedChanged += (_, _) => dimensions.Enabled = _changeSize.Checked;
        _size.SelectionChangeCommitted += (_, _) =>
        {
            if (_size.SelectedItem is ResolutionPreset selectedSize) _dimensions.SetPreset(selectedSize);
        };
        _size.Validated += (_, _) =>
        {
            if (_changeSize.Checked && ResolutionPreset.TryParse(_size.Text, out var size)) _dimensions.SetPreset(size);
        };
        _dimensions.Changed += () => _size.Text = _dimensions.Size.ToString();
        AddField("幅 × 高さ", dimensions);
        _changeMic = AddOption("マイク", _mic);
        _changeSpeaker = AddOption("スピーカー", _speaker);
        _changeShrink = AddOption("縮小表示", _shrink);
        _changeEnlarge = AddOption("拡大表示", _enlarge);
        AddField("個別編集のみ", new Label
        {
            Text = "表示名・PC名・IP・ポート・アカウント・接続経路・\n個別の音声機器・タグ・お気に入り",
            AutoSize = true, Enabled = false
        });
    }

    private CheckBox AddOption(string name, Control input)
    {
        var apply = new CheckBox { Text = "変更", AutoSize = true, AccessibleName = $"{name}を変更" };
        const string hint = "チェックした項目を次回の接続から適用します。";
        apply.AccessibleDescription = hint;
        _applyHint.SetToolTip(apply, hint);
        input.AccessibleName = name;
        input.Enabled = false;
        apply.CheckedChanged += (_, _) => input.Enabled = apply.Checked;
        AddField(name, Ui.Row(apply, input));
        return apply;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
            _applyHint.Dispose();
        base.Dispose(disposing);
    }

    private static ComboBox Choices(params string[] choices)
    {
        var field = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 250 };
        field.Items.AddRange(choices);
        field.SelectedIndex = 0;
        return field;
    }

    protected override void ReadValues()
    {
        HashSet<Guid> selected = _targets.CheckedItems.Cast<Target>().Select(target => target.Id).ToHashSet();
        if (selected.Count < 2)
            throw new InvalidDataException("一括編集する接続先を2件以上選んでください。");
        if (!_changeGroup.Checked && !_changeSize.Checked && !_changeMic.Checked && !_changeSpeaker.Checked &&
            !_changeShrink.Checked && !_changeEnlarge.Checked)
            throw new InvalidDataException("変更する項目を選んでください。");
        string group = _group.Text.Trim();
        if (_changeGroup.Checked && GroupMoveEditor.IsReserved(group))
            throw new InvalidDataException("このグループ名は予約されています。");
        ResolutionPreset size = default;
        if (_changeSize.Checked && !ResolutionPreset.TryParse(_size.Text, out size))
            throw new InvalidDataException($"解像度は幅×高さの形式で、各辺を{SessionOptions.MinDimension}～{SessionOptions.MaxDimension}の範囲で入力してください。");

        if (_save(selected, Apply) is string error)
            throw new IOException(error);

        Profile Apply(Profile profile)
        {
            SessionOptions previous = profile.Options;
            AudioChoice speaker = _changeSpeaker.Checked ? _speaker.SelectedIndex switch
            {
                0 => AudioChoice.Disabled, 1 => AudioChoice.Default, _ => AudioChoice.RemotePlayback
            } : previous.Speaker;
            var options = previous with
            {
                Width = _changeSize.Checked ? size.Width : previous.Width,
                Height = _changeSize.Checked ? size.Height : previous.Height,
                LockAspectRatio = _changeSize.Checked ? _dimensions.Lock.Checked : previous.LockAspectRatio,
                Microphone = _changeMic.Checked ? (_mic.SelectedIndex == 0 ? AudioChoice.Disabled : AudioChoice.Default) : previous.Microphone,
                Speaker = speaker,
                RemoteSpeaker = speaker.Id == AudioChoice.RemotePlayback.Id ? previous.RemoteSpeaker : null,
                ShrinkToFit = _changeShrink.Checked ? _shrink.SelectedIndex == 1 : previous.ShrinkToFit,
                EnlargeToFit = _changeEnlarge.Checked ? _enlarge.SelectedIndex == 1 : previous.EnlargeToFit
            };
            return profile with { Group = _changeGroup.Checked ? group : profile.Group, Options = options };
        }
    }

    private sealed record Target(Guid Id, string Caption)
    {
        public override string ToString() => Caption;
    }
}
