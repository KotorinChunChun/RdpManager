using System.ComponentModel;
using RdpManager.Core;
using RdpManager.RemoteDesktop;
using RdpManager.Windows;

namespace RdpManager;

internal sealed class MonitorSelectionEditor : EditorForm
{
    private const int VirtualPair = 4;
    private const string NativeResolution = "接続元と同じ解像度";
    private readonly DesktopMonitor[] _monitors;
    private readonly ComboBox _mode = new() { DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly Panel _map = new() { Height = 195, BackColor = Ui.Sidebar };
    private readonly Label _count = Ui.Label("");
    private readonly Panel _resolutions = new() { AutoScroll = true, Height = 128 };
    private readonly Dictionary<string, CheckBox> _tiles = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, ComboBox> _inputs = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, AspectResolutionFields> _sizes = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _selected = new(StringComparer.OrdinalIgnoreCase);
    private readonly ToolTip _hints = new();
    private bool _updating;
    private string? _savedPrimary;

    internal MonitorSelection Result { get; private set; }

    internal MonitorSelectionEditor(MonitorSelection selection, ResolutionPresetStore? presets = null,
        DesktopMonitor[]? monitors = null) : base("使用するモニター", apply: "OK", width: 720)
    {
        Result = selection;
        Disposed += (_, _) => _hints.Dispose();
        _monitors = monitors ?? DesktopMonitorMap.Read();
        IReadOnlyList<ResolutionPreset> candidates;
        try { candidates = presets?.ListForSelection() ?? ResolutionPresetStore.DefaultSizes; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        { candidates = ResolutionPresetStore.DefaultSizes; }

        _mode.Items.AddRange(["1枚（アプリ内）", "すべて（標準RDPの全画面）",
            "図から選択（標準RDPの全画面）", "図から選択（アプリ内）", "2画面（1枚のモニター内）"]);
        if (selection.Displays is { } saved)
        {
            _selected.UnionWith(saved.Select(display => display.DeviceName));
            _savedPrimary = saved.FirstOrDefault().DeviceName;
            if (saved.Any(display => _monitors.All(monitor => !StringComparer.OrdinalIgnoreCase.Equals(monitor.DeviceName, display.DeviceName))))
                ShowError("保存したモニターの一部が見つかりません。図から選び直してください。");
        }
        else if (selection is { Mode: MonitorMode.Selected, Ids: { } ids })
        {
            try
            {
                var current = DesktopMonitorMap.StandardIds(_monitors).ToDictionary(pair => pair.Value, pair => pair.Key);
                foreach (string id in ids.Split(','))
                {
                    if (int.TryParse(id, out int number) && current.TryGetValue(number, out string? key))
                    {
                        _savedPrimary ??= key;
                        _selected.Add(key);
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or InvalidOperationException or Win32Exception)
            { ShowError(ex.Message); }
        }

        foreach (DesktopMonitor monitor in _monitors)
        {
            string caption = monitor.Primary ? $"{monitor.Caption}（主）" : monitor.Caption;
            var tile = new CheckBox
            {
                Appearance = Appearance.Button, FlatStyle = FlatStyle.Flat, Text = caption, AccessibleName = caption,
                TextAlign = ContentAlignment.MiddleCenter, AutoEllipsis = true, UseVisualStyleBackColor = false
            };
            tile.CheckedChanged += (_, _) =>
            {
                if (_updating) return;
                if (tile.Checked) _selected.Add(monitor.DeviceName);
                else _selected.Remove(monitor.DeviceName);
                RefreshSelection();
            };
            _tiles.Add(monitor.DeviceName, tile);
            _map.Controls.Add(tile);
            _hints.SetToolTip(tile, $"{caption}  {monitor.Bounds.Width} × {monitor.Bounds.Height}");

            var input = new ComboBox { Width = 215, AccessibleName = $"{monitor.Caption}の解像度" };
            input.Items.Add(NativeResolution);
            input.Items.AddRange(candidates.Select(preset => (object)preset.ToString()).ToArray());
            MonitorDisplay? savedDisplay = selection.Displays?.Where(item =>
                StringComparer.OrdinalIgnoreCase.Equals(item.DeviceName, monitor.DeviceName)).Cast<MonitorDisplay?>().FirstOrDefault();
            var size = new AspectResolutionFields(savedDisplay?.Resolution ?? new(monitor.Bounds.Width, monitor.Bounds.Height),
                savedDisplay?.LockAspectRatio ?? true);
            input.Text = savedDisplay?.Resolution?.ToString() ?? NativeResolution;
            _sizes.Add(monitor.DeviceName, size);
            input.TextChanged += (_, _) =>
            {
                if (input.Text == NativeResolution)
                    size.SetPreset(new(monitor.Bounds.Width, monitor.Bounds.Height));
                else if (ResolutionPreset.TryParse(input.Text, out var preset) && preset.IsValid && preset != size.Size)
                    size.SetPreset(preset);
            };
            size.Changed += () => input.Text = size.Size.ToString();
            _inputs.Add(monitor.DeviceName, input);
            var row = new Panel { Height = 59, Width = 470, Tag = monitor.DeviceName };
            var label = Ui.Label($"{caption}  {monitor.Bounds.Width} × {monitor.Bounds.Height}");
            label.Location = new Point(1, 4);
            input.Location = new Point(215, 1);
            var dimensions = Ui.Row(size.Width, Ui.Label("×"), size.Height, size.Lock);
            dimensions.Location = new Point(0, 27);
            row.Controls.AddRange([label, input, dimensions]);
            _resolutions.Controls.Add(row);
        }

        _map.ClientSizeChanged += (_, _) => PositionTiles();
        _mode.SelectedIndexChanged += (_, _) => RefreshSelection();
        AddField("接続時の表示", _mode);
        AddField("現在の配置", _map);
        AddField("表示枚数", _count);
        AddField("各画面の解像度", _resolutions);
        _mode.SelectedIndex = selection is { Mode: MonitorMode.EmbeddedDual, Displays: null }
            ? VirtualPair : (int)selection.Mode;
        PositionTiles();
    }

    private void PositionTiles()
    {
        Rectangle[] rectangles = DesktopMonitorMap.DiagramBounds(_monitors, _map.ClientSize);
        for (int index = 0; index < rectangles.Length; index++)
            _tiles[_monitors[index].DeviceName].Bounds = rectangles[index];
    }

    private bool ChooseFromMap => _mode.SelectedIndex is (int)MonitorMode.Selected or (int)MonitorMode.EmbeddedDual;
    private bool Embedded => _mode.SelectedIndex == (int)MonitorMode.EmbeddedDual;

    private DesktopMonitor[] Chosen() => _monitors.Where(monitor => _selected.Contains(monitor.DeviceName))
        .OrderByDescending(monitor => StringComparer.OrdinalIgnoreCase.Equals(_savedPrimary, monitor.DeviceName))
        .ThenByDescending(monitor => monitor.Primary).ThenBy(monitor => monitor.Bounds.Left).ThenBy(monitor => monitor.Bounds.Top).ToArray();

    private void RefreshSelection()
    {
        _updating = true;
        var chosen = Chosen();
        foreach (DesktopMonitor monitor in _monitors)
        {
            var tile = _tiles[monitor.DeviceName];
            tile.Enabled = ChooseFromMap;
            tile.Checked = ChooseFromMap ? _selected.Contains(monitor.DeviceName) :
                _mode.SelectedIndex == (int)MonitorMode.All || monitor.Primary;
            tile.BackColor = tile.Checked ? Ui.Accent : Ui.Sidebar;
            tile.ForeColor = Color.White;
            tile.FlatAppearance.CheckedBackColor = Ui.Accent;
            tile.FlatAppearance.BorderColor = Color.White;
        }
        _count.Text = $"{(ChooseFromMap ? chosen.Length : _mode.SelectedIndex switch { (int)MonitorMode.All => _monitors.Length, VirtualPair => 2, _ => 1 })}枚";
        _resolutions.SuspendLayout();
        _resolutions.AutoScrollPosition = Point.Empty;
        foreach (Control row in _resolutions.Controls)
        {
            int index = Array.FindIndex(chosen, monitor => monitor.DeviceName == (string?)row.Tag);
            row.Visible = Embedded && index >= 0;
            if (index >= 0) row.Top = index * row.Height;
        }
        int rowHeight = _resolutions.Controls.Count == 0 ? LogicalToDeviceUnits(32) : _resolutions.Controls[0].Height;
        _resolutions.AutoScrollMinSize = new Size(0, Embedded ? chosen.Length * rowHeight : 0);
        _resolutions.Height = Embedded ? Math.Clamp(chosen.Length, 1, 4) * rowHeight + LogicalToDeviceUnits(3) : rowHeight;
        _resolutions.ResumeLayout();
        _updating = false;
    }

    protected override void ReadValues()
    {
        if (!ChooseFromMap)
        {
            Result = _mode.SelectedIndex switch
            {
                (int)MonitorMode.All => new(MonitorMode.All),
                VirtualPair => new(MonitorMode.EmbeddedDual),
                _ => default
            };
            return;
        }
        DesktopMonitor[] chosen = Chosen();
        if (chosen.Length is < 1 or > 16)
            throw new InvalidDataException("図からモニターを1～16枚選んでください。");
        if (!Embedded && !DesktopMonitorMap.IsContiguous(chosen))
            throw new InvalidDataException("標準RDPでは隣り合うモニターを選んでください。");
        var displays = chosen.Select(monitor => new MonitorDisplay(monitor.DeviceName,
            Embedded ? ReadResolution(monitor) : null, !Embedded || _sizes[monitor.DeviceName].Lock.Checked)).ToArray();
        if (Embedded) _ = EmbeddedMonitorLayout.FromSelection(displays, _monitors);
        Result = new(Embedded ? MonitorMode.EmbeddedDual : MonitorMode.Selected, Displays: displays);
    }

    private ResolutionPreset? ReadResolution(DesktopMonitor monitor)
    {
        string value = _inputs[monitor.DeviceName].Text.Trim();
        if (value == NativeResolution) return null;
        if (ResolutionPreset.TryParse(value, out var preset) && preset.IsValid) return preset;
        throw new InvalidDataException($"{monitor.Caption}の解像度を確認してください。");
    }

    internal static string Describe(MonitorSelection selection) => selection.Mode switch
    {
        MonitorMode.All => "すべて",
        MonitorMode.EmbeddedDual => $"{selection.Displays?.Length ?? 2}画面（アプリ内）",
        MonitorMode.Selected => $"指定（{selection.Displays?.Length ?? (selection.Ids ?? "").Split(',').Length}枚）",
        _ => "1枚"
    };
}
