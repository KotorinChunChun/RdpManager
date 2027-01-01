using RdpManager.Core;
using RdpManager.Sharing;
using RdpManager.Windows;

namespace RdpManager;

internal sealed partial class MainForm : Form, IMessageFilter
{
    private const string GroupDragFormat = "RdpManager.ProfileGroup";
    private static readonly Color RootGroupBackground = Color.FromArgb(48, 68, 100);
    private static readonly Color GroupGuideColor = Color.FromArgb(106, 133, 169);
    private readonly ProfileStore _store;
    private readonly DetachedWindowRecovery _detachedWindows;
    private readonly RdpPasswordStore _passwords;
    private readonly ResolutionPresetStore _resolutions;
    private readonly SettingsTemplateStore _templates;
    private readonly ScreenshotPreferences _screenshots;
    private readonly LastRecordingStore _lastRecordings;
    private readonly CaptureHistoryStore _captureHistory;
    private readonly GlobalPreferenceStore _globalStore;
    private readonly ConnectionHistoryStore _history;
    private readonly SidebarWidthStore _sidebarWidthStore;
    private int _sidebarWidth;
    private GlobalPreferences _global = new();
    private string? _globalLoadFailure;
    private string? _failureDetails;
    private SessionWindow? _clipboardTarget;
    private int _clipboardSelection;
    private bool _clipboardTargetActive;
    private Task? _clipboardHandoff;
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
    private readonly System.Windows.Forms.Timer _rdpPortTimer = new() { Interval = 5000 };
    private IReadOnlyList<ConnectionEntry> _entries = [];
    private readonly DataGridView _catalog = new()
    {
        Dock = DockStyle.Fill, ReadOnly = true, VirtualMode = true, MultiSelect = true,
        ClipboardCopyMode = DataGridViewClipboardCopyMode.Disable,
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
    private readonly GroupTree _groups = new()
    {
        Dock = DockStyle.Fill, Margin = Padding.Empty, BorderStyle = BorderStyle.None, BackColor = Ui.Sidebar, ForeColor = Ui.SidebarInk,
        HideSelection = false, FullRowSelect = true, ShowLines = false, ShowPlusMinus = false, ShowNodeToolTips = true,
        Indent = 12, DrawMode = TreeViewDrawMode.OwnerDrawAll, AccessibleName = "グループ", AllowDrop = true
    };
    private readonly TileBoard _board;
    private readonly TabControl _sessionTabs = new SessionTabs { Dock = DockStyle.Fill, AccessibleName = "接続タブ", Visible = false };
    private readonly SessionPanes _mainPanes;
    private readonly Panel _actionRow = new() { Height = 49, Dock = DockStyle.Fill, Margin = new Padding(10, 0, 10, 0) };
    private readonly SidebarSplitContainer _root = new() { Dock = DockStyle.Fill, FixedPanel = FixedPanel.Panel1,
        SplitterWidth = 6, BackColor = Ui.Line, AccessibleName = "左ペインの幅" };
    private readonly TableLayoutPanel _rail = Ui.Vertical(SizeType.AutoSize, SizeType.AutoSize, SizeType.AutoSize,
        SizeType.Percent, SizeType.AutoSize, SizeType.AutoSize);
    private readonly Panel _content = new() { Dock = DockStyle.Fill, Margin = Padding.Empty, Padding = new Padding(10, 4, 10, 4) };
    private readonly Label _catalogCount = Ui.Label("");
    private readonly Label _status = new() { AutoEllipsis = true, Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft };
    private readonly TableLayoutPanel _failureBar = new()
    {
        ColumnCount = 3, RowCount = 1, Dock = DockStyle.Fill, AutoSize = true, Visible = false,
        BackColor = Color.MistyRose, Margin = new Padding(10, 0, 10, 6), Padding = new Padding(8, 4, 3, 4)
    };
    private readonly Label _failureMessage = new()
    {
        AutoEllipsis = true, Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft,
        ForeColor = Color.Firebrick, AccessibleName = "失敗通知"
    };
    private readonly ToolbarButton _connectButton;
    private readonly ToolbarButton _editButton;
    private readonly ToolbarButton _reconnectButton;
    private readonly ToolTip _toolbarHint = new();
    private readonly TableLayoutPanel _catalogActions;
    private readonly FlowLayoutPanel _thumbnailTools;
    private readonly System.Windows.Forms.Timer _refresh = new() { Interval = 500 };
    private readonly System.Windows.Forms.Timer _searchDelay = new() { Interval = 140 };
    private readonly System.Windows.Forms.Timer _failureDismissTimer = new() { Interval = 10_000 };
    private GlobalHotKey? _hotkey;
    private readonly FocusReleaseShortcut _focusRelease;
    private ContextMenuStrip? _tileMenu;
    private const int HotkeyId = 1;
    private string? _loadError;
    private string? _catalogSaveError;
    private string _storageStatus = "未保存";
    private bool _updatingGroups;
    private bool _synchronizingSelection;
    private Guid? _draggedProfileId;
    private TreeNode? _groupDropTarget;
    private bool _closing;
    private bool _showingTabs;
    private WorkspaceView _browseView;
    private bool _exitInProgress;
    private bool _exitConfirmed;
    private bool _checkingReachability;

    internal MainForm(ProfileStore store, ResolutionPresetStore? resolutions = null, bool isTest = false,
        (Func<string> Read, Action<string> Write)? profileClipboard = null, AppUpdateService? updates = null)
    {
        _store = store;
        _detachedWindows = new(this);
        _profileClipboard = profileClipboard ?? (() => Clipboard.GetText(TextDataFormat.UnicodeText),
            text => Clipboard.SetText(text, TextDataFormat.UnicodeText));
        _focusRelease = new FocusReleaseShortcut(FocusedManagedSession, this, ForegroundFullScreenWindow, LeaveFullScreen)
        {
            LanWindowsKey = (key, up) => Form.ActiveForm is LanViewerWindow viewer && viewer.RouteWindowsKey(key, up)
        };
        _board = new TileBoard(GetConnectionBorder);
        _isTest = isTest;
        _passwords = new RdpPasswordStore(isTest);
        _resolutions = resolutions ?? new ResolutionPresetStore();
        _mainPanes = new SessionPanes(_sessionTabs) { Visible = false };
        _sessionTabs.Visible = true;
        _templates = new SettingsTemplateStore(Path.Combine(store.DataDirectory, "templates.json"));
        _lastRecordings = new LastRecordingStore(Path.Combine(store.DataDirectory, "last-recordings"));
        _captureHistory = new CaptureHistoryStore(Path.Combine(store.DataDirectory, "capture-history"));
        _screenshots = new ScreenshotPreferences(Path.Combine(store.DataDirectory, "screenshots.json"));
        _globalStore = new GlobalPreferenceStore(Path.Combine(store.DataDirectory, "application-settings.json"));
        _history = new ConnectionHistoryStore(Path.Combine(store.DataDirectory, "connection-history.json"));
        _sidebarWidthStore = new SidebarWidthStore(store.DataDirectory);
        _sidebarWidth = _sidebarWidthStore.Load();
        try { _global = _globalStore.Load(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            _global = new GlobalPreferences(ClipboardMode.Off);
            string reason = ex.InnerException is { } cause ? $"{ex.Message}\n{cause.Message}" : ex.Message;
            _globalLoadFailure = $"アプリ共通設定を読み込めません。クリップボードの同期を停止しています。\n\n" +
                $"対象ファイル　{_globalStore.FilePath}\n理由　{reason}";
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

        _connectButton = new ToolbarButton("接続", ToolbarIcon.Connect, _toolbarHint,
            async (_, _) => await RunConnectionCommand(reconnect: false));
        _reconnectButton = new ToolbarButton("再接続", ToolbarIcon.Reconnect, _toolbarHint,
            async (_, _) => await RunConnectionCommand(reconnect: true));
        _editButton = new ToolbarButton("編集", ToolbarIcon.Edit, _toolbarHint, (_, _) => EditSelection());
        _listView = new ToolbarButton("リスト", ToolbarIcon.List, _toolbarHint, (_, _) => ShowBoard(false));
        _thumbnailView = new ToolbarButton("サムネ", ToolbarIcon.Thumbnails, _toolbarHint, (_, _) => ShowBoard(true));
        _catalogActions = SidebarButtons(new ToolbarButton("追加", ToolbarIcon.Add, _toolbarHint,
                (sender, _) => ShowAddCommands((Control)sender!), opensMenu: true),
            _editButton, _connectButton, _reconnectButton);
        _thumbnailSize.Items.AddRange(["小", "中", "大"]);
        _thumbnailSize.SelectedIndex = (int)ThumbnailSize.Medium;
        _thumbnailTools = Ui.Row(Ui.Label("サムネの大きさ"), _thumbnailSize);
        _thumbnailTools.Margin = new Padding(0, 4, 10, 6);

        InitializeUpdates(updates);
        BuildUi();
        WireEvents();
        LoadProfiles();
        if (_globalLoadFailure is string failure)
            ShowFailure(failure);
        ShowBoard(false);
    }

    private void BuildUi()
    {
        _root.Size = ClientSize;
        _root.Panel1MinSize = 88;
        _root.Panel2MinSize = 420;
        _root.SplitterDistance = SidebarWidthStore.DefaultWidth;
        _root.Panel2.BackColor = Ui.Canvas;

        _rail.Padding = new Padding(3, 5, 3, 3);
        _rail.BackColor = Ui.Sidebar;
        var views = SidebarButtons(_listView, _thumbnailView);
        _catalogActions.Margin = new Padding(0, 3, 0, 0);
        _groups.ImageList = _groupIcons;
        _groups.ImageKey = _groups.SelectedImageKey = "グループ";
        _rail.Controls.Add(views, 0, 0);
        _rail.Controls.Add(_catalogActions, 0, 1);
        _rail.Controls.Add(_filters, 0, 2);
        _rail.Controls.Add(_groups, 0, 3);
        var dataActions = SidebarButtons(new ToolbarButton("接続設定テンプレート", ToolbarIcon.Templates, _toolbarHint,
                (sender, _) => ShowTemplateCommands((Control)sender!), opensMenu: true),
            new ToolbarButton("出力", ToolbarIcon.Export, _toolbarHint, (_, _) => BackupCatalog()));
        _rail.Controls.Add(dataActions, 0, 4);
        var dataSettings = Ui.Button("設定", (_, _) => ShowGlobalSettings());
        dataSettings.AccessibleName = "アプリ共通設定";
        var workspaceMenu = new ContextMenuStrip { Font = Ui.Body };
        workspaceMenu.Items.Add("タブ・ウィンドウ配置の保存・復元", null, async (_, _) => await ShowWorkspaceAsync());
        dataSettings.ContextMenuStrip = workspaceMenu;
        dataSettings.Disposed += (_, _) => workspaceMenu.Dispose();
        _rail.Controls.Add(SettingsAndTray(dataSettings), 0, 5);
        _root.Panel1.Controls.Add(_rail);
        SetSidebarBackground(Ui.DesktopBackground(_global.DesktopBackgroundRgb));

        var workspace = Ui.Vertical(SizeType.AutoSize, SizeType.Percent, SizeType.AutoSize, SizeType.AutoSize, SizeType.AutoSize,
            SizeType.AutoSize);
        var footer = new TableLayoutPanel { ColumnCount = 3, RowCount = 1, AutoSize = true, Dock = DockStyle.Fill, Margin = Padding.Empty };
        footer.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        footer.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        footer.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        _catalogCount.Margin = new Padding(12, 6, 10, 10);
        footer.Controls.Add(_catalogCount, 0, 0);
        footer.Controls.Add(_status, 1, 0);
        footer.Controls.Add(_thumbnailTools, 2, 0);
        _failureBar.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        _failureBar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        _failureBar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        _failureBar.Controls.Add(_failureMessage, 0, 0);
        _failureBar.Controls.Add(Ui.Button("詳細", (_, _) => ShowFailureDetails()), 1, 0);
        _failureBar.Controls.Add(Ui.Button("通知を閉じる", (_, _) => DismissFailure()), 2, 0);
        _actionRow.Controls.Add(_query);
        AddShareButton();
        _query.Dock = DockStyle.Top;
        _actionRow.Padding = new Padding(0, 10, 0, 0);
        _filters.Items.AddRange(["絞込なし", "お気に入り", "最近使った", "接続中"]);
        _filters.SelectedIndex = 0;
        _filters.Margin = new Padding(0, 5, 0, 5);
        _content.Controls.Add(_board);
        _content.Controls.Add(_catalog);
        _content.Controls.Add(_mainPanes);
        workspace.Controls.Add(_actionRow, 0, 0);
        workspace.Controls.Add(_content, 0, 1);
        workspace.Controls.Add(footer, 0, 2);
        workspace.Controls.Add(CreateGroupMoveNotice(), 0, 3);
        workspace.Controls.Add(_failureBar, 0, 4);
        workspace.Controls.Add(CreateUpdateNotice(), 0, 5);
        _root.Panel2.Controls.Add(workspace);
        Controls.Add(_root);
        ApplySidebarWidth();
        _root.SizeChanged += (_, _) => ApplySidebarWidth();
        _root.DpiChangedAfterParent += (_, _) => ApplySidebarWidth();
        _root.DragCompleted += SaveSidebarWidth;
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
        foreach (var (name, label, weight) in new[] { ("name", "接続先", 25f), ("group", "グループ", 14f),
            ("host", "PC名・IPアドレス", 22f), ("ip", "取得IP", 18f), ("ping", "Ping", 9f),
            ("account", "アカウント", 16f), ("tags", "タグ", 15f),
            ("resolution", "解像度", 12f), ("status", "状態", 10f) })
        {
            _catalog.Columns.Add(new DataGridViewTextBoxColumn
            {
                Name = name, HeaderText = label, FillWeight = weight,
                Visible = name != "account" || _global.ShowCatalogAccounts, AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill,
                MinimumWidth = name switch
                {
                    "resolution" => TextRenderer.MeasureText("8192 × 8192", Ui.Body).Width + 12,
                    "ip" => TextRenderer.MeasureText("255.255.255.255", Ui.Body).Width + 12,
                    "ping" => TextRenderer.MeasureText("999 ms", Ui.Body).Width + 12,
                    _ => 8
                },
                SortMode = DataGridViewColumnSortMode.Programmatic
            });
        }
        _catalog.Columns["ip"]!.ToolTipText = _catalog.Columns["ping"]!.ToolTipText =
            "直接接続では接続先、RD Gatewayを使う場合はゲートウェイを確認します。";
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
        AddIcon("接続中", GroupStatusColor("接続中"));
        AddIcon("到達不可", GroupStatusColor("到達不可"));
        AddIcon("未接続", GroupStatusColor("未接続"));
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

    private void WireEvents()
    {
        _catalog.CellValueNeeded += (_, e) =>
        {
            if (e.RowIndex < 0 || e.RowIndex >= _entries.Count)
                return;
            e.Value = CatalogValue(_entries[e.RowIndex], _catalog.Columns[e.ColumnIndex].Name);
        };
        _catalog.CellToolTipTextNeeded += (_, e) =>
        {
            if (e.ColumnIndex < 0 || e.RowIndex < 0 || e.RowIndex >= _entries.Count) return;
            if (_catalog.Columns[e.ColumnIndex].Name is "ip" or "ping" &&
                _entries[e.RowIndex].Target is { } target && _reachability.GetResult(target.ProbeEndpoint) is { } result)
                e.ToolTipText = $"{result.NameResolution}\nPing {result.Ping}\n{result.Tcp}";
        };
        _catalog.ColumnHeaderMouseClick += (_, e) =>
        {
            if (e.Button == MouseButtons.Left && e.ColumnIndex >= 0)
                SortCatalog(_catalog.Columns[e.ColumnIndex]);
        };
        _catalog.CellDoubleClick += async (_, e) =>
        {
            if (e.RowIndex >= 0 && e.RowIndex < _entries.Count)
                await ActivateEntryAsync(_entries[e.RowIndex]);
        };
        _catalog.CurrentCellChanged += (_, _) =>
        {
            if (!_showingTabs && _browseView == WorkspaceView.Catalog)
                SynchronizeSelection(SelectedCatalogEntry());
        };
        _catalog.CellMouseClick += (_, e) =>
        {
            if (e.RowIndex < 0 || e.RowIndex >= _entries.Count)
                return;
            if (e.Button == MouseButtons.Left)
                SynchronizeSelection(_entries[e.RowIndex]);
            else if (e.Button == MouseButtons.Right)
            {
                if (!_catalog.Rows[e.RowIndex].Selected)
                    SynchronizeSelection(_entries[e.RowIndex]);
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
        _failureDismissTimer.Tick += (_, _) => DismissFailure();
        VisibleChanged += (_, _) =>
        {
            if (Visible && _trayIcon is { Visible: true } icon) icon.Visible = false;
            if (!Disposing)
                RestartFailureDismissTimer();
        };
        _toolbarHint.SetToolTip(_filters, _filters.Text);
        _filters.SelectedIndexChanged += (_, _) =>
        {
            _toolbarHint.SetToolTip(_filters, _filters.Text);
            RefreshCatalog();
        };
        _thumbnailSize.SelectedIndexChanged += (_, _) => _board.CardSize = (ThumbnailSize)_thumbnailSize.SelectedIndex;
        _groups.DrawNode += DrawGroupNode;
        _groups.ItemDrag += DragGroupProfile;
        _groups.DragEnter += PreviewGroupDrop;
        _groups.DragOver += PreviewGroupDrop;
        _groups.DragLeave += (_, _) => HighlightGroupDrop(null);
        _groups.DragDrop += DropGroupProfile;
        _groups.AfterSelect += (_, e) =>
        {
            if (_updatingGroups || _synchronizingSelection || e.Node is null)
                return;
            if (e.Node.Tag is Profile profile)
            {
                if (e.Action == TreeViewAction.ByKeyboard) UpdateTreeSelection(e.Node, ModifierKeys);
                SelectTreeProfile(e.Node, profile);
            }
            else
                BrowseTreeGroup(e.Node);
        };
        _groups.NodeMouseDoubleClick += async (_, e) =>
        {
            if (e.Button == MouseButtons.Left && e.Node?.Tag is Profile profile)
                await ActivateEntryAsync(GetTreeEntry(profile));
        };
        _groups.NodeMouseClick += (_, e) =>
        {
            if (e.Button == MouseButtons.Left && e.Node?.Tag is Profile)
                UpdateTreeSelection(e.Node, ModifierKeys);
            else if (e.Button == MouseButtons.Right && e.Node?.Tag is Profile profile)
            {
                if (!_treeSelection.Contains(profile.Id)) UpdateTreeSelection(e.Node, Keys.None);
                _groups.SelectedNode = e.Node;
                ShowEntryMenu(GetTreeEntry(profile), _groups, _groups.PointToScreen(e.Location));
            }
            else if (e.Button == MouseButtons.Right && e.Node is { } groupNode &&
                (groupNode.Tag is string || groupNode == _allGroupNode))
            {
                _groups.SelectedNode = groupNode;
                ShowGroupMenu(groupNode.Tag as string, _groups.PointToScreen(e.Location));
            }
            else if (e.Button == MouseButtons.Left && e.Node is { Tag: not Profile } group &&
                group == _groups.SelectedNode && !_groups.IsExpanderHit(group, e.X))
            {
                if (_browseView != WorkspaceView.Catalog || _showingTabs) BrowseTreeGroup(group);
            }
        };
        _groups.KeyDown += async (_, e) =>
        {
            if (e.KeyData == Keys.Enter && _groups.SelectedNode is { Tag: not Profile } group)
            {
                e.Handled = e.SuppressKeyPress = true;
                BrowseTreeGroup(group);
                return;
            }
            if (e.KeyData is not (Keys.Enter or Keys.Apps or (Keys.Shift | Keys.F10)) ||
                _groups.SelectedNode is not { Tag: Profile profile } node)
                return;
            e.Handled = true;
            e.SuppressKeyPress = true;
            if (e.KeyData == Keys.Enter)
                await ActivateEntryAsync(GetTreeEntry(profile));
            else
            {
                if (!_treeSelection.Contains(profile.Id)) UpdateTreeSelection(node, Keys.None);
                ShowEntryMenu(GetTreeEntry(profile), _groups, _groups.PointToScreen(new Point(node.Bounds.Left, node.Bounds.Bottom)));
            }
        };
        _board.SelectionChanged += () =>
        {
            if (!_showingTabs && _browseView == WorkspaceView.Board)
                SynchronizeSelection(_board.Selection);
        };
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
        Shown += async (_, _) =>
        {
            Application.AddMessageFilter(this);
            _hotkey = GlobalHotKey.TryRegister(Handle, HotkeyId, Keys.F10);
            _refresh.Start();
            _rdpPortTimer.Start();
            await RefreshReachabilityAsync();
        };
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
        _catalogCount.Parent!.Visible = !tabView;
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
        if (tabView)
            SynchronizeSelection(SelectedEntry());
        else
            UpdateProfileActions();
        RefreshStatus();
    }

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
        if (WindowState == FormWindowState.Minimized)
            WindowState = FormWindowState.Normal;
        DesktopWindows.Activate(Handle);
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if (keyData is (Keys.Control | Keys.C) or (Keys.Control | Keys.V) && !_showingTabs)
        {
            Control? source = _groups.ContainsFocus ? _groups : _catalog.ContainsFocus ? _catalog :
                _board.ContainsFocus ? _board : null;
            if (source is not null)
            {
                if (keyData == (Keys.Control | Keys.V))
                    PasteProfiles();
                else
                    CopyProfiles(source, source == _groups ? _groups.SelectedNode?.Tag as Profile : SelectedProfile());
                return true;
            }
        }
        if (keyData == Keys.F2)
        {
            Profile? profile = _groups.ContainsFocus ? _groups.SelectedNode?.Tag as Profile
                : _catalog.ContainsFocus ? SelectedCatalogEntry()?.Profile
                : _board.ContainsFocus ? _board.Selection?.Profile
                : null;
            if (profile is not null)
            {
                if (_catalog.ContainsFocus)
                    EditSelection();
                else
                    EditProfile(profile);
                return true;
            }
        }
        return base.ProcessCmdKey(ref msg, keyData);
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == GlobalHotKey.WmHotKey && m.WParam == HotkeyId)
        {
            if (ForegroundFullScreenWindow() is { } window)
                LeaveFullScreen(window);
            else
                ReturnToBoard(_active.Values.FirstOrDefault(session => session.PresentationFocused));
            return;
        }
        base.WndProc(ref m);
    }

    private static Form? ForegroundFullScreenWindow() => Control.FromHandle(NativeInput.GetForegroundWindow()) switch
    {
        SessionWindow.JointDisplay joint => joint,
        SessionWindow { IsFullScreen: true } window => window,
        SessionGroupWindow { IsFullScreen: true } group => group,
        _ => null
    };

    private static void LeaveFullScreen(Form window)
    {
        if (window is SessionWindow session)
            session.LeaveFullScreen();
        else if (window is SessionGroupWindow group)
            group.LeaveFullScreen();
        else if (window is SessionWindow.JointDisplay joint)
            joint.Close();
    }

    private SessionWindow? FocusedManagedSession()
    {
        if (Control.FromHandle(NativeInput.GetForegroundWindow()) is not (MainForm or SessionWindow or SessionGroupWindow or SessionWindow.JointDisplay))
            return null;
        nint focus = NativeInput.FocusedWindow;
        return _active.Values.FirstOrDefault(session =>
            session.HasConnection && session.HasRemoteFocus(focus));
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

    internal string? DisconnectExitBlockReason()
    {
        if (_exitInProgress || _batchInProgress || _opening.Count > 0)
            return "操作中です。完了後に再試行してください。";
        if (_active.Values.Any(window => window.ActiveTransfers().Any()))
            return "ファイル転送中です。転送が終了してから再試行してください。";
        return DialogBlockReason();
    }

    internal void RequestDisconnectExit()
    {
        if (DisconnectExitBlockReason() != null) return;
        _exitInProgress = true;
        _ = CloseAfterExternalSessionsAsync(CaptureWorkspace(), interactive: false);
    }

    internal string? ManagementStopBlockReason()
    {
        if (HasLanActivity) return "LAN 画面共有または受付を終了してから停止してください。";
        if (_exitInProgress || _batchInProgress || _opening.Count > 0 || _launchingOfficial.Count > 0 || _active.Count > 0 ||
            _externalPages.Count > 0 || _tiles.Any(tile => tile.Managed is null && tile.IsAlive))
            return "接続中または取り込み中です。接続を切断し、取り込んだ画面を戻してから停止してください。";
        return DialogBlockReason();
    }

    private string? DialogBlockReason()
    {
        if (_settingsWindow is { IsDisposed: false } ||
            Application.OpenForms.Cast<Form>().Any(form => form.Visible && (form.Modal || form is EditorForm { Owner: not null })))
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
        if (!_exitConfirmed && e.CloseReason is (CloseReason.UserClosing or CloseReason.TaskManagerClosing) &&
            !ConfirmExit())
        {
            e.Cancel = true;
            return;
        }
        base.OnFormClosing(e);
        if (e.Cancel)
            return;
        foreach (ExternalRdpPage page in _externalPages.Values.ToArray())
        {
            if (!RestoreExternalTab(page.Tile))
            {
                e.Cancel = true;
                return;
            }
        }
        _closing = true;
        CloseLanWindows();
        foreach (var tile in _tiles.Where(tile => tile.Managed is null && tile.PlacementBeforeActivation is not null && tile.IsAlive))
            RestoreExternalPlacement(tile);
        foreach (SessionWindow window in _active.Values.ToArray())
            window.DisconnectAndClose();
    }

    private bool ConfirmExit()
    {
        if (_exitInProgress)
            return false;
        if (_batchInProgress)
        {
            ShowFailure("一括操作の結果を確認してから終了してください。");
            return false;
        }

        CollectOfficialWindows();
        SessionTile[] external = TrackedExternalSessions();
        var pending = _launchingOfficial.Values.ToArray();
        string[] targets = _active.Values
            .Where(window => window.HasConnection || window.HasPendingConnection)
            .Select(window => $"・{window.ProfileName}（{window.Status}）")
            .Concat(LanExitTargets())
            .Concat(external.Select(tile => $"・{tile.Caption}（Windows 標準 RDP）"))
            .Concat(pending.Select(launch => $"・{launch.Profile.Name}（Windows 標準 RDP 起動中）"))
            .ToArray();
        if (targets.Length == 0)
            return true;

        _exitInProgress = true;
        bool confirmed;
        try
        {
            string list = string.Join("\n", targets);
            using var dialog = new NoticeDialog(
                $"次の接続を切断して終了しますか？\n\n{list}\n\n接続先はシャットダウンされません。",
                confirm: true, confirmText: "切断して終了", workingArea: Screen.FromHandle(Handle).WorkingArea, defaultToCancel: true);
            confirmed = TransferGuard.Ask(this, _active.Values, "切断して終了",
                $"次の接続を切断します。シャットダウンはされません。\n{list}") ??
                dialog.ShowDialog(this) == DialogResult.OK;
        }
        finally
        {
            _exitInProgress = false;
        }
        if (!confirmed)
            return false;
        var workspace = CaptureWorkspace();
        if (external.Length == 0 && pending.Length == 0)
        {
            SaveWorkspace(workspace);
            return true;
        }

        _exitInProgress = true;
        BeginInvoke(async () => await CloseAfterExternalSessionsAsync(workspace));
        return false;
    }

    private SessionTile[] TrackedExternalSessions() => _tiles.Where(tile => tile.Managed is null && tile.IsAlive).ToArray();

    internal async Task CloseAfterExternalSessionsAsync(WorkspaceLayout? workspace,
        Action? collect = null, Func<SessionTile, Task<bool>>? disconnect = null, bool interactive = true)
    {
        collect ??= CollectOfficialWindows;
        disconnect ??= CloseTrackedExternalAsync;
        var closed = new List<string>();
        try
        {
            long deadline = Environment.TickCount64 + 30000;
            while (_launchingOfficial.Count > 0 && !IsDisposed && !_closing)
            {
                collect();
                if (_launchingOfficial.Count == 0)
                    break;
                if (Environment.TickCount64 >= deadline)
                {
                    if (interactive) ShowIncompleteExit("Windows 標準 RDP の起動を待っています。接続・認証の画面を確認してください。", closed);
                    return;
                }
                _status.Text = "Windows 標準 RDP の起動を待っています。";
                await Task.Delay(150);
            }
            foreach (SessionTile tile in TrackedExternalSessions())
            {
                if (!await disconnect(tile))
                {
                    if (!IsDisposed && !_closing)
                        if (interactive) ShowIncompleteExit($"「{tile.Caption}」を切断できませんでした。", closed);
                    return;
                }
                closed.Add(tile.Caption);
            }
            if (IsDisposed)
                return;
            SaveWorkspace(workspace);
            _exitConfirmed = true;
            Close();
        }
        finally
        {
            _exitConfirmed = false;
            _exitInProgress = false;
        }
    }

    private void ShowIncompleteExit(string message, List<string> closed)
    {
        string remaining = string.Join('\n', TrackedExternalSessions().Select(tile => $"・{tile.Caption}（Windows 標準 RDP）")
            .Concat(_launchingOfficial.Values.Select(launch => $"・{launch.Profile.Name}（起動中）"))
            .Concat(_active.Values.Where(window => window.HasConnection || window.HasPendingConnection)
                .Select(window => $"・{window.ProfileName}（{window.Status}）")));
        string disconnected = closed.Count == 0 ? "なし" : string.Join('\n', closed.Select(name => $"・{name}"));
        using var dialog = new NoticeDialog($"終了を中断しました。{message}\n\n切断済み\n{disconnected}\n\n残っている接続\n{remaining}",
            workingArea: Screen.FromHandle(Handle).WorkingArea);
        dialog.ShowDialog(this);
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
            _detachedWindows.Dispose();
            DisposeTray();
            CloseLanWindows();
            Application.RemoveMessageFilter(this);
            _focusRelease.Dispose();
            _refresh.Dispose();
            _searchDelay.Dispose();
            _failureDismissTimer.Dispose();
            _updateCheckDelay.Dispose();
            _updates.Dispose();
            _hotkey?.Dispose();
            _tileMenu?.Dispose();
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
