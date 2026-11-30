using System.ComponentModel;
using System.Net;
using RdpManager.Core;
using RdpManager.Windows;

namespace RdpManager;

internal sealed class MainForm : Form, IMessageFilter
{
    private readonly ProfileStore _store;
    private readonly ResolutionPresetStore _resolutions;
    private readonly SettingsTemplateStore _templates;
    private readonly ScreenshotPreferences _screenshots;
    private readonly GlobalPreferenceStore _globalStore;
    private readonly ConnectionHistoryStore _history;
    private GlobalPreferences _global = new();
    private SessionWindow? _clipboardTarget;
    private readonly bool _isTest;
    private readonly List<Profile> _profiles = [];
    private readonly List<SessionTile> _tiles = [];
    private readonly Dictionary<Guid, SessionWindow> _active = [];
    private readonly Dictionary<SessionWindow, TabPage> _pages = [];
    private readonly Dictionary<SessionTile, ExternalRdpPage> _externalPages = [];
    private readonly List<SessionGroupWindow> _floatingGroups = [];
    private readonly SessionTabDrag _tabDrag = new();
    private readonly Dictionary<string, TreeNode> _groupNodes = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<Guid, TreeNode> _profileNodes = [];
    private readonly ImageList _groupIcons = CreateGroupIcons();
    private readonly HashSet<(string Host, int Port)> _opening = [];
    private readonly Dictionary<(string Host, int Port), (Profile Profile, uint ProcessId)> _launchingOfficial = [];
    private readonly ReachabilityMonitor _reachability = new();
    private readonly System.Windows.Forms.Timer _rdpPortTimer = new() { Interval = 30000 };
    private readonly NotifyIcon _tray = new() { Icon = Ui.AppIcon, Text = "RdpManager" };
    private readonly ContextMenuStrip _trayMenu = new();
    private IReadOnlyList<ConnectionEntry> _entries = [];
    private readonly DataGridView _catalog = new()
    {
        Dock = DockStyle.Fill, ReadOnly = true, VirtualMode = true, MultiSelect = false,
        SelectionMode = DataGridViewSelectionMode.FullRowSelect, RowHeadersVisible = false,
        AllowUserToAddRows = false, AllowUserToDeleteRows = false, AllowUserToResizeRows = false,
        BackgroundColor = Color.White, BorderStyle = BorderStyle.None, GridColor = Ui.Line,
        AccessibleName = "接続先一覧"
    };
    private readonly TextBox _query = new() { PlaceholderText = "接続先を検索", AccessibleName = "接続先を検索", Dock = DockStyle.Fill };
    private readonly ComboBox _thumbnailSize = new()
    {
        DropDownStyle = ComboBoxStyle.DropDownList, Width = 62, AccessibleName = "サムネの大きさ",
        Margin = Padding.Empty
    };
    private readonly ToolbarButton _listView;
    private readonly ToolbarButton _thumbnailView;
    private readonly ComboBox _filters = new() { DropDownStyle = ComboBoxStyle.DropDownList, DropDownWidth = 150,
        Dock = DockStyle.Fill, AccessibleName = "絞り込み" };
    private readonly TreeView _groups = new()
    {
        Dock = DockStyle.Fill, BorderStyle = BorderStyle.None, BackColor = Ui.Sidebar, ForeColor = Ui.SidebarInk,
        HideSelection = false, FullRowSelect = true, ShowLines = false, ShowNodeToolTips = true,
        Indent = 12, AccessibleName = "グループ"
    };
    private readonly TileBoard _board;
    private readonly TabControl _sessionTabs = new() { Dock = DockStyle.Fill, AccessibleName = "接続タブ", Visible = false };
    private readonly SessionPanes _mainPanes;
    private readonly Panel _actionRow = new() { Height = 49, Dock = DockStyle.Fill, Margin = new Padding(10, 0, 10, 0) };
    private readonly SplitContainer _root = new() { Dock = DockStyle.Fill, FixedPanel = FixedPanel.Panel1,
        SplitterWidth = 6, BackColor = Ui.Line, AccessibleName = "左ペインの幅" };
    private readonly TableLayoutPanel _rail = Ui.Vertical(SizeType.AutoSize, SizeType.AutoSize, SizeType.AutoSize,
        SizeType.AutoSize, SizeType.AutoSize, SizeType.Percent, SizeType.AutoSize, SizeType.AutoSize, SizeType.AutoSize);
    private readonly Panel _content = new() { Dock = DockStyle.Fill, Margin = Padding.Empty, Padding = new Padding(10, 4, 10, 4) };
    private readonly Label _status = Ui.Label("");
    private readonly Label _saveNotice = new() { Dock = DockStyle.Fill, Height = 27, AutoEllipsis = true,
        ForeColor = Ui.SidebarInk, TextAlign = ContentAlignment.MiddleLeft, AccessibleName = "接続先の保存結果" };
    private readonly ToolbarButton _connectButton;
    private readonly ToolbarButton _editButton;
    private readonly ToolTip _toolbarHint = new();
    private readonly TableLayoutPanel _catalogActions;
    private readonly FlowLayoutPanel _thumbnailTools;
    private readonly System.Windows.Forms.Timer _refresh = new() { Interval = 500 };
    private readonly System.Windows.Forms.Timer _searchDelay = new() { Interval = 140 };
    private GlobalHotKey? _hotkey;
    private readonly FocusReleaseShortcut _focusRelease;
    private ContextMenuStrip? _tileMenu;
    private const int HotkeyId = 1;
    private string? _loadError;
    private string? _catalogSaveError;
    private string _storageStatus = "未保存";
    private bool _updatingGroups;
    private bool _closing;
    private bool _showingTabs;
    private WorkspaceView _browseView;
    private bool _quitRequested;
    private bool _checkingReachability;

    internal MainForm(ProfileStore store, ResolutionPresetStore? resolutions = null, bool isTest = false)
    {
        _store = store;
        _focusRelease = new FocusReleaseShortcut(FocusedSessionForRelease, this);
        _board = new TileBoard(GetConnectionBorder);
        _isTest = isTest;
        _resolutions = resolutions ?? new ResolutionPresetStore();
        _mainPanes = new SessionPanes(_sessionTabs) { Visible = false };
        _sessionTabs.Visible = true;
        _templates = new SettingsTemplateStore(Path.Combine(store.DataDirectory, "templates.json"));
        _screenshots = new ScreenshotPreferences(Path.Combine(store.DataDirectory, "screenshots.json"));
        _globalStore = new GlobalPreferenceStore(Path.Combine(store.DataDirectory, "application-settings.json"));
        _history = new ConnectionHistoryStore(Path.Combine(store.DataDirectory, "connection-history.json"));
        try { _global = _globalStore.Load(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            _global = new GlobalPreferences(ClipboardMode.Off);
        }
        Text = (isTest ? "［検証用］" : "") + WindowTitle.Create();
        Icon = Ui.AppIcon;
        Font = Ui.Body;
        ForeColor = Ui.Ink;
        BackColor = Ui.Canvas;
        ClientSize = new Size(1180, 690);
        MinimumSize = new Size(920, 450);
        AutoScaleMode = AutoScaleMode.Dpi;
        StartPosition = FormStartPosition.CenterScreen;

        _connectButton = new ToolbarButton("接続", ToolbarIcon.Connect, _toolbarHint, async (_, _) =>
        {
            if (SelectedEntry() is { } entry)
                await ActivateEntryAsync(entry);
        }, primary: true);
        _editButton = new ToolbarButton("編集", ToolbarIcon.Edit, _toolbarHint, (_, _) => WithProfile(EditProfile));
        _listView = new ToolbarButton("リスト", ToolbarIcon.List, _toolbarHint, (_, _) => ShowBoard(false));
        _thumbnailView = new ToolbarButton("サムネ", ToolbarIcon.Thumbnails, _toolbarHint, (_, _) => ShowBoard(true));
        _catalogActions = SidebarButtons(new ToolbarButton("追加", ToolbarIcon.Add, _toolbarHint,
                (sender, _) => ShowAddCommands((Control)sender!), opensMenu: true),
            _connectButton, _editButton);
        _thumbnailSize.Items.AddRange(["小", "中", "大"]);
        _thumbnailSize.SelectedIndex = (int)ThumbnailSize.Medium;
        _thumbnailTools = Ui.Row(Ui.Label("サムネの大きさ"), _thumbnailSize);
        _thumbnailTools.Margin = new Padding(0, 4, 10, 6);

        BuildUi();
        WireEvents();
        LoadProfiles();
        ShowBoard(false);
    }

    private void BuildUi()
    {
        _root.Size = ClientSize;
        _root.Panel1MinSize = 88;
        _root.Panel2MinSize = 420;
        _root.SplitterDistance = 190;
        _root.Panel2.BackColor = Ui.Canvas;

        _rail.Padding = new Padding(4, 8, 4, 6);
        _rail.BackColor = Ui.Sidebar;
        var views = SidebarButtons(_listView, _thumbnailView);
        _catalogActions.Margin = new Padding(0, 5, 0, 0);
        _groups.ImageList = _groupIcons;
        _groups.ImageKey = _groups.SelectedImageKey = "グループ";
        _rail.Controls.Add(SidebarHeading("表示切替", 0), 0, 0);
        _rail.Controls.Add(views, 0, 1);
        _rail.Controls.Add(_catalogActions, 0, 2);
        _rail.Controls.Add(_filters, 0, 3);
        _rail.Controls.Add(SidebarHeading("グループ"), 0, 4);
        _rail.Controls.Add(_groups, 0, 5);
        _rail.Controls.Add(_saveNotice, 0, 6);
        var dataActions = SidebarButtons(new ToolbarButton("接続設定テンプレート", ToolbarIcon.Templates, _toolbarHint,
                (sender, _) => ShowTemplateCommands((Control)sender!), opensMenu: true),
            new ToolbarButton("出力", ToolbarIcon.Export, _toolbarHint, (_, _) => BackupCatalog()));
        _rail.Controls.Add(dataActions, 0, 7);
        var dataSettings = Ui.Button("設定", (_, _) => ShowStorageInfo());
        dataSettings.AccessibleName = "接続先データの設定";
        dataSettings.Dock = DockStyle.Fill;
        _rail.Controls.Add(dataSettings, 0, 8);
        _root.Panel1.Controls.Add(_rail);

        var workspace = Ui.Vertical(SizeType.AutoSize, SizeType.Percent, SizeType.AutoSize);
        var footer = new TableLayoutPanel { ColumnCount = 2, RowCount = 1, AutoSize = true, Dock = DockStyle.Fill, Margin = Padding.Empty };
        footer.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        footer.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        footer.Controls.Add(_status, 0, 0);
        footer.Controls.Add(_thumbnailTools, 1, 0);
        _actionRow.Controls.Add(_query);
        _query.Dock = DockStyle.Top;
        _actionRow.Padding = new Padding(0, 10, 0, 0);
        _filters.Items.AddRange(["絞込なし", "お気に入り", "最近使った", "接続中"]);
        _filters.SelectedIndex = 0;
        _filters.Margin = new Padding(0, 5, 0, 2);
        _content.Controls.Add(_board);
        _content.Controls.Add(_catalog);
        _content.Controls.Add(_mainPanes);
        _status.Margin = new Padding(12, 6, 10, 10);
        workspace.Controls.Add(_actionRow, 0, 0);
        workspace.Controls.Add(_content, 0, 1);
        workspace.Controls.Add(footer, 0, 2);
        _root.Panel2.Controls.Add(workspace);
        Controls.Add(_root);
        foreach (Control surface in new Control[] { this, _rail, views, _actionRow, _catalogActions, dataActions, _content,
            _catalog, _board, _groups, _mainPanes, _sessionTabs })
            _tabDrag.WatchTarget(surface, DropSessionTab);
        _tabDrag.WatchTarget(_mainPanes.RightTabs, (item, point) => DropOnHost(_mainPanes.RightTabs, item, point));

        _catalog.EnableHeadersVisualStyles = false;
        _catalog.ColumnHeadersHeight = 35;
        _catalog.ColumnHeadersDefaultCellStyle.BackColor = Color.FromArgb(225, 235, 251);
        _catalog.ColumnHeadersDefaultCellStyle.ForeColor = Ui.Ink;
        _catalog.ColumnHeadersDefaultCellStyle.Font = Ui.Bold;
        _catalog.DefaultCellStyle.ForeColor = Ui.Ink;
        _catalog.DefaultCellStyle.SelectionBackColor = Color.FromArgb(218, 231, 255);
        _catalog.DefaultCellStyle.SelectionForeColor = Ui.Ink;
        _catalog.AlternatingRowsDefaultCellStyle.BackColor = Color.FromArgb(246, 249, 253);
        _catalog.RowTemplate.Height = 33;
        foreach (var (label, weight) in new[] { ("接続先", 25f), ("PC名・IPアドレス", 22f), ("アカウント", 16f),
            ("タグ", 15f), ("解像度", 12f), ("状態", 10f) })
        {
            _catalog.Columns.Add(new DataGridViewTextBoxColumn
            {
                HeaderText = label, FillWeight = weight, AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill,
                MinimumWidth = label == "解像度" ? TextRenderer.MeasureText("8192 × 8192", Ui.Body).Width + 12 : 8,
                SortMode = DataGridViewColumnSortMode.NotSortable
            });
        }
    }

    private static TableLayoutPanel SidebarButtons(params ToolbarButton[] buttons)
    {
        var panel = new TableLayoutPanel { ColumnCount = 2, RowCount = (buttons.Length + 1) / 2,
            Dock = DockStyle.Fill, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Margin = Padding.Empty };
        panel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        panel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        for (int index = 0; index < buttons.Length; index++)
        {
            ToolbarButton button = buttons[index];
            button.Size = new Size(32, 32);
            button.Dock = DockStyle.Fill;
            button.Margin = new Padding(1, 1, 1, 1);
            panel.Controls.Add(button, index % 2, index / 2);
        }
        return panel;
    }

    private static ImageList CreateGroupIcons()
    {
        var icons = new ImageList { ImageSize = new Size(12, 12), ColorDepth = ColorDepth.Depth32Bit };
        _ = icons.Handle;
        AddIcon("グループ", Color.Transparent);
        AddIcon("接続中", Color.LightGreen);
        AddIcon("到達不可", Color.LightCoral);
        AddIcon("未接続", Color.LightGray);
        return icons;

        void AddIcon(string name, Color color)
        {
            using var image = new Bitmap(12, 12);
            using var graphics = Graphics.FromImage(image);
            using var pen = new Pen(color, 1.6f);
            graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            graphics.DrawEllipse(pen, 2.5f, 2.5f, 7, 7);
            icons.Images.Add(name, image);
        }
    }

    private static Label SidebarHeading(string text, int top = 9)
    {
        var label = Ui.Label(text);
        label.ForeColor = Ui.SidebarInk;
        label.Font = Ui.Bold;
        label.Margin = new Padding(1, top, 0, 5);
        return label;
    }

    private void WireEvents()
    {
        _catalog.CellValueNeeded += (_, e) =>
        {
            if (e.RowIndex < 0 || e.RowIndex >= _entries.Count)
                return;
            ConnectionEntry entry = _entries[e.RowIndex];
            Profile? target = entry.Target;
            e.Value = e.ColumnIndex switch
            {
                0 => entry.Profile?.Favorite == true ? $"★  {entry.Name}" : entry.Name,
                1 => target is { Port: not 3389 } ? $"{target.Host} : {target.Port}" : entry.Host,
                2 => target?.UserName,
                3 => target?.Tags ?? "RDP取込",
                4 => entry.Session?.Managed is { HasConnection: true } managed ? $"{managed.DesktopSize.Width} × {managed.DesktopSize.Height}" :
                    target is not null ? $"{target.Options.Width} × {target.Options.Height}" : "",
                _ => entry.Status
            };
        };
        _catalog.CellDoubleClick += async (_, e) =>
        {
            if (e.RowIndex >= 0 && e.RowIndex < _entries.Count)
                await ActivateEntryAsync(_entries[e.RowIndex]);
        };
        _catalog.CurrentCellChanged += (_, _) => UpdateProfileActions();
        _catalog.CellMouseClick += (_, e) =>
        {
            if (e.Button == MouseButtons.Right && e.RowIndex >= 0 && e.RowIndex < _entries.Count)
            {
                _catalog.CurrentCell = _catalog[0, e.RowIndex];
                ShowEntryMenu(_entries[e.RowIndex], _catalog, Cursor.Position);
            }
        };
        _catalog.RowPostPaint += (_, e) =>
        {
            if (e.RowIndex >= 0 && e.RowIndex < _entries.Count)
            {
                var color = GetConnectionBorder(_entries[e.RowIndex]);
                if (!color.IsEmpty)
                {
                    using var line = new Pen(color, 2);
                    var bounds = Rectangle.Intersect(e.RowBounds, _catalog.ClientRectangle);
                    if (bounds.Width > 2 && bounds.Height > 2)
                        e.Graphics.DrawRectangle(line, bounds.X + 1, bounds.Y + 1, bounds.Width - 2, bounds.Height - 2);
                }
            }
        };
        _catalog.KeyDown += async (_, e) =>
        {
            if (e.KeyData is not (Keys.Enter or (Keys.Control | Keys.D) or Keys.Apps or (Keys.Shift | Keys.F10)))
                return;
            e.Handled = true;
            e.SuppressKeyPress = true;
            if (e.KeyData == (Keys.Control | Keys.D))
                WithProfile(DuplicateProfile);
            else if (SelectedCatalogEntry() is { } entry)
            {
                if (e.KeyData == Keys.Enter)
                    await ActivateEntryAsync(entry);
                else
                    ShowEntryMenu(entry, _catalog, _catalog.PointToScreen(_catalog.GetCellDisplayRectangle(0, _catalog.CurrentCell!.RowIndex, true).Location));
            }
        };
        _query.TextChanged += (_, _) => { _searchDelay.Stop(); _searchDelay.Start(); };
        _searchDelay.Tick += (_, _) => { _searchDelay.Stop(); RefreshCatalog(); };
        _toolbarHint.SetToolTip(_filters, _filters.Text);
        _filters.SelectedIndexChanged += (_, _) =>
        {
            _toolbarHint.SetToolTip(_filters, _filters.Text);
            RefreshCatalog();
        };
        _thumbnailSize.SelectedIndexChanged += (_, _) => _board.CardSize = (ThumbnailSize)_thumbnailSize.SelectedIndex;
        _groups.AfterSelect += (_, e) =>
        {
            if (!_updatingGroups)
                RefreshCatalog((e.Node?.Tag as Profile)?.Id);
        };
        _groups.NodeMouseDoubleClick += async (_, e) =>
        {
            if (e.Button == MouseButtons.Left && e.Node?.Tag is Profile profile)
                await ActivateEntryAsync(GetTreeEntry(profile));
        };
        _groups.NodeMouseClick += (_, e) =>
        {
            if (e.Button == MouseButtons.Right && e.Node?.Tag is Profile profile)
            {
                _groups.SelectedNode = e.Node;
                ShowEntryMenu(GetTreeEntry(profile), _groups, _groups.PointToScreen(e.Location));
            }
        };
        _groups.KeyDown += async (_, e) =>
        {
            if (e.KeyData is not (Keys.Enter or Keys.Apps or (Keys.Shift | Keys.F10)) ||
                _groups.SelectedNode is not { Tag: Profile profile } node)
                return;
            e.Handled = true;
            e.SuppressKeyPress = true;
            if (e.KeyData == Keys.Enter)
                await ActivateEntryAsync(GetTreeEntry(profile));
            else
                ShowEntryMenu(GetTreeEntry(profile), _groups, _groups.PointToScreen(new Point(node.Bounds.Left, node.Bounds.Bottom)));
        };
        _board.SelectionChanged += UpdateProfileActions;
        _board.Activated += async entry => await ActivateEntryAsync(entry);
        _board.DragRequested += tile => _tabDrag.Start(_board, (object?)tile.Managed ?? tile);
        _board.MenuRequested += (entry, point) => ShowEntryMenu(entry, _board, point);
        WatchSessionTabs(_sessionTabs);
        WatchSessionTabs(_mainPanes.RightTabs);
        _rdpPortTimer.Tick += async (_, _) => await RefreshReachabilityAsync();
        _refresh.Tick += (_, _) =>
        {
            CollectOfficialWindows();
            foreach (ExternalRdpPage page in _externalPages.Values.Where(page => !page.Tile.IsAlive).ToArray())
                RemoveSessionTab(page);
            if (_tiles.RemoveAll(tile => !tile.IsAlive) > 0)
                RefreshTiles();
            if (_checkingReachability)
                UpdateConnectionBorders();
            _board.RefreshPreviews();
        };
        _trayMenu.Items.Add("接続管理を開く", null, (_, _) => ShowManager());
        _trayMenu.Items.Add("管理接続を切断して終了", null, (_, _) => { _quitRequested = true; Close(); });
        _tray.ContextMenuStrip = _trayMenu;
        _tray.DoubleClick += (_, _) => ShowManager();
        Shown += async (_, _) =>
        {
            Application.AddMessageFilter(this);
            _hotkey = GlobalHotKey.TryRegister(Handle, HotkeyId, Keys.F10);
            _refresh.Start();
            _rdpPortTimer.Start();
            await RefreshReachabilityAsync();
        };
    }

    private void LoadProfiles()
    {
        try
        {
            _profiles.AddRange(_store.Load());
            if (File.Exists(_store.FilePath))
                SetStorageStatus($"保存済み　{File.GetLastWriteTime(_store.FilePath):yyyy/MM/dd HH:mm:ss}", "保存済み");
            else
                SetStorageStatus("接続先の保存ファイルはまだありません。", "未保存");
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            _loadError = $"接続先を読み込めません。{ex.Message}";
            SetStorageStatus(_loadError, "読み込み失敗", failed: true);
        }
        RefreshGroups();
        RefreshCatalog();
    }

    private void ShowStorageInfo()
    {
        using var dialog = new StorageInfoDialog(_isTest, _store.FilePath, _profiles.Count, _storageStatus, () =>
        {
            using var editor = new GlobalSettingsEditor(_globalStore, _global);
            if (editor.ShowDialog(ActiveForm ?? this) == DialogResult.OK)
                _global = editor.Settings;
        });
        if (dialog.ShowDialog(this) == DialogResult.Retry)
            RestoreCatalog();
    }

    private void SetStorageStatus(string detail, string caption, bool failed = false)
    {
        _storageStatus = detail;
        _saveNotice.Text = caption;
        _saveNotice.ForeColor = failed ? Color.MistyRose : Ui.SidebarInk;
    }

    private void ReportCatalogSaved()
    {
        _catalogSaveError = null;
        DateTime now = DateTime.Now;
        SetStorageStatus($"保存しました　{now:yyyy/MM/dd HH:mm:ss}", $"保存しました　{now:HH:mm:ss}");
    }

    private void RefreshGroups()
    {
        string? selected = SelectedGroup;
        Guid? selectedProfile = (_groups.SelectedNode?.Tag as Profile)?.Id;
        var groups = _profiles.Select(profile => profile.Group).Where(group => group.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.CurrentCultureIgnoreCase);
        _updatingGroups = true;
        _groups.BeginUpdate();
        try
        {
            var expanded = _groupNodes.Where(node => node.Value.IsExpanded).Select(node => node.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
            _groupNodes.Clear();
            _profileNodes.Clear();
            _groups.Nodes.Clear();
            var all = _groups.Nodes.Add("すべて");
            _groupNodes.Add("", _groups.Nodes.Add("グループ未設定"));
            _groupNodes[""].Tag = "";
            foreach (string group in groups)
            {
                TreeNodeCollection siblings = _groups.Nodes;
                int offset = 0;
                foreach (string segment in group.Split('/'))
                {
                    offset += segment.Length;
                    if (offset > 0)
                    {
                        string path = group[..offset];
                        if (!_groupNodes.TryGetValue(path, out TreeNode? node))
                        {
                            node = siblings.Add(segment.Length == 0 ? "/" : segment);
                            node.Tag = path;
                            _groupNodes.Add(path, node);
                        }
                        siblings = node.Nodes;
                    }
                    offset++;
                }
            }
            foreach (Profile profile in _profiles.OrderBy(profile => profile.Name, StringComparer.CurrentCultureIgnoreCase))
            {
                TreeNode node = _groupNodes.GetValueOrDefault(profile.Group, _groupNodes[""]).Nodes.Add(profile.Name);
                node.Tag = profile;
                _profileNodes.Add(profile.Id, node);
            }
            UpdateGroupIndicators();
            foreach (string path in expanded)
                _groupNodes.GetValueOrDefault(path)?.Expand();
            TreeNode selectedGroup = selected is null ? all : _groupNodes.GetValueOrDefault(selected, all);
            _groups.SelectedNode = selectedProfile is Guid id ? _profileNodes.GetValueOrDefault(id, selectedGroup) : selectedGroup;
        }
        finally
        {
            _groups.EndUpdate();
            _updatingGroups = false;
        }
    }

    private string? SelectedGroup => _groups.SelectedNode is { Tag: Profile } node
        ? node.Parent?.Tag as string : _groups.SelectedNode?.Tag as string;

    private ConnectionEntry GetTreeEntry(Profile profile) =>
        new(profile, _tiles.FirstOrDefault(tile => tile.ProfileId == profile.Id && tile.IsAlive));

    private void RefreshCatalog(Guid? select = null)
    {
        ConnectionEntry? previous = SelectedCatalogEntry();
        _entries = BuildEntries();
        _catalog.RowCount = _entries.Count;
        if (select is Guid id)
            SelectCatalogEntry(entry => entry.Profile?.Id == id);
        else if (previous is not null)
            SelectCatalogEntry(previous.SameTarget);
        _catalog.Invalidate();
        _board.SetCards(_entries);
        if (select is Guid cardSelection && !_showingTabs && _browseView == WorkspaceView.Board)
            _board.SelectProfile(cardSelection);
        UpdateProfileActions();
        RefreshStatus();
    }

    private IReadOnlyList<ConnectionEntry> BuildEntries()
    {
        string? group = SelectedGroup;
        bool connectedOnly = _filters.SelectedIndex == 3;
        var sessions = _tiles.Where(tile => tile.IsAlive && (!connectedOnly || tile.IsConnected)).ToLookup(tile => tile.ProfileId);
        var connected = connectedOnly ? sessions.Where(matches => matches.Key.HasValue).Select(matches => matches.Key!.Value).ToHashSet() : null;
        var profiles = ProfileSearch.Filter(_profiles, _query.Text, group, _filters.SelectedIndex == 1,
            _filters.SelectedIndex == 2, connected);
        var entries = profiles.SelectMany(profile => sessions[profile.Id].DefaultIfEmpty(),
            (profile, session) => new ConnectionEntry(profile, session)).ToList();
        bool allowUnregistered = ProfileSearch.InGroup("", group) && _filters.SelectedIndex is 0 or 3;
        if (allowUnregistered && _tiles.Count != 0)
        {
            var registered = _profiles.Select(profile => profile.Id).ToHashSet();
            var terms = _query.Text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            entries.AddRange(sessions.SelectMany(matches => matches)
                .Where(tile => (tile.ProfileId is not Guid id || !registered.Contains(id)) &&
                    terms.All(term => tile.Caption.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                        tile.Managed?.Target.Host.Contains(term, StringComparison.OrdinalIgnoreCase) == true ||
                        tile.Managed?.Target.UserName.Contains(term, StringComparison.OrdinalIgnoreCase) == true))
                .Select(tile => new ConnectionEntry(null, tile)));
        }
        return entries;
    }

    private enum WorkspaceView { Catalog, Board, Tabs }

    private void ShowBoard(bool show) => SetView(show ? WorkspaceView.Board : WorkspaceView.Catalog);

    private void ShowTabs() => SetView(WorkspaceView.Tabs, focusTab: true);

    private void SetView(WorkspaceView view, bool focusTab = false)
    {
        bool tabView = view == WorkspaceView.Tabs;
        bool boardView = view == WorkspaceView.Board;
        bool catalogView = view == WorkspaceView.Catalog;
        ConnectionEntry? previousSelection = !_showingTabs && !tabView && _browseView != view ? SelectedEntry() : null;
        if (_showingTabs && !tabView)
            _mainPanes.CachePreviews();
        _showingTabs = tabView;
        if (!tabView)
            _browseView = view;
        _listView.SetToggle(catalogView);
        _thumbnailView.SetToggle(boardView);

        _actionRow.Visible = !tabView;
        _status.Parent!.Visible = !tabView;
        _content.Padding = tabView ? Padding.Empty : new Padding(10, 4, 10, 4);
        _board.Visible = boardView;
        _catalog.Visible = catalogView;
        _thumbnailTools.Visible = boardView;
        _mainPanes.Visible = tabView;
        if (boardView)
        {
            _board.BringToFront();
            if (previousSelection is not null)
                _board.SelectEntry(previousSelection);
            _board.RefreshPreviews();
        }
        else if (catalogView)
        {
            _catalog.BringToFront();
            if (previousSelection is not null)
                SelectCatalogEntry(previousSelection.SameTarget);
        }
        else
        {
            _mainPanes.BringToFront();
            if (focusTab)
                FocusSelectedTab(_mainPanes.ActiveTabs);
        }
        UpdateProfileActions();
        RefreshStatus();
    }

    private static void FocusSelectedTab(TabControl tabs)
    {
        if (tabs.SelectedTab is ExternalRdpPage external)
            external.FocusLocally();
        else
            (tabs.SelectedTab?.Tag as SessionWindow)?.FocusLocally();
    }

    private void WatchSessionTabs(TabControl tabs)
    {
        tabs.Deselecting += (_, e) => (e.TabPage?.Tag as SessionWindow)?.CachePreview();
        tabs.SelectedIndexChanged += (_, _) =>
        {
            FocusSelectedTab(tabs);
            UpdateProfileActions();
        };
        _tabDrag.WatchSource(tabs, point => TabAt(tabs, point)?.Tag, TearOffSessionTab);
        tabs.MouseUp += (_, e) =>
        {
            if (e.Button == MouseButtons.Right && TabAt(tabs, e.Location) is TabPage page)
                ShowSessionPageMenu(tabs, page, e.Location);
        };
        tabs.KeyDown += (_, e) =>
        {
            if (e.KeyData is not (Keys.Apps or (Keys.Shift | Keys.F10)) || tabs.SelectedTab is not { } page)
                return;
            Point point = tabs.GetTabRect(tabs.SelectedIndex).Location;
            ShowSessionPageMenu(tabs, page, point);
            e.Handled = true;
            e.SuppressKeyPress = true;
        };
    }

    private void ShowSessionPageMenu(TabControl tabs, TabPage page, Point point)
    {
        var menu = NewMenu();
        if (page.Tag is SessionWindow window)
            AddManagedCommands(menu, window);
        else if (page is ExternalRdpPage external)
            AddExternalPageCommands(menu, external.Tile);
        if (menu.Items.Count > 0)
            menu.Show(tabs, point);
    }

    private void WatchConnectionMenu(Button button, object session, Action<ContextMenuStrip> configure)
    {
        _tabDrag.WatchSource(button, _ => session, TearOffSessionTab);
        button.Click += (_, _) => Open(new Point(0, button.Height));
        button.MouseUp += (_, e) =>
        {
            if (e.Button == MouseButtons.Right)
                Open(e.Location);
        };

        void Open(Point point)
        {
            var menu = NewMenu();
            configure(menu);
            menu.Show(button, point);
        }
    }

    private async Task RefreshReachabilityAsync()
    {
        if (_checkingReachability || _closing)
            return;
        _checkingReachability = true;
        try
        {
            await _reachability.RefreshAsync(_profiles.Select(profile => profile.ProbeEndpoint).ToArray());
            if (!_closing && !IsDisposed)
                UpdateConnectionBorders();
        }
        finally
        {
            _checkingReachability = false;
        }
    }

    private void UpdateConnectionBorders()
    {
        _catalog.Invalidate();
        _board.Invalidate();
        UpdateGroupIndicators();
    }

    private void UpdateGroupIndicators()
    {
        var connected = _tiles.Where(tile => tile.IsAlive && tile.IsConnected).Select(tile => tile.ProfileId).ToHashSet();
        foreach (var (id, node) in _profileNodes)
        {
            string status = connected.Contains(id) ? "接続中"
                : GetConnectionBorder(false, (Profile)node.Tag!) == Color.Firebrick ? "到達不可" : "未接続";
            if (node.ImageKey == status)
                continue;
            node.ImageKey = node.SelectedImageKey = status;
            node.ToolTipText = $"{node.Text} · {status}";
        }
    }

    private Color GetConnectionBorder(ConnectionEntry entry) => GetConnectionBorder(entry.IsConnected, entry.Target);

    private Color GetConnectionBorder(bool connected, Profile? target)
    {
        Reachability reachability = !connected && target is not null
            ? _reachability.Get(target.ProbeEndpoint.Host, target.ProbeEndpoint.Port)
            : Reachability.Unknown;
        return ConnectionBorder.Get(connected, reachability);
    }

    private void RefreshStatus()
    {
        _status.Text = _loadError ?? $"{_entries.Count:N0} 件 / 登録 {_profiles.Count:N0} 件";
    }

    private ConnectionEntry? SelectedCatalogEntry() => _catalog.CurrentCell is { RowIndex: >= 0 } cell &&
        cell.RowIndex < _entries.Count ? _entries[cell.RowIndex] : null;

    private void SelectCatalogEntry(Predicate<ConnectionEntry> match)
    {
        for (int index = 0; index < _entries.Count; index++)
        {
            if (match(_entries[index]))
            {
                _catalog.CurrentCell = _catalog[0, index];
                break;
            }
        }
    }

    private ConnectionEntry? SelectedEntry()
    {
        if (_showingTabs)
        {
            object? item = _mainPanes.ActiveTabs.SelectedTab?.Tag;
            if (item is SessionWindow window)
                return new ConnectionEntry(_profiles.Find(p => p.Id == window.ProfileId) ?? window.Target,
                    _tiles.Find(tile => tile.Managed == window));
            if (item is SessionTile tile)
                return new ConnectionEntry(_profiles.Find(p => p.Id == tile.ProfileId), tile);
            return null;
        }
        return _browseView == WorkspaceView.Board ? _board.Selection : SelectedCatalogEntry();
    }

    private Profile? SelectedProfile() => SelectedEntry()?.Profile;

    private void UpdateProfileActions()
    {
        Profile? profile = SelectedProfile();
        _editButton.Enabled = profile is not null;
        _connectButton.Visible = profile is not null &&
            FindManaged(profile)?.HasConnection != true && FindExternal(profile) is null && !_launchingOfficial.ContainsKey(Endpoint(profile));
    }

    private void WithProfile(Action<Profile> action)
    {
        if (SelectedProfile() is Profile profile)
            action(profile);
    }

    private void EditProfile(Profile profile)
    {
        if (_loadError is not null)
            return;
        using var editor = new ProfileEditor(profile, IsProfileInUse(profile.Id), value =>
            SaveProfile(value) ? null : _catalogSaveError ?? "接続先を保存できませんでした。",
            isNew: !_profiles.Any(item => item.Id == profile.Id));
        editor.ShowDialog(this);
    }

    private void DuplicateProfile(Profile profile)
    {
        var names = _profiles.Select(item => item.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        string stem = $"{profile.Name}（コピー）";
        string name = stem;
        for (int ordinal = 2; names.Contains(name); ordinal++)
            name = $"{stem} {ordinal}";
        EditProfile(profile with { Id = Guid.NewGuid(), Name = name, LastConnectedAt = null });
    }

    private bool SaveProfile(Profile profile, bool reportSuccess = true)
    {
        var updated = _profiles.ToList();
        int index = updated.FindIndex(item => item.Id == profile.Id);
        if (index >= 0)
            updated[index] = profile;
        else
            updated.Add(profile);
        return SaveCatalog(updated, profile.Id, reportSuccess);
    }

    private async Task DeleteProfileAsync(Profile profile)
    {
        var endpoint = Endpoint(profile);
        if (_launchingOfficial.ContainsKey(endpoint) || !_opening.Add(endpoint))
        {
            _status.Text = "接続処理が終わってから削除してください。";
            return;
        }
        try
        {
            bool inUse = IsProfileInUse(profile.Id);
            string message = inUse ? "この登録に関連する接続を閉じ、登録を削除しますか？" : "この登録を削除しますか？";
            using var dialog = new NoticeDialog($"{profile.Name}\n{profile.Address}\n\n{message}", true,
                inUse ? "切断して削除" : "削除");
            dialog.AcceptButton = dialog.CancelButton;
            dialog.ActiveControl = (Control?)dialog.CancelButton;
            if (dialog.ShowDialog(this) != DialogResult.OK) return;
            foreach (var tile in _tiles.Where(t => t.ProfileId == profile.Id && t.Managed is null).ToArray())
                if (!await CloseExternalAsync(tile)) return;
            if (_active.TryGetValue(profile.Id, out var managed))
            {
                managed.DisconnectAndClose();
                if (!managed.IsDisposed) return;
            }
            if (!_closing && SaveCatalog(_profiles.Where(item => item.Id != profile.Id).ToList()))
                _status.Text = $"「{profile.Name}」を削除しました。";
        }
        finally { _opening.Remove(endpoint); }
    }

    private bool IsProfileInUse(Guid id) => _active.ContainsKey(id) || _tiles.Any(tile => tile.ProfileId == id);

    private bool SaveCatalog(List<Profile> profiles, Guid? selected = null, bool reportSuccess = true)
    {
        if (_loadError is not null)
            return false;
        try
        {
            _store.Save(profiles);
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            _catalogSaveError = $"接続先を保存できませんでした。{ex.Message}";
            SetStorageStatus(_catalogSaveError, "保存に失敗しました", failed: true);
            return false;
        }
        _profiles.Clear();
        _profiles.AddRange(profiles);
        RefreshGroups();
        RefreshCatalog(selected);
        if (reportSuccess)
            ReportCatalogSaved();
        return true;
    }

    private void Import()
    {
        if (_loadError is not null)
            return;
        using var picker = new RdpFilePicker();
        if (picker.ShowDialog(this) != DialogResult.OK)
            return;
        var added = new List<Profile>();
        var failed = new List<string>();
        foreach (string path in picker.Paths)
        {
            try
            {
                added.Add(RdpImport.Read(path));
            }
            catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException or ArgumentException)
            {
                failed.Add($"{Path.GetFileName(path)}（{ex.Message}）");
            }
        }
        if (added.Count > 0 && !SaveCatalog(_profiles.Concat(added).ToList(), added[0].Id))
            return;
        _status.Text = failed.Count == 0 ? $"{added.Count:N0} 件を登録しました。" :
            $"{added.Count:N0} 件を登録しました。{failed.Count:N0} 件の読み込みに失敗しました。";
        if (failed.Count > 0)
        {
            using var notice = new NoticeDialog($"{_status.Text}\n\n{string.Join(Environment.NewLine, failed.Take(2))}");
            notice.ShowDialog(this);
        }
    }

    private void ShowAddCommands(Control anchor)
    {
        var menu = NewMenu();
        menu.ShowItemToolTips = true;
        menu.Items.Add("新規", null, (_, _) => EditProfile(new Profile
        {
            Group = SelectedGroup ?? "",
            Options = _global.NewConnectionOptions ?? SessionOptions.Default
        })).Enabled = _loadError is null;
        menu.Items.Add("複製", null, (_, _) => WithProfile(DuplicateProfile)).Enabled = SelectedProfile() is not null;
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(new ToolStripMenuItem("RDP取込", null, async (_, _) => await AttachExternalAsync())
        {
            ToolTipText = "標準RDPから接続設定を読み取って登録する", Enabled = _loadError is null
        });
        menu.Items.Add("RDPファイル登録", null, (_, _) => Import()).Enabled = _loadError is null;
        menu.Items.Add("CSV一括取込", null, (_, _) => ImportCsv()).Enabled = _loadError is null;
        menu.Show(anchor, new Point(0, anchor.Height));
    }

    private void ImportCsv()
    {
        using var editor = new DataPathEditor("CSV一括取込", "読み込む", "", "host（必須）、name、port、username、group、tags");
        if (editor.ShowDialog(this) != DialogResult.OK)
            return;
        try
        {
            var pending = CsvProfileImport.Read(editor.SelectedPath);
            var existing = _profiles.Select(ImportKey).ToHashSet();
            var additions = pending.Profiles.Where(profile => existing.Add(ImportKey(profile))).ToArray();
            int duplicates = pending.Profiles.Count - additions.Length;
            string report = $"登録対象 {additions.Length:N0} 件　既存・重複 {duplicates:N0} 件　無効 {pending.Problems.Count:N0} 件";
            string details = pending.Problems.Count == 0 ? report : $"{report}\n{string.Join('\n', pending.Problems.Take(2))}";
            if (additions.Length == 0)
            {
                using var notice = new NoticeDialog(details);
                notice.ShowDialog(this);
                return;
            }
            if (NoticeDialog.Confirm(this, $"{details}\n\n接続先一覧へ追加しますか？") &&
                SaveCatalog(_profiles.Concat(additions).ToList(), additions[0].Id))
                _status.Text = $"{additions.Length:N0} 件の接続先を追加しました。";
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException or ArgumentException)
        {
            _status.Text = $"CSVを読み込めません。{ex.Message}";
        }
    }

    private static ((string, int) Endpoint, string User) ImportKey(Profile profile) =>
        (Endpoint(profile), profile.UserName.ToUpperInvariant());

    private void BackupCatalog()
    {
        string documents = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        string defaultPath = Path.Combine(documents, $"RdpManager-接続先-{DateTime.Today:yyyyMMdd}.json");
        using var editor = new DataPathEditor("接続先をバックアップ", "保存", defaultPath);
        if (editor.ShowDialog(this) != DialogResult.OK)
            return;
        try
        {
            ProfileStore.SaveBackup(editor.SelectedPath, _profiles);
            _status.Text = $"バックアップを保存しました。{Path.GetFileName(editor.SelectedPath)}";
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException or ArgumentException)
        {
            _status.Text = $"バックアップを保存できません。{ex.Message}";
        }
    }

    private bool CanRestoreCatalog() => _opening.Count == 0 && _active.Count == 0 &&
        !_tiles.Any(tile => tile.Managed is null && tile.ProfileId.HasValue && tile.IsAlive);

    private void RestoreCatalog()
    {
        if (!CanRestoreCatalog())
        {
            _status.Text = "接続を切断し、関連付けた公式RDPを分離してから復元してください。";
            return;
        }
        using var editor = new DataPathEditor("バックアップから復元", "読み込む", "");
        if (editor.ShowDialog(this) != DialogResult.OK)
            return;
        try
        {
            var profiles = ProfileStore.ReadBackup(editor.SelectedPath);
            if (!NoticeDialog.Confirm(this, $"登録一覧を {profiles.Count:N0} 件のバックアップに置き換えますか？\n現在の一覧は自動で退避します。") ||
                !CanRestoreCatalog())
                return;
            string? preserved = _store.Restore(profiles);
            _loadError = null;
            _profiles.Clear();
            _profiles.AddRange(profiles);
            RefreshGroups();
            RefreshCatalog();
            ReportCatalogSaved();
            _status.Text = preserved is null ? $"{profiles.Count:N0} 件を復元しました。" :
                $"{profiles.Count:N0} 件を復元しました。退避ファイル　{Path.GetFileName(preserved)}";
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException or ArgumentException)
        {
            _status.Text = $"復元できません。{ex.Message}";
        }
    }

    private void Diagnose(Profile profile)
    {
        using var dialog = new ConnectionDiagnosticsDialog(profile, owner => ShowHistory(profile, owner),
            detail => RecordHistory(profile.Id, "接続診断", detail));
        dialog.ShowDialog(this);
    }

    private void RecordHistory(Guid id, string action, string detail)
    {
        try
        {
            _history.Add(new(id, DateTimeOffset.UtcNow, action, detail[..Math.Min(640, detail.Length)]));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            _status.Text = "接続履歴を保存できません。";
        }
    }

    private void ShowHistory(Profile profile, Form? owner = null)
    {
        try
        {
            using var dialog = new ConnectionHistoryDialog(profile, _history.ForProfile(profile.Id));
            dialog.ShowDialog(owner ?? ActiveForm ?? this);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            using var notice = new NoticeDialog("接続履歴を読み込めません。");
            notice.ShowDialog(owner ?? ActiveForm ?? this);
        }
    }

    private async Task WakeAndConnectAsync(Profile profile)
    {
        if (FindManaged(profile) is { } active)
        {
            ActivateSession(active);
            return;
        }
        using var dialog = new WakeConnectionDialog(profile, (action, detail) => RecordHistory(profile.Id, action, detail));
        if (dialog.ShowDialog(this) == DialogResult.OK && !_closing)
            await OpenManagedAsync(profile);
    }

    private Task ActivateEntryAsync(ConnectionEntry entry)
    {
        if (entry.Session is { IsAlive: true } session)
        {
            ActivateTile(session);
            return Task.CompletedTask;
        }
        return entry.Profile is { } profile ? OpenManagedAsync(profile) : Task.CompletedTask;
    }

    private void ShowTemplateCommands(Control anchor)
    {
        var menu = NewMenu();
        var selected = SelectedProfile();
        menu.Items.Add("選択先の設定をテンプレートに保存", null, (_, _) => SaveTemplate(selected!)).Enabled = selected is not null;
        menu.Items.Add("テンプレートを選択先の次回接続に適用", null, (_, _) => ApplyTemplate(selected!)).Enabled = selected is not null;
        menu.Items.Add("保存済みテンプレートを削除", null, (_, _) => DeleteTemplate());
        menu.Show(anchor, new Point(0, anchor.Height));
    }

    private void SaveTemplate(Profile profile)
    {
        using var editor = new NameEditor("選択先の接続設定をテンプレートに保存", "テンプレート名", profile.Name);
        if (editor.ShowDialog(this) != DialogResult.OK)
            return;
        var options = profile.Options with
        {
            Microphone = profile.Options.Microphone.Id == "none" ? AudioChoice.Disabled : AudioChoice.Default,
            Speaker = profile.Options.Speaker.Id switch { "none" => AudioChoice.Disabled, "remote" => AudioChoice.RemotePlayback, _ => AudioChoice.Default },
            RemoteSpeaker = null
        };
        try
        {
            _templates.Save(_templates.Load().Append(new SettingsTemplate(editor.Value, options)));
            _status.Text = $"テンプレート「{editor.Value}」を保存しました。";
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            _status.Text = ex.Message;
        }
    }

    private SettingsTemplate? ChooseTemplate(string title)
    {
        try
        {
            var items = _templates.Load();
            if (items.Count == 0)
            {
                _status.Text = "設定テンプレートがありません。";
                return null;
            }
            using var picker = new ListPicker<SettingsTemplate>(title, items.OrderBy(item => item.Name),
                item => $"{item.Name}　{TemplateSummary(item.Options)}");
            return picker.ShowDialog(this) == DialogResult.OK ? picker.Selected : null;
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            _status.Text = ex.Message;
            return null;
        }
    }

    private static string TemplateSummary(SessionOptions options)
    {
        string mic = options.Microphone.Id switch { "none" => "録音なし", "default" => "既定マイク", _ => options.Microphone.Name };
        string speaker = options.Speaker.Id switch
        {
            "none" => "再生なし",
            "remote" => options.RemoteSpeaker?.Name ?? "接続先で再生",
            "default" => "既定スピーカー",
            _ => options.Speaker.Name
        };
        return $"{options.Width} × {options.Height}　{mic}・{speaker}";
    }

    private static string TemplateDetails(SessionOptions options) =>
        $"{TemplateSummary(options)}\n縮小 {SettingState(options.ShrinkToFit)}　拡大 {SettingState(options.EnlargeToFit)}　キーを接続先へ {SettingState(options.ShortcutsToRemote)}";

    private static string SettingState(bool enabled) => enabled ? "オン" : "オフ";

    private void ApplyTemplate(Profile profile)
    {
        if (ChooseTemplate("適用する設定テンプレート") is not { } template ||
            !NoticeDialog.Confirm(this, $"接続先「{profile.Name}」の次回接続設定に「{template.Name}」を適用しますか？\n{TemplateDetails(template.Options)}"))
            return;
        if (SaveProfile(profile with { Options = template.Options }))
            _status.Text = $"「{profile.Name}」の次回接続設定を更新しました。";
    }

    private void DeleteTemplate()
    {
        if (ChooseTemplate("削除する設定テンプレート") is not { } template ||
            !NoticeDialog.Confirm(this, $"保存済みの接続設定テンプレート「{template.Name}」を削除しますか？\n{TemplateDetails(template.Options)}"))
            return;
        try
        {
            _templates.Save(_templates.Load().Where(item => !item.Name.Equals(template.Name, StringComparison.OrdinalIgnoreCase)));
            _status.Text = $"テンプレート「{template.Name}」を削除しました。";
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            _status.Text = ex.Message;
        }
    }

    private async Task OpenManagedAsync(Profile profile, SessionOptions? initialOptions = null, bool saveDefault = false,
        SessionTile? external = null, bool reconnect = false, bool confirmExternal = false)
    {
        var endpoint = Endpoint(profile);
        if (_launchingOfficial.ContainsKey(endpoint))
        {
            _status.Text = "公式RDPの起動を待っています。";
            return;
        }
        if (external is null && (reconnect ? _active.GetValueOrDefault(profile.Id) : FindManaged(profile)) is { } active)
        {
            ActivateSession(active);
            if (reconnect || active.Status is "切断済み" or "接続できません")
                active.ReconnectFromMenu();
            return;
        }
        if (external is null && !reconnect && FindExternal(profile) is { } attached)
        {
            ActivateTile(attached);
            return;
        }
        if (!_opening.Add(endpoint))
            return;
        try
        {
            if (confirmExternal && external is { IsAlive: true } && _global.ConfirmReconnect &&
                !NoticeDialog.ConfirmReconnect(ActiveForm ?? this, profile.Name))
                return;
            if (profile.UserName.Length == 0)
            {
                if (_active.TryGetValue(profile.Id, out var previous))
                {
                    profile = profile with { UserName = previous.Target.UserName };
                }
                else
                {
                    using var editor = new AccountEditor(profile);
                    if (editor.ShowDialog(this) != DialogResult.OK)
                        return;
                    profile = profile with { UserName = editor.UserName };
                    if (external is not null && _profiles.Find(p => p.Id == profile.Id) is { UserName.Length: 0 } registered &&
                        !SaveProfile(registered with { UserName = profile.UserName }))
                        return;
                }
            }
            if (external is not null && (_active.Values.Any(w => Endpoint(w.Target) == endpoint) ||
                _tiles.Any(t => t != external && t.Managed is null && t.IsAlive &&
                    _profiles.Any(p => p.Id == t.ProfileId && Endpoint(p) == endpoint))))
            {
                using var notice = new NoticeDialog("同じPCへの別の接続が開いています。再接続するには、その接続を先に閉じてください。");
                notice.ShowDialog(this);
                return;
            }
            foreach (var tile in _tiles.Where(tile => tile.Managed is null &&
                         (tile == external || _profiles.Any(item => item.Id == tile.ProfileId && Endpoint(item) == endpoint))).ToArray())
            {
                if (!await CloseExternalAsync(tile) || _closing || IsDisposed)
                    return;
            }
            if (CloseManagedAt(endpoint))
                ShowManaged(profile, initialOptions ?? profile.Options, saveDefault);
        }
        finally
        {
            _opening.Remove(endpoint);
        }
    }

    private static (string Host, int Port) Endpoint(Profile profile) =>
        (IPAddress.TryParse(profile.Host, out var address) ? address.ToString() : profile.Host.ToUpperInvariant(), profile.Port);

    private bool CloseManagedAt((string Host, int Port) endpoint)
    {
        foreach (var previous in _active.Values.Where(window => Endpoint(window.Target) == endpoint).ToArray())
        {
            previous.DisconnectAndClose();
            if (!previous.IsDisposed)
            {
                _status.Text = $"「{previous.ProfileName}」の切断を確認できません。";
                return false;
            }
        }
        return true;
    }

    private void OpenOfficial(Profile profile)
    {
        var endpoint = Endpoint(profile);
        if (_launchingOfficial.ContainsKey(endpoint) || !_opening.Add(endpoint))
            return;
        try
        {
            var candidates = _profiles.Where(item => Endpoint(item) == endpoint).Prepend(profile);
            if (candidates.Select(FindExternal).FirstOrDefault(tile => tile is not null) is { } external)
            {
                OpenOriginal(external);
                return;
            }
            if (FindManaged(profile) is not null &&
                !NoticeDialog.Confirm(this, $"「{profile.Name}」の現在の接続を切断し、公式RDPで開きますか？"))
                return;

            using var launch = new OfficialRdpLaunch(_store.DataDirectory, profile);
            if (!CloseManagedAt(endpoint))
                return;
            _launchingOfficial.Add(endpoint, (profile, launch.Start()));
            RecordHistory(profile.Id, "公式RDPを起動", profile.GatewayHost.Length > 0 ? $"RD Gateway　{profile.GatewayHost}" : "");
            UpdateProfileActions();
            _status.Text = "公式RDPを起動しました。";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or Win32Exception or InvalidOperationException)
        {
            using var notice = new NoticeDialog($"公式RDPを開けません。{ex.Message}");
            notice.ShowDialog(this);
        }
        finally
        {
            _opening.Remove(endpoint);
        }
    }

    private void CollectOfficialWindows()
    {
        if (_launchingOfficial.Count == 0)
            return;
        var windows = DesktopWindows.FindRdpWindows().ToLookup(window => window.ProcessId);
        bool changed = false;
        foreach (var (endpoint, launch) in _launchingOfficial.ToArray())
        {
            if (windows[launch.ProcessId].FirstOrDefault() is ExternalWindow window)
            {
                var tile = _tiles.FirstOrDefault(item => item.Handle == window.Handle && item.ProcessId == window.ProcessId);
                if (tile is null)
                {
                    tile = new SessionTile { Handle = window.Handle, ProcessId = window.ProcessId, Caption = launch.Profile.Name };
                    _tiles.Add(tile);
                }
                tile.ProfileId ??= launch.Profile.Id;
            }
            else if (DesktopWindows.IsRemoteDesktopProcess(launch.ProcessId))
            {
                continue;
            }
            changed |= _launchingOfficial.Remove(endpoint);
        }
        if (changed)
            RefreshTiles();
    }

    private SessionWindow? FindManaged(Profile profile) => _active.GetValueOrDefault(profile.Id) ??
        _active.Values.FirstOrDefault(window => Endpoint(window.Target) == Endpoint(profile));

    private SessionTile? FindExternal(Profile profile) =>
        _tiles.FirstOrDefault(tile => tile.Managed is null && tile.ProfileId == profile.Id && tile.IsAlive);

    private void ShowManaged(Profile profile, SessionOptions options, bool saveDefault)
    {
        var window = new SessionWindow(profile, options, saveDefault, MarkConnected, SaveDefaults,
            WindowUpdated, _resolutions, HideSession, _isTest, _screenshots, () => _tileMenu?.Visible == true,
            () => _global, SetClipboardTarget, current => _clipboardTarget == current,
            (action, detail) => RecordHistory(profile.Id, action, detail), ChooseDetachedClose,
            (session, point) => SeparateSession(session, point), SaveClipboardOverride) { PrefersTab = true };
        WatchConnectionMenu(window.DockGrip, window, menu => AddManagedCommands(menu, window));
        foreach (Control target in new[] { window, window.DockArea, window.DockGrip, window.DesktopDropArea })
            _tabDrag.WatchTarget(target, (item, _) => MergeWithSession(item, window));
        _active.Add(profile.Id, window);
        window.FormClosed += (_, _) =>
        {
            _active.Remove(profile.Id);
            if (_clipboardTarget == window)
                _clipboardTarget = null;
            if (_active.Count == 0)
                _focusRelease.Dispose();
            RemoveTab(window);
            _tiles.RemoveAll(tile => tile.Managed == window);
            if (!_closing)
            {
                RefreshTiles();
                if (window.DisconnectDetail is string detail)
                    _status.Text = $"「{window.ProfileName}」が切断されました。{detail}";
            }
        };
        _tiles.Add(new SessionTile
        {
            Caption = profile.Name, ProfileId = profile.Id, Handle = window.Handle,
            ProcessId = DesktopWindows.GetProcessId(window.Handle), Managed = window
        });
        ActivateSession(window);
        BeginInvoke(window.StartInitialConnection);
    }

    private void ActivateSession(SessionWindow window)
    {
        if (window.IsDisposed)
            return;
        if (!window.PrefersTab || window.IsFullScreen)
        {
            window.ShowDetached();
            return;
        }
        MoveSessionToHost(window, _pages.GetValueOrDefault(window)?.Parent as TabControl ?? _sessionTabs);
    }

    private void SetClipboardTarget(SessionWindow current)
    {
        if (_clipboardTarget == current)
            return;
        _clipboardTarget?.ResetClipboardSync();
        _clipboardTarget = current;
        current.ResetClipboardSync();
    }

    private void SeparateSession(object item, Point? position = null)
    {
        if (item is SessionWindow { IsDisposed: false } window)
        {
            window.PrefersTab = false;
            window.MoveToTab(null);
            RemoveTab(window);
            window.ShowDetached();
            if (position is Point point)
                window.PlaceAt(point);
            RefreshTiles();
        }
        else if (item is SessionTile external)
        {
            RestoreExternalTab(external, activate: true);
        }
    }

    private void HideSession(SessionWindow window)
    {
        if (_pages.ContainsKey(window))
        {
            window.MoveToTab(null);
            RemoveTab(window);
        }
        window.Hide();
        RefreshTiles();
    }

    private void ChooseDetachedClose(SessionWindow window)
    {
        using var dialog = new SessionCloseDialog(window.ProfileName);
        var choice = dialog.ShowDialog(window);
        if (choice is not (DialogResult.Yes or DialogResult.No))
            return;
        BeginInvoke(() =>
        {
            if (_closing || window.IsDisposed)
                return;
            if (choice == DialogResult.Yes)
                MoveSessionToHost(window, _sessionTabs);
            else
                window.DisconnectAndClose();
        });
    }

    private void ChooseDetachedGroupClose(SessionGroupWindow group)
    {
        using var dialog = new SessionCloseDialog(group.GroupName);
        var choice = dialog.ShowDialog(group);
        if (choice is DialogResult.Yes or DialogResult.No)
            BeginInvoke(async () => await CloseDetachedGroupAsync(group, choice == DialogResult.Yes));
    }

    private async Task CloseDetachedGroupAsync(SessionGroupWindow group, bool store)
    {
        if (_closing || group.IsDisposed)
            return;
        var sessions = group.Tabs.TabPages.Cast<TabPage>().Concat(group.Panes.RightTabs.TabPages.Cast<TabPage>())
            .Select(page => page.Tag).OfType<object>().ToArray();
        foreach (object item in sessions)
        {
            if (_closing)
                return;
            if (store)
            {
                if (!MoveSessionToHost(item, _sessionTabs))
                    return;
            }
            else if (item is SessionWindow window)
                window.DisconnectAndClose();
            else if (item is SessionTile tile && !await CloseExternalAsync(tile))
            {
                if (!_closing && tile.IsAlive && FindExternalTab(tile) is null)
                    MoveExternalToHost(tile, _sessionTabs);
                return;
            }
        }
        if (!group.IsDisposed)
            CloseEmptyHost(group.Tabs);
    }

    private void RemoveTab(SessionWindow window)
    {
        if (!_pages.Remove(window, out var page))
            return;
        RemoveSessionTab(page);
    }

    private void RemoveSessionTab(TabPage page)
    {
        var host = page.Parent as TabControl;
        if (page is ExternalRdpPage external)
            _externalPages.Remove(external.Tile);
        host?.TabPages.Remove(page);
        page.Dispose();
        if (host is not null)
            CloseEmptyHost(host);
    }

    private static TabPage? TabAt(TabControl tabs, Point point)
    {
        for (int i = 0; i < tabs.TabCount; i++)
        {
            if (tabs.GetTabRect(i).Contains(point))
                return tabs.TabPages[i];
        }
        return null;
    }

    private void DropSessionTab(object item, Point position)
    {
        var right = _mainPanes.RightTabs;
        DropOnHost(right.Visible && right.RectangleToScreen(right.ClientRectangle).Contains(position) ? right : _sessionTabs,
            item, position);
    }

    private void DropOnHost(TabControl host, object item, Point position)
    {
        TabPage? placement = host.Visible ? TabAt(host, host.PointToClient(position)) : null;
        MoveSessionToHost(item, host, placement);
    }

    private TabPage? FindSessionPage(object item) => item switch
    {
        SessionWindow window => _pages.GetValueOrDefault(window),
        SessionTile tile => FindExternalTab(tile),
        _ => null
    };

    private bool MoveSessionToHost(object item, TabControl host, TabPage? placement = null)
    {
        if (host.IsDisposed)
            return false;
        if (item is SessionWindow { IsDisposed: false } managed)
        {
            managed.LeaveFullScreen();
            managed.PrefersTab = true;
            if (!_pages.TryGetValue(managed, out var page))
            {
                page = new TabPage(managed.ProfileName) { Tag = managed, Padding = Padding.Empty };
                _pages.Add(managed, page);
                WatchPageDrop(page);
                PlacePage(page, host, placement);
                managed.MoveToTab(page);
            }
            else
            {
                PlacePage(page, host, placement);
            }
            ShowHostedPage(host, page);
            RefreshTiles();
            return true;
        }
        return item is SessionTile external && MoveExternalToHost(external, host, placement);
    }

    private void WatchPageDrop(TabPage page)
    {
        _tabDrag.WatchTarget(page, (item, point) =>
        {
            if (page.Parent is TabControl host)
                DropOnHost(host, item, point);
        });
    }

    private void PlacePage(TabPage page, TabControl host, TabPage? placement)
    {
        var previous = page.Parent as TabControl;
        if (previous == host && (placement is null || placement == page))
            return;
        int index = placement is null ? host.TabCount : host.TabPages.IndexOf(placement);
        previous?.TabPages.Remove(page);
        host.TabPages.Insert(Math.Clamp(index, 0, host.TabCount), page);
        if (previous is not null && previous != host)
            CloseEmptyHost(previous);
    }

    private void ShowHostedPage(TabControl host, TabPage page)
    {
        (host.Parent?.Parent as SessionPanes)?.SelectPane(host);
        host.SelectedTab = page;
        if (_mainPanes.ContainsHost(host))
        {
            ShowManager();
            ShowTabs();
        }
        else if (host.FindForm() is SessionGroupWindow group)
        {
            if (!group.Visible)
                group.Show();
            if (group.WindowState == FormWindowState.Minimized)
                group.WindowState = FormWindowState.Normal;
            group.RefreshTitle();
            DesktopWindows.Activate(group.Handle);
            FocusSelectedTab(host);
        }
    }

    private void CloseEmptyHost(TabControl host)
    {
        if (host.Parent?.Parent is not SessionPanes panes)
            return;
        panes.RefreshPanes();
        if (panes.Count != 0)
        {
            (panes.FindForm() as SessionGroupWindow)?.RefreshTitle();
            return;
        }
        if (panes == _mainPanes)
        {
            if (_showingTabs && !_closing)
                SetView(_browseView);
        }
        else if (host.FindForm() is SessionGroupWindow group)
        {
            _floatingGroups.Remove(group);
            group.Dispose();
        }
    }

    private void TearOffSessionTab(object item, Point position)
    {
        if (FindSessionPage(item)?.FindForm() is not Form owner || owner.Bounds.Contains(position))
            return;
        SeparateSession(item, position);
    }

    private void MarkConnected(Guid id)
    {
        _focusRelease.Refresh();
        if (_profiles.Find(profile => profile.Id == id) is Profile current)
            SaveProfile(current with { LastConnectedAt = DateTimeOffset.UtcNow }, reportSuccess: false);
    }

    private bool SaveDefaults(Guid id, SessionOptions options)
    {
        return _profiles.Find(profile => profile.Id == id) is Profile current && SaveProfile(current with { Options = options });
    }

    private bool SaveClipboardOverride(Guid id, bool automatic) =>
        _profiles.Find(profile => profile.Id == id) is Profile current &&
        SaveProfile(current with { AutomaticClipboard = automatic });

    private void WindowUpdated()
    {
        if (!_closing && !IsDisposed)
            RefreshTiles();
    }

    private async Task AttachExternalAsync()
    {
        IEnumerable<ExternalWindow> Candidates() => DesktopWindows.FindRdpWindows()
            .Where(window => !_tiles.Any(tile => tile.Handle == window.Handle && tile.ProcessId == window.ProcessId))
            .OrderBy(window => window.Title, StringComparer.CurrentCultureIgnoreCase);

        using var picker = new ListPicker<ExternalWindow>("RDP取込", Candidates(), window => window.Title, Candidates);
        if (picker.ShowDialog(this) != DialogResult.OK)
            return;
        foreach (ExternalWindow selected in picker.Selection)
        {
            if (_closing || IsDisposed) return;
            if (!DesktopWindows.IsRdpWindow(selected.Handle, selected.ProcessId) ||
                _tiles.Any(tile => tile.Handle == selected.Handle && tile.ProcessId == selected.ProcessId))
                continue;
            var settings = await Task.Run(() => RunningRdpSettings.Read(selected));
            if (!_closing && !IsDisposed)
                await ImportRunningWindowAsync(selected, settings);
        }
    }

    private async Task ImportRunningWindowAsync(ExternalWindow selected, RunningRdpSettings settings)
    {
        bool Available() => DesktopWindows.IsRdpWindow(selected.Handle, selected.ProcessId) &&
            !_tiles.Any(t => t.Handle == selected.Handle && t.ProcessId == selected.ProcessId);
        if (!Available()) return;
        Profile? Match(Profile value) => _profiles.FirstOrDefault(p => Endpoint(p) == Endpoint(value) &&
            p.UserName.Equals(value.UserName, StringComparison.OrdinalIgnoreCase) &&
            p.Name.Equals(value.Name, StringComparison.OrdinalIgnoreCase));

        var seed = settings.Profile with { Group = SelectedGroup ?? "" };
        if (Match(seed) is { } previous)
            seed = seed with { Group = previous.Group, Tags = previous.Tags, Favorite = previous.Favorite,
                WakeMac = previous.WakeMac, WakeBroadcast = previous.WakeBroadcast };
        Profile? saved = null;
        string? SaveImported(Profile value)
        {
            if (!Available()) return "対象のウィンドウが終了したか、すでに取り込まれています。";
            if (Match(value) is { } existing)
            {
                if (!NoticeDialog.Confirm(ActiveForm ?? this, $"「{existing.Name}」は登録済みです。表示中の設定で登録を更新しますか？"))
                    return "既存の登録を残して追加するには、表示名を変更してください。";
                value = value with { Id = existing.Id, LastConnectedAt = existing.LastConnectedAt };
            }
            if (!SaveProfile(value)) return _catalogSaveError ?? "接続先を保存できませんでした。";
            saved = value;
            return null;
        }
        using var editor = new ProfileEditor(seed, save: SaveImported, isNew: true,
            importSource: $"{selected.Title}\n{settings.Source}\n再接続には表示した接続先と接続経路を使用します。認証は Windows が行います。");
        if (editor.ShowDialog(this) != DialogResult.OK || saved is null) return;
        if (!Available())
        {
            _status.Text = $"「{saved.Name}」を登録しました。元のウィンドウの状態が変わったため、一覧から接続してください。";
            return;
        }
        var tile = new SessionTile { Handle = selected.Handle, ProcessId = selected.ProcessId, Caption = saved.Name, ProfileId = saved.Id };
        _tiles.Add(tile);
        RefreshCatalog(saved.Id);
        _status.Text = $"「{saved.Name}」を登録しました。";
        if (editor.ReconnectAfterImport)
            await OpenManagedAsync(saved, external: tile);
    }

    private void RefreshTiles()
    {
        UpdateConnectionBorders();
        RefreshCatalog();
    }

    private void ActivateTile(SessionTile tile)
    {
        if (!tile.IsAlive)
            return;
        if (tile.Managed is { } window)
        {
            ActivateSession(window);
            return;
        }
        if (ShowExternalTab(tile))
            return;
        ShowOriginalWindow(tile);
    }

    private bool ShowExternalTab(SessionTile tile) =>
        MoveExternalToHost(tile, FindExternalTab(tile)?.Parent as TabControl ?? _sessionTabs);

    private bool MoveExternalToHost(SessionTile tile, TabControl host, TabPage? placement = null)
    {
        if (host.IsDisposed || tile.Managed is not null || !_tiles.Contains(tile) ||
            !DesktopWindows.IsRdpWindow(tile.Handle, tile.ProcessId))
            return false;
        ExternalRdpPage? page = FindExternalTab(tile);
        if (page is not null)
        {
            PlacePage(page, host, placement);
            ShowHostedPage(host, page);
            return true;
        }

        page = new ExternalRdpPage(tile);
        _externalPages.Add(tile, page);
        WatchConnectionMenu(page.DockGrip, tile, menu => AddExternalPageCommands(menu, tile));
        WatchPageDrop(page);
        PlacePage(page, host, placement);
        ShowHostedPage(host, page);
        if (!page.TryAttach())
        {
            RemoveSessionTab(page);
            _status.Text = "このRDPウィンドウを結合できません。元のウィンドウを使用します。";
            return false;
        }
        tile.IsHosted = true;
        page.FocusLocally();
        RefreshTiles();
        return true;
    }

    private ExternalRdpPage? FindExternalTab(SessionTile tile) =>
        _externalPages.GetValueOrDefault(tile);

    private bool RestoreExternalTab(SessionTile tile, bool activate = false)
    {
        if (FindExternalTab(tile) is not ExternalRdpPage page)
            return true;
        if (!page.Release())
        {
            using var notice = new NoticeDialog("元のRDPウィンドウに戻せませんでした。標準RDPの状態を確認してください。");
            notice.ShowDialog(this);
            return false;
        }
        bool bringToFront = activate && !page.RestoresMinimized && tile.PlacementBeforeActivation is null;
        tile.IsHosted = false;
        RemoveSessionTab(page);
        RefreshTiles();
        if (bringToFront && tile.IsAlive)
            DesktopWindows.BringVisibleToFront(tile.Handle);
        return true;
    }

    private void ShowOriginalWindow(SessionTile tile)
    {
        if (tile.IsMinimized)
            tile.PlacementBeforeActivation ??= DesktopWindows.GetPlacement(tile.Handle);
        if (!DesktopWindows.Activate(tile.Handle))
            _status.Text = $"「{tile.Caption}」を前面に出せません。タスクバーから選んでください。";
    }

    private void ShowEntryMenu(ConnectionEntry entry, Control owner, Point point)
    {
        if (entry.Profile is Profile profile)
        {
            ShowProfileMenu(profile, owner, point, entry.Session);
            return;
        }
        if (entry.Session is not { IsAlive: true } tile)
            return;
        var menu = NewMenu();
        if (tile.Managed is SessionWindow managed)
        {
            AddManagedCommands(menu, managed, transientTile: tile);
        }
        else
        {
            AddExternalCommands(menu, tile);
        }
        if (tile.Managed is null)
            AddExternalClosing(menu, tile);
        menu.Show(owner, owner.PointToClient(point));
    }

    private void AddExternalCommands(ContextMenuStrip menu, SessionTile tile, Profile? profile = null)
    {
        AddHostCommands(menu, tile);
        SeparateMenuItems(menu);
        menu.Items.Add("操作する", null, (_, _) => ActivateTile(tile));
        menu.Items.Add("公式RDPで開く", null, (_, _) => OpenOriginal(tile));
        menu.Items.Add("設定を変えて開き直す", null, (_, _) => ReopenExternal(tile));
        if (profile is not null)
            menu.Items.Add("再接続", null, async (_, _) => await OpenManagedAsync(profile, external: tile,
                reconnect: true, confirmExternal: true));
        menu.Items.Add("接続先を関連付け", null, (_, _) => Associate(tile));
        if ((profile ?? _profiles.Find(p => p.Id == tile.ProfileId)) is { } target)
        {
            SeparateMenuItems(menu);
            menu.Items.Add("接続情報", null, (_, _) => ShowConnectionInfo(target, external: tile));
            menu.Items.Add("接続履歴", null, (_, _) => ShowHistory(target));
            menu.Items.Add("接続診断", null, (_, _) => Diagnose(target));
        }
    }

    private void AddExternalClosing(ContextMenuStrip menu, SessionTile tile)
    {
        SeparateMenuItems(menu);
        menu.Items.Add("一覧から分離", null, (_, _) => Detach(tile));
        menu.Items.Add("切断", null, async (_, _) =>
        {
            if (NoticeDialog.ConfirmDisconnect(menu.SourceControl?.FindForm() ?? this, tile.Caption))
                await CloseExternalAsync(tile);
        });
    }

    private void AddExternalPageCommands(ContextMenuStrip menu, SessionTile tile)
    {
        AddExternalCommands(menu, tile);
        AddExternalClosing(menu, tile);
    }

    private void OpenOriginal(SessionTile tile)
    {
        if (tile.IsAlive && RestoreExternalTab(tile))
            ShowOriginalWindow(tile);
    }

    private ContextMenuStrip NewMenu()
    {
        _tileMenu?.Dispose();
        _tileMenu = new ContextMenuStrip { Font = Ui.Body };
        return _tileMenu;
    }

    private static void SeparateMenuItems(ContextMenuStrip menu)
    {
        if (menu.Items.Count > 0 && menu.Items[^1] is not ToolStripSeparator)
            menu.Items.Add(new ToolStripSeparator());
    }

    private void AddManagedCommands(ContextMenuStrip menu, SessionWindow window, Profile? profile = null, SessionTile? transientTile = null)
    {
        AddHostCommands(menu, window);
        SeparateMenuItems(menu);
        menu.Items.Add("操作する", null, (_, _) => ActivateSession(window));
        menu.Items.Add("設定", null, (_, _) => { ActivateSession(window); window.EditSettings(); });
        menu.Items.Add("再接続", null, async (_, _) =>
        {
            if (profile is not null)
                await OpenManagedAsync(profile, reconnect: true);
            else
            {
                ActivateSession(window);
                window.ReconnectFromMenu();
            }
        });
        menu.Items.Add("公式RDPで開く", null, (_, _) => OpenOfficial(window.OfficialProfile));
        if (window.HasConnection)
        {
            SeparateMenuItems(menu);
            menu.Items.Add("ファイルのドロップコピー", null, (_, _) =>
            {
                ActivateSession(window);
                window.ShowFileDropWindow();
            });
            menu.Items.Add("補助プログラムの状態", null, async (_, _) => await window.ShowRemoteHelperStatusAsync());
        }
        if (window.CanTransferClipboard)
        {
            var clipboard = new ToolStripMenuItem("クリップボード");
            clipboard.DropDownItems.Add("手元から接続先へ", null, async (_, _) =>
            {
                ActivateSession(window);
                await window.TransferClipboardAsync(toRemote: true);
            });
            clipboard.DropDownItems.Add("接続先から手元へ", null, async (_, _) =>
            {
                ActivateSession(window);
                await window.TransferClipboardAsync(toRemote: false);
            });
            menu.Items.Add(clipboard);
        }
        SeparateMenuItems(menu);
        menu.Items.Add("接続情報", null, (_, _) => ShowConnectionInfo(window.OfficialProfile, window));
        menu.Items.Add("接続履歴", null, (_, _) => ShowHistory(profile ?? window.Target, menu.SourceControl?.FindForm()));
        menu.Items.Add("接続診断", null, (_, _) => Diagnose(profile ?? window.Target));
        if (profile is null)
            AddManagedClosing(menu, window, transientTile);
    }

    private void AddManagedClosing(ContextMenuStrip menu, SessionWindow window, SessionTile? transientTile = null)
    {
        SeparateMenuItems(menu);
        menu.Items.Add("非表示", null, (_, _) => window.HidePresentation());
        if (transientTile is not null)
            menu.Items.Add("一覧から分離", null, (_, _) => Detach(transientTile));
        menu.Items.Add("切断", null, (_, _) => window.RequestDisconnect(menu.SourceControl?.FindForm() ?? this));
    }

    private void AddHostCommands(ContextMenuStrip menu, object item)
    {
        var current = FindSessionPage(item)?.Parent as TabControl;
        if (current is not null)
            menu.Items.Add("分離", null, (_, _) => SeparateSession(item));
        var destinations = new ToolStripMenuItem("結合先");
        destinations.DropDownItems.Add("新規ウィンドウ", null, (_, _) =>
        {
            var group = CreateFloatingGroup();
            if (!MoveSessionToHost(item, group.Tabs))
                CloseEmptyHost(group.Tabs);
        });
        if (current != _sessionTabs)
            destinations.DropDownItems.Add("メインウィンドウ", null, (_, _) => MoveSessionToHost(item, _sessionTabs));
        foreach (var group in _floatingGroups.Where(group => !group.Panes.ContainsHost(current) && group.Panes.Count > 0))
            destinations.DropDownItems.Add(group.GroupName, null, (_, _) => MoveSessionToHost(item, group.Panes.ActiveTabs));
        foreach (var window in _active.Values.Where(window => window != item && !window.IsDisposed && !_pages.ContainsKey(window)))
            destinations.DropDownItems.Add(window.ProfileName, null, (_, _) => MergeWithSession(item, window));
        foreach (var tile in _tiles.Where(tile => tile != item && tile.Managed is null && tile.IsAlive && !_externalPages.ContainsKey(tile)))
            destinations.DropDownItems.Add(tile.Caption, null, (_, _) => MergeWithSession(item, tile));
        menu.Items.Add(destinations);
        if (current?.Parent?.Parent is SessionPanes panes && panes.Count > 1)
        {
            bool onRight = current == panes.RightTabs;
            menu.Items.Add(onRight ? "左側に表示" : "右側に表示", null, (_, _) =>
                MoveSessionToHost(item, onRight ? panes.LeftTabs : panes.RightTabs));
        }
    }

    private SessionGroupWindow CreateFloatingGroup(Rectangle? bounds = null)
    {
        var group = new SessionGroupWindow(_isTest, () => _global.FullScreenOnMaximize, ChooseDetachedGroupClose);
        if (bounds is Rectangle placement && !placement.IsEmpty)
        {
            group.StartPosition = FormStartPosition.Manual;
            group.Bounds = placement;
        }
        _floatingGroups.Add(group);
        WatchSessionTabs(group.Tabs);
        WatchSessionTabs(group.Panes.RightTabs);
        _tabDrag.WatchTarget(group, (item, point) => DropOnHost(group.Panes.ActiveTabs, item, point));
        _tabDrag.WatchTarget(group.Tabs, (item, point) => DropOnHost(group.Tabs, item, point));
        _tabDrag.WatchTarget(group.Panes.RightTabs, (item, point) => DropOnHost(group.Panes.RightTabs, item, point));
        group.Activated += (_, _) => FocusSelectedTab(group.Panes.ActiveTabs);
        return group;
    }

    private void MergeWithSession(object item, object target)
    {
        if (item == target)
            return;
        if (FindSessionPage(target)?.Parent is TabControl existing)
        {
            MoveSessionToHost(item, existing);
            return;
        }
        Rectangle? bounds = target switch
        {
            SessionWindow { IsDisposed: false } window => window.WindowState == FormWindowState.Normal ? window.Bounds : window.RestoreBounds,
            SessionTile tile when DesktopWindows.GetPlacement(tile.Handle) is { } placement => ToRectangle(placement.Native.NormalPosition),
            _ => null
        };
        var group = CreateFloatingGroup(bounds);
        if (!MoveSessionToHost(target, group.Tabs))
        {
            CloseEmptyHost(group.Tabs);
            return;
        }
        if (!MoveSessionToHost(item, group.Tabs))
            SeparateSession(target);
    }

    private static Rectangle ToRectangle(NativeRectangle bounds) => Rectangle.FromLTRB(bounds.Left, bounds.Top, bounds.Right, bounds.Bottom);

    private void ShowProfileMenu(Profile profile, Control owner, Point point, SessionTile? selectedSession = null)
    {
        var menu = NewMenu();
        var managed = selectedSession is { IsAlive: true } ? selectedSession.Managed : FindManaged(profile);
        var external = selectedSession is { IsAlive: true, Managed: null } ? selectedSession : FindExternal(profile);
        if (managed is SessionWindow window)
            AddManagedCommands(menu, window, profile);
        else if (external is not null)
        {
            AddExternalCommands(menu, external, profile);
        }
        else
        {
            menu.Items.Add("接続", null, async (_, _) => await OpenManagedAsync(profile));
            if (profile.WakeMac.Length > 0 && profile.GatewayHost.Length == 0)
                menu.Items.Add("起動して接続", null, async (_, _) => await WakeAndConnectAsync(profile));
            menu.Items.Add("公式RDPで開く", null, (_, _) => OpenOfficial(profile)).Enabled = !_launchingOfficial.ContainsKey(Endpoint(profile));
            SeparateMenuItems(menu);
            menu.Items.Add("接続情報", null, (_, _) => ShowConnectionInfo(profile));
            menu.Items.Add("接続履歴", null, (_, _) => ShowHistory(profile));
            menu.Items.Add("接続診断", null, (_, _) => Diagnose(profile));
        }
        SeparateMenuItems(menu);
        menu.Items.Add("編集", null, (_, _) => EditProfile(profile));
        menu.Items.Add("複製", null, (_, _) => DuplicateProfile(profile));
        menu.Items.Add(profile.Favorite ? "お気に入りから外す" : "お気に入りに追加", null,
            (_, _) => SaveProfile(profile with { Favorite = !profile.Favorite }));
        if (managed is not null)
            AddManagedClosing(menu, managed);
        else if (external is not null)
            AddExternalClosing(menu, external);
        SeparateMenuItems(menu);
        menu.Items.Add("削除", null, async (_, _) => await DeleteProfileAsync(profile));
        menu.Show(owner, owner.PointToClient(point));
    }

    private void ShowConnectionInfo(Profile target, SessionWindow? managed = null, SessionTile? external = null)
    {
        var options = target.Options;
        if (managed is { HasConnection: true })
            options = options with { Width = managed.DesktopSize.Width, Height = managed.DesktopSize.Height };
        string account = target.UserName.Length == 0 ? "接続時に入力" : target.UserName;
        string mode = managed?.Status ?? (external is null ? "未接続" : "標準RDPを取り込み中");
        string settings = managed is null ? "登録設定" : "今回の接続設定";
        string route = target.GatewayHost.Length == 0 ? "" : $"\nRD Gateway　{target.GatewayHost}";
        string details = $"{target.Name}　（{mode}）\n接続先　{target.Address}{route}\n利用アカウント　{account}\n\n{settings}\n{TemplateDetails(options)}";
        using var dialog = new NoticeDialog(details) { Text = WindowTitle.Create("接続情報"), ClientSize = new Size(560, 250) };
        dialog.ShowDialog(ActiveForm ?? this);
    }

    private Profile? ChooseProfile()
    {
        if (_profiles.Count == 0)
        {
            _status.Text = "先に接続先一覧でPCを登録してください。";
            return null;
        }
        using var picker = new ListPicker<Profile>("接続先と利用アカウント", _profiles.OrderBy(profile => profile.Name),
            profile => $"{profile.Name}   {profile.Host}   {profile.UserName}");
        return picker.ShowDialog(this) == DialogResult.OK ? picker.Selected : null;
    }

    private void Associate(SessionTile tile)
    {
        if (ChooseProfile() is not Profile profile)
            return;
        if (!_tiles.Contains(tile) || !tile.IsAlive)
            return;
        if (FindExternal(profile) is SessionTile existing && existing != tile)
        {
            _status.Text = "この接続先には別の公式RDPウィンドウが関連付けられています。";
            return;
        }
        tile.ProfileId = profile.Id;
        tile.Caption = profile.Name;
        if (FindExternalTab(tile) is ExternalRdpPage page)
        {
            page.Text = tile.Caption;
            (page.FindForm() as SessionGroupWindow)?.RefreshTitle();
        }
        RefreshTiles();
    }

    private async void ReopenExternal(SessionTile tile)
    {
        Profile? profile = _profiles.Find(item => item.Id == tile.ProfileId) ?? ChooseProfile();
        if (profile is null)
            return;
        string user = profile.UserName.Length == 0 ? "次の画面で入力" : profile.UserName;
        const string detail = "元の公式RDPを閉じてからアプリ管理の接続を開きます。";
        using var editor = new SessionOptionsEditor($"{profile.Name}　{profile.Host}　{user}\n{detail}", profile.Options);
        if (editor.ShowDialog(this) == DialogResult.OK)
            await OpenManagedAsync(profile, editor.Result, editor.SaveDefault, tile, confirmExternal: true);
    }

    private async Task<bool> CloseExternalAsync(SessionTile tile)
    {
        if (!RestoreExternalTab(tile))
            return false;
        if (tile.IsAlive)
        {
            DesktopWindows.Activate(tile.Handle);
            if (DesktopWindows.RequestRdpClose(tile.Handle, tile.ProcessId))
            {
                _status.Text = $"「{tile.Caption}」の終了を待っています。標準RDPに切断確認が出た場合は応答してください。";
                long deadline = Environment.TickCount64 + 30000;
                while (tile.IsAlive && !_closing && Environment.TickCount64 < deadline)
                    await Task.Delay(100);
            }
        }
        if (_closing || IsDisposed)
            return false;
        if (tile.IsAlive)
        {
            _status.Text = $"「{tile.Caption}」を閉じられませんでした。公式RDPの画面を確認してください。";
            return false;
        }
        if (_tiles.Remove(tile))
            RefreshTiles();
        return true;
    }

    private void Detach(SessionTile tile)
    {
        bool wasHosted = tile.IsHosted;
        if (wasHosted && !RestoreExternalTab(tile, activate: true))
            return;
        if (!_tiles.Remove(tile))
            return;
        RefreshTiles();
        if (tile.Managed is { } managed && tile.IsAlive)
        {
            if (managed.PrefersTab)
                SeparateSession(managed);
            else
                managed.ShowDetached();
        }
        else if (tile.IsAlive)
        {
            bool restored = RestoreExternalPlacement(tile);
            if (!wasHosted && tile.PlacementBeforeActivation is null && !tile.IsMinimized)
                DesktopWindows.Activate(tile.Handle);
            _status.Text = restored ? $"「{tile.Caption}」を分離しました。" : "分離しました。元のウィンドウ位置はタスクバーから調整できます。";
        }
    }

    private static bool RestoreExternalPlacement(SessionTile tile) =>
        tile.PlacementBeforeActivation is not WindowPlacement placement || DesktopWindows.RestorePlacement(tile.Handle, placement);

    internal void ReturnToBoard(SessionWindow? active = null)
    {
        if (active is not null && !_tiles.Any(tile => tile.Managed == active))
        {
            _tiles.Add(new SessionTile
            {
                Handle = active.Handle, ProcessId = DesktopWindows.GetProcessId(active.Handle), Caption = active.ProfileName,
                ProfileId = active.ProfileId, Managed = active
            });
            RefreshTiles();
        }
        ShowManager();
        ShowBoard(true);
        _board.Focus();
    }

    internal void ShowManager()
    {
        if (!Visible)
            Show();
        _tray.Visible = false;
        if (WindowState == FormWindowState.Minimized)
            WindowState = FormWindowState.Normal;
        DesktopWindows.Activate(Handle);
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == GlobalHotKey.WmHotKey && m.WParam == HotkeyId)
        {
            ReturnToBoard(_active.Values.FirstOrDefault(window => window.PresentationFocused));
            return;
        }
        base.WndProc(ref m);
    }

    private SessionWindow? FocusedSessionForRelease()
    {
        if (Control.FromHandle(NativeInput.GetForegroundWindow()) is not (MainForm or SessionWindow or SessionGroupWindow))
            return null;
        nint focus = NativeInput.FocusedWindow;
        return _active.Values.FirstOrDefault(session =>
            session.HasConnection && session.ReleaseFocusWithAltCtrl && session.HasRemoteFocus(focus));
    }

    public bool PreFilterMessage(ref Message message)
    {
        if (message.Msg != 0x0100 || message.WParam != (nint)Keys.Tab ||
            ModifierKeys is not (Keys.Control or (Keys.Control | Keys.Shift)) ||
            Control.FromHandle(NativeInput.GetForegroundWindow()) is not Form current)
            return false;

        nint focus = NativeInput.FocusedWindow;
        if (_active.Values.Any(session => session.HasRemoteFocus(focus)) ||
            _externalPages.Values.Any(page => page.HasRemoteFocus(focus)))
            return false;
        return SwitchWindow(current, ModifierKeys.HasFlag(Keys.Shift));
    }

    internal bool SwitchWindow(Form current, bool reverse)
    {
        Form[] windows = new Form[] { this }.Concat(_active.Values).Concat(_floatingGroups)
            .Where(window => window.Visible && window.Enabled && !window.IsDisposed).ToArray();
        int index = Array.IndexOf(windows, current);
        if (index < 0 || windows.Length < 2)
            return false;
        int step = reverse ? windows.Length - 1 : 1;
        Form next = windows[(index + step) % windows.Length];
        if (next.WindowState == FormWindowState.Minimized)
            next.WindowState = FormWindowState.Normal;
        next.Activate();
        return true;
    }

    internal string? ManagementStopBlockReason()
    {
        if (_opening.Count > 0 || _active.Count > 0 || _externalPages.Count > 0)
            return "接続中または取り込み中です。接続を切断し、取り込んだ画面を戻してから停止してください。";
        if (Application.OpenForms.Cast<Form>().Any(form => form.Visible && form.Modal))
            return "ダイアログを閉じてから停止してください。";
        return null;
    }

    internal void RequestManagementStop()
    {
        if (ManagementStopBlockReason() is null)
            Close();
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (!_quitRequested && _active.Count > 0 &&
            e.CloseReason is CloseReason.UserClosing or CloseReason.TaskManagerClosing)
        {
            e.Cancel = true;
            _mainPanes.CachePreviews();
            _tray.Visible = true;
            Hide();
            return;
        }
        foreach (ExternalRdpPage page in _externalPages.Values.ToArray())
        {
            if (!RestoreExternalTab(page.Tile))
            {
                e.Cancel = true;
                _quitRequested = false;
                return;
            }
        }
        _closing = true;
        foreach (var tile in _tiles.Where(tile => tile.Managed is null && tile.PlacementBeforeActivation is not null && tile.IsAlive))
            RestoreExternalPlacement(tile);
        foreach (SessionWindow window in _active.Values.ToArray())
            window.DisconnectAndClose();
        base.OnFormClosing(e);
    }

    protected override void OnActivated(EventArgs e)
    {
        base.OnActivated(e);
        if (_showingTabs)
            FocusSelectedTab(_mainPanes.ActiveTabs);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            Application.RemoveMessageFilter(this);
            _focusRelease.Dispose();
            _refresh.Dispose();
            _searchDelay.Dispose();
            _hotkey?.Dispose();
            _tileMenu?.Dispose();
            _tray.Dispose();
            _trayMenu.Dispose();
            _toolbarHint.Dispose();
            _groupIcons.Dispose();
            _rdpPortTimer.Dispose();
            _reachability.Dispose();
            foreach (var group in _floatingGroups)
                group.Dispose();
        }
        base.Dispose(disposing);
    }

}
