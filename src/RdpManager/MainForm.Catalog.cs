using System.ComponentModel;
using RdpManager.Core;

namespace RdpManager;

internal sealed partial class MainForm
{
    private string? SelectedGroup { get; set; }

    private void LoadProfiles()
    {
        try
        {
            _profiles.AddRange(_store.Load());
            if (File.Exists(_store.FilePath))
                _storageStatus = $"保存済み　{File.GetLastWriteTime(_store.FilePath):yyyy/MM/dd HH:mm:ss}";
            else
                _storageStatus = "接続先の保存ファイルはまだありません。";
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            _loadError = $"接続先を読み込めません。{ex.Message}";
            _storageStatus = _loadError;
            ShowFailure(_loadError);
        }
        if (_loadError is null && _globalLoadFailure is null && _global.LegacyNestedGroups is null)
        {
            _global = _global.CaptureLegacyGroups(_profiles.Select(profile => profile.Group));
            if (File.Exists(_globalStore.FilePath) || _global.LegacyNestedGroups is { Length: > 0 })
            {
                try { _globalStore.Save(_global); }
                catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
                { ShowFailure($"旧グループの継承設定を保存できません。{ex.Message}"); }
            }
        }
        RefreshGroups();
        RefreshCatalog();
    }

    private GlobalSettingsEditor? _settingsWindow;

    private void ShowGlobalSettings()
    {
        if (_settingsWindow is { IsDisposed: false } open)
        {
            (open.OwnedForms.LastOrDefault(form => form.Visible) ?? open).Activate();
            return;
        }
        var editor = new GlobalSettingsEditor(_globalStore, _global, _globalLoadFailure, _resolutions, () =>
        {
            foreach (SessionWindow session in _active.Values)
                session.RefreshResolutionChoices();
        }, ShowBackupSettings, _updates, () => CheckForUpdatesAsync(manual: true));
        _settingsWindow = editor;
        SettingsWindow.Show(this, editor, result =>
        {
            _settingsWindow = null;
            if (result == DialogResult.OK) ApplyGlobalSettings(editor.Settings);
        });
    }

    private void SaveRemoteKeyFavorites(RemoteKeyFavorite[] favorites)
    {
        if (_globalLoadFailure is not null)
            throw new InvalidDataException(_globalLoadFailure);
        var next = _global with { RemoteKeyFavorites = favorites };
        _globalStore.Save(next);
        _global = next;
        _settingsWindow?.UpdateRemoteKeyFavorites(favorites);
    }

    private void ApplyGlobalSettings(GlobalPreferences settings)
    {
        _global = settings;
        if (_catalog.Columns["account"] is { } account)
        {
            account.Visible = settings.ShowCatalogAccounts;
            _catalog.InvalidateColumn(account.Index);
        }
        Color background = Ui.DesktopBackground(settings.DesktopBackgroundRgb);
        SetSidebarBackground(background);
        foreach (SessionWindow session in _active.Values)
        {
            session.SetDesktopBackground(background);
            session.RefreshFullScreenSourceName();
        }
        foreach (ExternalRdpPage page in _externalPages.Values)
            page.SetDesktopBackground(background);
        if (_globalLoadFailure is not null && _failureDetails == _globalLoadFailure)
            DismissFailure();
        _globalLoadFailure = null;
    }

    private void SetSidebarBackground(Color background)
    {
        _rail.BackColor = _root.Panel1.BackColor = _groups.BackColor = background;
        _groups.ForeColor = DesignForeground(background);
        _groups.Invalidate();
    }

    private static Color DesignForeground(Color background) => background.GetBrightness() >= .54f ? Ui.Ink : Ui.SidebarInk;

    private void ShowFailure(string message)
    {
        _failureDetails = message;
        _failureMessage.Text = message.Split('\n', 2)[0].TrimEnd();
        _failureBar.Visible = true;
        RestartFailureDismissTimer();
    }

    private void RestartFailureDismissTimer()
    {
        _failureDismissTimer.Stop();
        if (Visible && _failureDetails is not null)
            _failureDismissTimer.Start();
    }

    private void ShowFailureDetails()
    {
        if (_failureDetails is not string message)
            return;
        using var dialog = new NoticeDialog(message, workingArea: Screen.FromControl(this).WorkingArea)
        {
            Text = WindowTitle.Create("失敗通知の詳細")
        };
        dialog.ShowDialog(this);
    }

    private void DismissFailure()
    {
        _failureDismissTimer.Stop();
        _failureBar.Visible = false;
        _failureMessage.Text = "";
        _failureDetails = null;
    }

    private void ReportCatalogSaved()
    {
        _catalogSaveError = null;
        DateTime now = DateTime.Now;
        _storageStatus = $"保存しました　{now:yyyy/MM/dd HH:mm:ss}";
    }

    private void RefreshGroups()
    {
        string? selected = SelectedGroup;
        var selectedNode = _groups.SelectedNode;
        Guid? selectedProfile = (selectedNode?.Tag as Profile)?.Id;
        bool fromAll = selectedNode?.Parent == _allGroupNode;
        bool expandAll = _allGroupNode?.IsExpanded == true;
        _updatingGroups = true;
        _groups.BeginUpdate();
        try
        {
            var collapsed = _groupNodes.Where(pair => pair.Value.Nodes.Count > 0 && !pair.Value.IsExpanded)
                .Select(pair => pair.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
            _groupNodes.Clear();
            _profileNodes.Clear();
            _allProfileNodes.Clear();
            _groups.Nodes.Clear();
            var all = _allGroupNode = _groups.Nodes.Add("すべて");
            all.ToolTipText = all.Text;
            foreach (string group in new[] { "" }.Concat(GroupNames()))
            {
                var node = _groups.Nodes.Add(GroupDisplayName(group));
                node.Tag = group;
                node.ToolTipText = node.Text;
                _groupNodes.Add(group, node);
            }
            foreach (Profile profile in _profiles.OrderBy(profile => profile.Name, StringComparer.CurrentCultureIgnoreCase))
            {
                _profileNodes.Add(profile.Id, AddProfileNode(_groupNodes[profile.Group], profile));
                _allProfileNodes.Add(profile.Id, AddProfileNode(all, profile));
            }
            _treeSelection.IntersectWith(_profileNodes.Keys);
            UpdateGroupIndicators();
            foreach (var (name, node) in _groupNodes)
                if (!collapsed.Contains(name)) node.Expand();
            if (expandAll) all.Expand();
            TreeNode selectedGroup = selected is null ? all : _groupNodes.GetValueOrDefault(selected, all);
            if (selectedGroup == all) SelectedGroup = null;
            var nodes = fromAll ? _allProfileNodes : _profileNodes;
            _groups.SelectedNode = selectedProfile is Guid id ? nodes.GetValueOrDefault(id, selectedGroup) : selectedGroup;
        }
        finally
        {
            _groups.EndUpdate();
            _updatingGroups = false;
        }

        static TreeNode AddProfileNode(TreeNode parent, Profile profile)
        {
            var node = parent.Nodes.Add(profile.Name);
            node.Tag = profile;
            return node;
        }
    }

    private ConnectionEntry GetTreeEntry(Profile profile) =>
        WithSharingStatus(profile, _tiles.FirstOrDefault(tile => tile.ProfileId == profile.Id && tile.IsAlive));

    private void DragGroupProfile(object? sender, ItemDragEventArgs e)
    {
        if (_loadError is not null || e.Button != MouseButtons.Left || e.Item is not TreeNode { Tag: Profile profile })
            return;
        _draggedProfileId = profile.Id;
        try { _groups.DoDragDrop(new DataObject(GroupDragFormat, profile.Id.ToString("D")), DragDropEffects.Move); }
        finally
        {
            _draggedProfileId = null;
            HighlightGroupDrop(null);
        }
    }

    private TreeNode? GetGroupDropTarget(DragEventArgs e)
    {
        if (_loadError is not null || _draggedProfileId is not Guid id ||
            (e.AllowedEffect & DragDropEffects.Move) == 0 ||
            e.Data?.GetData(GroupDragFormat, autoConvert: false) is not string payload ||
            !Guid.TryParseExact(payload, "D", out Guid dragged) || dragged != id)
            return null;
        Point point = _groups.PointToClient(new Point(e.X, e.Y));
        if (!_groups.ClientRectangle.Contains(point) || _groups.GetNodeAt(point) is not TreeNode node ||
            DropGroup(node) is not string group ||
            !_profileNodes.TryGetValue(id, out TreeNode? source) || source.Tag is not Profile profile ||
            (group.Equals(profile.Group, StringComparison.OrdinalIgnoreCase) &&
                (!_treeSelection.Contains(id) || _treeSelection.All(selected => _profiles.Any(item => item.Id == selected &&
                    item.Group.Equals(group, StringComparison.OrdinalIgnoreCase))))))
            return null;
        return node;
    }

    private static string? DropGroup(TreeNode? node) => node?.Tag switch
    {
        string group => group,
        Profile profile => profile.Group,
        _ => null
    };

    private void PreviewGroupDrop(object? sender, DragEventArgs e)
    {
        TreeNode? target = GetGroupDropTarget(e);
        e.Effect = target is null ? DragDropEffects.None : DragDropEffects.Move;
        HighlightGroupDrop(target);
    }

    private void DropGroupProfile(object? sender, DragEventArgs e)
    {
        TreeNode? target = GetGroupDropTarget(e);
        HighlightGroupDrop(null);
        e.Effect = DragDropEffects.None;
        if (DropGroup(target) is not string group || _draggedProfileId is not Guid id ||
            _profiles.Find(profile => profile.Id == id) is not Profile profile)
            return;
        HashSet<Guid> ids = _treeSelection.Contains(id) ? [.. _treeSelection] : [id];
        var targets = _profiles.Where(item => ids.Contains(item.Id)).ToArray();
        bool moved = GroupChanges(targets, group).Length > 0
            ? ShowGroupMove(targets, group) : CommitGroupMove(targets, group) is null;
        if (moved) e.Effect = DragDropEffects.Move;
    }

    private void HighlightGroupDrop(TreeNode? node)
    {
        if (_groupDropTarget == node)
            return;
        TreeNode? previous = _groupDropTarget;
        _groupDropTarget = node;
        if (previous is { IsVisible: true })
            _groups.Invalidate(new Rectangle(0, previous.Bounds.Y, _groups.ClientSize.Width, previous.Bounds.Height));
        if (node is { IsVisible: true })
            _groups.Invalidate(new Rectangle(0, node.Bounds.Y, _groups.ClientSize.Width, node.Bounds.Height));
    }

    private void DrawGroupNode(object? sender, DrawTreeNodeEventArgs e)
    {
        if (e.Node is not TreeNode node)
            return;

        bool selected = node.Tag is Profile profile && _treeSelection.Count > 0
            ? _treeSelection.Contains(profile.Id) : e.State.HasFlag(TreeNodeStates.Selected);
        bool highlighted = selected || node == _groupDropTarget;
        bool device = node.Tag is Profile;
        bool compact = _groups.CompactNames;
        bool group = node.Tag is string || node == _allGroupNode;
        bool highContrast = SystemInformation.HighContrast;
        bool standardPalette = _groups.BackColor == Ui.Sidebar;
        bool light = _groups.BackColor.GetBrightness() >= .54f;
        Color groupBackground = standardPalette ? RootGroupBackground :
            light ? ControlPaint.Dark(_groups.BackColor, .08f) : ControlPaint.Light(_groups.BackColor, .12f);
        Color background = highlighted ? SystemColors.Highlight : group && !highContrast
            ? groupBackground : _groups.BackColor;
        Color foreground = highlighted ? SystemColors.HighlightText : highContrast ? SystemColors.WindowText : DesignForeground(background);
        if (device && compact && !highContrast)
        {
            foreground = selected || !light ? GroupStatusColor(node.ImageKey) : node.ImageKey switch
            {
                "接続中" => Color.DarkGreen,
                "再接続待ち" => Ui.Accent,
                "到達不可" => Color.DarkRed,
                _ => Ui.Ink
            };
            if (selected)
                background = Color.FromArgb(42, 70, 111);
        }
        var row = new Rectangle(0, e.Bounds.Y, _groups.ClientSize.Width, e.Bounds.Height);
        using var brush = new SolidBrush(background);
        e.Graphics.FillRectangle(brush, row);

        using var guide = new SolidBrush(highlighted || highContrast ? foreground : standardPalette ? GroupGuideColor :
            light ? ControlPaint.Dark(_groups.BackColor, .3f) : ControlPaint.Light(_groups.BackColor, .3f));
        int lineWidth = _groups.LogicalToDeviceUnits(1);
        if (group)
            e.Graphics.FillRectangle(guide, row.Left, row.Top, row.Width, lineWidth);
        else if (node.Parent is not null)
            e.Graphics.FillRectangle(guide, row.Left, row.Top, lineWidth, row.Height);

        int left = _groups.LogicalToDeviceUnits(2);
        int iconSize = _groups.LogicalToDeviceUnits(12);
        if (device)
        {
            int icon = _groupIcons.Images.IndexOfKey(node.ImageKey);
            if (!compact && icon >= 0)
                _groupIcons.Draw(e.Graphics, left, row.Y + (row.Height - iconSize) / 2, iconSize, iconSize, icon);
        }
        else if (node.Nodes.Count > 0)
        {
            int edge = _groups.LogicalToDeviceUnits(9);
            int x = left + (iconSize - edge) / 2;
            int y = row.Top + (row.Height - edge) / 2;
            using var pen = new Pen(foreground);
            e.Graphics.DrawRectangle(pen, x, y, edge, edge);
            int inset = _groups.LogicalToDeviceUnits(2);
            e.Graphics.DrawLine(pen, x + inset, y + edge / 2, x + edge - inset, y + edge / 2);
            if (!node.IsExpanded)
                e.Graphics.DrawLine(pen, x + edge / 2, y + inset, x + edge / 2, y + edge - inset);
        }
        int nameLeft = device ? _groups.DeviceNameLeft : _groups.GroupNameLeft;
        var textBounds = Rectangle.FromLTRB(nameLeft, row.Top, row.Right, row.Bottom);
        var flags = TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine |
            TextFormatFlags.NoPadding | TextFormatFlags.PreserveGraphicsClipping;
        if (!device || !compact)
            flags |= TextFormatFlags.EndEllipsis;
        Font nameFont = group ? Ui.Bold : device && compact ? Ui.CompactBody : _groups.Font;
        TextRenderer.DrawText(e.Graphics, node.Text, nameFont, textBounds, foreground, flags);
        if (selected && _groups.Focused)
            ControlPaint.DrawFocusRectangle(e.Graphics, row, foreground, background);
    }

    private void BrowseTreeGroup(TreeNode node)
    {
        bool synchronizing = _synchronizingSelection;
        _synchronizingSelection = true;
        try
        {
            _treeSelection.Clear();
            _treeSelectionAnchor = null;
            SelectedGroup = node.Tag as string;
            RefreshCatalog();
            ShowBoard(false);
            _groups.Invalidate();
        }
        finally { _synchronizingSelection = synchronizing; }
    }

    private void SelectTreeProfile(TreeNode node, Profile profile)
    {
        bool previous = _synchronizingSelection;
        _synchronizingSelection = true;
        try
        {
            SelectedGroup = node.Parent == _allGroupNode ? null : profile.Group;
            bool matches = BuildEntries().Any(entry => entry.Profile?.Id == profile.Id);
            if (!matches)
            {
                _query.Clear();
                _searchDelay.Stop();
                _filters.SelectedIndex = 0;
            }
            RefreshCatalog(profile.Id);
            if (_showingTabs) ShowBoard(_browseView == WorkspaceView.Board);
        }
        finally { _synchronizingSelection = previous; }
        _selectingFromTree = true;
        try { SynchronizeSelection(_entries.FirstOrDefault(entry => entry.Profile?.Id == profile.Id)); }
        finally { _selectingFromTree = false; }
    }

    private void RefreshCatalog(Guid? select = null)
    {
        ConnectionEntry? previous = SelectedCatalogEntry();
        HashSet<Guid>? selected = !select.HasValue && _catalog.SelectedRows.Count > 1 ? SelectedCatalogProfileIds() : null;
        bool synchronizing = _synchronizingSelection;
        _synchronizingSelection = true;
        try
        {
            _entries = BuildEntries();
            _catalog.RowCount = _entries.Count;
            if (select is Guid id)
                SelectCatalogEntry(entry => entry.Profile?.Id == id);
            else if (previous is not null)
                SelectCatalogEntry(previous.SameTarget);
            if (selected is { Count: > 1 })
            {
                for (int index = 0; index < _entries.Count; index++)
                    _catalog.Rows[index].Selected = _entries[index].Profile is { } profile && selected.Contains(profile.Id);
            }
            _catalog.Invalidate();
            _board.SetCards(_entries);
            if (SelectedCatalogEntry() is { } current)
                _board.SelectEntry(current);
        }
        finally { _synchronizingSelection = synchronizing; }
        if (select.HasValue || _groups.SelectedNode?.Tag is Profile)
            SynchronizeSelection(SelectedEntry());
        else
            UpdateProfileActions();
        RefreshStatus();
    }

    private void SynchronizeSelection(ConnectionEntry? entry)
    {
        if (_synchronizingSelection || _updatingGroups)
            return;
        _synchronizingSelection = true;
        try
        {
            if (entry is not null)
            {
                if (!entry.SameTarget(SelectedCatalogEntry()))
                    SelectCatalogEntry(entry.SameTarget);
                if (!entry.SameTarget(_board.Selection))
                    _board.SelectEntry(entry);
            }
            var treeProfiles = _groups.SelectedNode == _allGroupNode || _groups.SelectedNode?.Parent == _allGroupNode
                ? _allProfileNodes : _profileNodes;
            if (entry?.Profile is { } profile && treeProfiles.TryGetValue(profile.Id, out TreeNode? node))
            {
                if (_groups.SelectedNode?.Tag is not Profile current || current.Id != profile.Id)
                {
                    if (!_selectingFromTree)
                    {
                        _treeSelection.Clear();
                        _treeSelectionAnchor = null;
                        _groups.Invalidate();
                    }
                    _groups.SelectedNode = node;
                    node.EnsureVisible();
                }
            }
            else if (_groups.SelectedNode?.Tag is Profile)
            {
                _groups.SelectedNode = SelectedGroup is { } path ? _groupNodes.GetValueOrDefault(path, _groups.Nodes[0])
                    : _groups.Nodes[0];
            }
        }
        finally { _synchronizingSelection = false; }
        UpdateProfileActions();
    }

    private IReadOnlyList<ConnectionEntry> BuildEntries()
    {
        string? group = SelectedGroup;
        bool connectedOnly = _filters.SelectedIndex == 3;
        var sessions = _tiles.Where(tile => tile.IsAlive && (!connectedOnly || tile.IsConnected)).ToLookup(tile => tile.ProfileId);
        var connected = connectedOnly ? sessions.Where(matches => matches.Key.HasValue).Select(matches => matches.Key!.Value).ToHashSet() : null;
        connected?.UnionWith(_lanViewers.Where(pair => pair.Value.Sharing).Select(pair => pair.Key));
        var profiles = ProfileSearch.Filter(_profiles.Where(profile => MatchesCatalogGroup(profile.Group, group)), _query.Text, null, _filters.SelectedIndex == 1,
            _filters.SelectedIndex == 2, connected);
        var entries = profiles.SelectMany(profile => sessions[profile.Id].DefaultIfEmpty(),
            WithSharingStatus).ToList();
        bool allowUnregistered = MatchesCatalogGroup("", group) && _filters.SelectedIndex is 0 or 3;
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
        return SortEntries(entries);
    }

    private async Task RefreshReachabilityAsync()
    {
        if (_checkingReachability || _closing)
            return;
        _checkingReachability = true;
        try
        {
            await _reachability.RefreshAsync(_profiles.Select(profile => profile.ProbeEndpoint).ToArray());
            if (_closing || IsDisposed || !IsHandleCreated) return;
            // A modal loop can end before the network probe. Update the catalog on its owner thread.
            if (InvokeRequired)
                await InvokeAsync(RefreshAfterProbe);
            else
                RefreshAfterProbe();
        }
        catch (InvalidOperationException) when (_closing || IsDisposed || !IsHandleCreated)
        {
            // The window was destroyed while dispatching the probe result.
        }
        finally
        {
            _checkingReachability = false;
        }
    }

    private void RefreshAfterProbe()
    {
        if (_closing || IsDisposed || !IsHandleCreated) return;
        _localTarget = new();
        if (_catalogSortColumn is "ip" or "ping" or "status") RefreshCatalog();
        UpdateConnectionBorders();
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
        foreach (var (id, node) in _profileNodes.Concat(_allProfileNodes))
        {
            string status = SharedView(id)?.WaitingForReconnect == true ? "再接続待ち" :
                connected.Contains(id) || SharedView(id)?.Sharing == true ? "接続中"
                : GetConnectionBorder(false, (Profile)node.Tag!) == Color.Firebrick ? "到達不可" : "未接続";
            var profile = (Profile)node.Tag!;
            string label = IsLocalTarget(profile) ? $"【自端末】{profile.Name}" : profile.Name;
            if (node.Text != label) node.Text = label;
            else if (node.ImageKey == status)
                continue;
            node.ImageKey = node.SelectedImageKey = status;
            node.ToolTipText = $"{node.Text} · {status} · {node.Parent!.ToolTipText}";
        }
    }

    private Color GetConnectionBorder(ConnectionEntry entry) => GetConnectionBorder(entry.IsConnected, entry.Target);

    private static Color GroupStatusColor(string status) => status switch
    {
        "接続中" => Color.LightGreen,
        "再接続待ち" => Color.LightSkyBlue,
        "到達不可" => Color.FromArgb(255, 155, 155),
        _ => Color.LightGray
    };

    private sealed class GroupTree : TreeView
    {
        internal bool CompactNames => Width <= LogicalToDeviceUnits(112);
        internal int GroupNameLeft => LogicalToDeviceUnits(14);
        internal int DeviceNameLeft => LogicalToDeviceUnits(CompactNames ? 4 : 14);

        internal bool IsExpanderHit(TreeNode node, int x) => x >= 0 && x < GroupNameLeft && node.Nodes.Count > 0;

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            UpdateRowHeight();
        }

        protected override void OnFontChanged(EventArgs e)
        {
            base.OnFontChanged(e);
            UpdateRowHeight();
        }

        protected override void OnDpiChangedAfterParent(EventArgs e)
        {
            base.OnDpiChangedAfterParent(e);
            UpdateRowHeight();
        }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            Invalidate();
        }

        private void UpdateRowHeight() => ItemHeight = Font.Height + LogicalToDeviceUnits(3);

        protected override CreateParams CreateParams
        {
            get
            {
                const int noHorizontalScroll = 0x8000; // TVS_NOHSCROLL
                var parameters = base.CreateParams;
                parameters.Style |= noHorizontalScroll;
                return parameters;
            }
        }

        protected override void WndProc(ref Message m)
        {
            const int leftButtonDown = 0x0201;
            const int leftButtonDoubleClick = 0x0203;
            if (m.Msg is leftButtonDown or leftButtonDoubleClick)
            {
                int position = unchecked((int)m.LParam);
                int x = unchecked((short)position);
                int y = unchecked((short)(position >> 16));
                if (x >= 0 && x < GroupNameLeft && GetNodeAt(x, y) is { } node && IsExpanderHit(node, x))
                {
                    if (m.Msg == leftButtonDown) node.Toggle();
                    return;
                }
            }
            base.WndProc(ref m);
        }
    }

    private Color GetConnectionBorder(bool connected, Profile? target)
    {
        Reachability reachability = !connected && target is not null
            ? _reachability.Get(target.ProbeEndpoint.Host, target.ProbeEndpoint.Port)
            : Reachability.Unknown;
        return ConnectionBorder.Get(connected, reachability);
    }

    private void RefreshStatus()
    {
        _catalogCount.Text = $"{_entries.Count:N0} 件 / 登録 {_profiles.Count:N0} 件";
        _status.Text = "";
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

    private HashSet<Guid> SelectedCatalogProfileIds() => _catalog.SelectedRows.Cast<DataGridViewRow>()
        .Where(row => row.Index >= 0 && row.Index < _entries.Count)
        .Select(row => _entries[row.Index].Profile)
        .OfType<Profile>()
        .Select(profile => profile.Id)
        .ToHashSet();

    private void UpdateProfileActions()
    {
        ConnectionEntry? entry = SelectedEntry();
        Profile? profile = entry?.Profile;
        var (managed, external) = GetSelectedConnection(entry);
        var shared = profile is null ? null : SharedView(profile.Id);
        bool hasSession = managed is not null || external is not null || shared is not null;
        bool stopRetry = managed?.IsAutomaticReconnectPending == true;
        _editButton.Enabled = profile is not null;
        var (name, icon) = managed?.IsAwaitingCredentials == true ? ("中止", ToolbarIcon.StopReconnect) :
            stopRetry ? (SessionWindow.StopReconnectCommand, ToolbarIcon.StopReconnect) :
            shared?.WaitingForReconnect == true ? ("待機を終了", ToolbarIcon.Disconnect) :
            hasSession ? ("切断", ToolbarIcon.Disconnect) : ("接続", ToolbarIcon.Connect);
        _connectButton.SetCommand(name, icon, _toolbarHint);
        _connectButton.Enabled = shared?.Leaving != true &&
            (hasSession || (profile is not null && !_launchingOfficial.ContainsKey(Endpoint(profile))));
        _reconnectButton.SetCommand(managed?.IsAwaitingCredentials == true ? SessionWindow.CredentialRetryCommand : "再接続",
            ToolbarIcon.Reconnect, _toolbarHint);
        _reconnectButton.Enabled = shared?.WaitingForReconnect == true ||
            !stopRetry && (managed is not null || (external is not null && profile is not null));
    }

    private void WithProfile(Action<Profile> action)
    {
        if (SelectedProfile() is Profile profile)
            action(profile);
    }

    private void EditSelection()
    {
        if (!_showingTabs && _browseView == WorkspaceView.Catalog)
        {
            HashSet<Guid> selected = SelectedCatalogProfileIds();
            if (selected.Count > 1)
            {
                EditProfiles(selected);
                return;
            }
        }
        WithProfile(EditProfile);
    }

    private void EditProfiles(HashSet<Guid> selected)
    {
        if (_loadError is not null || _profiles.Count < 2)
            return;
        IReadOnlyList<ResolutionPreset> resolutions;
        IReadOnlyList<string>? order = null;
        IReadOnlyDictionary<ResolutionPreset, string>? labels = null;
        IReadOnlyList<ResolutionPreset>? allChoices = null;
        try { (resolutions, order, labels) = _resolutions.GetSelection(out allChoices); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            ShowFailure($"登録した解像度を読み込めません。{ex.Message}");
            resolutions = new ResolutionPresetStore().List();
        }
        var candidates = _profiles.OrderByDescending(profile => selected.Contains(profile.Id))
            .ThenBy(profile => profile.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
        var editor = new BulkProfileEditor(candidates, selected, resolutions, Save, order, labels, allChoices);
        SettingsWindow.Show(this, editor, _ => { });

        string? Save(HashSet<Guid> targets, Func<Profile, Profile> apply)
        {
            if (_profiles.Count(profile => targets.Contains(profile.Id)) != targets.Count)
                return "対象の接続先が変更されました。対象を選び直してください。";
            List<Profile> updated = _profiles.Select(profile => targets.Contains(profile.Id) ? apply(profile) : profile).ToList();
            if (!SaveCatalog(updated))
                return _catalogSaveError ?? "接続先を保存できませんでした。";
            _status.Text = $"{targets.Count:N0} 件の次回接続設定を保存しました。";
            return null;
        }
    }

    private void EditProfile(Profile profile) => OpenProfileEditor(profile, null);

    private void OpenProfileEditor(Profile profile, SessionWindow? failed)
    {
        if (_loadError is not null)
            return;
        Profile? original = _profiles.Find(item => item.Id == profile.Id);
        var editor = new ProfileEditor(profile, failed is null && IsProfileInUse(profile.Id), value =>
        {
            if (failed is not null && (!failed.CanEditFailedTarget || FindManaged(profile) != failed))
                return "接続状態が変わりました。設定を開き直してください。";
            Profile? current = _profiles.Find(item => item.Id == profile.Id);
            if (current is null ? original is not null : current with { LastConnectedAt = original?.LastConnectedAt, LastWindowDetached = original?.LastWindowDetached, LastMethod = original?.LastMethod ?? default } != original)
                return "編集中に接続先の設定が変更されました。設定を開き直してください。";
            if (!SaveProfile(value with
            {
                LastConnectedAt = current?.LastConnectedAt ?? value.LastConnectedAt,
                LastWindowDetached = current?.LastWindowDetached,
                LastMethod = current is not null && SameRegistration(current, value) ? current.LastMethod : default
            }))
                return _catalogSaveError ?? "接続先を保存できませんでした。";
            if (failed is not null && !MatchesRegistration(failed, value))
                failed.OnRegistrationChanged();
            return null;
        }, isNew: original is null, globalClipboard: _global.Clipboard, resolutions: _resolutions, passwords: _passwords,
            enterCredentials: original is null ? null : owner => OpenWithNewCredentialsAsync(profile, owner));
        SettingsWindow.Show(failed?.PlacementOwner ?? this, editor, _ => { });
    }

    private void DuplicateProfile(Profile profile)
    {
        string name = ProfileClipboard.AvailableDuplicateName(profile.Name, _profiles.Select(item => item.Name), _profiles.Count + 2)!;
        EditProfile(profile with { Id = Guid.NewGuid(), Name = name, LastConnectedAt = null, LastWindowDetached = null, LastMethod = default });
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
            ShowFailure("接続処理が終わってから削除してください。");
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
            SharedView(profile.Id)?.EndReturn();
            foreach (var tile in _tiles.Where(t => t.ProfileId == profile.Id && t.Managed is null).ToArray())
                if (!await CloseExternalAsync(tile)) return;
            if (_active.TryGetValue(profile.Id, out var managed))
            {
                if (TransferGuard.Ask(this, [managed], "切断して削除") == false) return;
                managed.DisconnectAndClose();
                if (!managed.IsDisposed) return;
            }
            if (!_closing && SaveCatalog(_profiles.Where(item => item.Id != profile.Id).ToList()))
            {
                _status.Text = $"「{profile.Name}」を削除しました。";
                try { _passwords.Delete(profile.Id); }
                catch (Win32Exception ex)
                {
                    ShowFailure($"「{profile.Name}」の登録は削除しました。保存したパスワードを削除できませんでした。{ex.Message}");
                }
            }
        }
        finally { _opening.Remove(endpoint); }
    }

    private bool IsProfileInUse(Guid id) => SharedView(id) is not null || _active.ContainsKey(id) || _tiles.Any(tile => tile.ProfileId == id);

    private bool SaveCatalog(List<Profile> profiles, Guid? selected = null, bool reportSuccess = true)
    {
        if (_loadError is not null)
            return false;
        try
        {
            if (_globalLoadFailure is null && profiles.Any(profile => profile.Group.Contains('/')) &&
                (!File.Exists(_globalStore.FilePath) || _globalStore.Load().LegacyNestedGroups is null))
                _globalStore.Save(_global);
            _store.Save(profiles);
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            _catalogSaveError = $"接続先を保存できませんでした。{ex.Message}";
            _storageStatus = _catalogSaveError;
            ShowFailure(_catalogSaveError);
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
        _status.Text = $"{added.Count:N0} 件を登録しました。";
        if (failed.Count > 0)
        {
            string message = $"{added.Count:N0} 件を登録しました。{failed.Count:N0} 件の読み込みに失敗しました。" +
                $"\n\n{string.Join(Environment.NewLine, failed.Take(2))}";
            ShowFailure(message);
            using var notice = new NoticeDialog(message);
            notice.ShowDialog(this);
        }
    }

    private MonitorSelection DefaultMonitors()
    {
        if (_global.NewConnectionEngine == "External") return new(MonitorMode.All);
        if (_global.NewConnectionEngine != "IronRDP") return default;
        var size = _global.NewConnectionOptions ?? SessionOptions.Default;
        return new(MonitorMode.EmbeddedDual, Layout: new(
            [new(0, 0, new(size.Width, size.Height), size.LockAspectRatio)], [Screen.FromControl(this).DeviceName]));
    }

    private void ShowAddCommands(Control anchor)
    {
        var menu = NewMenu();
        menu.ShowItemToolTips = true;
        menu.Items.Add("新規", null, (_, _) => EditProfile(new Profile
        {
            Group = SelectedGroup ?? "",
            Monitors = DefaultMonitors(),
            Options = _global.NewConnectionOptions ?? SessionOptions.Default
        })).Enabled = _loadError is null;
        menu.Items.Add("複製", null, (_, _) => WithProfile(DuplicateProfile)).Enabled = SelectedProfile() is not null;
        AddProfileClipboardCommands(menu, _catalog.Visible ? _catalog : _board, SelectedProfile());
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(new ToolStripMenuItem("RDP取込", null, async (_, _) => await AttachExternalAsync())
        {
            ToolTipText = "標準RDPから接続設定を読み取って登録する", Enabled = _loadError is null
        });
        menu.Items.Add("RDPファイル登録", null, (_, _) => Import()).Enabled = _loadError is null;
        menu.Items.Add("CSV一括取込", null, (_, _) => ImportCsv()).Enabled = _loadError is null;
        menu.Items.Add("RDCManファイル取込", null, (_, _) => ImportRdg()).Enabled = _loadError is null;
        menu.Show(anchor, new Point(0, anchor.Height));
    }

    private void ImportCsv() => ImportMany("CSV一括取込", "CSV",
        "host（必須）、name、port、username、group、tags", CsvProfileImport.Read);

    private void ImportRdg() => ImportMany("RDCManファイル取込", "RDG",
        "RDCMan の .rdg ファイル", RdgProfileImport.Read, previewEntries: true);

    private void ImportMany(string title, string format, string instruction, Func<string, CsvProfileImportResult> read,
        bool previewEntries = false)
    {
        using var editor = new DataPathEditor(title, "読み込む", "", instruction,
            hintLabel: previewEntries ? "ファイル形式" : "CSVの列");
        if (editor.ShowDialog(this) != DialogResult.OK)
            return;
        try
        {
            var pending = read(editor.SelectedPath);
            var existing = _profiles.Select(ImportKey).ToHashSet();
            var skipped = new List<Profile>();
            var additions = new List<Profile>();
            foreach (var profile in pending.Profiles)
                (existing.Add(ImportKey(profile)) ? additions : skipped).Add(profile);
            int duplicates = skipped.Count;
            string report = $"登録対象 {additions.Count:N0} 件　既存・重複 {duplicates:N0} 件　無効 {pending.Problems.Count:N0} 件";
            string details = pending.Problems.Count == 0 ? report : $"{report}\n{string.Join('\n', pending.Problems.Take(previewEntries ? 20 : 2))}";
            if (previewEntries)
            {
                details += Preview("追加する接続先", additions) + Preview("重複として除外", skipped);
                details += "\n\n接続時のパスワード入力は Windows が行います。";
            }
            using var dialog = new NoticeDialog(additions.Count == 0 ? details : $"{details}\n\n接続先一覧へ追加しますか？",
                confirm: additions.Count > 0, workingArea: Screen.FromHandle(Handle).WorkingArea, defaultToCancel: additions.Count > 0);
            if (dialog.ShowDialog(this) == DialogResult.OK && additions.Count > 0 &&
                SaveCatalog(_profiles.Concat(additions).ToList(), additions[0].Id))
                _status.Text = $"{additions.Count:N0} 件の接続先を追加しました。";
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException or ArgumentException)
        {
            ShowFailure($"{format}を読み込めません。{ex.Message}");
        }

        static string Preview(string label, List<Profile> profiles)
        {
            const int limit = 50;
            if (profiles.Count == 0)
                return "";
            var lines = profiles.Take(limit).Select(profile => $"・{profile.Group}　{profile.Name}　{profile.Address}");
            string more = profiles.Count > limit ? $"\nほか {profiles.Count - limit:N0} 件" : "";
            return $"\n\n{label}\n{string.Join('\n', lines)}{more}";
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
            ShowFailure($"バックアップを保存できません。{ex.Message}");
        }
    }

    private bool CanRestoreCatalog() => !HasLanActivity && _opening.Count == 0 && _active.Count == 0 && _launchingOfficial.Count == 0 &&
        !_tiles.Any(tile => tile.Managed is null && tile.ProfileId.HasValue && tile.IsAlive);

    private void ApplyRestoredCatalog(IReadOnlyList<Profile> profiles)
    {
        if (_loadError is not null && _failureDetails == _loadError)
            DismissFailure();
        _loadError = null;
        _profiles.Clear();
        _profiles.AddRange(profiles);
        RefreshGroups();
        RefreshCatalog();
        ReportCatalogSaved();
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
            ShowFailure($"テンプレートを保存できません。{ex.Message}");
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
            ShowFailure($"テンプレートを読み込めません。{ex.Message}");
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
            ShowFailure($"テンプレートを削除できません。{ex.Message}");
        }
    }
}
