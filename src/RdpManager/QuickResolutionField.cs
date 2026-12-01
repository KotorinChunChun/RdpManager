using RdpManager.Core;

namespace RdpManager;

internal sealed class QuickResolutionField : IDisposable
{
    private readonly Action<ResolutionPreset> _apply;
    private readonly Action _applyAutomatic;
    private readonly Action<string> _report;
    private readonly ToolTip _hint = new();
    private ResolutionPreset _current;
    private bool _automatic;
    internal ResolutionPresetStore Presets { get; }

    internal ResolutionComboBox Input { get; } = new()
    {
        Width = 140, MaxDropDownItems = 16, DropDownWidth = 230, DropDownStyle = ComboBoxStyle.DropDownList,
        AccessibleName = "解像度", Anchor = AnchorStyles.Left, Margin = new Padding(0, 0, 10, 0)
    };

    internal QuickResolutionField(ResolutionPresetStore store, Action<ResolutionPreset> apply, Action applyAutomatic, Action<string> report)
    {
        Presets = store;
        _apply = apply;
        _applyAutomatic = applyAutomatic;
        _report = report;
        const string instructions = "「自動」または固定解像度を選択。幅と高さを指定するには歯車の「設定」を開きます。";
        Input.AccessibleDescription = instructions;
        _hint.SetToolTip(Input, instructions);
        RefreshChoices(reportFailure: false);
        Input.DropDown += (_, _) => RefreshChoices();
        Input.SelectionChangeCommitted += (_, _) =>
        {
            if (Equals(Input.SelectedItem, ResolutionComboBox.AutomaticChoice))
                _applyAutomatic();
            else if (Input.SelectedItem is ResolutionPreset choice && (_automatic || choice != _current))
                _apply(choice);
        };
    }

    internal void ShowCurrent(ResolutionPreset current, bool automatic = false)
    {
        _current = current;
        _automatic = automatic;
        object selection = automatic ? ResolutionComboBox.AutomaticChoice : current;
        if (!Input.Items.Contains(selection))
            Input.Items.Add(selection);
        Input.SelectedItem = selection;
    }

    internal void RefreshChoices(bool reportFailure = true)
    {
        IReadOnlyList<ResolutionPreset> choices;
        try
        {
            choices = Presets.List();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            if (reportFailure)
                _report($"登録した解像度を読み込めません。{ex.Message}");
            choices = ResolutionPresetStore.DefaultSizes;
        }
        Input.BeginUpdate();
        try
        {
            Input.SetChoices(_current.IsValid && !choices.Contains(_current) ? [.. choices, _current] : choices,
                includeAutomatic: true);
            if (_current.IsValid || _automatic)
                ShowCurrent(_current, _automatic);
        }
        finally
        {
            Input.EndUpdate();
        }
    }

    public void Dispose() => _hint.Dispose();
}
