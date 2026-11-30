using System.Reflection;
using RdpManager;
using RdpManager.Core;

internal static partial class Program
{
    private static void VerifySplitAndGlobalSettings(MainForm manager, string directory)
    {
        var preferences = new GlobalPreferenceStore(Path.Combine(directory, "global-qa.json"));
        Require(preferences.Load() == new GlobalPreferences(), "Existing installations did not get the defined defaults.");
        UseModal<GlobalSettingsEditor>(() =>
        {
            using var dialog = new GlobalSettingsEditor(preferences, preferences.Load());
            dialog.ShowDialog(manager);
        }, dialog =>
        {
            ControlOf<ComboBox>(dialog).SelectedIndex = (int)ClipboardMode.AutomaticText;
            ControlOf<CheckBox>(dialog, box => box.Text.Contains("最大化")).Checked = true;
            ButtonNamed(dialog, "保存").PerformClick();
        });
        Require(preferences.Load() == new GlobalPreferences(ClipboardMode.AutomaticText, true),
            "Global settings were not persisted.");
        foreach (var size in new ResolutionPreset[] { new(1920, 1200), new(2560, 1080), new(3440, 1440), new(2880, 1800), new(3840, 2160), new(5120, 2160) })
            Require(new ResolutionPresetStore().List().Contains(size), $"Missing resolution {size}.");

        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        static SessionWindow NewWindow(string name)
        {
            var target = new Profile { Name = name, Host = "fixture.invalid" };
            var session = new SessionWindow(target, target.Options, false, _ => { }, (_, _) => false, () => { });
            typeof(SessionWindow).GetField("_initialStarted", flags)!.SetValue(session, true);
            return session;
        }
        using var left = NewWindow("左画面");
        using var right = NewWindow("右画面");
        var drop = typeof(MainForm).GetMethod("DropSessionTab", flags)!;
        var hide = typeof(MainForm).GetMethod("HideSession", flags)!;
        var panes = ControlOf<SessionPanes>(manager);
        try
        {
            drop.Invoke(manager, [left, Point.Empty]);
            drop.Invoke(manager, [right, Point.Empty]);
            var page = panes.LeftTabs.SelectedTab!;
            var commands = new ContextMenuStrip();
            using (commands)
            {
                typeof(MainForm).GetMethod("AddHostCommands", flags)!.Invoke(manager, [commands, right]);
                commands.Items.Cast<ToolStripItem>().Single(item => item.Text == "右側に表示").PerformClick();
            }
            manager.PerformLayout();
            Application.DoEvents();
            Require(page == panes.RightTabs.SelectedTab && panes.LeftTabs.SelectedTab?.Tag == left &&
                panes.LeftTabs.Visible && panes.RightTabs.Visible && panes.LeftTabs.ClientSize.Width > 250 &&
                panes.RightTabs.ClientSize.Width > 250, "Both original tab presentations must remain visible in usable panes.");
            Require(ControlOf<ComboBox>(page, field => field.AccessibleName == "解像度").Width >= 140,
                "The session resolution field is too narrow.");
            hide.Invoke(manager, [left]);
            Require(panes.Panel1Collapsed && panes.RightTabs.Visible && panes.RightTabs.SelectedTab == page,
                "Closing the left pane should expand the original right tab.");
        }
        finally
        {
            hide.Invoke(manager, [left]);
            hide.Invoke(manager, [right]);
        }

        var profile = new Profile { Name = "最大化試験", Host = "fixture.invalid" };
        using var window = new SessionWindow(profile, profile.Options, false, _ => { }, (_, _) => false, () => { },
            preferences: preferences.Load);
        typeof(SessionWindow).GetField("_initialStarted", flags)!.SetValue(window, true);
        window.Show();
        window.WindowState = FormWindowState.Maximized;
        While(() => !window.IsFullScreen, 1200);
        Require(window.IsFullScreen && window.Bounds == Screen.FromControl(window).Bounds,
            "Maximizing a detached session did not activate full-screen mode.");
        window.LeaveFullScreen();
        Application.DoEvents();
        Require(!window.IsFullScreen && window.WindowState == FormWindowState.Normal, "Full-screen exit re-maximized the session.");
        window.DisconnectAndClose();

        using var group = new SessionGroupWindow(isTest: true, () => true);
        group.Show();
        Rectangle normal = group.Bounds;
        group.WindowState = FormWindowState.Maximized;
        While(() => group.FormBorderStyle != FormBorderStyle.None, 1200);
        Require(group.FormBorderStyle == FormBorderStyle.None && group.Bounds == Screen.FromControl(group).Bounds,
            "A detached group did not enter full screen.");
        typeof(SessionGroupWindow).GetMethod("LeaveFullScreen", flags)!.Invoke(group, null);
        Require(group.WindowState == FormWindowState.Normal && group.Bounds == normal, "The group lost its normal bounds.");
    }
}
