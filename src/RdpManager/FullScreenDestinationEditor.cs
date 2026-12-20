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

    internal const string IronName = "IronRDP（録画・複数画面対応）";
    internal const string ActiveName = "Windows標準（ActiveX）";
    private readonly ComboBox _engine = new() { AccessibleName = "接続エンジン", Width = 252, DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly Label _engineReason = Ui.Label("");
    private readonly Control _engineRow;
    private bool Iron => _engine.SelectedIndex == 1;
    internal bool GatewayConfigured;

    private void SyncEngine()
    {
        bool multiple = _sizes.Count > 1;
        if (GatewayConfigured) _engine.SelectedIndex = 0;
        else if (multiple) _engine.SelectedIndex = 1;
        _engine.Enabled = !GatewayConfigured && !multiple && !_recordingActive;
        _engineReason.Text = GatewayConfigured ? "RD GatewayではIronRDPを使えません" :
            multiple ? "複数画面にはIronRDPが必要です" : _recordingActive ? "録画中は変更できません" : "";
        _engineReason.Visible = _engineReason.Text.Length > 0;
        SetFieldVisible(_engineRow, !UsesStandard);
    }
    protected override void OnLoad(EventArgs e)
    {
        base.OnLoad(e);
        RefreshMode();
    }
    private readonly Label _localCount = Ui.Label("");
    private readonly Label _selectedDetails = new() { AutoSize = true, MaximumSize = new Size(540, 0),
        AccessibleName = "選択中の画面と表示先" };
    private readonly Label _configurationNotice = Ui.Label("");
    private readonly Control _countRow;
    private readonly Control _arrangeTools;
    private readonly Control _resolutionRow;
    private readonly Panel _localDivider = new() { Height = 1, BackColor = SystemColors.ControlDark };
    private sealed class ScreenCountInput : NumericUpDown
    {
        private int _wheel;
        protected override void OnMouseWheel(MouseEventArgs e)
        {
            if (e is HandledMouseEventArgs handled) handled.Handled = true;
            _wheel += e.Delta;
            int steps = _wheel / SystemInformation.MouseWheelScrollDelta;
            _wheel %= SystemInformation.MouseWheelScrollDelta;
            if (steps != 0) Value = Math.Clamp(Value + steps, Minimum, Maximum);
        }
    }

    private readonly NumericUpDown _count = new ScreenCountInput { Minimum = 1 };
    private readonly Button _collect;
    private readonly Button _distribute;
    private readonly Panel _remoteMap = new() { Height = 148, BackColor = Ui.Sidebar };
    private readonly Panel _localMap = new() { Height = 178, BackColor = Ui.Sidebar };
    private readonly ResolutionComboBox _resolution = new()
    {
        DropDownStyle = ComboBoxStyle.DropDownList, Width = 166, DropDownWidth = 370, MaxDropDownItems = 16
    };
    private readonly List<ResolutionPreset> _sizes;
    private readonly List<DesktopMonitor> _placement;
    private readonly List<Rectangle> _geometry;
    private readonly List<bool> _ratioLocks;
    private readonly List<Guid> _screenIds;
    private Guid _primaryScreenId;
    private readonly Button _primary;
    private readonly ContextMenuStrip _remoteMenu = new();
    private readonly ContextMenuStrip _localMenu = new();
    private int _contextScreen = -1;
    private DesktopMonitor? _contextMonitor;
    private Point _contextPoint;
    private readonly AspectResolutionFields _dimensions;
    private readonly Button _add;
    private readonly Button _remove;
    private Point _dragStart;
    private Rectangle _dragBounds;
    private bool _dragging;
    private Point _dragTarget;
    private readonly HashSet<int> _selectedScreens = [];
    private Rectangle[]? _gridPreview;
    private readonly bool _recordingActive;
    private (int Screen, bool Insert, bool Vertical, bool Before)? _drop;
    private readonly List<Button> _remoteTiles = [];
    private readonly Button[] _localTiles;
    private readonly ToolTip _hints = new();
    private readonly Dictionary<float, Font> _diagramFonts = [];
    private readonly IReadOnlyList<ResolutionPreset> _presets;
    private readonly IReadOnlyList<ResolutionPreset>? _allPresets;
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
        MonitorSelection? saved = null, string? startupNotice = null, string apply = "適用", bool recordingActive = false)
        : base("画面構成・表示先", apply, width: 740)
    {
        _recordingActive = recordingActive;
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
        _engine.Items.AddRange([ActiveName, IronName]);
        _engine.SelectedIndex = _sizes.Count > 1 || saved is { Mode: MonitorMode.EmbeddedDual } ? 1 : 0;
        _placement = [.. placement];
        _geometry = layout is null ? [new Rectangle(0, 0, singleSize.Width, singleSize.Height)] : [.. layout.Monitors];
        _ratioLocks = layout is null ? [singleRatioLock] : [.. layout.RatioLocks];
        _screenIds = layout is null ? [EmbeddedMonitorLayout.LegacyScreenId(0)] : [.. layout.ScreenIds];
        _primaryScreenId = _screenIds[layout?.PrimaryIndex ?? 0];
        _dimensions = new AspectResolutionFields(_sizes[0], _ratioLocks[0]);
        _remove = Ui.Button("選択画面を外す", (_, _) => RemoveSelected());
        _primary = Ui.Button("主画面にする", (_, _) => SetPrimary(_selected));
        _remoteMenu.Items.Add("ここに画面を追加", null, (_, _) => AddScreen(_contextPoint));
        _remoteMenu.Items.Add("主画面にする", null, (_, _) => { if (_contextScreen >= 0) SetPrimary(_contextScreen); });
        _remoteMenu.Items.Add("選択画面を外す", null, (_, _) => { if (_contextScreen >= 0) RemoveSelected(); });
        _remoteMenu.Opening += (_, _) =>
        {
            _remoteMenu.Items[0].Enabled = _sizes.Count < VirtualMonitorLimits.MaximumCount;
            _remoteMenu.Items[1].Enabled = _contextScreen >= 0 && _screenIds[_contextScreen] != _primaryScreenId;
            _remoteMenu.Items[2].Enabled = _contextScreen >= 0 && _sizes.Count > 1;
        };
        _remoteMap.MouseUp += (_, args) =>
        {
            if (args.Button != MouseButtons.Right) return;
            OpenRemoteMenu(-1, args.Location);
        };
        _localMenu.Items.Add("接続先の主画面にする", null, (_, _) =>
        {
            if (_contextMonitor is not { } monitor) return;
            _standardSelection.Add(monitor.DeviceName);
            _standardPrimary = monitor.DeviceName;
            RefreshMaps();
        });
        _localTiles = new Button[monitors.Length];
        try { (_presets, _groupOrder, _labels) = presets.GetSelection(out _allPresets); }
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
            tile.MouseUp += (_, args) =>
            {
                if (args.Button != MouseButtons.Right || !UsesStandard || _standardScope.SelectedIndex == 0) return;
                _contextMonitor = monitor;
                _localMenu.Show(tile, args.Location);
            };
            _hints.SetToolTip(tile, $"{caption}　{monitor.Bounds.Width} × {monitor.Bounds.Height}");
            _localTiles[index] = tile;
            _localMap.Controls.Add(tile);
        }

        _count.Maximum = VirtualMonitorLimits.MaximumCount;
        _count.Width = 130;
        _count.Value = _sizes.Count;
        _count.ValueChanged += (_, _) => ChangeCount((int)_count.Value);
        _remoteMap.ClientSizeChanged += (_, _) => PositionTiles();
        _localMap.ClientSizeChanged += (_, _) => PositionTiles();
        _resolution.SelectionChangeCommitted += (_, _) =>
        {
            if (_resolution.SelectedItem is ResolutionPreset size)
                SetResolution(size, preset: true);
            UpdateCustomResolution();
        };
        _dimensions.Changed += () => SetResolution(_dimensions.Size);
        _dimensions.Lock.CheckedChanged += (_, _) => _ratioLocks[_selected] = _dimensions.Lock.Checked;
        _add = Ui.Button("画面を追加", (_, _) => AddScreen());
        _countRow = Ui.Row(_count, _add, _remove, _primary);
        _resolutionRow = Ui.Row(_resolution, _dimensions.Lock, _dimensions.Width, Ui.Label("×"), _dimensions.Height);
        _count.AccessibleName = "リモート画面の枚数";
        _resolution.AccessibleName = "選択画面の解像度";
        _configurationNotice.ForeColor = Color.Firebrick;
        _configurationNotice.MaximumSize = new Size(530, 0);
        AddField("開き方", _opening);
        AddField("リモート画面の枚数", _countRow);
        _engineRow = Ui.Row(_engine, _engineReason);
        AddField("接続エンジン", _engineRow);
        AddField("リモート画面の配置", _remoteMap);
        var arrangeTools = Ui.Row(Ui.Button("横一列", (_, _) => Arrange(MonitorGeometry.ArrangeLine(_geometry))),
            Ui.Button("上端をY=0に揃える", (_, _) => Arrange(_geometry.Select(rectangle => new Rectangle(rectangle.X, 0, rectangle.Width, rectangle.Height)).ToArray())),
            Ui.Button("格子状に整列 ▼", (sender, _) => OpenGridPicker((Control)sender!)));
        _arrangeTools = arrangeTools;
        AddField("配置操作", arrangeTools);
        AddField("選択中の画面", _selectedDetails);
        AddField("選択画面の解像度", _resolutionRow);
        AddField("標準RDPの表示先", _standardScope);
        AddField("", _localDivider);
        _localMap.AccessibleName = "最大化時のモニター";
        AddField("最大化時のモニター", _localMap);
        _collect = Ui.Button("1枚に集約 ▼", (_, _) => ChooseSingleDestination());
        _distribute = Ui.Button("位置で自動割り当て", (_, _) =>
        {
            int[] assignment = MonitorGeometry.AssignByPosition(_geometry, _monitors.Select(m => m.Bounds).ToArray());
            for (int i = 0; i < assignment.Length; i++) _placement[i] = _monitors[assignment[i]];
            RefreshMaps();
        });
        AddField("全画面で使う枚数", Ui.Row(_localCount, _collect, _distribute));
        AddField("", _configurationNotice);
        _opening.SelectedIndexChanged += (_, _) => RefreshMode();
        _standardScope.SelectedIndexChanged += (_, _) => RefreshMaps();
        UseResizableFields(new Size(900, 760), new Size(680, 580), _remoteMap, _localMap);
        CreateRemoteTiles();
        SelectScreen(Math.Clamp(currentSource, 0, _sizes.Count - 1));
        RefreshMode();
        if (startupNotice is not null) ShowError(startupNotice);
        Disposed += (_, _) =>
        {
            _hints.Dispose();
            _remoteMenu.Dispose();
            _localMenu.Dispose();
            foreach (Font font in _diagramFonts.Values) font.Dispose();
        };
    }


    private bool UsesStandard => _opening.SelectedIndex == 1;

    private void RefreshMode()
    {
        SetFieldVisible(_countRow, !UsesStandard);
        SyncEngine();
        SetFieldVisible(_remoteMap, !UsesStandard);
        SetFieldVisible(_arrangeTools, !UsesStandard);
        SetFieldVisible(_selectedDetails, !UsesStandard);
        SetFieldVisible(_resolutionRow, !UsesStandard);
        SetFieldVisible(_standardScope, UsesStandard);
        RefreshMaps();
    }

    private void ChooseSingleDestination()
    {
        var menu = new ContextMenuStrip();
        foreach (var monitor in _monitors)
        {
            var item = new ToolStripMenuItem($"{monitor.Caption}{(monitor.Primary ? "（主）" : "")}　{monitor.Bounds.Width} × {monitor.Bounds.Height}")
                { Checked = _placement.All(m => m == monitor) };
            item.Click += (_, _) => AssignAll(monitor);
            menu.Items.Add(item);
        }
        menu.Closed += (_, _) => menu.Dispose();
        menu.Show(_collect, new Point(0, _collect.Height));
    }

    internal void AssignAll(DesktopMonitor monitor)
    {
        for (int i = 0; i < _placement.Count; i++) _placement[i] = monitor;
        RefreshMaps();
    }

    private void ReadStandardSelection(MonitorSelection? saved)
    {
        if (saved is not { Mode: MonitorMode.Selected } selection)
            return;
        try
        {
            var outputs = DesktopMonitorMap.ResolveStandard(selection, _monitors);
            _standardSelection.UnionWith(outputs.Select(monitor => monitor.DeviceName));
            _standardPrimary = outputs[0].DeviceName;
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
                    var sizes = displays.Select(display => display.Resolution ?? new ResolutionPreset(options.Width, options.Height)).ToArray();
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
        var selected = destinationNames is null ? [] : DesktopMonitorMap.Resolve(destinationNames, monitors, saved.Positions);
        var placement = Enumerable.Range(0, layout?.Monitors.Length ?? 1)
            .Select(index => selected.ElementAtOrDefault(index) ?? fallback).ToArray();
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
            if (selection.Displays is null)
                return $"標準RDP・{selected}枚を指定";
            var local = DesktopMonitorMap.Read();
            var targets = DesktopMonitorMap.ResolveStandard(selection, local);
            return $"標準RDP・{targets.Length}枚・{string.Join("、", targets.Select(monitor => monitor.Caption))}";
        }
        string[]? names = selection.Layout?.Destinations ?? (selection.Mode == MonitorMode.EmbeddedDual
            ? selection.Displays?.Select(display => display.DeviceName).ToArray() : null);
        if (names is null)
            return $"アプリ内・{count}画面・現在のモニター";
        var monitors = DesktopMonitorMap.Read();
        var captions = DesktopMonitorMap.Resolve(names, monitors, selection.Positions).Select(monitor => monitor.Caption);
        return $"アプリ内・{count}画面・全画面時 {string.Join("、", captions.Distinct())}";
    }

    private static Button DiagramButton(string name)
    {
        var button = new Button
        {
            FlatStyle = FlatStyle.Flat, AccessibleName = name, ForeColor = Color.White,
            UseVisualStyleBackColor = false, UseMnemonic = false, AutoEllipsis = false
        };
        button.FlatAppearance.BorderColor = Color.White;
        return button;
    }

    private void ChangeCount(int count)
    {
        int columns = count > _geometry.Count ? MonitorGeometry.GridColumns(_geometry) : 0;
        int previous = _geometry.Count;
        if (count < _sizes.Count)
        {
            _sizes.RemoveRange(count, _sizes.Count - count);
            _placement.RemoveRange(count, _placement.Count - count);
            _geometry.RemoveRange(count, _geometry.Count - count);
            _ratioLocks.RemoveRange(count, _ratioLocks.Count - count);
            _screenIds.RemoveRange(count, _screenIds.Count - count);
            EnsurePrimary();
        }
        while (_sizes.Count < count)
        {
            var size = _sizes[0];
            _sizes.Add(size);
            _placement.Add(_monitors.FirstOrDefault(monitor => !_placement.Contains(monitor)) ?? _placement[0]);
            var edge = _geometry.MaxBy(screen => screen.Right);
            _geometry.Add(new Rectangle(edge.Right, edge.Top, size.Width, size.Height));
            _ratioLocks.Add(_ratioLocks[0]);
            _screenIds.Add(Guid.NewGuid());
        }
        if (columns > 0)
        {
            int[] order = Enumerable.Range(0, previous)
                .OrderBy(i => _geometry[i].Top).ThenBy(i => _geometry[i].Left)
                .Concat(Enumerable.Range(previous, count - previous)).ToArray();
            var grid = MonitorGeometry.ArrangeGrid(order.Select(i => _geometry[i]).ToArray(), columns);
            var origin = _geometry[order[0]].Location;
            // A wider last row can change its start when the preceding row has mixed heights.
            for (int i = 0; i < count; i++)
            {
                grid[i].Offset(origin);
                _geometry[order[i]] = grid[i];
            }
        }
        CreateRemoteTiles();
        SelectScreen(Math.Min(_selected, count - 1));
        SyncEngine();
    }

    private void RemoveSelected()
    {
        if (_sizes.Count <= 1)
            return;
        _sizes.RemoveAt(_selected);
        _geometry.RemoveAt(_selected);
        _placement.RemoveAt(_selected);
        _ratioLocks.RemoveAt(_selected);
        _screenIds.RemoveAt(_selected);
        EnsurePrimary();
        _count.Value = _sizes.Count;
    }

    private void EnsurePrimary()
    {
        if (!_screenIds.Contains(_primaryScreenId))
            _primaryScreenId = _screenIds[Math.Min(_selected, _screenIds.Count - 1)];
    }

    private void SetPrimary(int index)
    {
        _primaryScreenId = _screenIds[index];
        SelectScreen(index);
    }

    private void AddScreen(Point? location = null)
    {
        if (_sizes.Count >= VirtualMonitorLimits.MaximumCount) return;
        _count.Value++;
        if (location is Point point)
        {
            var closest = _geometry.Take(_geometry.Count - 1)
                .MinBy(screen => Math.Abs(screen.X + screen.Width / 2 - point.X) + Math.Abs(screen.Y + screen.Height / 2 - point.Y));
            Rectangle added = _geometry[^1];
            bool after = point.X >= closest.X + closest.Width / 2;
            _geometry[^1] = new Rectangle(after ? closest.Right : closest.Left - added.Width, closest.Top, added.Width, added.Height);
        }
        SelectScreen(_sizes.Count - 1);
    }

    private void OpenRemoteMenu(int index, Point client)
    {
        if (index >= 0) SelectScreen(index);
        _contextScreen = index;
        Rectangle[] tiles = DesktopMonitorMap.DiagramBounds(_geometry, _remoteMap.ClientSize);
        double factor = (double)_geometry[0].Width / Math.Max(1, tiles[0].Width);
        _contextPoint = new Point(_geometry[0].X + (int)Math.Round((client.X - tiles[0].X) * factor),
            _geometry[0].Y + (int)Math.Round((client.Y - tiles[0].Y) * factor));
        _remoteMenu.Show(_remoteMap, client);
    }

    private void Arrange(Rectangle[] next)
    {
        ReplaceGeometry(next);
        ShowError("");
        RefreshMaps();
    }

    protected override bool ProcessCmdKey(ref Message message, Keys keyData)
    {
        if (!UsesStandard && keyData == Keys.Delete && _remoteMap.ContainsFocus && _sizes.Count > 1)
        {
            RemoveSelected();
            return true;
        }
        return base.ProcessCmdKey(ref message, keyData);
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
            var next = ResizeGeometry(sizes);
            _ = EmbeddedMonitorLayout.FromGeometry(next, [.. _ratioLocks]);
            ReplaceGeometry(next);
            _sizes[_selected] = size;
            ShowError("");
        }
        catch (InvalidDataException ex)
        {
            _dimensions.SetPreset(_sizes[_selected]);
            ShowError(ex.Message + LargestAvailable());
        }
        if (preset)
            _resolution.SelectedItem = _resolution.Items.Contains(_sizes[_selected]) ? _sizes[_selected] : ResolutionComboBox.CustomChoice;
        RefreshMaps();
    }

    private Rectangle[] ResizeGeometry(IReadOnlyList<ResolutionPreset> sizes) =>
        MonitorGeometry.Resize(_geometry, sizes.Select(size => new Size(size.Width, size.Height)).ToArray());

    private string LargestAvailable()
    {
        foreach (var size in _presets.Concat(ResolutionPresetStore.DefaultSizes).Distinct()
            .OrderByDescending(size => (long)size.Width * size.Height))
        {
            try
            {
                _ = EmbeddedMonitorLayout.FromGeometry(ResizeGeometry(_sizes.Select((current, index) =>
                    index == _selected ? size : current).ToArray()), [.. _ratioLocks]);
                return $"\n現在の配置での最大候補　{size}";
            }
            catch (InvalidDataException) { }
        }
        return "";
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
            tile.Click += (_, _) =>
            {
                if (_dragBounds.IsEmpty) SelectScreen(index);
            };
            tile.KeyDown += (_, args) =>
            {
                if (args.KeyCode != Keys.Space || !args.Control) return;
                SelectTile(index, toggle: true);
                args.SuppressKeyPress = true;
            };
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
                if (!_dragging && !_selectedScreens.Contains(index)) SelectScreen(index);
                _dragging = true;
                tile.BringToFront();
                PreviewMove(index, tile, delta);
            };
            tile.MouseUp += (_, args) =>
            {
                if (args.Button == MouseButtons.Right)
                {
                    OpenRemoteMenu(index, _remoteMap.PointToClient(tile.PointToScreen(args.Location)));
                    return;
                }
                if (args.Button != MouseButtons.Left || _dragBounds.IsEmpty) return;
                if (_dragging)
                {
                    PreviewMove(index, tile, new Point(Cursor.Position.X - _dragStart.X, Cursor.Position.Y - _dragStart.Y));
                    ApplyMove(index);
                    SelectScreen(index, keepSelection: true);
                }
                else
                    SelectTile(index, (ModifierKeys & Keys.Control) != 0);
                _dragging = false;
                _drop = null;
                _dragBounds = Rectangle.Empty;
            };
            _remoteTiles.Add(tile);
            _remoteMap.Controls.Add(tile);
        }
        _remoteMap.ResumeLayout();
    }

    private void PreviewMove(int index, Button tile, Point delta)
    {
        Rectangle screen = _geometry[index];
        double scale = (double)screen.Width / Math.Max(1, _dragBounds.Width);
        Point requested = new((int)Math.Round(delta.X * scale), (int)Math.Round(delta.Y * scale));
        bool free = (ModifierKeys & Keys.Alt) != 0;
        bool bothAxes = false;
        _dragTarget = free ? requested : MonitorGeometry.Snap(_geometry, _selectedScreens, requested,
            Math.Max(1, (int)Math.Ceiling(LogicalToDeviceUnits(8) * scale)), out bothAxes);
        _drop = free || _selectedScreens.Count > 1 ? null : DropAt(index, _remoteMap.PointToClient(Cursor.Position));
        if (bothAxes && _drop is { Insert: true }) _drop = null;
        PositionTiles();
        foreach (int selected in _selectedScreens)
        {
            Control moving = _remoteTiles[selected];
            moving.Location = new Point(moving.Left + (int)Math.Round(_dragTarget.X / scale),
                moving.Top + (int)Math.Round(_dragTarget.Y / scale));
        }
        for (int candidate = 0; candidate < _remoteTiles.Count; candidate++)
            _remoteTiles[candidate].FlatAppearance.BorderColor = _drop is { } drop && drop.Screen == candidate
                ? drop.Insert ? Color.Gold : Color.LightSkyBlue : Color.White;
        _selectedDetails.Text = _drop is { } displayed ?
            displayed.Insert ? $"画面 {displayed.Screen + 1} の境界に挿入" : $"画面 {displayed.Screen + 1} と入れ替え" :
            $"{_selectedScreens.Count} 画面を移動　({screen.X + _dragTarget.X}, {screen.Y + _dragTarget.Y})";
    }

    private (int Screen, bool Insert, bool Vertical, bool Before)? DropAt(int source, Point pointer)
    {
        for (int index = 0; index < _remoteTiles.Count; index++)
        {
            if (index == source) continue;
            Rectangle bounds = _remoteTiles[index].Bounds;
            if (!bounds.Contains(pointer)) continue;
            int left = pointer.X - bounds.Left, right = bounds.Right - pointer.X;
            int top = pointer.Y - bounds.Top, bottom = bounds.Bottom - pointer.Y;
            int side = Math.Min(left, right), horizontal = Math.Min(top, bottom);
            int tolerance = Math.Min(LogicalToDeviceUnits(12), Math.Min(bounds.Width, bounds.Height) / 4);
            bool vertical = horizontal < side;
            return (index, Math.Min(side, horizontal) <= tolerance, vertical, vertical ? top <= bottom : left <= right);
        }
        return null;
    }

    private void ApplyMove(int source)
    {
        if (_drop is not { } drop)
        {
            Rectangle[] next = MonitorGeometry.Translate(_geometry, _selectedScreens, _dragTarget);
            if (MonitorGeometry.IsValid(next))
                Arrange(next);
            else
                ShowError("画面が重ならず、辺が接する位置へ移動してください。");
            return;
        }
        int target = drop.Screen;
        if (drop.Insert)
        {
            var order = Enumerable.Range(0, _geometry.Count).Where(index => index != source)
                .OrderBy(index => drop.Vertical ? _geometry[index].Y : _geometry[index].X).ToList();
            order.Insert(order.IndexOf(target) + (drop.Before ? 0 : 1), source);
            Arrange(MonitorGeometry.ArrangeLine(_geometry, order, drop.Vertical));
            return;
        }

        try
        {
            Size[] sizes = _geometry.Select(screen => screen.Size).ToArray();
            (sizes[source], sizes[target]) = (sizes[target], sizes[source]);
            Rectangle[] slots = MonitorGeometry.Resize(_geometry, sizes);
            (slots[source], slots[target]) = (slots[target], slots[source]);
            Arrange(slots);
        }
        catch (InvalidDataException ex) { ShowError(ex.Message); }
    }

    internal bool MoveRemoteScreen(int index, Point target)
    {
        Rectangle[] next = [.. _geometry];
        if (!MonitorGeometry.TryMove(next, index, target)) return false;
        ReplaceGeometry(next);
        RefreshMaps();
        return true;
    }

    private void SelectTile(int index, bool toggle)
    {
        if (!toggle)
        {
            SelectScreen(index);
            return;
        }
        if (!_selectedScreens.Add(index) && _selectedScreens.Count > 1)
            _selectedScreens.Remove(index);
        SelectScreen(_selectedScreens.Contains(index) ? index : _selectedScreens.Min(), keepSelection: true);
    }

    private void SelectScreen(int index, bool keepSelection = false)
    {
        _selected = index;
        if (!keepSelection) _selectedScreens.Clear();
        _selectedScreens.Add(index);
        ResolutionPreset size = _sizes[index];
        _dimensions.SetPreset(size);
        _dimensions.Lock.Checked = _ratioLocks[index];
        _remove.Enabled = _sizes.Count > 1;
        _primary.Enabled = _screenIds[index] != _primaryScreenId;
        var choices = !_presets.Contains(size) && _allPresets?.Contains(size) == true ? [.. _presets, size] : _presets;
        _resolution.SetChoices(choices, groupOrder: _groupOrder, labels: _labels, allChoices: _allPresets, includeCustom: true);
        _resolution.SelectedItem = choices.Contains(size) ? size : ResolutionComboBox.CustomChoice;
        _resolution.AccessibleDescription = $"画面 {index + 1} の解像度";
        UpdateCustomResolution();
        RefreshMaps();
    }

    private void UpdateCustomResolution()
    {
        bool custom = Equals(_resolution.SelectedItem, ResolutionComboBox.CustomChoice);
        _resolution.SetCustomExpansion(custom);
        _dimensions.Width.Enabled = _dimensions.Height.Enabled = custom;
    }

    private void PositionTiles()
    {
        Rectangle[] sourceRectangles = DesktopMonitorMap.DiagramBounds(_gridPreview ?? (IReadOnlyList<Rectangle>)_geometry, _remoteMap.ClientSize);
        for (int index = 0; index < Math.Min(sourceRectangles.Length, _remoteTiles.Count); index++)
        {
            var tile = _remoteTiles[index];
            tile.Bounds = sourceRectangles[index];
            string name = $"画面 {index + 1}";
            string primary = _screenIds[index] == _primaryScreenId ? "（主）" : "";
            FitLabel(tile, $"{name}{primary}\n{_sizes[index]}", $"{index + 1}{primary}");
            tile.FlatAppearance.BorderColor = Color.White;
            _hints.SetToolTip(tile, $"{name}{primary}　{_sizes[index]}　→ {_placement[index].Caption}");
        }

        Rectangle[] monitorRectangles = DesktopMonitorMap.DiagramBounds(_monitors, _localMap.ClientSize);
        for (int index = 0; index < monitorRectangles.Length; index++)
        {
            var tile = _localTiles[index];
            tile.Bounds = monitorRectangles[index];
            var monitor = _monitors[index];
            var ids = Enumerable.Range(0, _placement.Count).Where(i => _placement[i] == monitor)
                .Select(i => i + 1).ToArray();
            string compact = UsesStandard || ids.Length == 0 ? tile.AccessibleDescription ?? "" :
                ids.Length > 1 && ids[^1] - ids[0] == ids.Length - 1 ? $"画面 {ids[0]}～{ids[^1]}" :
                $"画面 {string.Join(", ", ids)}";
            FitLabel(tile, $"{tile.AccessibleName}\n{tile.AccessibleDescription}", $"{tile.AccessibleName}\n{compact}",
                $"{monitor.Number}{(monitor.Primary ? " 主" : "")}\n{(ids.Length > 0 && !UsesStandard ? $"{ids.Length}枚" : compact)}", monitor.Number.ToString());
        }
    }

    private void FitLabel(Button tile, params string[] labels)
    {
        var available = new Size(Math.Max(1, tile.Width - LogicalToDeviceUnits(6)),
            Math.Max(1, tile.Height - LogicalToDeviceUnits(5)));
        const TextFormatFlags flags = TextFormatFlags.NoPadding | TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix;
        foreach (string label in labels.Distinct())
            for (float points = Font.SizeInPoints; points >= 5; points -= 1)
            {
                if (!_diagramFonts.TryGetValue(points, out Font? font))
                {
                    font = new Font(Font.FontFamily, points);
                    _diagramFonts.Add(points, font);
                }
                Size measured = TextRenderer.MeasureText(label, font, new Size(available.Width, int.MaxValue), flags);
                if (measured.Width > available.Width || measured.Height > available.Height) continue;
                tile.Font = font;
                tile.Text = label;
                return;
            }
        tile.Text = "";
    }

    private void RefreshMaps()
    {
        _add.Enabled = _sizes.Count < VirtualMonitorLimits.MaximumCount;
        for (int index = 0; index < _remoteTiles.Count; index++)
        {
            var tile = _remoteTiles[index];
            tile.AccessibleDescription = $"{_sizes[index]}、表示先 {_placement[index].Caption}";
            tile.BackColor = index == _selected ? Ui.Accent : _selectedScreens.Contains(index) ? Color.MidnightBlue : Ui.Sidebar;
        }
        _collect.Visible = _distribute.Visible = !UsesStandard;
        _distribute.Enabled = _monitors.Length > 1 && _sizes.Count > 1;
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
            _hints.SetToolTip(tile, $"{tile.AccessibleName}　{monitor.Bounds.Width} × {monitor.Bounds.Height}\n{description}");
            tile.Enabled = !standardAll;
            bool highlighted = UsesStandard ? description == "使用" : _placement[_selected] == monitor;
            tile.BackColor = highlighted ? Ui.Accent : Ui.Sidebar;
        }
        _selectedDetails.Text = $"画面 {_selected + 1}{(_screenIds[_selected] == _primaryScreenId ? "（主）" : "")}　{_sizes[_selected]}　→ {_placement[_selected].Caption}";
        int used = UsesStandard ? (standardAll ? _monitors.Length : StandardSelection().Length) : _placement.Distinct().Count();
        _localCount.Text = $"{used} 枚";
        _configurationNotice.Text = !UsesStandard && GatewayConfigured && _sizes.Count > 1 ? "RD Gatewayでは1画面を選択してください。" : UsesStandard ? (standardAll ? "" : StandardSelectionError() ?? "") : LayoutIssue();
        if (AcceptButton is Button apply)
            apply.Enabled = _configurationNotice.Text.Length == 0;
        PositionTiles();
    }

    private void OpenGridPicker(Control anchor)
    {
        var picker = new MonitorGridPicker(_geometry, [.. _ratioLocks], preview =>
        {
            _gridPreview = preview;
            PositionTiles();
        }, Arrange);
        picker.Show(anchor, new Point(0, anchor.Height));
    }

    private string LayoutIssue()
    {
        if (_recordingActive && _geometry.Count > VirtualMonitorLimits.MaximumRecordingCount)
            return "録画中は5画面以上に変更できません。録画を停止してください。";
        try { _ = EmbeddedMonitorLayout.FromGeometry([.. _geometry], [.. _ratioLocks]); }
        catch (InvalidDataException ex) { return ex.Message; }
        return "";
    }

    private DesktopMonitor[] StandardSelection() => _monitors.Where(monitor => _standardSelection.Contains(monitor.DeviceName))
        .OrderByDescending(monitor => StringComparer.OrdinalIgnoreCase.Equals(monitor.DeviceName, _standardPrimary))
        .ThenByDescending(monitor => monitor.Primary).ToArray();

    private string? StandardSelectionError()
    {
        var chosen = StandardSelection();
        if (_missingStandardIds || chosen.Length != _standardSelection.Count)
            return "保存したモニターが見つかりません。図で選び直してください。";
        if (chosen.Length is < 1 or > MonitorSelection.MaximumStandardCount)
            return $"標準RDPで使うモニターを1～{MonitorSelection.MaximumStandardCount}枚選んでください。";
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
                var selected = StandardSelection();
                SelectionResult = new(MonitorMode.Selected,
                    Displays: selected.Select(monitor => new MonitorDisplay(monitor.DeviceName)).ToArray(),
                    Positions: selected.Select(monitor => monitor.Position).ToArray());
            }
            return;
        }

        int primary = _screenIds.IndexOf(_primaryScreenId);
        LayoutResult = _layout is not null && _layout.Monitors.SequenceEqual(_geometry) && _layout.RatioLocks.SequenceEqual(_ratioLocks) &&
            _layout.PrimaryIndex == primary && _layout.ScreenIds.SequenceEqual(_screenIds)
            ? _layout : EmbeddedMonitorLayout.FromGeometry([.. _geometry], [.. _ratioLocks], primaryIndex: primary, screenIds: [.. _screenIds]);
        Result = _placement.Select(monitor => monitor.DeviceName).ToArray();
        bool sameLayout = _layout is not null ? ReferenceEquals(LayoutResult, _layout) :
            _sizes.Count == 1 && _sizes[0] == _initialSize && _ratioLocks[0] == _initialRatio;
        if (_saved is { UsesStandardFullScreen: false } saved && sameLayout && !_hasStartupNotice &&
            _placement.SequenceEqual(_initialPlacement) && saved.Displays is null &&
            (saved.Layout is null || saved.Positions is not null &&
                saved.Layout.Destinations.SequenceEqual(Result, StringComparer.OrdinalIgnoreCase)) &&
            (_sizes.Count > 1 || Iron == (saved.Mode == MonitorMode.EmbeddedDual)))
            SelectionResult = saved;
        else
        {
            SelectionResult = LayoutResult.WithDestinations(Result, Iron) with
            {
                Positions = _placement.Select(monitor => monitor.Position).ToArray()
            };
        }
    }
}
