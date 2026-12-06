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
        var profileStore = new ProfileStore(Path.Combine(directory, "preset-profile.json"));
        var previousProfile = new Profile { Name = "候補編集の試験", Host = "fixture.invalid",
            Options = SessionOptions.Default with { Width = 1438, Height = 900, LockAspectRatio = false } };
        profileStore.Save([previousProfile]);
        var builtIn = new ResolutionPreset(1440, 900);
        var legacy = new ResolutionPreset(1438, 900);
        var added = new ResolutionPreset(1234, 900);
        var fhd = new ResolutionPreset(1920, 1080);
        var portrait = new ResolutionPreset(1080, 1920);
        var firstPreset = new ResolutionPreset(800, 600);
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
                RequireInsideEditor(form, list);
                var workingArea = Screen.FromControl(editor).WorkingArea;
                int scale(int logical) => logical * form.DeviceDpi / 96;
                Require(form.MaximizeBox && form.FormBorderStyle == FormBorderStyle.Sizable &&
                    workingArea.Contains(form.Bounds) && list.Width >= Math.Min(scale(460), workingArea.Width - scale(340)),
                    $"The enlarged editor cannot be resized or does not fit the owner monitor. Window {form.Bounds}, working area {workingArea}, list {list.Size}, scale {form.DeviceDpi}.");
                int visibleRows = list.ClientSize.Height / list.ItemHeight;
                int expectedRows = Math.Min(list.Items.Count, (Math.Min(scale(840), workingArea.Height) - scale(120)) / list.ItemHeight);
                Require(visibleRows >= expectedRows, "The enlarged editor still displays too few candidates.");
                Size original = form.Size;
                int listHeight = list.Height;
                form.Height -= scale(96);
                form.PerformLayout();
                Require(list.Height == listHeight - (original.Height - form.Height) && form.Height < original.Height,
                    "The list height did not follow the window height.");
                foreach (string action in new[] { "適用", "上へ", "既定サイズを追加", "候補を保存", "キャンセル" })
                    RequireInsideEditor(form, ButtonNamed(form, action));
                form.Size = original;
                var restore = ButtonNamed(form, "既定サイズを追加");
                var name = ControlOf<TextBox>(form, input => input.AccessibleName == "補足名");
                var reference = ControlOf<ComboBox>(form, input => input.AccessibleName == "比較する解像度");
                var preview = ControlOf<ResolutionComparisonPreview>(form);
                RequireInsideEditor(form, name);
                RequireInsideEditor(form, preview);
                var width = ControlOf<NumericUpDown>(form, input => input.AccessibleName == "横幅");
                var height = ControlOf<NumericUpDown>(form, input => input.AccessibleName == "高さ");
                var ratio = ControlOf<CheckBox>(form, input => input.Text == "縦横比を固定");
                var apply = ButtonNamed(form, "適用");
                var top = ButtonNamed(form, "上へ");
                var bottom = ButtonNamed(form, "下へ");
                Require(ReferenceEquals(height.Parent, ratio.Parent) && height.Right <= ratio.Left &&
                    ReferenceEquals(name.Parent, apply.Parent) && name.Right <= apply.Left &&
                    top.Width == bottom.Width && top.Top == bottom.Top &&
                    reference.PointToScreen(Point.Empty).Y > top.PointToScreen(Point.Empty).Y,
                    "Resolution commands and comparison area did not align in the right column.");
                list.SelectedItem = firstPreset;
                Require(width.Value == 800 && height.Value == 600 && name.Text == "SVGA",
                    "A selected preset did not populate all editing fields.");
                list.SelectedItem = portrait;
                Require(width.Value == 1080 && height.Value == 1920 && name.Text == "FHD" && Equals(reference.SelectedItem, fhd) &&
                    preview.AccessibleDescription?.Contains("選択 1080 × 1920、比較 1920 × 1080", StringComparison.Ordinal) == true,
                    "The editor did not show the legacy portrait name and default comparison.");
                var comparison = ResolutionComparisonPreview.Fit(new RectangleF(5, 7, 225, 180), portrait, fhd);
                Require(comparison.Selection.Location == comparison.Reference.Location &&
                    comparison.Selection.Width == comparison.Reference.Height &&
                    comparison.Selection.Height == comparison.Reference.Width &&
                    comparison.Selection.Height == 180 &&
                    comparison.Selection.Width < comparison.Reference.Width,
                    "The comparison does not align the outlines using one pixel scale.");
                using (var bitmap = new Bitmap(preview.Width, preview.Height))
                {
                    preview.DrawToBitmap(bitmap, new Rectangle(Point.Empty, bitmap.Size));
                    var colors = new HashSet<int>();
                    for (int y = 0; y < bitmap.Height; y++)
                        for (int x = 0; x < bitmap.Width; x++)
                            colors.Add(bitmap.GetPixel(x, y).ToArgb());
                    Require(colors.Contains(ResolutionComparisonPreview.SelectionColor.ToArgb()) &&
                        colors.Contains(ResolutionComparisonPreview.ReferenceColor.ToArgb()),
                        "The preview did not draw both outlines.");
                }
                reference.SelectedItem = builtIn;
                Require(preview.AccessibleDescription?.Contains("比較 1440 × 900", StringComparison.Ordinal) == true,
                    "Changing the reference did not update the comparison.");
                name.Text = "キャンセルする補足名";
                Require(list.GetItemText(portrait)?.Contains("FHD", StringComparison.Ordinal) == true,
                    "A draft name replaced a stored caption before it was applied.");
                ButtonNamed(form, "適用").PerformClick();
                Require(list.GetItemText(portrait)?.Contains(name.Text, StringComparison.Ordinal) == true,
                    "Applying a name did not update its row.");
                Require(list.Items.Contains(builtIn) && list.Items.Contains(legacy) && !restore.Enabled,
                    "The editor did not load the legacy custom choice and built-in sizes.");
                Remove(form, builtIn);
                Require(restore.Enabled, "Removing a default did not enable restoration.");
                ButtonNamed(form, "キャンセル").PerformClick();
            });
            Require(saved == 0 && store.List().Contains(builtIn) && store.GetLabels()[portrait] == "FHD",
                "Cancelling changed a saved preset or name.");

            Edit(form =>
            {
                var list = ControlOf<ListBox>(form);
                var name = ControlOf<TextBox>(form, field => field.AccessibleName == "補足名");
                var width = ControlOf<NumericUpDown>(form, field => field.AccessibleName == "横幅");
                var height = ControlOf<NumericUpDown>(form, field => field.AccessibleName == "高さ");
                var lockRatio = ControlOf<CheckBox>(form, control => control.Text == "縦横比を固定");
                var preview = ControlOf<ResolutionComparisonPreview>(form);
                list.SelectedItem = fhd;
                Require(lockRatio.Checked && width.Value == 1920 && height.Value == 1080,
                    "The shared editor did not initially lock the selected preset's aspect ratio.");
                width.Value = 1600;
                Require(height.Value == 900, "Width changes did not maintain the selected 16:9 aspect ratio.");
                lockRatio.Checked = false;
                width.Value = 1500;
                Require(height.Value == 900, "Disabling the ratio lock did not allow independent axes.");
                list.SelectedItem = firstPreset;
                Require(!lockRatio.Checked && name.Text == "SVGA" && width.Value == 800 && height.Value == 600,
                    "Reading another preset changed its exact size or reenabled locking during the same edit.");
                Require(!Children(form).OfType<TextBox>().Any(field => field.AccessibleName == "追加する解像度"),
                    "The separate resolution string field is still present.");
                name.Text = "業務用";
                width.Value = added.Width;
                Require(height.Value == 600, "Changing width silently changed the other axis.");
                height.Value = added.Height;
                Require(preview.AccessibleDescription?.Contains("1234 × 900", StringComparison.Ordinal) == true,
                    "The comparison did not update for the draft dimensions.");
                ButtonNamed(form, "候補を保存").PerformClick();
                Require(form.Visible && Children(form).OfType<Label>().Any(label => label.Text.Contains("「適用」", StringComparison.Ordinal)),
                    "Saving did not identify an unapplied draft resolution.");
                int existingCount = list.Items.OfType<ResolutionPreset>().Count();
                ButtonNamed(form, "適用").PerformClick();
                Require(list.Items.OfType<ResolutionPreset>().Count() == existingCount + 1 && Equals(list.SelectedItem, added) &&
                    list.GetItemText(firstPreset)?.Contains("SVGA", StringComparison.Ordinal) == true &&
                    list.GetItemText(added)?.Contains("業務用", StringComparison.Ordinal) == true,
                    "Adding exact dimensions changed the previously selected preset or lost the draft label.");
                ButtonNamed(form, "適用").PerformClick();
                Require(list.Items.OfType<ResolutionPreset>().Count() == existingCount + 1,
                    "Applying a supplementary name duplicated the registered size.");
                Remove(form, builtIn);
                Remove(form, legacy);
                list.SelectedItem = fhd;
                name.Clear();
                ButtonNamed(form, "候補を保存").PerformClick();
            });
            var reloaded = new ResolutionPresetStore(path);
            Require(saved == 1 && reloaded.List().Count(size => size == added) == 1 &&
                    !reloaded.List().Contains(builtIn) && !reloaded.List().Contains(legacy) &&
                    quick.Input.Items.Contains(added) && !quick.Input.Items.Contains(builtIn),
                "The saved modifications were not reflected in the file and the active resolution picker.");
            Require(reloaded.GetLabels()[added] == "業務用" && reloaded.GetLabels()[fhd] == "" &&
                reloaded.GetLabels()[firstPreset] == "SVGA",
                "Saving did not keep the existing name, the new name and the explicit blank separate.");
            using var resolutionMenu = quick.CreateMenuItem();
            Require(resolutionMenu.DropDownItems.OfType<ToolStripMenuItem>().SelectMany(group => group.DropDownItems.OfType<ToolStripMenuItem>())
                .Any(item => item.Text?.Contains("1234 × 900　業務用", StringComparison.Ordinal) == true),
                "The toolbar menu does not show the saved resolution name.");
            quick.ShowCurrent(builtIn);
            typeof(ComboBox).GetMethod("OnDropDown", flags)!.Invoke(quick.Input, [EventArgs.Empty]);
            Require(Equals(quick.Input.SelectedItem, builtIn) && !reloaded.List().Contains(builtIn),
                "Deleting a preset changed the current resolution or registered it again.");

            Edit(form =>
            {
                Require(ControlOf<CheckBox>(form, field => field.Text == "縦横比を固定").Checked,
                    "Reopening the shared editor did not restore its default ratio lock.");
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
            ResolutionPreset[] selected = [firstPreset, new(1280, 960), new(1366, 768), fhd, new(2560, 1440), added];
            Require(saved == 3 && reloaded.ListForSelection().ToHashSet().SetEquals(selected) && reloaded.List().Contains(builtIn) &&
                quick.Input.Items.Contains(added) && quick.Input.Items.Contains("自動") &&
                quick.Input.Items.Contains(builtIn) && !quick.Input.Items.Contains(new ResolutionPreset(1600, 900)),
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
            Require(reloaded.GetLabels()[added] == "業務用" && reloaded.GetLabels()[fhd] == "",
                "Editing favorites and order rewrote the saved labels.");
            ButtonNamed(editor, "キャンセル").PerformClick();

            void Edit(Action<ResolutionPresetsEditor> steps) =>
                UseModal<ResolutionPresetsEditor>(() => ButtonNamed(editor, "候補を編集").PerformClick(), steps);

            static void Remove(ResolutionPresetsEditor form, ResolutionPreset size)
            {
                ControlOf<ListBox>(form).SelectedItem = size;
                ButtonNamed(form, "削除").PerformClick();
            }
        });
        Require(profileStore.Load().Single().Options == previousProfile.Options,
            "Changing shared preset defaults rewrote the saved resolution or ratio lock of an individual profile.");
        Console.WriteLine("PASS Shared resolution settings edit, cancel, reload, restore built-in choices and preserve the aspect-ratio setting of existing profiles.");
    }
}
