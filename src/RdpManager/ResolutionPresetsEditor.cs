using RdpManager.Core;

namespace RdpManager;

internal sealed class ResolutionPresetsEditor : EditorForm
{
    private readonly ResolutionPresetStore _store;
    private readonly List<ResolutionPreset> _choices;
    private readonly List<string> _groups;
    private readonly AspectResolutionFields _dimensions = new(ComparisonDefault, locked: true);
    private readonly Button _applyCandidate;
    private ResolutionPreset _loadedSize;
    private string _loadedName = "";
    private bool _refreshingList;
    private readonly Button _up;
    private readonly Button _down;
    private static readonly ResolutionPreset ComparisonDefault = new(1920, 1080);
    private readonly HashSet<ResolutionPreset> _favorites;
    private readonly Dictionary<ResolutionPreset, string> _labels;
    private readonly TextBox _name = new() { Width = 142, AccessibleName = "補足名", PlaceholderText = "例 FHD", MaxLength = ResolutionPresetStore.LabelMaxLength };
    private readonly ComboBox _reference = new() { Width = 254, DropDownStyle = ComboBoxStyle.DropDownList, AccessibleName = "比較する解像度" };
    private readonly ResolutionComparisonPreview _preview = new();
    private readonly Label _selectionLegend = Ui.Label("");
    private readonly Label _referenceLegend = Ui.Label("");
    private readonly CheckBox _favoritesOnly = new() { Text = "候補にお気に入りだけ表示", AutoSize = true };
    private readonly ListBox _list = new()
    {
        Dock = DockStyle.Fill, Margin = new Padding(0, 0, 14, 0), Font = Ui.Body, IntegralHeight = false,
        DrawMode = DrawMode.OwnerDrawFixed, FormattingEnabled = true, AccessibleName = "登録した解像度"
    };
    private readonly Button _remove;
    private readonly Button _restore;
    private readonly Button _favorite;

    internal ResolutionPresetsEditor(ResolutionPresetStore store, IReadOnlyList<ResolutionPreset> choices)
        : base("解像度の候補", "候補を保存")
    {
        _store = store;
        _choices = choices.Distinct().ToList();
        _groups = store.ListGroups().ToList();
        _labels = new Dictionary<ResolutionPreset, string>(store.GetLabels());
        var (favorites, favoritesOnly) = store.GetFavorites();
        _favorites = favorites.ToHashSet();
        _favoritesOnly.Checked = favoritesOnly;
        _list.ItemHeight = Math.Max(_list.Font.Height + 5, 19);
        _list.DrawItem += DrawItem;
        _list.Format += (_, e) =>
        {
            if (e.ListItem is ResolutionPreset size)
                e.Value = (_favorites.Contains(size) ? "★ " : "") + size.WithLabel(_labels.GetValueOrDefault(size));
        };
        _applyCandidate = Ui.Button("適用", (_, _) => ApplyCandidate());
        _up = Ui.Button("上へ", (_, _) => MoveSelection(-1));
        _down = Ui.Button("下へ", (_, _) => MoveSelection(1));
        _remove = Ui.Button("削除", (_, _) => RemoveSelected());
        _favorite = Ui.Button("★ お気に入り", (_, _) => ToggleFavorite());
        _restore = Ui.Button("既定サイズを追加", (_, _) =>
        {
            _choices.AddRange(ResolutionPresetStore.DefaultSizes.Except(_choices).ToArray());
            RefreshList(_list.SelectedItem is ResolutionPreset size ? size : null);
        });
        _list.SelectedIndexChanged += (_, _) =>
        {
            if (_refreshingList) return;
            RefreshButtons();
            if (_list.SelectedItem is ResolutionPreset size)
                LoadDraft(size);
        };
        _dimensions.Changed += () =>
        {
            if (_name.Text == _loadedName)
                LoadDraftName(_dimensions.Size);
            UpdateDraftDisplay();
        };
        _reference.SelectedIndexChanged += (_, _) => RefreshComparison();
        _dimensions.Width.Width = _dimensions.Height.Width = 62;
        foreach (var button in new[] { _up, _down, _favorite, _remove })
            button.Width = 143;
        _restore.Width = 292;
        var edit = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill, AutoSize = true, Margin = Padding.Empty,
            FlowDirection = FlowDirection.TopDown, WrapContents = false
        };
        edit.Controls.AddRange([
            Ui.Row(_dimensions.Width, Ui.Label("×"), _dimensions.Height, _dimensions.Lock),
            Ui.Row(Ui.Label("補足名"), _name, _applyCandidate),
            Ui.Row(_up, _down), Ui.Row(_favorite, _remove), _restore, _favoritesOnly
        ]);
        var comparison = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill, AutoSize = true, Margin = Padding.Empty,
            FlowDirection = FlowDirection.TopDown, WrapContents = false
        };
        comparison.Controls.AddRange([
            Ui.Label("比較する解像度"), _reference, _preview, _selectionLegend, _referenceLegend
        ]);
        var column = Ui.Vertical(SizeType.AutoSize, SizeType.Percent, SizeType.AutoSize);
        column.Controls.Add(edit, 0, 0);
        column.Controls.Add(comparison, 0, 2);
        var commands = new Panel { Dock = DockStyle.Fill, Margin = Padding.Empty, AutoScroll = true,
            AutoScrollMinSize = new Size(0, edit.GetPreferredSize(Size.Empty).Height + comparison.GetPreferredSize(Size.Empty).Height) };
        column.Dock = DockStyle.Top;
        commands.Controls.Add(column);
        commands.Resize += (_, _) => column.Height = Math.Max(commands.ClientSize.Height, commands.AutoScrollMinSize.Height);
        _selectionLegend.ForeColor = ResolutionComparisonPreview.SelectionColor;
        _referenceLegend.ForeColor = ResolutionComparisonPreview.ReferenceColor;
        var content = new TableLayoutPanel { ColumnCount = 2, RowCount = 1, Dock = DockStyle.Fill, Margin = Padding.Empty };
        content.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        content.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 324));
        content.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        content.Controls.Add(_list, 0, 0);
        content.Controls.Add(commands, 1, 0);
        UseResizableContent(content, new Size(920, 840), new Size(640, 360));
        LoadDraft(_choices.Count > 0 ? _choices[0] : ComparisonDefault);
        RefreshList(_choices.Count > 0 ? _choices[0] : null);
    }

    private void LoadDraft(ResolutionPreset size)
    {
        _dimensions.SetPreset(size);
        _loadedSize = size;
        LoadDraftName(size);
        UpdateDraftDisplay();
    }

    private void LoadDraftName(ResolutionPreset size)
    {
        _loadedName = _labels.GetValueOrDefault(size, "");
        _name.Text = _loadedName;
    }

    private void UpdateDraftDisplay()
    {
        RefreshComparison();
    }

    private void ApplyCandidate()
    {
        ResolutionPreset size = _dimensions.Size;
        if (!_choices.Contains(size))
            _choices.Add(size);
        _labels[size] = _name.Text.Trim();
        ShowError("");
        LoadDraft(size);
        RefreshList(size);
    }

    private void RemoveSelected()
    {
        if (_list.SelectedItem is ResolutionPreset size)
        {
            int index = _list.SelectedIndex;
            _choices.Remove(size);
            _favorites.Remove(size);
            _labels.Remove(size);
            if (ResolutionPresetStore.DefaultLabels.TryGetValue(size, out string? defaultName))
                _labels[size] = defaultName;
            RefreshList();
            _list.SelectedIndex = Math.Min(index, _list.Items.Count - 1);
        }
    }

    private void ToggleFavorite()
    {
        if (_list.SelectedItem is not ResolutionPreset size)
            return;
        if (!_favorites.Add(size))
            _favorites.Remove(size);
        RefreshList(size);
    }

    private void RefreshList(object? selected = null)
    {
        object? previous = _list.SelectedItem;
        _refreshingList = true;
        _list.BeginUpdate();
        try
        {
            _list.Items.Clear();
            foreach (string group in _groups)
            {
                var sizes = _choices.Where(size => size.RatioGroup == group).ToArray();
                if (sizes.Length == 0) continue;
                _list.Items.Add(group);
                _list.Items.AddRange(sizes.Cast<object>().ToArray());
            }
            _list.SelectedItem = selected;
        }
        finally
        {
            _list.EndUpdate();
            _refreshingList = false;
        }
        if (!Equals(previous, selected) && selected is ResolutionPreset newSelection)
            LoadDraft(newSelection);
        RefreshButtons();
        _restore.Enabled = ResolutionPresetStore.DefaultSizes.Any(size => !_choices.Contains(size));
        object? reference = _reference.SelectedItem;
        _reference.BeginUpdate();
        _reference.Items.Clear();
        _reference.Items.AddRange(_choices.Prepend(ComparisonDefault).Distinct().Cast<object>().ToArray());
        _reference.SelectedItem = reference is ResolutionPreset preset && _reference.Items.Contains(preset) ? preset : ComparisonDefault;
        _reference.EndUpdate();
        UpdateDraftDisplay();
    }

    private void RefreshComparison()
    {
        if (_reference.SelectedItem is not ResolutionPreset reference)
            return;
        ResolutionPreset size = _dimensions.Size;
        _preview.ShowSizes(size, reference);
        string subject = Equals(_list.SelectedItem, size) ? "選択" : "入力";
        _selectionLegend.Text = $"━ {subject}　{size}";
        _referenceLegend.Text = $"┄ 比較　{reference}";
    }

    private void RefreshButtons()
    {
        _remove.Enabled = _favorite.Enabled = _list.SelectedItem is ResolutionPreset;
        _up.Enabled = CanMove(-1);
        _down.Enabled = CanMove(1);
        _favorite.Text = _list.SelectedItem is ResolutionPreset size && _favorites.Contains(size)
            ? "★ お気に入り解除" : "★ お気に入り";
    }

    private object[] Peers(object item) => item is ResolutionPreset size
        ? _choices.Where(choice => choice.RatioGroup == size.RatioGroup).Cast<object>().ToArray()
        : _groups.Where(group => _choices.Any(choice => choice.RatioGroup == group)).Cast<object>().ToArray();

    private bool CanMove(int step)
    {
        if (_list.SelectedItem is not { } item) return false;
        object[] peers = Peers(item);
        return (uint)(Array.IndexOf(peers, item) + step) < (uint)peers.Length;
    }

    private void MoveSelection(int step)
    {
        if (!CanMove(step) || _list.SelectedItem is not { } item) return;
        object[] peers = Peers(item);
        object neighbor = peers[Array.IndexOf(peers, item) + step];
        if (item is ResolutionPreset size && neighbor is ResolutionPreset otherSize)
        {
            int from = _choices.IndexOf(size), to = _choices.IndexOf(otherSize);
            (_choices[from], _choices[to]) = (_choices[to], _choices[from]);
        }
        else if (item is string group && neighbor is string otherGroup)
        {
            int from = _groups.IndexOf(group), to = _groups.IndexOf(otherGroup);
            (_groups[from], _groups[to]) = (_groups[to], _groups[from]);
        }
        RefreshList(item);
    }

    private void DrawItem(object? sender, DrawItemEventArgs e)
    {
        if (e.Index < 0) return;
        e.DrawBackground();
        object item = _list.Items[e.Index];
        bool selected = e.State.HasFlag(DrawItemState.Selected);
        if (item is ResolutionPreset size)
        {
            const TextFormatFlags flags = TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix |
                TextFormatFlags.EndEllipsis | TextFormatFlags.SingleLine;
            Color color = selected ? SystemColors.HighlightText : Ui.Ink;
            int width = LogicalToDeviceUnits(25);
            var cell = e.Bounds with { Width = width };
            if (_favorites.Contains(size))
                TextRenderer.DrawText(e.Graphics, "★", Ui.Body, cell, color, flags);
            cell.X += width;
            cell.Width = TextRenderer.MeasureText(e.Graphics, "8192 × 8192", Ui.Body).Width + LogicalToDeviceUnits(8);
            TextRenderer.DrawText(e.Graphics, size.ToString(), Ui.Body, cell, color, flags);
            cell.X += cell.Width;
            cell.Width = Math.Max(0, e.Bounds.Right - cell.X);
            if (cell.Width > 0 && _labels.TryGetValue(size, out string? name))
                TextRenderer.DrawText(e.Graphics, name, Ui.Body, cell, color, flags);
        }
        else
        {
            if (!selected) e.Graphics.FillRectangle(SystemBrushes.Control, e.Bounds);
            TextRenderer.DrawText(e.Graphics, item.ToString(), Ui.Bold, e.Bounds,
                selected ? SystemColors.HighlightText : Ui.Ink, TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
            e.Graphics.DrawLine(SystemPens.ControlDark, e.Bounds.Left, e.Bounds.Bottom - 1, e.Bounds.Right, e.Bounds.Bottom - 1);
        }
        e.DrawFocusRectangle();
    }

    protected override void ReadValues()
    {
        ResolutionPreset size = _dimensions.Size;
        if (_choices.Contains(size))
            _labels[size] = _name.Text.Trim();
        else if (size != _loadedSize || _name.Text != _loadedName)
            throw new InvalidDataException("入力した解像度を「適用」してから保存してください。");
        _store.SaveOrderedChoices(_choices, _favorites, _favoritesOnly.Checked, _groups, _labels);
    }
}
