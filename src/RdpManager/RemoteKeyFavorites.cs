using RdpManager.Core;
using RdpManager.Recording;
using RdpManager.RemoteDesktop;
using RdpManager.Windows;

namespace RdpManager;

internal sealed class RemoteKeyFavoriteEditor : EditorForm
{
    private static readonly Keys[] AvailableKeys =
    [
        .. Enumerable.Range((int)Keys.A, 26).Select(value => (Keys)value),
        .. Enumerable.Range((int)Keys.D0, 10).Select(value => (Keys)value),
        .. Enumerable.Range((int)Keys.F1, 24).Select(value => (Keys)value),
        Keys.Enter, Keys.Tab, Keys.Escape, Keys.Space, Keys.Back, Keys.Insert, Keys.Delete,
        Keys.Home, Keys.End, Keys.PageUp, Keys.PageDown, Keys.Left, Keys.Right, Keys.Up, Keys.Down, Keys.Snapshot
    ];

    private readonly TextBox _name = new() { MaxLength = 60 };
    private readonly ComboBox _key = new() { DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly CheckBox _ctrl = Modifier("Ctrl");
    private readonly CheckBox _alt = Modifier("Alt");
    private readonly CheckBox _shift = Modifier("Shift");
    private readonly CheckBox _win = Modifier("Win");

    internal RemoteKeyFavoriteEditor() : base("キー送信のお気に入り", "登録")
    {
        _key.Items.AddRange(AvailableKeys.Select(key => new KeyChoice(key)).Cast<object>().ToArray());
        _key.SelectedIndex = 0;
        AddField("名前", _name);
        AddField("修飾キー", Ui.Row(_ctrl, _alt, _shift, _win));
        AddField("キー", _key);
    }

    internal RemoteKeyFavorite? Result { get; private set; }

    private static CheckBox Modifier(string text) => new() { Text = text, AutoSize = true };

    protected override void ReadValues()
    {
        string name = _name.Text.Trim();
        if (name.Length == 0 || _key.SelectedItem is not KeyChoice choice)
            throw new InvalidDataException("名前と送信するキーを指定してください。");
        RemoteKeyModifiers modifiers = (_ctrl.Checked ? RemoteKeyModifiers.Ctrl : 0) |
            (_alt.Checked ? RemoteKeyModifiers.Alt : 0) | (_shift.Checked ? RemoteKeyModifiers.Shift : 0) |
            (_win.Checked ? RemoteKeyModifiers.Win : 0);
        var favorite = new RemoteKeyFavorite(name, (int)choice.Key, modifiers);
        _ = Chord(favorite);
        Result = favorite;
    }

    internal static KeyboardScan[] Chord(RemoteKeyFavorite favorite)
    {
        var result = new List<KeyboardScan>();
        if (favorite.Modifiers.HasFlag(RemoteKeyModifiers.Ctrl)) result.Add(new(Keys.LControlKey, 0x1d));
        if (favorite.Modifiers.HasFlag(RemoteKeyModifiers.Alt)) result.Add(new(Keys.LMenu, 0x38));
        if (favorite.Modifiers.HasFlag(RemoteKeyModifiers.Shift)) result.Add(new(Keys.LShiftKey, 0x2a));
        if (favorite.Modifiers.HasFlag(RemoteKeyModifiers.Win)) result.Add(new(Keys.LWin, 0x15b));
        result.Add(NativeInput.ScanFor((Keys)favorite.Key));
        return [..result];
    }

    internal static RemoteShortcut? Builtin(RemoteKeyFavorite favorite) => ((Keys)favorite.Key, favorite.Modifiers) switch
    {
        (Keys.Delete, RemoteKeyModifiers.Ctrl | RemoteKeyModifiers.Alt) => RemoteShortcut.SecureAttention,
        (Keys.Tab, RemoteKeyModifiers.Alt) => RemoteShortcut.SwitchApps,
        (Keys.Snapshot, RemoteKeyModifiers.Alt) => RemoteShortcut.CopyActiveWindow,
        (Keys.S, RemoteKeyModifiers.Win | RemoteKeyModifiers.Shift) => RemoteShortcut.SnipRegion,
        _ => null
    };

    private sealed record KeyChoice(Keys Key)
    {
        public override string ToString() => Key switch
        {
            >= Keys.D0 and <= Keys.D9 => ((int)(Key - Keys.D0)).ToString(),
            Keys.Snapshot => "PrintScreen",
            Keys.Back => "Backspace",
            _ => Key.ToString()
        };
    }
}

internal sealed partial class SessionWindow
{
    private void ConfigureRemoteKeyFavorites(Action<RemoteKeyFavorite[]>? save)
    {
        if (save is null) return;
        var favorites = new ToolStripMenuItem("お気に入り");
        _keyMenu.Items.Add(new ToolStripSeparator());
        _keyMenu.Items.Add(favorites);
        _keyMenu.Opening += (_, _) =>
        {
            foreach (ToolStripItem old in favorites.DropDownItems.Cast<ToolStripItem>().ToArray())
                old.Dispose();
            var current = _preferences().RemoteKeyFavorites ?? [];
            foreach (RemoteKeyFavorite favorite in current)
            {
                favorites.DropDownItems.Add(favorite.Name.Replace("&", "&&"), null, (_, _) =>
                {
                    try
                    {
                        RemoteShortcut? builtin = RemoteKeyFavoriteEditor.Builtin(favorite);
                        SendShortcut(favorite.Name, builtin, builtin is null ? RemoteKeyFavoriteEditor.Chord(favorite) : null);
                    }
                    catch (Exception ex) when (RecordingSegment.Expected(ex)) { ReportError(ex.Message); }
                });
            }
            if (current.Length != 0) favorites.DropDownItems.Add(new ToolStripSeparator());
            favorites.DropDownItems.Add("登録…", null, async (_, _) =>
            {
                using var dialog = new RemoteKeyFavoriteEditor();
                if (await SettingsWindow.ShowAsync(_presentation.FindForm() ?? this, dialog, (_keyButton as ToolbarButton)?.CommandAnchor ?? _keyButton) != DialogResult.OK ||
                    IsDisposed || dialog.Result is not { } favorite) return;
                try
                {
                    var latest = _preferences().RemoteKeyFavorites ?? [];
                    save([.. latest.Where(item => !item.Name.Equals(favorite.Name, StringComparison.OrdinalIgnoreCase)), favorite]);
                }
                catch (Exception ex) when (RecordingSegment.Expected(ex)) { ReportError(ex.Message); }
            });
            if (current.Length == 0) return;
            var remove = new ToolStripMenuItem("削除");
            foreach (RemoteKeyFavorite favorite in current)
                remove.DropDownItems.Add(favorite.Name.Replace("&", "&&"), null, (_, _) =>
                {
                    try { save((_preferences().RemoteKeyFavorites ?? []).Where(item => item != favorite).ToArray()); }
                    catch (Exception ex) when (RecordingSegment.Expected(ex)) { ReportError(ex.Message); }
                });
            favorites.DropDownItems.Add(remove);
        };
    }
}
