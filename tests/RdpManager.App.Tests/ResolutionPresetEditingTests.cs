using System.Reflection;
using RdpManager;
using RdpManager.Core;

internal static partial class Program
{
    private static void VerifyResolutionPresetEditing(string directory)
    {
        string path = Path.Combine(directory, "preset-editing.json");
        File.WriteAllText(path, """[{"width":1438,"height":900}]""");
        var store = new ResolutionPresetStore(path);
        var global = new GlobalPreferenceStore(Path.Combine(directory, "preset-global.json"));
        var builtIn = new ResolutionPreset(1440, 900);
        var legacy = new ResolutionPreset(1438, 900);
        var added = new ResolutionPreset(1234, 900);
        int saved = 0;
        using var quick = new QuickResolutionField(store, _ => { }, () => { }, _ => { });
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        quick.ShowCurrent(new ResolutionPreset(1024, 768));
        UseModal<GlobalSettingsEditor>(() =>
        {
            using var editor = new GlobalSettingsEditor(global, global.Load(), resolutions: store, resolutionsSaved: () =>
            {
                saved++;
                quick.RefreshChoices();
            });
            editor.ShowDialog();
        }, editor =>
        {
            Edit(form =>
            {
                var list = ControlOf<ListBox>(form);
                Require(list.Visible && list.Width > 300 && list.Height > 180 &&
                        form.ClientRectangle.Contains(form.RectangleToClient(list.RectangleToScreen(list.ClientRectangle))),
                    "The resolution list does not fill its row or fits outside the editor.");
                var restore = ButtonNamed(form, "既定サイズを追加");
                Require(list.Items.Contains(builtIn) && list.Items.Contains(legacy) && !restore.Enabled,
                    "The editor did not load the legacy custom choice and built-in sizes.");
                Remove(form, builtIn);
                Require(restore.Enabled, "Removing a default did not enable restoration.");
                ButtonNamed(form, "キャンセル").PerformClick();
            });
            Require(saved == 0 && store.List().Contains(builtIn), "Cancelling removed a saved preset.");

            Edit(form =>
            {
                var input = ControlOf<TextBox>(form);
                input.Text = "100×300";
                ButtonNamed(form, "追加").PerformClick();
                Require(Children(form).OfType<Label>().Any(label => label.Text.Contains("ピクセルで入力", StringComparison.Ordinal)),
                    "Invalid dimension input was not explained.");
                input.Text = "1234x900";
                ButtonNamed(form, "追加").PerformClick();
                input.Text = "1234×900";
                ButtonNamed(form, "追加").PerformClick();
                Remove(form, builtIn);
                Remove(form, legacy);
                ButtonNamed(form, "候補を保存").PerformClick();
            });
            var reloaded = new ResolutionPresetStore(path);
            Require(saved == 1 && reloaded.List().Count(size => size == added) == 1 &&
                    !reloaded.List().Contains(builtIn) && !reloaded.List().Contains(legacy) &&
                    quick.Input.Items.Contains(added) && !quick.Input.Items.Contains(builtIn),
                "The saved modifications were not reflected in the file and the active resolution picker.");
            quick.ShowCurrent(builtIn);
            typeof(ComboBox).GetMethod("OnDropDown", flags)!.Invoke(quick.Input, [EventArgs.Empty]);
            Require(Equals(quick.Input.SelectedItem, builtIn) && !reloaded.List().Contains(builtIn),
                "Deleting a preset changed the current resolution or registered it again.");

            Edit(form =>
            {
                ButtonNamed(form, "既定サイズを追加").PerformClick();
                ButtonNamed(form, "候補を保存").PerformClick();
            });
            Require(saved == 2 && reloaded.List().Contains(builtIn) && reloaded.List().Contains(added) &&
                    !reloaded.List().Contains(legacy) && !File.Exists(global.FilePath),
                "Restoring built-in sizes changed a custom choice or an unrelated preference.");
            Edit(form =>
            {
                ControlOf<ListBox>(form).SelectedItem = added;
                ButtonNamed(form, "★ お気に入り").PerformClick();
                Require(ControlOf<ListBox>(form).GetItemText(added)?.StartsWith("★", StringComparison.Ordinal) == true,
                    "The favorite was not marked in the list.");
                ControlOf<CheckBox>(form, control => control.Text == "候補にお気に入りだけ表示").Checked = true;
                ButtonNamed(form, "候補を保存").PerformClick();
            });
            Require(saved == 3 && reloaded.ListForSelection().SequenceEqual([added]) && reloaded.List().Contains(builtIn) &&
                quick.Input.Items.Contains(added) && quick.Input.Items.Contains("自動") &&
                quick.Input.Items.Contains(builtIn) && !quick.Input.Items.Contains(new ResolutionPreset(1920, 1080)),
                "Favorite filtering hid the current resolution or automatic choice, or discarded existing presets.");
            Edit(form =>
            {
                var list = ControlOf<ListBox>(form);
                list.SelectedItem = "16:9";
                ButtonNamed(form, "上へ").PerformClick();
                var firstSize = new ResolutionPreset(1366, 768);
                list.SelectedItem = firstSize;
                ButtonNamed(form, "上へ").PerformClick();
                ControlOf<CheckBox>(form, check => check.Text == "候補にお気に入りだけ表示").Checked = false;
                ButtonNamed(form, "候補を保存").PerformClick();
            });
            Require(reloaded.ListGroups()[0] == "16:9" && reloaded.List().First() == new ResolutionPreset(1366, 768) &&
                quick.Input.Items[1] is ResolutionPreset { Width: 1366, Height: 768 },
                "Saved group and item order did not reach the resolution picker.");
            ButtonNamed(editor, "キャンセル").PerformClick();

            void Edit(Action<ResolutionPresetsEditor> steps) =>
                UseModal<ResolutionPresetsEditor>(() => ButtonNamed(editor, "候補を編集").PerformClick(), steps);

            static void Remove(ResolutionPresetsEditor form, ResolutionPreset size)
            {
                ControlOf<ListBox>(form).SelectedItem = size;
                ButtonNamed(form, "削除").PerformClick();
            }
        });
        Console.WriteLine("PASS Shared resolution settings edit, cancel, reload and restore built-in choices.");
    }
}
