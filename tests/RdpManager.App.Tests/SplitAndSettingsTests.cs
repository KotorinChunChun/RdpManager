using System.Reflection;
using RdpManager;
using RdpManager.Core;
using RdpManager.Windows;

internal static partial class Program
{
    private static void VerifyDesktopBackgroundSettings()
    {
        var data = Directory.CreateTempSubdirectory("RdpManager-background-");
        var catalog = new ProfileStore(Path.Combine(data.FullName, "profiles.json"));
        var preferences = new GlobalPreferenceStore(Path.Combine(data.FullName, "application-settings.json"));
        const int rgb = 0x315A73;
        Color selected = Color.FromArgb(49, 90, 115);
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        try
        {
            File.WriteAllText(preferences.FilePath, "{\"clipboard\":3}");
            Require(preferences.Load().DesktopBackgroundRgb is null, "Old settings no longer use the default background.");
            using var manager = new MainForm(catalog, isTest: true);
            using var source = new Form();
            var tile = new SessionTile { Handle = source.Handle, ProcessId = (uint)Environment.ProcessId, Caption = "取り込み試験" };
            using var external = new ExternalRdpPage(tile);
            var pages = (Dictionary<SessionTile, ExternalRdpPage>)typeof(MainForm).GetField("_externalPages", flags)!.GetValue(manager)!;
            pages.Add(tile, external);
            try
            {
                manager.Show();
                var fixture = new Profile { Name = "余白色の試験", Host = "fixture.invalid" };
                SessionWindow session = OpenFixture(fixture);
                Require(session.DesktopDropArea.BackColor == Ui.Sidebar, "The old settings changed the default appearance.");
                typeof(SessionWindow).GetProperty(nameof(SessionWindow.HasConnection), flags)!.SetValue(session, true);

                UseModal<GlobalSettingsEditor>(() => ButtonNamed(manager, "アプリ共通設定").PerformClick(), editor =>
                {
                    var input = ControlOf<ComboBox>(editor, combo => combo.AccessibleName == "接続画面の余白色");
                    var preview = ControlOf<Panel>(editor, control => control.AccessibleName == "余白色のプレビュー");
                    RequireInsideEditor(editor, input);
                    RequireInsideEditor(editor, preview);
                    Require(input.Text == "濃紺（標準）" && preview.BackColor == Ui.Sidebar, "The default color preview is wrong.");
                    input.SelectedIndex = input.FindStringExact("白");
                    Require(preview.BackColor.ToArgb() == Color.White.ToArgb(),
                        $"Selecting a color did not update the preview: {input.Text}, {preview.BackColor}.");
                    input.Text = "#12XX34";
                    ButtonNamed(editor, "保存").PerformClick();
                    Require(editor.Visible && preferences.Load().DesktopBackgroundRgb is null,
                        "An invalid color was saved.");
                    input.Text = "#315a73";
                    Require(preview.BackColor == selected, "The custom color was not previewed.");
                    ButtonNamed(editor, "保存").PerformClick();
                });

                var split = ControlOf<SplitContainer>(manager, control => control.Panel1.Contains(ControlOf<TreeView>(manager)));
                var tree = ControlOf<TreeView>(manager);
                Require(preferences.Load().DesktopBackgroundRgb == rgb && session.HasConnection &&
                    session.DesktopDropArea.BackColor == selected && ControlOf<DesktopFocusPanel>(external).BackColor == selected &&
                    split.Panel1.BackColor == selected && tree.BackColor == selected && tree.Parent!.BackColor == selected,
                    "The saved color was not applied to existing presentations without disconnecting.");
                session.DisconnectAndClose();
                var nextProfile = fixture with { Id = Guid.NewGuid() };
                SessionWindow next = OpenFixture(nextProfile);
                Require(next.DesktopDropArea.BackColor == selected, "A new presentation does not use the saved color.");
                next.DisconnectAndClose();
                using var restarted = new MainForm(catalog, isTest: true);
                Require(ControlOf<TreeView>(restarted).BackColor == selected, "The saved sidebar background did not survive restarting.");
                restarted.Show();
                UseModal<GlobalSettingsEditor>(() => ButtonNamed(restarted, "アプリ共通設定").PerformClick(), editor =>
                {
                    var choice = ControlOf<ComboBox>(editor, input => input.AccessibleName == "接続画面の余白色");
                    choice.SelectedIndex = choice.FindStringExact("濃紺（標準）");
                    ButtonNamed(editor, "保存").PerformClick();
                });
                Require(preferences.Load().DesktopBackgroundRgb is null && ControlOf<TreeView>(restarted).BackColor == Ui.Sidebar,
                    "Resetting the common setting did not restore the standard sidebar background.");
            }
            finally
            {
                pages.Remove(tile);
            }

            SessionWindow OpenFixture(Profile profile)
            {
                typeof(MainForm).GetMethod("ShowManaged", flags)!.Invoke(manager, [profile, profile.Options, false]);
                var sessions = (Dictionary<Guid, SessionWindow>)typeof(MainForm).GetField("_active", flags)!.GetValue(manager)!;
                SessionWindow session = sessions[profile.Id];
                typeof(SessionWindow).GetField("_initialStarted", flags)!.SetValue(session, true);
                return session;
            }
        }
        finally
        {
            File.Delete(preferences.FilePath);
            File.Delete(Path.Combine(data.FullName, "connection-history.json"));
            data.Delete();
        }
    }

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
            ((ComboBox)typeof(GlobalSettingsEditor).GetField("_clipboard", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(dialog)!).SelectedIndex = (int)ClipboardMode.AutomaticText;
            var maximize = Children(dialog).OfType<CheckBox>().Single(box => box.Text.Contains("最大化"));
            Require(!maximize.Checked && maximize.Text.Contains("独立ウィンドウ"), "Unexpected maximize default or scope.");
            maximize.Checked = true;
            ControlOf<ComboBox>(dialog, box => box.Items.Contains("ストリーミング")).SelectedIndex = (int)FileTransferMode.Stream;
            ((NumericUpDown)typeof(GlobalSettingsEditor).GetField("_transferLimit", Hidden)!.GetValue(dialog)!).Value = 8;
            ButtonNamed(dialog, "保存").PerformClick();
        });
        Require(preferences.Load() == new GlobalPreferences(ClipboardMode.AutomaticText, FullScreenOnMaximize: true)
            { TransferMode = FileTransferMode.Stream, TransferLimitMiB = 8 },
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
            CloseFixtureTab(manager, left);
            Require(panes.Panel1Collapsed && panes.RightTabs.Visible && panes.RightTabs.SelectedTab == page,
                "Closing the left pane should expand the original right tab.");
        }
        finally
        {
            CloseFixtureTab(manager, left);
            CloseFixtureTab(manager, right);
        }

        // The remaining checks exercise ordinary maximize with the opt-in disabled.
        preferences.Save(preferences.Load() with { FullScreenOnMaximize = false });
        var profile = new Profile { Name = "最大化試験", Host = "fixture.invalid" };
        using var window = new SessionWindow(profile, profile.Options, false, _ => { }, (_, _) => false, () => { },
            preferences: preferences.Load);
        typeof(SessionWindow).GetField("_initialStarted", flags)!.SetValue(window, true);
        window.Show();
        ShowWindow(window.Handle, 3); // SW_MAXIMIZE
        Application.DoEvents();
        Require(!window.IsFullScreen && window.WindowState == FormWindowState.Maximized && window.FormBorderStyle == FormBorderStyle.Sizable,
            "Maximizing a detached session should preserve standard window chrome.");
        ButtonNamed(window, "全画面").PerformClick();
        Require(window.IsFullScreen && window.Bounds == Screen.FromControl(window).Bounds,
            "The explicit full-screen button did not fill its monitor.");
        ExitWithHotkey(window);
        Application.DoEvents();
        Require(!window.IsFullScreen && window.WindowState == FormWindowState.Maximized,
            "Full-screen exit did not restore the maximized window.");
        window.DisconnectAndClose();

        using var group = new SessionGroupWindow(isTest: true);
        group.Show();
        ShowWindow(group.Handle, 3);
        Application.DoEvents();
        Require(!group.IsFullScreen && group.WindowState == FormWindowState.Maximized &&
            group.FormBorderStyle == FormBorderStyle.Sizable, "Maximizing a group entered full screen.");
        group.EnterFullScreen(Screen.FromControl(group).Bounds);
        Require(group.IsFullScreen, "The group cannot still be displayed in full screen.");
        ExitWithHotkey(group);
        Require(!group.IsFullScreen && group.WindowState == FormWindowState.Maximized, "The group lost its maximized state.");

        void ExitWithHotkey(Form target)
        {
            target.Activate();
            While(() => NativeInput.GetForegroundWindow() != target.Handle, 500);
            if (NativeInput.GetForegroundWindow() == target.Handle)
                SendMessage(manager.Handle, GlobalHotKey.WmHotKey, 1, 0);
            else
            {
                Console.WriteLine("SKIP foreground hotkey delivery (Windows did not grant foreground activation).");
                typeof(MainForm).GetMethod("LeaveFullScreen", BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, [target]);
            }
        }
    }
}
