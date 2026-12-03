using RdpManager.Core;

namespace RdpManager;

internal sealed class ResolutionPresetsEditor : EditorForm
{
    private readonly ResolutionPresetStore _store;
    private readonly HashSet<ResolutionPreset> _choices;
    private readonly HashSet<ResolutionPreset> _favorites;
    private readonly CheckBox _favoritesOnly = new() { Text = "候補にお気に入りだけ表示", AutoSize = true };
    private readonly ListBox _list = new() { Height = 244, IntegralHeight = false, FormattingEnabled = true, AccessibleName = "登録した解像度" };
    private readonly TextBox _input = new() { Width = 164, PlaceholderText = "例 1920 × 1080", AccessibleName = "追加する解像度" };
    private readonly Button _remove;
    private readonly Button _restore;
    private readonly Button _favorite;

    internal ResolutionPresetsEditor(ResolutionPresetStore store, IReadOnlyList<ResolutionPreset> choices)
        : base("解像度の候補", "候補を保存")
    {
        _store = store;
        _choices = choices.ToHashSet();
        var (favorites, favoritesOnly) = store.GetFavorites();
        _favorites = favorites.ToHashSet();
        _favoritesOnly.Checked = favoritesOnly;
        _list.Format += (_, e) =>
        {
            if (e.ListItem is ResolutionPreset size)
                e.Value = _favorites.Contains(size) ? $"★ {size}" : size.ToString();
        };
        _remove = Ui.Button("削除", (_, _) => RemoveSelected());
        _favorite = Ui.Button("★ お気に入り", (_, _) => ToggleFavorite());
        _restore = Ui.Button("既定サイズを追加", (_, _) =>
        {
            _choices.UnionWith(ResolutionPresetStore.DefaultSizes);
            RefreshList(_list.SelectedItem is ResolutionPreset size ? size : null);
        });
        _list.SelectedIndexChanged += (_, _) => RefreshButtons();
        _input.KeyDown += (_, e) =>
        {
            if (e.KeyData == Keys.Enter)
            {
                e.SuppressKeyPress = true;
                AddSize();
            }
        };
        AddField("解像度", Ui.Row(_input, Ui.Button("追加", (_, _) => AddSize())));
        AddField("候補", _list);
        AddField("", Ui.Row(_favorite, _remove, _restore));
        AddField("表示", _favoritesOnly);
        RefreshList();
    }

    private void AddSize()
    {
        if (!ResolutionPreset.TryParse(_input.Text, out ResolutionPreset size))
        {
            ShowError($"幅と高さを {SessionOptions.MinDimension}～{SessionOptions.MaxDimension} ピクセルで入力してください。");
            _input.Focus();
            return;
        }
        _choices.Add(size);
        _input.Clear();
        ShowError("");
        RefreshList(size);
    }

    private void RemoveSelected()
    {
        if (_list.SelectedItem is ResolutionPreset size)
        {
            int index = _list.SelectedIndex;
            _choices.Remove(size);
            _favorites.Remove(size);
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

    private void RefreshList(ResolutionPreset? selected = null)
    {
        _list.BeginUpdate();
        try
        {
            _list.Items.Clear();
            _list.Items.AddRange(_choices.OrderBy(size => size.Width).ThenBy(size => size.Height).Cast<object>().ToArray());
            _list.SelectedItem = selected;
        }
        finally
        {
            _list.EndUpdate();
        }
        RefreshButtons();
        _restore.Enabled = ResolutionPresetStore.DefaultSizes.Any(size => !_choices.Contains(size));
    }

    private void RefreshButtons()
    {
        _remove.Enabled = _favorite.Enabled = _list.SelectedIndex >= 0;
        _favorite.Text = _list.SelectedItem is ResolutionPreset size && _favorites.Contains(size)
            ? "★ お気に入り解除" : "★ お気に入り";
    }

    protected override void ReadValues()
    {
        if (!string.IsNullOrWhiteSpace(_input.Text))
            throw new InvalidDataException("入力した解像度を追加するか、入力を消してから保存してください。");
        _store.SaveChoices(_choices, _favorites, _favoritesOnly.Checked);
    }
}
