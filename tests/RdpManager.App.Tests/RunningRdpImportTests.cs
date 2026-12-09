using System.Reflection;
using System.Diagnostics;
using System.Text;
using RdpManager;
using RdpManager.Core;
using RdpManager.RemoteDesktop;
using RdpManager.Windows;

internal static partial class Program
{
    // Run explicitly on a designated LAN test machine with saved Windows credentials.
    private static int VerifyLiveImport(string host, string user)
    {
        var directory = Directory.CreateTempSubdirectory("rdp-import-qa-");
        var store = new ProfileStore(Path.Combine(directory.FullName, "profiles.json"));
        var profile = new Profile { Name = "取込試験", Host = host, UserName = user,
            Options = new SessionOptions(1024, 768, AudioChoice.Disabled, AudioChoice.Disabled) };
        using var form = new MainForm(store, isTest: true);
        using var launch = new OfficialRdpLaunch(directory.FullName, profile);
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var active = (Dictionary<Guid, SessionWindow>)typeof(MainForm).GetField("_active", flags)!.GetValue(form)!;
        Exception? failure = null;
        ThreadExceptionEventHandler onError = (_, e) => { failure = e.Exception; Console.Error.WriteLine(e.Exception); };
        Application.ThreadException += onError;
        form.Shown += async (_, _) =>
        {
            using var original = Process.GetProcessById((int)launch.Start());
            try
            {
                ExternalWindow? selected = null;
                await WaitUntil(() => (selected = DesktopWindows.FindRdpWindows().FirstOrDefault(w => w.ProcessId == original.Id)) is not null,
                    "The standard RDP test window did not open.");
                var settings = await Task.Run(() => RunningRdpSettings.Read(selected!));
                Require(settings.Profile.Host == host && settings.Profile.UserName == user &&
                    settings.Profile.Options == profile.Options, "The running mstsc window's file settings did not match.");
                Console.WriteLine("PASS Read endpoint, account, resolution and disabled audio from running mstsc.");

                Task? change = null;
                UseModal<ProfileEditor>(() => change = (Task)typeof(MainForm).GetMethod("ImportRunningWindowAsync", flags)!
                    .Invoke(form, [selected, settings])!, editor => ButtonNamed(editor, "保存").PerformClick());
                await change!.WaitAsync(TimeSpan.FromSeconds(40));
                var saved = store.Load().Single();
                Require(!DesktopWindows.IsAlive(selected!.Handle, selected.ProcessId) && active.ContainsKey(saved.Id),
                    "Managed reconnection did not follow closure of the original window.");
                await WaitUntil(() => active[saved.Id].HasConnection, "The managed connection did not reach authenticated state.");
                Console.WriteLine("PASS Imported settings persisted and the managed session authenticated after standard RDP closed.");
                var connected = active[saved.Id];
                var view = ControlOf<RdpView>(connected.DockArea.Parent!.Parent!);
                var clipboardWait = Stopwatch.StartNew();
                while ((view.GetOcx() is not object control || !RdpClipboard.IsAvailable(control)) &&
                    clipboardWait.Elapsed < TimeSpan.FromSeconds(5))
                    await Task.Delay(150);
                Console.WriteLine(view.CanUseNativeManualClipboard() || view.EnableNativeManualClipboard()
                    ? "PASS Native manual clipboard controller is available after authentication."
                    : "Native manual clipboard controller unavailable. Manual text sync uses the opt-in helper.");
                UseModal<NoticeDialog>(() => typeof(MainForm).GetMethod("ShowConnectionInfo", flags)!
                    .Invoke(form, [connected.OfficialProfile, connected, null]), dialog =>
                {
                    Require(Children(dialog).OfType<Label>().Any(l => l.Text.Contains(saved.Address) &&
                        l.Text.Contains(user) && l.Text.Contains("接続中")), "Live connection details did not match.");
                    ButtonNamed(dialog, "閉じる").PerformClick();
                });
                Console.WriteLine("PASS Verified the authenticated connection's address, account and status on screen.");
                UseModal<NoticeDialog>(() => change = (Task)typeof(MainForm).GetMethod("DeleteProfileAsync", flags)!.Invoke(form, [saved])!,
                    dialog => ButtonNamed(dialog, "切断して削除").PerformClick());
                await change!;
                Require(store.Load().Count == 0 && active.Count == 0, "Active imported registration was not deleted.");
                Console.WriteLine("PASS Confirmed disconnect and deletion removed the session and saved registration.");
            }
            catch (Exception ex) { failure = ex; Console.Error.WriteLine(ex); }
            finally
            {
                foreach (var session in active.Values.ToArray())
                    if (session.IsHandleCreated) session.DisconnectAndClose();
                if (!original.HasExited)
                {
                    original.CloseMainWindow();
                    // Close only the test-owned client if Windows is still showing a sign-in prompt.
                    if (!original.WaitForExit(3000)) { original.Kill(); original.WaitForExit(); }
                }
                form.Close();
            }
        };
        try { Application.Run(form); }
        finally { Application.ThreadException -= onError; directory.Delete(recursive: true); }
        return failure is null ? 0 : 1;
    }

    private static async Task WaitUntil(Func<bool> ready, string failure)
    {
        var time = Stopwatch.StartNew();
        while (!ready())
        {
            Require(time.Elapsed < TimeSpan.FromSeconds(35), failure);
            await Task.Delay(150);
        }
    }

    private static void VerifyRunningRdpImport(string directory)
    {
        string rdp = Path.Combine(directory, "remote sample.rdp");
        File.WriteAllText(rdp, "full address:s:[::1]:3397\nusername:s:demo\ndomain:s:QA\n" +
            "desktopwidth:i:1280\ndesktopheight:i:720\naudiomode:i:2\npassword 51:b:FAKE_SECRET", Encoding.Unicode);
        var settings = RunningRdpSettings.Resolve("friendly - Remote Desktop Connection", [rdp, "/h:800"], "");
        var p = settings.Profile;
        Require(p.Host == "::1" && p.Port == 3397 && p.UserName == @"QA\demo" &&
            p.Options is { Width: 1280, Height: 800, Speaker.Id: "none" }, "File or command settings lost.");
        var other = RunningRdpSettings.Resolve("他のPC", [rdp, "/v:other.invalid:3391"], "");
        Require(other.Profile.Host == "other.invalid" && other.Profile.Port == 3391 &&
            other.Profile.UserName == "", "A different host inherited the original account.");
        var gui = RunningRdpSettings.Resolve("作業用 - [::1]:3397 - リモート デスクトップ接続", [], rdp);
        Require(gui.Profile.UserName == p.UserName && gui.Profile.Options.Width == 1280, "Matching default file not read.");
        var unmatched = RunningRdpSettings.Resolve("other.invalid - Remote Desktop Connection", [], rdp);
        Require(unmatched.Profile.Host == "other.invalid" && unmatched.Profile.UserName == "", "Unrelated default file was used.");
        Require(RunningRdpSettings.Resolve("リモート デスクトップ接続", [], rdp).Profile.Host == "",
            "An unidentified window used another session's server.");

        var store = new ProfileStore(Path.Combine(directory, "running-import-profiles.json"));
        using var form = new MainForm(store);
        form.Show();
        using var native = new NativeRdpFixture();
        var window = new ExternalWindow(native.Handle, (uint)Environment.ProcessId, "試験用 - リモート デスクトップ接続");
        const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Instance;
        void Import() => ((Task)typeof(MainForm).GetMethod("ImportRunningWindowAsync", flags)!
            .Invoke(form, [window, settings])!).GetAwaiter().GetResult();
        UseModal<ProfileEditor>(Import, dialog =>
        {
            Require(dialog.ReconnectAfterImport, "Reconnection should be selected on import.");
            var reconnect = ControlOf<CheckBox>(dialog, c => c.Text.Contains("再接続"));
            ControlOf<Panel>(dialog, panel => panel.AccessibleName == "設定項目").ScrollControlIntoView(reconnect);
            RequireInsideEditor(dialog, reconnect);
            ButtonNamed(dialog, "キャンセル").PerformClick();
        });
        Require(store.Load().Count == 0 && DesktopWindows.IsAlive(window.Handle, window.ProcessId), "Cancel changed the source or saved a profile.");
        UseModal<ProfileEditor>(Import, dialog =>
        {
            ControlOf<CheckBox>(dialog, c => c.Text.Contains("再接続")).Checked = false;
            ButtonNamed(dialog, "保存").PerformClick();
        });
        var saved = store.Load().Single();
        var entries = (IReadOnlyList<ConnectionEntry>)typeof(MainForm).GetField("_entries", flags)!.GetValue(form)!;
        Require(entries.Count == 1 && entries[0].Profile?.Id == saved.Id && entries[0].Session?.Handle == window.Handle &&
            saved.Options == p.Options && !File.ReadAllText(store.FilePath).Contains("FAKE_SECRET"), "Import was not durably linked.");
        string copied = "";
        using var reopened = new MainForm(new ProfileStore(store.FilePath), profileClipboard: (() => "", text => copied = text));
        reopened.Show();
        var grid = ControlOf<DataGridView>(reopened);
        Require(grid.RowCount == 1 && new ProfileStore(store.FilePath).Load().Single().UserName == @"QA\demo" &&
            !grid.Columns["account"]!.Visible, "Restart lost imported account.");
        void OpenMenu() => typeof(MainForm).GetMethod("ShowProfileMenu", flags)!.Invoke(reopened,
            [saved, grid, grid.PointToScreen(Point.Empty), null]);
        void Choose(string name)
        {
            OpenMenu();
            var menu = (ContextMenuStrip)typeof(MainForm).GetField("_tileMenu", flags)!.GetValue(reopened)!;
            menu.Items.OfType<ToolStripMenuItem>().Single(i => i.Text == name).PerformClick();
            menu.Close();
        }
        UseModal<NoticeDialog>(() => Choose("接続情報"), dialog =>
        {
            Require(Children(dialog).OfType<Label>().Any(l => l.Text.Contains("[::1]:3397") &&
                l.Text.Contains(@"QA\demo") && l.Text.Contains("1280 × 800")), "Connection information is incomplete.");
            Button copy = ButtonNamed(dialog, "AI用にコピー");
            copy.PerformClick();
            Require(dialog.Visible && copy.Text == "コピーしました" && copied.Contains("IPv6（ループバック）、ポート 3397") &&
                copied.Contains("接続方式: 未接続") && copied.Contains("登録あり（ドメイン指定）") &&
                !copied.Contains("::1") && !copied.Contains("demo"), $"The AI diagnostic copy is incomplete or exposes identifiers.\n{copied}");
            ButtonNamed(dialog, "閉じる").PerformClick();
        });
        UseModal<NoticeDialog>(() => Choose("削除"), dialog => ButtonNamed(dialog, "キャンセル").PerformClick());
        Require(store.Load().Count == 1, "Cancelled deletion removed the profile.");
        UseModal<NoticeDialog>(() => Choose("削除"), dialog => ButtonNamed(dialog, "削除").PerformClick());
        Require(store.Load().Count == 0 && grid.RowCount == 0, "Deleted entry persisted.");
    }
}
