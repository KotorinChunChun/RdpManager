using RdpManager.Core;

namespace RdpManager;

internal sealed class QuickResolutionField : IDisposable
{
    private readonly ResolutionPresetStore _store;
    private readonly Action<ResolutionPreset> _apply;
    private readonly Action<string> _report;
    private readonly ToolTip _hint = new();
    private ResolutionPreset _current;

    internal ResolutionComboBox Input { get; } = new()
    {
        Width = 140, MaxDropDownItems = 16, DropDownWidth = 230, MaxLength = 21,
        AccessibleName = "解像度", Anchor = AnchorStyles.Left, Margin = new Padding(0, 0, 10, 0)
    };

    internal QuickResolutionField(ResolutionPresetStore store, Action<ResolutionPreset> apply, Action<string> report)
    {
        _store = store;
        _apply = apply;
        _report = report;
        const string instructions = "一覧から選択するか、幅×高さを入力してEnterで登録・適用";
        Input.AccessibleDescription = instructions;
        _hint.SetToolTip(Input, instructions);
        Input.DropDown += (_, _) => RefreshChoices();
        Input.SelectionChangeCommitted += (_, _) =>
        {
            if (Input.SelectedItem is ResolutionPreset choice && choice != _current)
                _apply(choice);
        };
        Input.KeyDown += (_, e) =>
        {
            if (e.KeyCode == Keys.Enter && !Input.DroppedDown)
            {
                e.SuppressKeyPress = true;
                Register();
            }
        };
    }

    internal void ShowCurrent(ResolutionPreset current)
    {
        _current = current;
        if (Input.Items.Contains(current))
            Input.SelectedItem = current;
        else
            Input.Text = current.ToString();
    }

    private void RefreshChoices()
    {
        IReadOnlyList<ResolutionPreset> choices;
        try
        {
            choices = _store.List();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            _report($"登録した解像度を読み込めません。{ex.Message}");
            choices = new ResolutionPresetStore().List();
        }
        Input.BeginUpdate();
        try
        {
            Input.SetChoices(_current.IsValid && !choices.Contains(_current) ? [.. choices, _current] : choices);
            ShowCurrent(_current);
        }
        finally
        {
            Input.EndUpdate();
        }
    }

    private void Register()
    {
        if (!ResolutionPreset.TryParse(Input.Text, out var preset))
        {
            _report($"解像度は幅×高さの形式で、各辺を{SessionOptions.MinDimension}～{SessionOptions.MaxDimension}の範囲で入力してください。");
            return;
        }
        try
        {
            _store.Add(preset);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            _report($"解像度を登録できません。{ex.Message}");
            return;
        }
        RefreshChoices();
        if (preset != _current)
            _apply(preset);
        else
            _report($"{preset} を登録しました。");
    }

    public void Dispose() => _hint.Dispose();
}
