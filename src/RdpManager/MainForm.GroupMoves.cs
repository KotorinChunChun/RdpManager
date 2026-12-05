using RdpManager.Core;

namespace RdpManager;

internal sealed partial class MainForm
{
    private TreeNode? _allGroupNode;
    private bool _selectingFromTree;
    private readonly Dictionary<Guid, TreeNode> _allProfileNodes = [];
    private readonly HashSet<Guid> _treeSelection = [];
    private TreeNode? _treeSelectionAnchor;
    private Dictionary<Guid, string>? _lastGroupMove;
    private readonly Panel _groupMoveNotice = new() { Dock = DockStyle.Fill, AutoSize = true, Visible = false };
    private readonly Label _groupMoveLabel = Ui.Label("");

    private static bool MatchesCatalogGroup(string candidate, string? filter) =>
        filter is null || string.Equals(candidate, filter, StringComparison.OrdinalIgnoreCase);

    private static string GroupDisplayName(string group) => group.Length == 0 ? "グループ未設定" : group;

    private string[] GroupNames() => _profiles.Select(profile => profile.Group).Concat(_global.GroupDefaults?.Keys.AsEnumerable() ?? [])
        .Where(group => group.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.CurrentCultureIgnoreCase).ToArray();

    private Control CreateGroupMoveNotice()
    {
        var row = Ui.Row(_groupMoveLabel, Ui.Button("元に戻す", (_, _) => UndoGroupMove()),
            Ui.Button("閉じる", (_, _) => _groupMoveNotice.Hide()));
        row.Dock = DockStyle.Top;
        _groupMoveNotice.Controls.Add(row);
        return _groupMoveNotice;
    }

    private void UpdateTreeSelection(TreeNode node, Keys modifier)
    {
        if (node.Tag is not Profile profile) return;
        if ((modifier & Keys.Shift) != 0 && _treeSelectionAnchor is { TreeView: not null } anchor &&
            anchor.IsVisible && node.IsVisible)
        {
            if ((modifier & Keys.Control) == 0) _treeSelection.Clear();
            if (anchor.Bounds.Top > node.Bounds.Top) (anchor, node) = (node, anchor);
            for (TreeNode? current = anchor; current is not null; current = current.NextVisibleNode)
            {
                if (current.Tag is Profile entry) _treeSelection.Add(entry.Id);
                if (current == node) break;
            }
        }
        else
        {
            if ((modifier & Keys.Control) == 0) _treeSelection.Clear();
            if (!_treeSelection.Add(profile.Id)) _treeSelection.Remove(profile.Id);
            _treeSelectionAnchor = node;
        }
        _groups.Invalidate();
    }

    private void AddGroupMoveCommand(ContextMenuStrip menu, Control owner, Profile profile)
    {
        HashSet<Guid> ids = owner == _groups && _treeSelection.Contains(profile.Id) ? [.. _treeSelection]
            : owner == _catalog && SelectedCatalogProfileIds() is { Count: > 1 } selected && selected.Contains(profile.Id)
                ? selected : [profile.Id];
        var targets = _profiles.Where(item => ids.Contains(item.Id)).ToArray();
        menu.Items.Add("所属グループを変更", null, (_, _) => ShowGroupMove(targets)).Enabled =
            targets.Length > 0 && _loadError is null;
    }

    private bool ShowGroupMove(Profile[] targets, string? initial = null)
    {
        using var editor = new GroupMoveEditor(targets.Length, GroupNames(), initial,
            group => GroupChanges(targets, group), group => CommitGroupMove(targets, group));
        return editor.ShowDialog(this) == DialogResult.OK;
    }

    private string GroupChanges(Profile[] targets, string destination)
    {
        var changed = new HashSet<string>();
        int changedCount = 0;
        foreach (var target in targets)
        {
            var before = EffectiveConnection(target);
            var after = EffectiveConnection(target with { Group = destination });
            var previous = before.Profile.Options;
            var next = after.Profile.Options;
            bool different = false;
            Add("解像度", before.AutomaticResolution != after.AutomaticResolution ||
                !before.AutomaticResolution && (previous.Width != next.Width || previous.Height != next.Height ||
                    previous.LockAspectRatio != next.LockAspectRatio));
            Add("マイク", previous.Microphone.Id != next.Microphone.Id);
            Add("スピーカー", previous.Speaker.Id != next.Speaker.Id || previous.RemoteSpeaker?.Id != next.RemoteSpeaker?.Id);
            Add("拡大・縮小", previous.ShrinkToFit != next.ShrinkToFit || previous.EnlargeToFit != next.EnlargeToFit);
            Add("クリップボード", Clipboard(before.Profile) != Clipboard(after.Profile));
            if (different) changedCount++;

            void Add(string label, bool applies)
            {
                if (!applies) return;
                different = true;
                changed.Add(label);
            }
        }
        return changedCount == 0 ? "" :
            $"{targets.Length:N0}台中{changedCount:N0}台は、次回接続から {string.Join("、", changed)} が変わります。";

        ClipboardMode Clipboard(Profile profile) =>
            SessionWindow.ResolveClipboardMode(profile.Clipboard ?? _global.Clipboard, profile.AutomaticClipboard);
    }

    private string? CommitGroupMove(Profile[] targets, string destination)
    {
        var ids = targets.Select(profile => profile.Id).ToHashSet();
        var originals = _profiles.Where(profile => ids.Contains(profile.Id) && !MatchesCatalogGroup(profile.Group, destination))
            .ToDictionary(profile => profile.Id, profile => profile.Group);
        if (originals.Count == 0) return null;
        string? filter = SelectedGroup;
        if (filter is not null && originals.Values.Any(group => MatchesCatalogGroup(group, filter)))
            SelectedGroup = destination;
        if (!SaveCatalog(_profiles.Select(profile => originals.ContainsKey(profile.Id) ? profile with { Group = destination } : profile).ToList(),
            originals.Count == 1 ? originals.Keys.Single() : null))
        {
            SelectedGroup = filter;
            return _catalogSaveError ?? "接続先を保存できませんでした。";
        }
        _lastGroupMove = originals;
        _groupMoveLabel.Text = $"{originals.Count:N0}台を「{GroupDisplayName(destination)}」へ移動しました。";
        _groupMoveNotice.Show();
        return null;
    }

    private void UndoGroupMove()
    {
        if (_lastGroupMove is not { } originals) return;
        if (!SaveCatalog(_profiles.Select(profile => originals.TryGetValue(profile.Id, out string? group)
            ? profile with { Group = group } : profile).ToList())) return;
        _lastGroupMove = null;
        _groupMoveNotice.Hide();
    }
}
