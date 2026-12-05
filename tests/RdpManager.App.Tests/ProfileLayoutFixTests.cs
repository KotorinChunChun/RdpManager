using System.Reflection;
using RdpManager;
using RdpManager.Core;
using RdpManager.RemoteDesktop;
using RdpManager.Windows;

internal static partial class Program
{
    private static void VerifyProfileEditorFit(MainForm owner, string directory)
    {
        var profile = new Profile { Name = "画面の試験", Host = "fixture.invalid",
            Options = SessionOptions.Default with { Speaker = AudioChoice.RemotePlayback, Microphone = AudioChoice.Disabled } };
        foreach (var (area, source) in new (Rectangle Area, string? Source)[]
        {
            (new(0, 0, 1600, 852), "検証用の標準RDP"),
            (new(0, 0, 1280, 680), null)
        })
        {
            using var editor = new ProfileEditor(profile, importSource: source, workArea: area);
            UseModal<ProfileEditor>(() => editor.ShowDialog(owner), dialog =>
            {
                var save = (Button)dialog.AcceptButton!;
                var cancel = (Button)dialog.CancelButton!;
                var viewport = ControlOf<Panel>(dialog, panel => panel.AccessibleName == "設定項目");
                Require(area.Contains(dialog.Bounds) && save.Visible && cancel.Visible, "Editor did not fit the working area.");
                RequireInsideEditor(dialog, save);
                RequireInsideEditor(dialog, cancel);
                Rectangle footer = save.RectangleToScreen(save.ClientRectangle);
                var devices = ControlOf<ComboBox>(dialog, input => input.AccessibleName == "接続先の再生機器");
                viewport.ScrollControlIntoView(devices);
                Require(devices.Parent!.ClientRectangle.Contains(devices.Bounds) &&
                    viewport.RectangleToScreen(viewport.ClientRectangle).Contains(devices.RectangleToScreen(devices.ClientRectangle)),
                    $"The playback device combo is clipped. Row {devices.Parent.ClientRectangle} device {devices.Bounds}; " +
                    $"viewport {viewport.RectangleToScreen(viewport.ClientRectangle)} device {devices.RectangleToScreen(devices.ClientRectangle)}.");
                devices.DroppedDown = true;
                Require(devices.DroppedDown, "The playback device list could not open.");
                devices.SelectedIndex = 0;
                devices.DroppedDown = false;
                var last = ControlOf<CheckBox>(dialog, field => source is null ? field.Text == "お気に入り" : field.Text.Contains("再接続"));
                viewport.ScrollControlIntoView(last);
                Require(viewport.RectangleToScreen(viewport.ClientRectangle).Contains(last.RectangleToScreen(last.ClientRectangle)) &&
                    footer == save.RectangleToScreen(save.ClientRectangle), "Scrolling moved the footer or did not reveal the last item.");
                if (source is null)
                {
                    last.Checked = true;
                    save.PerformClick();
                }
                else
                    cancel.PerformClick();
                Console.WriteLine($"PASS {area.Width}x{area.Height}, DPI {dialog.DeviceDpi}, footer {save.Height}px, playback {devices.Height}px");
            });
            Require(editor.DialogResult == (source is null ? DialogResult.OK : DialogResult.Cancel) &&
                (source is not null || editor.Result.Favorite), "The fixed footer did not save or cancel normally.");
        }

        DesktopMonitor[] local = DesktopMonitorMap.Read();
        string display = local[0].DeviceName;
        var initial = new ResolutionPreset(1920, 1080);
        var changed = new ResolutionPreset(1280, 720);
        var selection = new MonitorSelection(MonitorMode.EmbeddedDual, Layout: new(
            [new(0, 0, initial), new(1920, 0, initial)], [display, display]));
        var presets = new ResolutionPresetStore();
        presets.SaveChoices(presets.List(), [changed], favoritesOnly: false);
        using var multi = new ProfileEditor(profile with { Monitors = selection }, resolutions: presets);
        UseModal<ProfileEditor>(() => multi.ShowDialog(owner), dialog =>
        {
            var summary = ControlOf<Label>(dialog, label => label.AccessibleName == "画面別の解像度");
            Require(summary.Visible && summary.Text.Count(character => character == '×') == 2 &&
                !Children(dialog).OfType<NumericUpDown>().Any(input => input.Visible && input.Maximum > 1000 &&
                    input.AccessibleName != "ポート"), "The parent editor did not replace the separate resolution inputs.");
            UseModal<FullScreenDestinationEditor>(() => ButtonNamed(dialog, "画面構成・表示先").PerformClick(), config =>
            {
                ButtonNamed(config, "画面 2").PerformClick();
                var picker = ControlOf<ResolutionComboBox>(config);
                picker.SelectedItem = changed;
                typeof(ComboBox).GetMethod("OnSelectionChangeCommitted", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .Invoke(picker, [EventArgs.Empty]);
                ((Button)config.AcceptButton!).PerformClick();
            });
            Application.DoEvents();
            Require(summary.Text.Contains($"画面 1　{initial}", StringComparison.Ordinal) &&
                summary.Text.Contains($"画面 2　{changed}", StringComparison.Ordinal), "The parent summary lost the changed screen.");
            ((Button)dialog.AcceptButton!).PerformClick();
        });
        var store = new ProfileStore(Path.Combine(directory, "profile-fit.json"));
        store.Save([multi.Result]);
        Profile loaded = store.Load().Single();
        using var reloaded = new ProfileEditor(loaded, resolutions: presets);
        UseModal<ProfileEditor>(() => reloaded.ShowDialog(owner), dialog =>
        {
            Require(ControlOf<Label>(dialog, label => label.AccessibleName == "画面別の解像度").Text
                .Contains($"画面 2　{changed}", StringComparison.Ordinal), "The saved size is absent in the reopened editor.");
            ((Button)dialog.CancelButton!).PerformClick();
        });
        Require(EmbeddedMonitorLayout.FromSession(loaded.Monitors, new(loaded.Options.Width, loaded.Options.Height), null, local)
            .Resolutions.SequenceEqual([initial, changed]), "The effective session changed both resolutions or lost the edited one.");

        var mixed = new MonitorSelection(MonitorMode.EmbeddedDual, Layout: new(
            [new(0, 0, new(3840, 2160)), new(3840, 0, new(800, 600))], [display, display]));
        using var diagram = new FullScreenDestinationEditor(mixed, profile.Options, presets);
        UseModal<FullScreenDestinationEditor>(() => diagram.ShowDialog(owner), config =>
        {
            var tile = ButtonNamed(config, "画面 2");
            Require(tile.Visible && tile.Text == "2", "The small remote screen did not use a legible number.");
            tile.PerformClick();
            DesktopMonitor destination = local[Math.Min(1, local.Length - 1)];
            ButtonNamed(config, destination.Primary ? $"{destination.Caption}（主）" : destination.Caption).PerformClick();
            var details = ControlOf<Label>(config, label => label.AccessibleName == "選択中の画面と表示先");
            Require(details.Text.Contains("画面 2　800 × 600", StringComparison.Ordinal) &&
                details.Text.Contains(destination.Caption, StringComparison.Ordinal), "The details did not follow the screen and destination.");
            ((Button)config.CancelButton!).PerformClick();
        });
        Console.WriteLine("PASS Editable per-screen sizes survive save/reopen and the small diagram tile retains its details.");
    }
}
