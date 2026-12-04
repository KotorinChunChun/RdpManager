using RdpManager.Core;

namespace RdpManager;

internal sealed class AspectResolutionFields
{
    private ResolutionPreset _ratio;
    private bool _updating;

    internal NumericUpDown Width { get; } = Dimension("横幅");
    internal NumericUpDown Height { get; } = Dimension("高さ");
    internal CheckBox Lock { get; } = new() { Text = "縦横比を固定", AutoSize = true };
    internal event Action? Changed;
    internal ResolutionPreset Size => new((int)Width.Value, (int)Height.Value);

    internal AspectResolutionFields(ResolutionPreset initial, bool locked)
    {
        SetPreset(initial);
        Lock.Checked = locked;
        Lock.CheckedChanged += (_, _) => _ratio = Size;
        Width.ValueChanged += (_, _) => Link(Width, Height, _ratio.Height, _ratio.Width);
        Height.ValueChanged += (_, _) => Link(Height, Width, _ratio.Width, _ratio.Height);
    }

    internal void SetPreset(ResolutionPreset preset)
    {
        _updating = true;
        try
        {
            Width.Value = Math.Clamp(preset.Width, SessionOptions.MinDimension, SessionOptions.MaxDimension);
            Height.Value = Math.Clamp(preset.Height, SessionOptions.MinDimension, SessionOptions.MaxDimension);
            _ratio = Size;
        }
        finally { _updating = false; }
    }

    private void Link(NumericUpDown edited, NumericUpDown paired, int numerator, int denominator)
    {
        if (_updating)
            return;
        if (!Lock.Checked)
        {
            Changed?.Invoke();
            return;
        }
        _updating = true;
        try
        {
            decimal result = decimal.Round(edited.Value * numerator / denominator, 0, MidpointRounding.AwayFromZero);
            if (result < paired.Minimum || result > paired.Maximum)
            {
                edited.Value = Math.Clamp(edited.Value, decimal.Ceiling(paired.Minimum * denominator / numerator),
                    decimal.Floor(paired.Maximum * denominator / numerator));
                result = decimal.Round(edited.Value * numerator / denominator, 0, MidpointRounding.AwayFromZero);
            }
            paired.Value = result;
        }
        finally { _updating = false; }
        Changed?.Invoke();
    }

    private static NumericUpDown Dimension(string name) => new()
    {
        Minimum = SessionOptions.MinDimension, Maximum = SessionOptions.MaxDimension,
        Width = 87, AccessibleName = name
    };
}
