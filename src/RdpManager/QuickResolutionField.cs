using RdpManager.Core;

namespace RdpManager;

internal sealed class QuickResolutionField : IDisposable
{
    private readonly Action<ResolutionPreset> _apply;
    private readonly Action? _applyAutomatic;
    private readonly Action<string> _report;
    private readonly ToolTip _hint = new();
    private ResolutionPreset _current;
    private bool _automatic;
    internal ResolutionPresetStore Presets { get; }
    internal Func<Size>? GetViewport { get; set; }

    internal ResolutionComboBox Input { get; } = new()
    {
        Width = 180, MaxDropDownItems = 16, DropDownWidth = 230, DropDownStyle = ComboBoxStyle.DropDownList,
        AccessibleName = "解像度", Anchor = AnchorStyles.Left, Margin = new Padding(0, 0, 10, 0)
    };

    internal QuickResolutionField(ResolutionPresetStore store, Action<ResolutionPreset> apply, Action? applyAutomatic,
        Action<string> report, int? monitorNumber = null)
    {
        Presets = store;
        _apply = apply;
        _applyAutomatic = applyAutomatic;
        _report = report;
        string instructions = "「自動」または固定解像度を選択。幅と高さを指定するには歯車の「設定」を開きます。";
        if (monitorNumber is int number)
        {
            Input.AccessibleName = $"画面 {number} の解像度";
            Input.SelectionPrefix = $"{number}  ";
            instructions = $"画面 {number} の解像度を選びます。変更は再接続して反映します。";
        }
        Input.AccessibleDescription = instructions;
        _hint.SetToolTip(Input, instructions);
        RefreshChoices(reportFailure: false);
        Input.DropDown += (_, _) => { ReadViewport(); RefreshChoices(); };
        Input.SelectionChangeCommitted += (_, _) => ApplyChoice(Input.SelectedItem);
    }

    private void ApplyChoice(object? selection)
    {
        if (Equals(selection, ResolutionComboBox.AutomaticChoice))
            _applyAutomatic?.Invoke();
        else if (selection is ResolutionPreset choice && (_automatic || choice != _current))
            _apply(choice);
    }

    private void ReadViewport()
    {
        Input.CandidateViewport = GetViewport?.Invoke() ?? Size.Empty;
        Input.DropDownWidth = Input.CandidateViewport.IsEmpty ? 230 : Input.LogicalToDeviceUnits(370);
    }

    internal ToolStripMenuItem CreateMenuItem()
    {
        ReadViewport();
        RefreshChoices();
        var item = new ToolStripMenuItem($"{Input.AccessibleName}（{Input.SelectedItem}）") { Enabled = Input.Enabled };
        Input.AddMenuChoices(item, ApplyChoice);
        return item;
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
        IReadOnlyList<string>? groupOrder = null;
        IReadOnlyList<ResolutionPreset>? allChoices = null;
        IReadOnlyDictionary<ResolutionPreset, string>? labels = null;
        try
        {
            (choices, groupOrder, labels) = Presets.GetSelection(out allChoices);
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
                includeAutomatic: _applyAutomatic is not null, groupOrder: groupOrder, labels: labels, allChoices: allChoices);
            if (_current.IsValid || _automatic)
                ShowCurrent(_current, _automatic);
        }
        finally
        {
            Input.EndUpdate();
        }
    }

    public void Dispose()
    {
        _hint.Dispose();
        if (Input.Parent is null)
            Input.Dispose();
    }
}
