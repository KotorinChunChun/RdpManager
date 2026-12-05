namespace RdpManager;

internal sealed class MonitorTargetEditor : EditorForm
{
    private readonly CheckedListBox _screens;
    internal int[] Result { get; private set; } = [];

    internal MonitorTargetEditor(string title, IReadOnlyList<Rectangle> monitors, IReadOnlyList<int> selected)
        : base(title, "適用")
    {
        _screens = ScreenChoices(monitors, selected);
        AddField("対象画面", _screens);
    }

    internal static CheckedListBox ScreenChoices(IReadOnlyList<Rectangle> monitors, IReadOnlyList<int>? selected)
    {
        var list = new CheckedListBox
        {
            CheckOnClick = true, IntegralHeight = false, Height = Math.Min(112, 24 * monitors.Count + 4),
            AccessibleName = "対象画面"
        };
        for (int index = 0; index < monitors.Count; index++)
        {
            Rectangle monitor = monitors[index];
            list.Items.Add($"画面 {index + 1}（{monitor.Width} × {monitor.Height}）", selected is null || selected.Contains(index));
        }
        return list;
    }

    protected override void ReadValues()
    {
        Result = _screens.CheckedIndices.Cast<int>().ToArray();
        if (Result.Length == 0)
            throw new InvalidDataException("対象画面を1枚以上選んでください。");
    }
}
