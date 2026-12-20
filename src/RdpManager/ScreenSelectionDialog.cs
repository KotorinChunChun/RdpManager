using RdpManager.Core;

namespace RdpManager;

/// <summary>Chooses several remote screens at once when there are too many screens for combination shortcuts.</summary>
internal sealed class ScreenSelectionDialog : EditorForm
{
    private readonly CheckBox[] _screens;
    internal int[] SelectedScreens { get; private set; } = [];

    internal ScreenSelectionDialog(IReadOnlyList<ResolutionPreset> resolutions, IReadOnlyCollection<int>? selected)
        : base("表示する画面", "適用", 420)
    {
        _screens = resolutions.Select((resolution, index) => new CheckBox
        {
            Text = $"画面 {index + 1}（{resolution}）",
            AccessibleName = $"画面 {index + 1}を表示",
            Checked = selected is null || selected.Contains(index),
            AutoSize = true
        }).ToArray();
        var list = new FlowLayoutPanel
        {
            FlowDirection = FlowDirection.TopDown, AutoSize = true, WrapContents = false,
            AccessibleName = "表示する画面の一覧", Margin = Padding.Empty
        };
        list.Controls.AddRange(_screens);
        AddField("画面", list);
    }

    protected override void ReadValues()
    {
        SelectedScreens = _screens.Select((box, index) => (box, index)).Where(item => item.box.Checked)
            .Select(item => item.index).ToArray();
        if (SelectedScreens.Length == 0)
            throw new InvalidDataException("表示する画面を1つ以上選んでください。");
    }
}
