using System.Reflection;
using RdpManager;
using RdpManager.Core;
using RdpManager.Windows;

internal static partial class Program
{
    private static void VerifyRememberConnection(string directory)
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var path = Path.Combine(directory, "remember-connection", "profiles.json");
        var store = new ProfileStore(path);
        var profile = new Profile { Name = "専用の保存試験", Host = "fixture.invalid", UserName = "tester",
            Options = new(800, 600, AudioChoice.Disabled, AudioChoice.Default),
            InheritFromGroup = InheritedSettings.Clipboard | InheritedSettings.Resolution };
        var optedOut = profile with { Id = Guid.NewGuid(), Name = "保存しない", RememberLastConnection = false };
        store.Save([profile, optedOut]);
        using var manager = new MainForm(store);
        manager.Show();
        var updated = profile.Options with { Width = 1280, Height = 720, Microphone = AudioChoice.Default,
            Speaker = AudioChoice.Disabled, ShrinkToFit = false, EnlargeToFit = true };
        var monitors = DesktopMonitorMap.Read();
        var selection = new MonitorSelection(MonitorMode.EmbeddedDual, Layout: new(
            [new(0, 0, new(1280, 720)), new(1280, 0, new(1024, 768))],
            [monitors[0].DeviceName, monitors[^1].DeviceName], PrimaryIndex: 1),
            Positions: [monitors[0].Position, monitors[^1].Position]);
        var remember = typeof(MainForm).GetMethod("RememberAppliedConnection", flags)!;
        Require((bool)remember.Invoke(manager, [profile, profile.Options, updated, selection, false])!,
            "Persisting applied settings failed.");
        Require((bool)remember.Invoke(manager, [optedOut, optedOut.Options, updated, selection, false])!,
            "An opt-out profile treated the unchanged settings as a failure.");
        var saved = new ProfileStore(path).Load();
        var included = saved.Single(item => item.Id == profile.Id);
        Require(included.Options == updated && included.Monitors.Matches(selection) &&
            included.InheritFromGroup == InheritedSettings.Clipboard && included.UserName == profile.UserName &&
            saved.Single(item => item.Id == optedOut.Id) == optedOut,
            "The save did not round-trip the applied options, or it changed data outside the selected settings.");

        using var editor = new ProfileEditor(optedOut);
        UseModal<ProfileEditor>(() => editor.ShowDialog(manager), dialog =>
        {
            var rememberControl = ControlOf<CheckBox>(dialog, check => check.Text == "直前の接続方法を記憶する");
            var picker = ControlOf<ResolutionComboBox>(dialog);
            var width = ControlOf<NumericUpDown>(dialog, input => input.AccessibleName == "横幅");
            var aspect = ControlOf<CheckBox>(dialog, check => check.Text == "縦横比を固定");
            Require(!rememberControl.Checked, "A reopened profile lost its opt-out.");
            var pickerBounds = picker.RectangleToScreen(picker.ClientRectangle);
            var aspectBounds = aspect.RectangleToScreen(aspect.ClientRectangle);
            var widthBounds = width.RectangleToScreen(width.ClientRectangle);
            Require(!width.Enabled && picker.Visible && aspect.Visible && width.Visible &&
                pickerBounds.Right <= aspectBounds.Left && aspectBounds.Right <= widthBounds.Left &&
                pickerBounds.Top < widthBounds.Bottom && widthBounds.Top < pickerBounds.Bottom,
                "The aspect lock and disabled custom inputs were not on the right of the resolution picker.");
            picker.SelectedItem = ResolutionComboBox.CustomChoice;
            typeof(ComboBox).GetMethod("OnSelectionChangeCommitted", flags)!.Invoke(picker, [EventArgs.Empty]);
            Require(width.Enabled, "The custom selection did not enable the numeric input.");
            aspect.Checked = false;
            width.Value = 1234;
            ((Button)dialog.AcceptButton!).PerformClick();
        });
        Require(editor.Result.Options.Width == 1234 && !editor.Result.RememberLastConnection,
            "Saving a custom resolution modified the memory setting.");
    }
}
