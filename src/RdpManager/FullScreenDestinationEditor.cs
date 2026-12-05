using RdpManager.Core;
using RdpManager.RemoteDesktop;
using RdpManager.Windows;

namespace RdpManager;

internal sealed class FullScreenDestinationEditor : EditorForm
{
    private readonly DesktopMonitor[] _monitors;
    private readonly EmbeddedMonitorLayout? _layout;
    private readonly MonitorSelection? _saved;
    private readonly ResolutionPreset _initialSize;
    private readonly bool _initialRatio;
    private readonly bool _hasStartupNotice;
    private readonly DesktopMonitor[] _initialPlacement;
    private readonly ComboBox _opening = new() { DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly ComboBox _standardScope = new() { DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly HashSet<string> _standardSelection = new(StringComparer.OrdinalIgnoreCase);
    private string? _standardPrimary;
    private bool _missingStandardIds;
    private bool _expandingOptions;
    private readonly CheckBox _custom = new() { Text = "カスタム", AutoSize = true };
    private readonly CheckBox _recordingConnection = new() { Text = "1画面で録画対応の接続を使う", AutoSize = true };
    private readonly Label _localCount = Ui.Label("");
    private readonly Label _selectedDetails = new() { AutoSize = true, MaximumSize = new Size(540, 0),
        AccessibleName = "選択中の画面と表示先" };
    private readonly Label _configurationNotice = Ui.Label("");
    private readonly Control _countRow;
    private readonly Control _resolutionRow;
    private readonly Control _dimensionsRow;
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
    internal MonitorSelection SelectionResult { get; private set; }
    internal ResolutionPreset SelectedResolution => _sizes[0];

    internal FullScreenDestinationEditor(MonitorSelection saved, SessionOptions options, ResolutionPresetStore presets,
        DesktopMonitor[]? monitors = null, string apply = "適用")
        : this(PrepareDraft(saved, options, monitors ?? DesktopMonitorMap.Read()), saved, options, presets, apply) { }

    private FullScreenDestinationEditor((DesktopMonitor[] Monitors, DesktopMonitor[] Placement, EmbeddedMonitorLayout? Layout, string? Notice) draft,
        MonitorSelection saved, SessionOptions options, ResolutionPresetStore presets, string apply)
        : this(draft.Monitors, draft.Placement, 0, draft.Layout, new ResolutionPreset(options.Width, options.Height),
            presets, options.LockAspectRatio, saved, draft.Notice, apply) { }

    internal FullScreenDestinationEditor(DesktopMonitor[] monitors, DesktopMonitor[] placement, int currentSource,
        EmbeddedMonitorLayout? layout, ResolutionPreset singleSize, ResolutionPresetStore presets, bool singleRatioLock = true,
        MonitorSelection? saved = null, string? startupNotice = null, string apply = "適用")
        : base("画面構成・表示先", apply, width: 740)
    {
        _monitors = monitors;
        _layout = layout;
        _saved = saved;
        _initialSize = singleSize;
        _initialRatio = singleRatioLock;
        _hasStartupNotice = startupNotice is not null;
        _initialPlacement = [.. placement];
        _opening.Items.AddRange(["RdpManager内", "Windows標準RDPで全画面"]);
        _standardScope.Items.AddRange(["すべて", "図から選択"]);
        _opening.SelectedIndex = saved is { UsesStandardFullScreen: true } ? 1 : 0;
        _standardScope.SelectedIndex = saved is { Mode: MonitorMode.Selected } ? 1 : 0;
        ReadStandardSelection(saved);
        _sizes = layout is null ? [singleSize] : [.. layout.Resolutions];
        _recordingConnection.Checked = _sizes.Count == 1 && saved is { Mode: MonitorMode.EmbeddedDual };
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
                if (UsesStandard)
                {
                    _missingStandardIds = false;
                    _standardSelection.RemoveWhere(name => !_monitors.Any(item =>
                        StringComparer.OrdinalIgnoreCase.Equals(item.DeviceName, name)));
                    if (!_standardSelection.Add(monitor.DeviceName))
                        _standardSelection.Remove(monitor.DeviceName);
                }
                else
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
        _countRow = Ui.Row(_count, _remove);
        _resolutionRow = Ui.Row(_resolution, _custom);
        _dimensionsRow = Ui.Row(_dimensions.Width, Ui.Label("×"), _dimensions.Height, _dimensions.Lock);
        _count.AccessibleName = "リモート画面の枚数";
        _resolution.AccessibleName = "選択画面の解像度";
        _configurationNotice.ForeColor = Color.Firebrick;
        _configurationNotice.MaximumSize = new Size(530, 0);
        AddField("開き方", _opening);
        AddField("リモート画面の枚数", _countRow);
        AddField("", _recordingConnection);
        AddField("リモート画面の配置", _remoteMap);
        AddField("選択中の画面", _selectedDetails);
        AddField("選択画面の解像度", _resolutionRow);
        AddField("幅 × 高さ", _dimensionsRow);
        AddField("標準RDPの表示先", _standardScope);
        AddField("手元のモニター", _localMap);
        AddField("全画面で使う枚数", _localCount);
        AddField("", _configurationNotice);
        _opening.SelectedIndexChanged += (_, _) => RefreshMode();
        _standardScope.SelectedIndexChanged += (_, _) => RefreshMaps();
        _custom.CheckedChanged += (_, _) =>
        {
            if (!_expandingOptions)
                SetFieldVisible(_dimensionsRow, !UsesStandard && _custom.Checked);
        };
        CreateRemoteTiles();
        SelectScreen(Math.Clamp(currentSource, 0, _sizes.Count - 1));
        RefreshMode();
        if (startupNotice is not null) ShowError(startupNotice);
        Disposed += (_, _) => _hints.Dispose();
    }


    private bool UsesStandard => _opening.SelectedIndex == 1;

    private void RefreshMode()
    {
        SetFieldVisible(_countRow, !UsesStandard);
        SetFieldVisible(_recordingConnection, !UsesStandard && _sizes.Count == 1);
        SetFieldVisible(_remoteMap, !UsesStandard);
        SetFieldVisible(_selectedDetails, !UsesStandard);
        SetFieldVisible(_resolutionRow, !UsesStandard);
        SetFieldVisible(_dimensionsRow, !UsesStandard && _custom.Checked);
        SetFieldVisible(_standardScope, UsesStandard);
        RefreshMaps();
    }

    private void ReadStandardSelection(MonitorSelection? saved)
    {
        if (saved is not { Mode: MonitorMode.Selected } selection)
            return;
        if (selection.Displays is { Length: > 0 } displays)
        {
            _standardSelection.UnionWith(displays.Select(display => display.DeviceName));
            _standardPrimary = displays[0].DeviceName;
            return;
        }
        try
        {
            var lookup = DesktopMonitorMap.StandardIds(_monitors).ToDictionary(pair => pair.Value, pair => pair.Key);
            string[] ids = (selection.Ids ?? "").Split(',');
            foreach (string id in ids)
                if (int.TryParse(id, out int number) && lookup.TryGetValue(number, out string? device))
                {
                    _standardPrimary ??= device;
                    _standardSelection.Add(device);
                }
            _missingStandardIds = _standardSelection.Count != ids.Length;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            _missingStandardIds = true;
        }
    }

    private static (DesktopMonitor[] Monitors, DesktopMonitor[] Placement, EmbeddedMonitorLayout? Layout, string? Notice)
        PrepareDraft(MonitorSelection saved, SessionOptions options, DesktopMonitor[] monitors)
    {
        var fallback = monitors.FirstOrDefault(monitor => monitor.Primary) ?? monitors[0];
        EmbeddedMonitorLayout? layout = null;
        string? notice = null;
        if (saved.Mode == MonitorMode.EmbeddedDual)
        {
            try
            {
                layout = EmbeddedMonitorLayout.FromSession(saved, new Size(options.Width, options.Height), null, monitors);
            }
            catch (InvalidDataException ex)
            {
                notice = ex.Message;
                if (saved.Displays is { Length: > 0 } displays)
                {
                    var sizes = displays.Take(4).Select(display => display.Resolution ?? new ResolutionPreset(options.Width, options.Height)).ToArray();
                    var bounds = new Rectangle[sizes.Length];
                    for (int index = 0; index < bounds.Length; index++)
                        bounds[index] = new Rectangle(index == 0 ? 0 : bounds[index - 1].Right, 0, sizes[index].Width, sizes[index].Height);
                    try { layout = EmbeddedMonitorLayout.FromGeometry(bounds, displays.Take(bounds.Length).Select(display => display.LockAspectRatio).ToArray()); }
                    catch (InvalidDataException) { }
                }
            }
        }
        string[]? destinationNames = saved.Layout?.Destinations ??
            (saved.Mode == MonitorMode.EmbeddedDual ? saved.Displays?.Select(display => display.DeviceName).ToArray() : null);
        var placement = new DesktopMonitor[layout?.Monitors.Length ?? 1];
        for (int index = 0; index < placement.Length; index++)
        {
            string? name = destinationNames?.ElementAtOrDefault(index);
            var display = monitors.FirstOrDefault(item => StringComparer.OrdinalIgnoreCase.Equals(item.DeviceName, name));
            if (name is not null && display is null)
                notice ??= "保存した表示先が見つかりません。手元のモニター図で選び直せます。";
            placement[index] = display ?? fallback;
        }
        return (monitors, placement, layout, notice);
    }

    internal static string? DescribeResolutions(MonitorSelection selection, SessionOptions options)
    {
        if (selection.Mode != MonitorMode.EmbeddedDual)
            return null;
        var draft = PrepareDraft(selection, options, DesktopMonitorMap.Read());
        return draft.Layout is { Monitors.Length: > 1 } layout
            ? string.Join("　", layout.Resolutions.Select((size, index) => $"画面 {index + 1}　{size}"))
            : null;
    }

    internal static string Describe(MonitorSelection selection)
    {
        if (selection.Mode == MonitorMode.All)
            return "標準RDP・全モニター";
        int count = selection.Layout?.Screens.Length ?? selection.Displays?.Length ??
            (selection.Mode == MonitorMode.EmbeddedDual ? 2 : 1);
        if (selection.Mode == MonitorMode.Selected)
        {
            int selected = selection.Displays?.Length ?? (selection.Ids ?? "").Split(',').Length;
            if (selection.Displays is not { } displays)
                return $"標準RDP・{selected}枚を指定";
            var local = DesktopMonitorMap.Read();
            var targets = displays.Select(display => local.FirstOrDefault(monitor =>
                StringComparer.OrdinalIgnoreCase.Equals(monitor.DeviceName, display.DeviceName))?.Caption ?? "要再選択");
            return $"標準RDP・{selected}枚・{string.Join("、", targets.Distinct())}";
        }
        string[]? names = selection.Layout?.Destinations ?? (selection.Mode == MonitorMode.EmbeddedDual
            ? selection.Displays?.Select(display => display.DeviceName).ToArray() : null);
        if (names is null)
            return $"アプリ内・{count}画面・現在のモニター";
        var monitors = DesktopMonitorMap.Read();
        var captions = names.Distinct(StringComparer.OrdinalIgnoreCase).Select(name =>
            monitors.FirstOrDefault(monitor => StringComparer.OrdinalIgnoreCase.Equals(monitor.DeviceName, name))?.Caption ?? "要再選択");
        return $"アプリ内・{count}画面・全画面時 {string.Join("、", captions.Distinct())}";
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
        SetFieldVisible(_recordingConnection, !UsesStandard && count == 1);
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
        _expandingOptions = true;
        _custom.Checked = !_presets.Contains(size);
        _expandingOptions = false;
        SetFieldVisible(_dimensionsRow, !UsesStandard && _custom.Checked);
        RefreshMaps();
    }

    private void PositionTiles()
    {
        Rectangle[] sourceRectangles = DesktopMonitorMap.DiagramBounds(_geometry, _remoteMap.ClientSize);
        for (int index = 0; index < Math.Min(sourceRectangles.Length, _remoteTiles.Count); index++)
        {
            var tile = _remoteTiles[index];
            tile.Bounds = sourceRectangles[index];
            string full = $"画面 {index + 1}\n{_sizes[index]}";
            Size needed = TextRenderer.MeasureText(full, tile.Font);
            int padding = LogicalToDeviceUnits(5);
            tile.Text = tile.Width >= needed.Width + padding && tile.Height >= needed.Height + padding
                ? full : (index + 1).ToString();
        }

        Rectangle[] monitorRectangles = DesktopMonitorMap.DiagramBounds(_monitors, _localMap.ClientSize);
        for (int index = 0; index < monitorRectangles.Length; index++)
            _localTiles[index].Bounds = monitorRectangles[index];
    }

    private void RefreshMaps()
    {
        for (int index = 0; index < _remoteTiles.Count; index++)
        {
            var tile = _remoteTiles[index];
            tile.AccessibleDescription = $"{_sizes[index]}、表示先 {_placement[index].Caption}";
            tile.BackColor = index == _selected ? Ui.Accent : Ui.Sidebar;
        }
        bool standardAll = UsesStandard && _standardScope.SelectedIndex == 0;
        for (int index = 0; index < _monitors.Length; index++)
        {
            var monitor = _monitors[index];
            var tile = _localTiles[index];
            string description = UsesStandard
                ? (standardAll || _standardSelection.Contains(monitor.DeviceName) ? "使用" : "未使用")
                : string.Join("、", Enumerable.Range(0, _placement.Count)
                    .Where(source => _placement[source] == monitor).Select(source => $"画面 {source + 1}"));
            if (description.Length == 0)
                description = "未使用";
            tile.Text = $"{tile.AccessibleName}\n{description}";
            tile.AccessibleDescription = description;
            tile.Enabled = !standardAll;
            bool highlighted = UsesStandard ? description == "使用" : _placement[_selected] == monitor;
            tile.BackColor = highlighted ? Ui.Accent : Ui.Sidebar;
        }
        _selectedDetails.Text = $"画面 {_selected + 1}　{_sizes[_selected]}　→ {_placement[_selected].Caption}";
        int used = UsesStandard ? (standardAll ? _monitors.Length : StandardSelection().Length) : _placement.Distinct().Count();
        _localCount.Text = $"{used} 枚";
        _configurationNotice.Text = UsesStandard && !standardAll ? StandardSelectionError() ?? "" : "";
        if (AcceptButton is Button apply)
            apply.Enabled = _configurationNotice.Text.Length == 0;
        PositionTiles();
    }

    private DesktopMonitor[] StandardSelection() => _monitors.Where(monitor => _standardSelection.Contains(monitor.DeviceName))
        .OrderByDescending(monitor => StringComparer.OrdinalIgnoreCase.Equals(monitor.DeviceName, _standardPrimary))
        .ThenByDescending(monitor => monitor.Primary).ToArray();

    private string? StandardSelectionError()
    {
        var chosen = StandardSelection();
        if (_missingStandardIds || chosen.Length != _standardSelection.Count)
            return "保存したモニターが見つかりません。図で選び直してください。";
        if (chosen.Length is < 1 or > 16)
            return "標準RDPで使うモニターを1～16枚選んでください。";
        return DesktopMonitorMap.IsContiguous(chosen) ? null : "標準RDPでは辺が接するモニターを選んでください。";
    }

    protected override void ReadValues()
    {
        if (UsesStandard)
        {
            if (_standardScope.SelectedIndex == 0)
                SelectionResult = new(MonitorMode.All);
            else
            {
                if (StandardSelectionError() is string issue)
                    throw new InvalidDataException(issue);
                SelectionResult = new(MonitorMode.Selected, Displays: StandardSelection()
                    .Select(monitor => new MonitorDisplay(monitor.DeviceName)).ToArray());
            }
            return;
        }

        LayoutResult = _layout is not null && _layout.Monitors.SequenceEqual(_geometry) && _layout.RatioLocks.SequenceEqual(_ratioLocks)
            ? _layout : EmbeddedMonitorLayout.FromGeometry([.. _geometry], [.. _ratioLocks]);
        Result = _placement.Select(monitor => monitor.DeviceName).ToArray();
        bool sameLayout = _layout is not null ? ReferenceEquals(LayoutResult, _layout) :
            _sizes.Count == 1 && _sizes[0] == _initialSize && _ratioLocks[0] == _initialRatio;
        if (_saved is { UsesStandardFullScreen: false } saved && sameLayout && !_hasStartupNotice &&
            _placement.SequenceEqual(_initialPlacement) &&
            (_sizes.Count > 1 || _recordingConnection.Checked == (saved.Mode == MonitorMode.EmbeddedDual)))
            SelectionResult = saved;
        else
        {
            if (Result.Length > 4)
                throw new InvalidDataException("新しい画面構成は4画面まで指定できます。");
            SelectionResult = LayoutResult.WithDestinations(Result, _recordingConnection.Checked);
        }
    }
}
