using System.Reflection;
using RdpManager;
using RdpManager.Core;

internal static partial class Program
{
    private static void VerifyRdgImportDialog(string directory)
    {
        var store = new ProfileStore(Path.Combine(directory, "rdg-import", "profiles.json"));
        var existing = new Profile { Name = "既存", Host = "existing.invalid" };
        store.Save([existing]);
        string rdg = Path.Combine(store.DataDirectory, "fixture.rdg");
        File.WriteAllText(rdg, """
            <RDCMan><file><properties><name>検証</name></properties>
              <server><properties><name>existing.invalid</name></properties></server>
              <server><properties><name>new.invalid</name><displayName>新規端末</displayName></properties></server>
            </file></RDCMan>
            """);
        using var manager = new MainForm(store, isTest: true);
        manager.Show();
        UseModal<NoticeDialog>(() => UseModal<DataPathEditor>(() => UseToolbarMenu(manager, "追加", "RDCManファイル取込"),
            picker =>
            {
                ControlOf<TextBox>(picker).Text = rdg;
                ButtonNamed(picker, "読み込む").PerformClick();
            }), preview =>
        {
            string message = ControlOf<Label>(preview).Text;
            Require(message.Contains("登録対象 1 件") && message.Contains("既存・重複 1 件") &&
                message.Contains("新規端末") && message.Contains("existing.invalid"), "The RDG preview did not explain the import.");
            ButtonNamed(preview, "続ける").PerformClick();
        });
        var profiles = store.Load();
        Require(profiles.Count == 2 && profiles[0] == existing && profiles[1].Group == "検証",
            "RDG import replaced an existing entry or lost its group.");
        manager.Close();
    }

    private static void VerifyWorkspaceAndBatch(string directory)
    {
        string path = Path.Combine(directory, "work-area", "profiles.json");
        var store = new ProfileStore(path);
        var left = new Profile { Name = "Left QA", Host = "left.invalid" };
        var right = new Profile { Name = "Right QA", Host = "right.invalid" };
        var detached = new Profile { Name = "Detached QA", Host = "detached.invalid" };
        Profile[] profiles = [left, right, detached];
        store.Save(profiles);
        using var manager = new MainForm(store, isTest: true);
        manager.Show();
        const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Instance;
        var active = (Dictionary<Guid, SessionWindow>)typeof(MainForm).GetField("_active", flags)!.GetValue(manager)!;
        var show = typeof(MainForm).GetMethod("ShowManaged", flags)!;
        foreach (var profile in profiles)
        {
            show.Invoke(manager, [profile, profile.Options, false]);
            var session = active[profile.Id];
            typeof(SessionWindow).GetField("_initialStarted", flags)!.SetValue(session, true);
            typeof(SessionWindow).GetProperty(nameof(SessionWindow.HasConnection), flags)!.SetValue(session, true);
            typeof(SessionWindow).GetMethod("SetStatus", flags)!.Invoke(session, ["接続中", null, false]);
        }
        var panes = ControlOf<SessionPanes>(manager);
        var move = typeof(MainForm).GetMethod("MoveSessionToHost", flags)!;
        var separate = typeof(MainForm).GetMethod("SeparateSession", flags)!;
        move.Invoke(manager, [active[right.Id], panes.RightTabs, null]);
        separate.Invoke(manager, [active[detached.Id], null]);
        var saved = (WorkspaceLayout)typeof(MainForm).GetMethod("CaptureWorkspace", flags)!.Invoke(manager, null)!;
        Require(saved.Hosts[0].Left.SequenceEqual([left.Id]) && saved.Hosts[0].Right.SequenceEqual([right.Id]) &&
            saved.Hosts[1].Kind == WorkspaceHostKind.Detached && saved.Hosts[1].Left.SequenceEqual([detached.Id]),
            "Workspace capture did not record the connected placement.");
        move.Invoke(manager, [active[right.Id], panes.LeftTabs, null]);
        move.Invoke(manager, [active[detached.Id], panes.LeftTabs, null]);
        new WorkspaceLayoutStore(Path.Combine(store.DataDirectory, "workspace-layout.json")).Save(saved);
        var workspace = ButtonNamed(manager, "接続先データの設定").ContextMenuStrip!.Items.OfType<ToolStripMenuItem>()
            .Single(item => item.Text == "タブ・ウィンドウ配置の保存・復元");
        UseModal<NoticeDialog>(workspace.PerformClick, dialog =>
        {
            string summary = ControlOf<Label>(dialog).Text;
            Require(profiles.All(profile => summary.Contains(profile.Name, StringComparison.Ordinal)),
                "The workspace menu did not list the saved connections before reopening them.");
            ButtonNamed(dialog, "開き直す").PerformClick();
        });
        Require(panes.LeftTabs.SelectedTab?.Tag == active[left.Id] && panes.RightTabs.SelectedTab?.Tag == active[right.Id] &&
            active[detached.Id].Visible && !active[detached.Id].PrefersTab,
            "Workspace restore did not move the same sessions back to their recorded hosts.");
        var batch = typeof(MainForm).GetMethod("RunBatchAsync", flags)!;
        ConnectionEntry[] selection = [new(left, null), new(right, null)];
        bool reported = false;
        Exception? failure = null;
        using var resultsTimer = new System.Windows.Forms.Timer { Interval = 50 };
        resultsTimer.Tick += (_, _) =>
        {
            if (Application.OpenForms.OfType<NoticeDialog>().FirstOrDefault(dialog => dialog.Visible &&
                Children(dialog).OfType<Button>().Any(button => button.Text == "閉じる")) is not { } results)
                return;
            resultsTimer.Stop();
            try
            {
                string summary = ControlOf<Label>(results).Text;
                Require(summary.Contains("Left QA　切断済み") && summary.Contains("Right QA　切断済み") &&
                    !summary.Contains("Detached QA"), "Batch result did not match the selected targets.");
                reported = true;
            }
            catch (Exception ex) { failure = ex; }
            finally { ButtonNamed(results, "閉じる").PerformClick(); }
        };
        UseModal<NoticeDialog>(() => ((Task)batch.Invoke(manager, [selection, false])!).GetAwaiter().GetResult(), confirmation =>
        {
            resultsTimer.Start();
            ButtonNamed(confirmation, "切断").PerformClick();
        });
        if (failure is not null)
            throw failure;
        Require(reported && active.Count == 1 && active[detached.Id].HasConnection,
            "Batch disconnect affected a session outside the selection or did not report results.");
        active[detached.Id].DisconnectAndClose();
        manager.Close();
    }
}
