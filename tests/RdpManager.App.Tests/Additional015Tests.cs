using System.Reflection;
using RdpManager;
using RdpManager.Core;

internal static partial class Program
{
    private static void VerifyGroupMove(string directory)
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        string root = Path.Combine(directory, "group-move");
        var store = new ProfileStore(Path.Combine(root, "profiles.json"));
        Profile[] profiles =
        [
            new() { Name = "A", Host = "a.invalid", Group = "運用", InheritFromGroup = InheritedSettings.Resolution },
            new() { Name = "B", Host = "b.invalid", Group = "", InheritFromGroup = InheritedSettings.Resolution },
            new() { Name = "C", Host = "c.invalid", Group = "開発/旧", UserName = "fake-user" }
        ];
        store.Save(profiles);
        using var manager = new MainForm(store);
        var global = new GlobalPreferences
        {
            GroupDefaults = new() { ["空のグループ"] = new(SessionOptions.Default with { Width = 1600 }, false, ClipboardMode.Off) }
        };
        typeof(MainForm).GetMethod("ApplyGlobalSettings", flags)!.Invoke(manager, [global]);
        typeof(MainForm).GetMethod("RefreshGroups", flags)!.Invoke(manager, null);
        manager.Show();
        Application.DoEvents();
        var tree = ControlOf<TreeView>(manager);
        var catalog = ControlOf<DataGridView>(manager);
        var all = tree.Nodes[0];
        all.Expand();
        Require(all.Nodes.Count == 3 && all.Nodes.Cast<TreeNode>().Select(node => ((Profile)node.Tag!).Id).Distinct().Count() == 3 &&
            tree.Nodes.Cast<TreeNode>().Any(node => node.Text == "開発/旧") &&
            tree.Nodes.Cast<TreeNode>().Any(node => node.Text == "空のグループ" && node.Nodes.Count == 0),
            "The flat tree did not represent all registered profiles and the empty default group.");
        Require(catalog.Columns["group"] is { Visible: true, Index: 1 } && catalog.Columns["account"] is { Visible: false },
            "The catalog column order or the account privacy default is wrong.");
        typeof(MainForm).GetMethod("ApplyGlobalSettings", flags)!.Invoke(manager, [global with { ShowCatalogAccounts = true }]);
        Require(catalog.Columns["account"] is { Visible: true } account &&
            catalog.Rows.Cast<DataGridViewRow>().Any(row => Equals(row.Cells[account.Index].Value, "fake-user")),
            "The account column did not restore the registered user.");

        var select = typeof(MainForm).GetMethod("UpdateTreeSelection", flags)!;
        select.Invoke(manager, [all.Nodes[0], Keys.None]);
        select.Invoke(manager, [all.Nodes[2], Keys.Shift]);
        var selected = (HashSet<Guid>)typeof(MainForm).GetField("_treeSelection", flags)!.GetValue(manager)!;
        Require(selected.Count == 3, "Mouse range selection did not include the registered devices.");
        var delta = typeof(MainForm).GetMethod("GroupChanges", flags)!;
        Require(((string)delta.Invoke(manager, [profiles, "空のグループ"])!).Contains("3台中2台", StringComparison.Ordinal),
            "The group move did not compare each effective inherited configuration.");
        var commit = typeof(MainForm).GetMethod("CommitGroupMove", flags)!;
        Require(commit.Invoke(manager, [profiles, "空のグループ"]) is null &&
            store.Load().All(profile => profile.Group == "空のグループ"), "A batch move did not save every profile.");
        ButtonNamed(manager, "元に戻す").PerformClick();
        Require(profiles.All(profile => store.Load().Contains(profile)), "Undo did not restore each profile's original group.");

        using var editor = new GroupMoveEditor(3, ["空のグループ"], null, _ => "2台変更", _ => null);
        UseModal<GroupMoveEditor>(() => editor.ShowDialog(manager), form =>
        {
            var destinations = ControlOf<ComboBox>(form);
            destinations.SelectedIndex = destinations.Items.Count - 1;
            var name = ControlOf<TextBox>(form);
            name.Text = "すべて";
            Require(!((Button)form.AcceptButton!).Enabled, "A reserved group name could be accepted.");
            name.Text = "空のグループ";
            Require(((Button)form.AcceptButton!).Text.Contains("既存", StringComparison.Ordinal),
                "An existing empty group was not reused.");
            ((Button)form.CancelButton!).PerformClick();
        });
        manager.Close();
        Console.WriteLine("PASS Flat catalog, duplicate nodes, account visibility, range selection, effective settings, empty groups and undo");
    }

    private static void VerifyAccountPersistence(string directory)
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var store = new ProfileStore(Path.Combine(directory, "account-qa", "profiles.json"));
        var saved = new Profile { Name = "保存するアカウント", Host = "127.0.0.1", Port = 1 };
        var singleUse = new Profile { Name = "今回のみ", Host = "127.0.0.1", Port = 2 };
        var canceled = new Profile { Name = "取消", Host = "127.0.0.1", Port = 3 };
        store.Save([saved, singleUse, canceled]);

        using (var manager = new MainForm(store, isTest: true))
        {
            manager.Show();
            Choose(saved, "fixture\\persistent", remember: true);
            Choose(singleUse, "fixture\\single", remember: false);
            Choose(canceled, "fixture\\canceled", remember: null);

            void Choose(Profile profile, string account, bool? remember)
            {
                UseModal<AccountEditor>(() => OpenAccount(manager, profile), editor =>
                {
                    var save = ControlOf<CheckBox>(editor, option => option.Text == "この接続先にアカウント名を保存する");
                    Require(save.Visible && !save.Checked, "The account-save checkbox is missing or on by default.");
                    ControlOf<TextBox>(editor).Text = account;
                    save.Checked = remember != false;
                    ButtonNamed(editor, remember is null ? "キャンセル" : "接続").PerformClick();
                });
                var session = Active(manager).GetValueOrDefault(profile.Id);
                Require(remember is null ? session is null : session?.Target.UserName == account,
                    "The chosen account was not passed to the intended connection.");
                if (session is not null) CloseFixtureTab(manager, session);
            }
        }

        Profile[] profiles = store.Load().ToArray();
        Require(profiles.Single(profile => profile.Id == saved.Id).UserName == "fixture\\persistent" &&
            profiles.Where(profile => profile.Id != saved.Id).All(profile => profile.UserName.Length == 0),
            "Saving one account affected another profile or the account was not written.");
        using var reloaded = new MainForm(store, isTest: true);
        reloaded.Show();
        Profile persisted = profiles.Single(profile => profile.Id == saved.Id);
        OpenAccount(reloaded, persisted);
        Require(!Application.OpenForms.OfType<AccountEditor>().Any() &&
            Active(reloaded).GetValueOrDefault(saved.Id)?.Target.UserName == persisted.UserName,
            "Reopening the catalog did not reuse the saved account.");
        CloseFixtureTab(reloaded, Active(reloaded)[saved.Id]);
        Console.WriteLine("PASS Opt-in account saving, one-time use, cancellation and reuse after reloading");

        static Dictionary<Guid, SessionWindow> Active(MainForm manager) =>
            (Dictionary<Guid, SessionWindow>)typeof(MainForm).GetField("_active", flags)!.GetValue(manager)!;

        static void OpenAccount(MainForm manager, Profile profile) =>
            ((Task)typeof(MainForm).GetMethod("OpenManagedAsync", flags)!.Invoke(manager,
                [profile, null, false, null, false, false, null])!).GetAwaiter().GetResult();
    }

    private static void VerifyIsolatedSettings(string directory)
    {
        var store = new ProfileStore(Path.Combine(directory, "isolated-settings", "profiles.json"));
        using var main = new MainForm(store);
        using var detached = new Form();
        main.Show();
        detached.Show();
        ButtonNamed(main, "アプリ共通設定").PerformClick();
        var global = Application.OpenForms.OfType<GlobalSettingsEditor>().Single();
        Require(!main.Enabled && detached.Enabled && global.Enabled, "Common settings blocked the independent window.");
        ButtonNamed(global, "バックアップ・復元").PerformClick();
        var storage = Application.OpenForms.OfType<StorageInfoDialog>().Single();
        Require(!global.Enabled && !main.Enabled && detached.Enabled && storage.Enabled,
            "The backup page blocked the independent window.");
        ButtonNamed(storage, "戻る").PerformClick();
        Require(global.Enabled, "Closing the backup page did not restore common settings.");
        ButtonNamed(global, "候補を編集").PerformClick();
        var resolution = Application.OpenForms.OfType<ResolutionPresetsEditor>().Single();
        Require(!global.Enabled && !main.Enabled && detached.Enabled, "The resolution editor blocked the independent window.");
        ((Button)resolution.CancelButton!).PerformClick();
        ((Button)global.CancelButton!).PerformClick();
        Require(main.Enabled && detached.Enabled, "Closing settings did not restore the main window.");
        var profile = new Profile { Name = "ウィンドウ設定", Host = "fixture.invalid" };
        using var session = new SessionWindow(profile, profile.Options, false, _ => { }, (_, _) => false, () => { },
            screenshots: new ScreenshotPreferences(Path.Combine(directory, "isolated-settings", "screenshots.json")));
        typeof(SessionWindow).GetField("_initialStarted", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(session, true);
        session.ShowDetached();
        ButtonNamed(session, "設定").PerformClick();
        var options = Application.OpenForms.OfType<SessionOptionsEditor>().Single();
        Require(!session.Enabled && main.Enabled && detached.Enabled,
            "A session editor disabled an unrelated window.");
        ButtonNamed(options, "保存先を設定").PerformClick();
        var screenshot = Application.OpenForms.OfType<ScreenshotFolderEditor>().Single();
        Require(!options.Enabled && detached.Enabled && main.Enabled, "A nested session editor blocked an unrelated window.");
        screenshot.Close();
        options.Close();
        Application.DoEvents();
        Require(session.Enabled && main.Enabled && detached.Enabled, "Closing nested editors did not restore their owners.");
        session.DisconnectAndClose();
        var order = typeof(MainForm).GetMethod("OrderDetachedMenu", BindingFlags.Static | BindingFlags.NonPublic)!;
        using var menu = new ContextMenuStrip();
        foreach (string caption in new[] { "分離", "結合先", "操作する", "設定", "再接続", "WebRTC画面共有", "メインウィンドウに格納", "切断" })
            menu.Items.Add(caption);
        order.Invoke(null, [menu]);
        Require(menu.Items.Cast<ToolStripItem>().Select(item => item is ToolStripSeparator ? "|" : item.Text)
            .SequenceEqual(["結合先", "メインウィンドウに格納", "|", "再接続", "WebRTC画面共有", "切断", "|", "分離", "設定"]),
            "The dedicated detached menu order is wrong.");
        main.Close();
        Console.WriteLine("PASS Nested settings only block their owners; detached menu order and separators");
    }
}
