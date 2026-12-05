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
    private readonly List<Rectangle> _geometry;
    private readonly List<bool> _ratioLocks;
    private readonly AspectResolutionFields _dimensions;
    private readonly Button _remove;
    private Point _dragStart;
    private Rectangle _dragBounds;
    private bool _dragging;
    private readonly List<Button> _remoteTiles = [];
    private readonly Button[] _localTiles;
    private readonly ToolTip _hints = new();
    private readonly IReadOnlyList<ResolutionPreset> _presets;
    private readonly IReadOnlyList<string>? _groupOrder;
    private readonly IReadOnlyDictionary<ResolutionPreset, string>? _labels;
    private int _selected;

    internal string[] Result { get; private set; } = [];
    internal EmbeddedMonitorLayout? LayoutResult { get; private set; }
    internal ResolutionPreset SelectedResolution => _sizes[0];

    internal FullScreenDestinationEditor(DesktopMonitor[] monitors, DesktopMonitor[] placement, int currentSource,
        EmbeddedMonitorLayout? layout, ResolutionPreset singleSize, ResolutionPresetStore presets, bool singleRatioLock = true)
        : base("画面構成・表示先", "適用", width: 740)
    {
        _monitors = monitors;
        _layout = layout;
        _sizes = layout is null ? [singleSize] : [.. layout.Resolutions];
        _placement = [.. placement];
        _geometry = layout is null ? [new Rectangle(0, 0, singleSize.Width, singleSize.Height)] : [.. layout.Monitors];
        _ratioLocks = layout is null ? [singleRatioLock] : [.. layout.RatioLocks];
        _dimensions = new AspectResolutionFields(_sizes[0], _ratioLocks[0]);
        _remove = Ui.Button("選択画面を外す", (_, _) => RemoveSelected());
        _localTiles = new Button[monitors.Length];
        try { (_presets, _groupOrder, _labels) = presets.GetSelection(); }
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

        _count.Maximum = Math.Max(4, _sizes.Count);
        _count.Value = _sizes.Count;
        _count.ValueChanged += (_, _) => ChangeCount((int)_count.Value);
        _remoteMap.ClientSizeChanged += (_, _) => PositionTiles();
        _localMap.ClientSizeChanged += (_, _) => PositionTiles();
        _resolution.SelectionChangeCommitted += (_, _) =>
        {
            if (_resolution.SelectedItem is ResolutionPreset size)
                SetResolution(size, preset: true);
        };
        _dimensions.Changed += () => SetResolution(_dimensions.Size);
        _dimensions.Lock.CheckedChanged += (_, _) => _ratioLocks[_selected] = _dimensions.Lock.Checked;
        AddField("リモート画面の枚数", Ui.Row(_count, _remove));
        _count.AccessibleName = "リモート画面の枚数";
        AddField("リモート画面の配置", _remoteMap);
        AddField("選択画面の解像度", _resolution);
        AddField("幅 × 高さ", Ui.Row(_dimensions.Width, Ui.Label("×"), _dimensions.Height, _dimensions.Lock));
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
            _geometry.RemoveRange(count, _geometry.Count - count);
            _ratioLocks.RemoveRange(count, _ratioLocks.Count - count);
            RepairGeometry();
        }
        while (_sizes.Count < count)
        {
            var size = _sizes[0];
            _sizes.Add(size);
            _placement.Add(_monitors.FirstOrDefault(monitor => !_placement.Contains(monitor)) ?? _placement[0]);
            var edge = _geometry.MaxBy(screen => screen.Right);
            _geometry.Add(new Rectangle(edge.Right, edge.Top, size.Width, size.Height));
            _ratioLocks.Add(_ratioLocks[0]);
        }
        CreateRemoteTiles();
        SelectScreen(Math.Min(_selected, count - 1));
    }

    private void RemoveSelected()
    {
        if (_sizes.Count <= 1)
            return;
        _sizes.RemoveAt(_selected);
        _geometry.RemoveAt(_selected);
        _placement.RemoveAt(_selected);
        _ratioLocks.RemoveAt(_selected);
        RepairGeometry();
        _count.Value = _sizes.Count;
    }

    private void RepairGeometry()
    {
        Rectangle[] next = [.. _geometry];
        MonitorGeometry.Repair(next);
        ReplaceGeometry(next);
    }

    private void ReplaceGeometry(Rectangle[] next)
    {
        _geometry.Clear();
        _geometry.AddRange(next);
    }

    private void SetResolution(ResolutionPreset size, bool preset = false)
    {
        if (preset) _dimensions.SetPreset(size);
        if (size == _sizes[_selected])
            return;
        var sizes = _sizes.Select((item, index) => index == _selected ? size : item).ToArray();
        try
        {
            ReplaceGeometry(MonitorGeometry.Resize(_geometry, sizes.Select(item => new Size(item.Width, item.Height)).ToArray()));
            _sizes[_selected] = size;
            ShowError("");
        }
        catch (InvalidDataException ex)
        {
            _dimensions.SetPreset(_sizes[_selected]);
            ShowError(ex.Message);
        }
        _resolution.SetChoices(_presets.Contains(_sizes[_selected]) ? _presets : [.. _presets, _sizes[_selected]],
            groupOrder: _groupOrder, labels: _labels);
        _resolution.SelectedItem = _sizes[_selected];
        RefreshMaps();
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
            tile.Click += (_, _) => { if (!_dragging) SelectScreen(index); };
            tile.MouseDown += (_, args) =>
            {
                if (args.Button != MouseButtons.Left) return;
                _dragStart = Cursor.Position;
                _dragBounds = tile.Bounds;
                _dragging = false;
            };
            tile.MouseMove += (_, args) =>
            {
                if (args.Button != MouseButtons.Left || _dragBounds.IsEmpty || _geometry.Count < 2) return;
                var delta = new Point(Cursor.Position.X - _dragStart.X, Cursor.Position.Y - _dragStart.Y);
                if (!_dragging && Math.Abs(delta.X) + Math.Abs(delta.Y) < LogicalToDeviceUnits(6)) return;
                _dragging = true;
                tile.BringToFront();
                tile.Location = new Point(_dragBounds.X + delta.X, _dragBounds.Y + delta.Y);
            };
            tile.MouseUp += (_, args) =>
            {
                if (args.Button != MouseButtons.Left || _dragBounds.IsEmpty) return;
                if (_dragging)
                {
                    Rectangle screen = _geometry[index];
                    double scale = (double)screen.Width / Math.Max(1, _dragBounds.Width);
                    var target = new Point(screen.X + (int)Math.Round((Cursor.Position.X - _dragStart.X) * scale),
                        screen.Y + (int)Math.Round((Cursor.Position.Y - _dragStart.Y) * scale));
                    MoveRemoteScreen(index, target);
                }
                _dragging = false;
                _dragBounds = Rectangle.Empty;
                SelectScreen(index);
            };
            _remoteTiles.Add(tile);
            _remoteMap.Controls.Add(tile);
        }
        _remoteMap.ResumeLayout();
    }

    internal bool MoveRemoteScreen(int index, Point target)
    {
        Rectangle[] next = [.. _geometry];
        if (!MonitorGeometry.TryMove(next, index, target)) return false;
        ReplaceGeometry(next);
        RefreshMaps();
        return true;
    }

    private void SelectScreen(int index)
    {
        _selected = index;
        ResolutionPreset size = _sizes[index];
        _dimensions.SetPreset(size);
        _dimensions.Lock.Checked = _ratioLocks[index];
        _remove.Enabled = _sizes.Count > 1;
        _resolution.SetChoices(_presets.Contains(size) ? _presets : [.. _presets, size], groupOrder: _groupOrder, labels: _labels);
        _resolution.SelectedItem = size;
        _resolution.AccessibleDescription = $"画面 {index + 1} の解像度";
        RefreshMaps();
    }

    private void PositionTiles()
    {
        Rectangle[] sourceRectangles = DesktopMonitorMap.DiagramBounds(_geometry, _remoteMap.ClientSize);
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
        LayoutResult = _layout is not null && _layout.Monitors.SequenceEqual(_geometry) && _layout.RatioLocks.SequenceEqual(_ratioLocks)
            ? _layout : EmbeddedMonitorLayout.FromGeometry([.. _geometry], [.. _ratioLocks]);
        Result = _placement.Select(monitor => monitor.DeviceName).ToArray();
    }
}
