using RdpManager.Core;
using RdpManager.RemoteDesktop;
using RdpManager.Windows;

namespace RdpManager;

internal sealed class FullScreenDestinationEditor : EditorForm
{
    private readonly DesktopMonitor[] _monitors;
    private readonly EmbeddedMonitorLayout? _layout;
    private readonly NumericUpDown _count = new() { Minimum = 1 };
    private readonly Panel _remoteMap = new() { Height = 148, BackColor = Ui.Sidebar };
    private readonly Panel _localMap = new() { Height = 178, BackColor = Ui.Sidebar };
    private readonly ResolutionComboBox _resolution = new()
    {
        DropDownStyle = ComboBoxStyle.DropDownList, DropDownWidth = 240, MaxDropDownItems = 16
    };
    private readonly List<ResolutionPreset> _sizes;
    private readonly List<DesktopMonitor> _placement;
    private readonly List<Button> _remoteTiles = [];
    private readonly Button[] _localTiles;
    private readonly ToolTip _hints = new();
    private readonly IReadOnlyList<ResolutionPreset> _presets;
    private int _selected;

    internal string[] Result { get; private set; } = [];
    internal EmbeddedMonitorLayout? LayoutResult { get; private set; }
    internal ResolutionPreset SelectedResolution => _sizes[0];

    internal FullScreenDestinationEditor(DesktopMonitor[] monitors, DesktopMonitor[] placement, int currentSource,
        EmbeddedMonitorLayout? layout, ResolutionPreset singleSize, ResolutionPresetStore presets)
        : base("画面構成・表示先", "適用", width: 740)
    {
        _monitors = monitors;
        _layout = layout;
        _sizes = layout is null ? [singleSize] : [.. layout.Resolutions];
        _placement = [.. placement];
        _localTiles = new Button[monitors.Length];
        try { _presets = presets.ListForSelection(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        { _presets = ResolutionPresetStore.DefaultSizes; }

        for (int index = 0; index < monitors.Length; index++)
        {
            DesktopMonitor monitor = monitors[index];
            string caption = monitor.Primary ? $"{monitor.Caption}（主）" : monitor.Caption;
            var tile = DiagramButton(caption);
            tile.Click += (_, _) =>
            {
                _placement[_selected] = monitor;
                RefreshMaps();
            };
            _hints.SetToolTip(tile, $"{caption}　{monitor.Bounds.Width} × {monitor.Bounds.Height}");
            _localTiles[index] = tile;
            _localMap.Controls.Add(tile);
        }

        _count.Maximum = layout is null ? 1 : Math.Max(4, layout.Monitors.Length);
        _count.Value = _sizes.Count;
        _count.Enabled = layout is not null;
        _count.ValueChanged += (_, _) => ChangeCount((int)_count.Value);
        _remoteMap.ClientSizeChanged += (_, _) => PositionTiles();
        _localMap.ClientSizeChanged += (_, _) => PositionTiles();
        _resolution.SelectionChangeCommitted += (_, _) =>
        {
            if (_resolution.SelectedItem is ResolutionPreset size)
            {
                _sizes[_selected] = size;
                RefreshMaps();
            }
        };
        AddField("リモート画面の枚数", _count);
        AddField("リモート画面の配置", _remoteMap);
        AddField("選択画面の解像度", _resolution);
        AddField("手元のモニター", _localMap);
        CreateRemoteTiles();
        SelectScreen(Math.Clamp(currentSource, 0, _sizes.Count - 1));
        Disposed += (_, _) => _hints.Dispose();
    }

    private static Button DiagramButton(string name)
    {
        var button = new Button
        {
            FlatStyle = FlatStyle.Flat, AccessibleName = name, ForeColor = Color.White,
            UseVisualStyleBackColor = false, UseMnemonic = false, AutoEllipsis = true
        };
        button.FlatAppearance.BorderColor = Color.White;
        return button;
    }

    private void ChangeCount(int count)
    {
        if (count < _sizes.Count)
        {
            _sizes.RemoveRange(count, _sizes.Count - count);
            _placement.RemoveRange(count, _placement.Count - count);
        }
        while (_sizes.Count < count)
        {
            _sizes.Add(_sizes[0]);
            _placement.Add(_monitors.FirstOrDefault(monitor => !_placement.Contains(monitor)) ?? _placement[0]);
        }
        CreateRemoteTiles();
        SelectScreen(Math.Min(_selected, count - 1));
    }

    private void CreateRemoteTiles()
    {
        _remoteMap.SuspendLayout();
        foreach (var existing in _remoteTiles)
            existing.Dispose();
        _remoteTiles.Clear();
        for (int source = 0; source < _sizes.Count; source++)
        {
            int index = source;
            var tile = DiagramButton($"画面 {index + 1}");
            tile.Click += (_, _) => SelectScreen(index);
            _remoteTiles.Add(tile);
            _remoteMap.Controls.Add(tile);
        }
        _remoteMap.ResumeLayout();
    }

    private void SelectScreen(int index)
    {
        _selected = index;
        ResolutionPreset size = _sizes[index];
        _resolution.SetChoices(_presets.Contains(size) ? _presets : [.. _presets, size]);
        _resolution.SelectedItem = size;
        _resolution.AccessibleDescription = $"画面 {index + 1} の解像度";
        RefreshMaps();
    }

    private void PositionTiles()
    {
        Rectangle[] remote = _layout?.Arrange(_sizes) ?? [new Rectangle(0, 0, _sizes[0].Width, _sizes[0].Height)];
        Rectangle[] sourceRectangles = DesktopMonitorMap.DiagramBounds(remote, _remoteMap.ClientSize);
        for (int index = 0; index < Math.Min(sourceRectangles.Length, _remoteTiles.Count); index++)
            _remoteTiles[index].Bounds = sourceRectangles[index];

        Rectangle[] monitorRectangles = DesktopMonitorMap.DiagramBounds(_monitors, _localMap.ClientSize);
        for (int index = 0; index < monitorRectangles.Length; index++)
            _localTiles[index].Bounds = monitorRectangles[index];
    }

    private void RefreshMaps()
    {
        for (int index = 0; index < _remoteTiles.Count; index++)
        {
            var tile = _remoteTiles[index];
            tile.Text = $"画面 {index + 1}\n{_sizes[index]}";
            tile.AccessibleDescription = $"{_sizes[index]}、表示先 {_placement[index].Caption}";
            tile.BackColor = index == _selected ? Ui.Accent : Ui.Sidebar;
        }
        for (int index = 0; index < _monitors.Length; index++)
        {
            var tile = _localTiles[index];
            string[] assignments = Enumerable.Range(0, _placement.Count)
                .Where(source => _placement[source] == _monitors[index]).Select(source => $"画面 {source + 1}").ToArray();
            tile.Text = assignments.Length == 0 ? tile.AccessibleName : $"{tile.AccessibleName}\n{string.Join("、", assignments)}";
            tile.AccessibleDescription = assignments.Length == 0 ? "割り当てなし" : string.Join("、", assignments);
            tile.BackColor = _placement[_selected] == _monitors[index] ? Ui.Accent : Ui.Sidebar;
        }
        PositionTiles();
    }

    protected override void ReadValues()
    {
        LayoutResult = _layout?.WithResolutions(_sizes);
        Result = _placement.Select(monitor => monitor.DeviceName).ToArray();
    }
}
