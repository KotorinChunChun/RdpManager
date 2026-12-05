namespace RdpManager;

internal sealed class GroupMoveEditor : EditorForm
{
    private sealed record Destination(string? Name)
    {
        public override string ToString() => Name switch
        {
            null => "新しいグループを作成して移動…",
            "" => "グループ未設定",
            _ => Name
        };
    }

    private readonly ComboBox _destinations = new() { DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly TextBox _name = new() { PlaceholderText = "新しいグループ名" };
    private readonly Label _changes = new() { AutoSize = true, MaximumSize = new Size(420, 0), AccessibleName = "次回接続の設定差分" };
    private readonly string[] _existing;
    private readonly Func<string, string> _describe;
    private readonly Func<string, string?> _save;

    internal GroupMoveEditor(int count, string[] groups, string? initial, Func<string, string> describe, Func<string, string?> save)
        : base("所属グループの変更", "移動")
    {
        _existing = groups;
        _describe = describe;
        _save = save;
        _destinations.Items.AddRange(new[] { "" }.Concat(groups).Select(name => new Destination(name)).Append(new(null)).ToArray());
        AddField("対象", Ui.Label($"{count:N0}台"));
        AddField("移動先", _destinations);
        AddField("グループ名", _name);
        AddField("", _changes);
        _destinations.SelectedIndexChanged += (_, _) => UpdateChoice();
        _name.TextChanged += (_, _) => UpdateChoice();
        var existing = _destinations.Items.Cast<Destination>().FirstOrDefault(choice =>
            string.Equals(choice.Name, initial ?? "", StringComparison.OrdinalIgnoreCase));
        _destinations.SelectedItem = existing ?? _destinations.Items[0];
    }

    internal static bool IsReserved(string name) => name is "すべて" or "グループ未設定";

    private (string? Group, string? Error, bool ExistingName) DestinationChoice()
    {
        if ((_destinations.SelectedItem as Destination)?.Name is string saved)
            return (saved, null, false);
        string typed = _name.Text.Trim();
        if (typed.Length == 0) return (null, "グループ名を入力してください。", false);
        if (IsReserved(typed)) return (null, "この名前は予約されています。", false);
        string? existing = _existing.FirstOrDefault(name => name.Equals(typed, StringComparison.OrdinalIgnoreCase));
        return (existing ?? typed, null, existing is not null);
    }

    private void UpdateChoice()
    {
        _name.Enabled = (_destinations.SelectedItem as Destination)?.Name is null;
        var choice = DestinationChoice();
        var accept = (Button)AcceptButton!;
        accept.Enabled = choice.Error is null;
        accept.Text = choice.ExistingName ? $"既存の「{choice.Group}」へ移動" : "移動";
        ShowError(choice.Error ?? "");
        _changes.Text = choice.Group is { } group ? _describe(group) : "";
        _changes.Visible = _changes.Text.Length > 0;
    }

    protected override void ReadValues()
    {
        var choice = DestinationChoice();
        if (choice.Group is not { } group)
            throw new InvalidDataException(choice.Error);
        if (_save(group) is string error)
            throw new IOException(error);
    }
}
