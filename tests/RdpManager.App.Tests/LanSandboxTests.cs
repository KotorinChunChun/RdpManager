using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using RdpManager;
using RdpManager.Core;
using RdpManager.Sharing;
using RdpManager.Windows;

internal static partial class Program
{
    // Opt-in isolated Windows test. No test command exists in the application.
    // Only an empty Windows Sandbox with our temporary fixture mapping may act as a host.
    private static int LanSandbox(string role, string folder)
    {
        Control.CheckForIllegalCrossThreadCalls = true;
        using var context = new ApplicationContext();
        using var start = new System.Windows.Forms.Timer { Interval = 30 };
        int result = -1;
        start.Tick += (_, _) =>
        {
            start.Stop();
            result = ExecuteLanTrial(role, folder);
            context.ExitThread();
        };
        start.Start();
        Application.Run(context);
        return result;
    }

    private static int ExecuteLanTrial(string role, string folder)
    {
        try
        {
            folder = Path.GetFullPath(folder);
            bool isViewer = role is "viewer" or "invite-viewer";
            if (!isViewer)
                Require(Environment.UserName.Equals("WDAGUtilityAccount", StringComparison.OrdinalIgnoreCase) &&
                    folder.StartsWith(@"C:\ae\", StringComparison.OrdinalIgnoreCase) &&
                    LanDesktop.IsInteractiveDesktop(), "Requires the interactive QA Sandbox.");
            Require(File.Exists(Path.Combine(folder, "fixture.ready")), "Missing isolated fixture.");
            if (isViewer)
            {
                Require(!LanDesktop.IsInteractiveDesktop(), "Run only in an isolated test desktop.");
                if (File.Exists(Path.Combine(folder, "rtc.check"))) LanRtcViewerTrial(folder, role == "invite-viewer");
                else if (role == "viewer") LanViewerTrial(folder);
                else LanInvitationViewer(folder);
            }
            else if (role == "surface") LanTestSurface(folder);
            else if (role == "hotkeys") CheckSandboxHotkeys();
            else if (role == "rtc-desktop") CheckSandboxRtcDesktop(folder);
            else if (File.Exists(Path.Combine(folder, "rtc.check")) && role is "host" or "invite-host")
                LanRtcHostTrial(folder, role == "invite-host");
            else if (role == "invite-host") LanInvitationHost(folder);
            else if (role == "host") LanHostTrial(folder);
            else throw new ArgumentException("Unknown Sandbox test.");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex);
            return 2;
        }
    }

    private static void LanWait(string reason, Func<bool> condition, int ms = 6000)
    {
        While(() => !condition(), ms);
        Require(condition(), "Timeout: " + reason);
    }

    private static ProfileStore LanStore(string folder, string address)
    {
        var store = new ProfileStore(Path.Combine(folder, "test-data", "profiles.json"));
        store.Save([new Profile { Name = "QA display", Host = address }]);
        return store;
    }

    // The shared QA directory carries only an encrypted, one-use test invitation.
    // The receiving key lives for the duration of this test process.
    private static void WriteFixture(string path, byte[] bytes)
    {
        File.WriteAllBytes(path + ".tmp", bytes);
        File.Move(path + ".tmp", path);
    }

    private static void CheckHostControl(MainForm main, LanHostWindow host, string folder, Process surface)
    {
        string F(string name) => Path.Combine(folder, name);
        var session = Process.GetCurrentProcess().SessionId;
        if (File.Exists(F("support.check")))
        {
            LanWait("first host frame", () => host.Sharing);
            var monitor = Screen.PrimaryScreen!.Bounds;
            var target = new Point(monitor.Width / 3 + 16, monitor.Height * 2 / 3 + 16);
            Console.WriteLine($"Before marker: host={host.Bounds} target={target} surface visible={DesktopWindows.GetProcessId(NativeInput.WindowFromPoint(target)) == surface.Id} screen={monitor} desktop={LanDesktop.IsInteractiveDesktop()}");
        }
        LanWait("read-only marker", () => host.Sharing && File.Exists(F("readonly")), 14000);
        Require(!File.Exists(F("clicked")), "Read-only input reached target.");
        var handle = main.Handle;
        ButtonNamed(main, "タスクトレイに格納").PerformClick();
        Require(!main.Visible && host.Visible && host.Sharing, "Tray interrupted sharing or hid the controls.");
        ButtonNamed(host, "操作を許可").PerformClick();
        LanWait("remote test edit", () => File.Exists(F("typed")), 16000);
        if (File.Exists(F("support.check"))) ProbeSandboxTransitions(folder, host, surface);
        ButtonNamed(host, "操作を取り消す").PerformClick();
        LanWait("withdrawal", () => File.Exists(F("revoked")), 11000);
        Require(!File.Exists(F("unexpected")) && Process.GetCurrentProcess().SessionId == session &&
            !surface.HasExited && LanDesktop.IsInteractiveDesktop() && host.Sharing && !main.Visible,
            "Unexpected input, window or session change.");
        main.ShowManager();
        Require(main.Visible && main.Handle == handle && host.Visible && host.Sharing, "Restore interrupted sharing.");
        File.WriteAllText(F("restored"), "ok");
        Console.WriteLine("PASS live tray hide/restore, initial read only, click and A permitted, revoked click and A blocked");
    }

    private static bool LanControlGranted(LanViewerWindow viewer) =>
        Children(viewer).OfType<Label>().Any(c => c.Text.StartsWith("操作できます"));

    private static Action CheckViewerControl(LanViewerWindow viewer, string folder)
    {
        string F(string name) => Path.Combine(folder, name);
        var view = ControlOf<LanScreenView>(viewer);
        // First-frame delivery can precede the fixture input window's first paint.
        // Wait for its marker in the decoded image, never click a guessed location.
        var point = Point.Empty;
        var expected = Color.FromArgb(51, 196, 83);
        int samples = 0;
        bool MarkerReady()
        {
            if (!point.IsEmpty) return true;
            if (!viewer.Sharing || !view.Visible || view.Width < 40 || view.Height < 40) return false;
            using var image = new Bitmap(view.Width, view.Height);
            view.DrawToBitmap(image, view.ClientRectangle);
            samples++;
            if (samples == 1 || samples == 50)
                Console.WriteLine($"Probe: view={view.Size} picture={view.Picture}, target sample={image.GetPixel(image.Width / 3 + 16, image.Height * 2 / 3 + 16)}");
            for (int x = image.Width / 3; x < image.Width / 2; x += 4)
            for (int y = image.Height / 2; y < image.Height - 12; y += 4)
            {
                var c = image.GetPixel(x, y);
                if (Math.Abs(c.R - expected.R) + Math.Abs(c.G - expected.G) + Math.Abs(c.B - expected.B) >= 24) continue;
                point = new Point(x + 12, y + 12);
                return true;
            }
            return false;
        }
        LanWait("synthetic input marker", MarkerReady);
        Console.WriteLine($"PASS viewer {view.Width}x{view.Height}, marker at {point}, samples={samples}");
        void Click()
        {
            viewer.Activate();
            view.Focus();
            Require(view.Focused, "Viewer is not focused.");
            int coords = point.X | (point.Y << 16);
            SendMessage(view.Handle, 0x201, 1, coords);
            SendMessage(view.Handle, 0x202, 0, coords);
        }
        void Letter()
        {
            SendMessage(view.Handle, 0x100, (int)Keys.A, 0x001e0001);
            SendMessage(view.Handle, 0x101, (int)Keys.A, unchecked((int)0xc01e0001));
        }
        Click();
        While(() => !File.Exists(F("clicked")), 350);
        Require(!File.Exists(F("clicked")), "Read-only viewer was able to click.");
        File.WriteAllText(F("readonly"), "ok");
        LanWait("control", () => LanControlGranted(viewer));
        Letter();
        While(() => !File.Exists(F("typed")), 150);
        Require(!File.Exists(F("typed")), "Input before focusing the picture.");
        Click();
        LanWait("fixture click", () => File.Exists(F("clicked")));
        LanWait("fixture focus", () => File.Exists(F("focus")));
        Letter();
        LanWait("fixture letter", () => File.Exists(F("typed")));
        if (File.Exists(F("support.check"))) CheckSharingTransitions(folder, viewer, view);
        LanWait("revoke", () => !LanControlGranted(viewer) && viewer.Sharing);
        Click();
        Letter();
        While(() => !File.Exists(F("unexpected")), 450);
        Require(!File.Exists(F("unexpected")), "Input delivered after revoke.");
        File.WriteAllText(F("revoked"), "ok");
        LanWait("tray restore", () => File.Exists(F("restored")));
        return () =>
        {
            // Recheck against a *new* frame after restoring the manager.
            expected = Color.FromArgb(161, 70, 213);
            point = Point.Empty;
            LanWait("updated marker after restore", MarkerReady, 10000);
            Console.WriteLine($"PASS updated marker at {point}");
            Click();
        };
    }

    private static Process StartLanSurface(string folder) =>
        Process.Start(new ProcessStartInfo(Environment.ProcessPath!)
        {
            ArgumentList = { typeof(Program).Assembly.Location, "--lan-sandbox", "surface", folder },
            UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden
        })!;

    private static void LanInvitationHost(string folder)
    {
        string F(string name) => Path.Combine(folder, name);
        var session = Process.GetCurrentProcess().SessionId;
        using var main = new MainForm(new ProfileStore(Path.Combine(folder, "owner", "profiles.json")), isTest: true);
        main.Show();
        ButtonNamed(main, "このPCを共有").PerformClick();
        using var host = Application.OpenForms.OfType<LanHostWindow>().Single();
        SelectDirectLan(host);
        host.Location = new Point(12, 12);
        using var surface = StartLanSurface(folder);
        try
        {
            LanWait("test surface", () => File.Exists(F("surface")), 10000);
            var ip = ControlOf<ComboBox>(host, c => c.AccessibleName == "共有元の LAN アドレス").SelectedItem!;
            WriteFixture(F("private.address"), Encoding.UTF8.GetBytes(ip.ToString()!));
            LanWait("viewer key", () => File.Exists(F("viewer.pub")), 25000);
            using var key = RSA.Create();
            key.ImportSubjectPublicKeyInfo(File.ReadAllBytes(F("viewer.pub")), out _);
            // Leave a TCP connection in the backlog. No TLS or sharing request can complete yet.
            using (var pending = new LanListener((IPAddress)ip))
            {
                WriteFixture(F("pending"), key.Encrypt(Encoding.ASCII.GetBytes(pending.Invitation.Code), RSAEncryptionPadding.OaepSHA256));
                LanWait("invitation connection timeout", () => File.Exists(F("timed-out")), 22000);
            }
            foreach (bool allow in new[] { false, true })
            {
                ButtonNamed(host, "招待コードを発行").PerformClick();
                var box = ControlOf<TextBox>(host, b => b.AccessibleName == "招待コード");
                Require(box.Visible && box.Text.StartsWith("RDM1-") && host.Listening, "No invitation.");
                WriteFixture(F(allow ? "invite2" : "invite1"), key.Encrypt(Encoding.ASCII.GetBytes(box.Text), RSAEncryptionPadding.OaepSHA256));
                var read = ButtonNamed(host, "閲覧のみ許可");
                LanWait("incoming invitation", () => read.Visible, 18000);
                Require(!host.Sharing && box.TextLength == 0, "Premature sharing or lingering invitation.");
                if (!allow)
                {
                    ButtonNamed(host, "拒否").PerformClick();
                    LanWait("decline", () => !host.Listening);
                    continue;
                }
                read.PerformClick();
                CheckHostControl(main, host, folder, surface);
                LanWait("viewer disconnect", () => !host.Listening && !host.Sharing, 22000);
            }
            Require(!surface.HasExited && LanDesktop.IsInteractiveDesktop() && Process.GetCurrentProcess().SessionId == session,
                "Invitation disconnect changed the Windows session.");
            Console.WriteLine("PASS invite grant, revocation and disconnect kept the same signed-in session");
        }
        finally
        {
            File.WriteAllText(F("done"), "ok");
            surface.WaitForExit(2500);
            host.Close();
        }
    }

    private static void LanInvitationViewer(string folder)
    {
        string F(string name) => Path.Combine(folder, name);
        var store = LanStore(folder, File.ReadAllText(F("private.address")));
        using var main = new MainForm(store, isTest: true);
        main.Show();
        Application.DoEvents();
        using var key = RSA.Create(2048);
        WriteFixture(F("viewer.pub"), key.ExportSubjectPublicKeyInfo());
        LanWait("stalled invitation", () => File.Exists(F("pending")), 10000);
        var pending = LanInvitation.Parse(Encoding.ASCII.GetString(
            key.Decrypt(File.ReadAllBytes(F("pending")), RSAEncryptionPadding.OaepSHA256)));
        using (var stalled = new LanViewerWindow(store.Load().Single(), pending))
        {
            bool approval = false;
            foreach (var label in Children(stalled).OfType<Label>())
                label.TextChanged += (_, _) => approval |= label.Text.Contains("承認");
            stalled.Show();
            LanWait("invitation timeout", () => stalled.Finished, 17000);
            Require(!approval && !stalled.Sharing, "Approval shown before the invitation handshake.");
            Require(Children(stalled).OfType<Label>().Any(l => l.Visible && l.Text.Contains("ファイアウォール")),
                "Missing connection timeout guidance.");
            stalled.Close();
            Console.WriteLine("PASS stalled TLS connection did not show approval and explained the connection timeout");
        }
        File.WriteAllText(F("timed-out"), "ok");
        foreach (bool allow in new[] { false, true })
        {
            string invite = F(allow ? "invite2" : "invite1");
            LanWait("invitation", () => File.Exists(invite), 10000);
            UseModal<LanConnectionDialog>(() => ButtonNamed(main, "接続").PerformClick(), dialog =>
            {
                Require(dialog.Method == ConnectionMethod.Rdp, "Refusal changed preference.");
                ControlOf<RadioButton>(dialog, c => c.Text.Contains("招待コード")).Checked = true;
                SelectDirectLan(dialog);
                ControlOf<TextBox>(dialog).Text = Encoding.ASCII.GetString(
                    key.Decrypt(File.ReadAllBytes(invite), RSAEncryptionPadding.OaepSHA256));
                ((Button)dialog.AcceptButton!).PerformClick();
            });
            var viewer = Application.OpenForms.OfType<LanViewerWindow>().Single();
            if (!allow)
            {
                LanWait("decline", () => viewer.Finished, 15000);
                Require(!viewer.Sharing && Children(viewer).OfType<Label>().Any(l => l.Text.Contains("承認されなかった")) &&
                    store.Load().Single().LastMethod == ConnectionMethod.Rdp &&
                    !Application.OpenForms.OfType<SessionWindow>().Any(), "Refusal did not leave the registration intact.");
                viewer.Close();
                Console.WriteLine("PASS invitation rejected without RDP fallback or persistence");
                continue;
            }

            LanWait("invitation image", () => viewer.Sharing || viewer.Finished, 15000);
            Require(viewer.Sharing && main.ManagementStopBlockReason() != null, "No invitation image.");
            var saved = store.Load().Single().LastMethod;
            Require(saved == ConnectionMethod.LanInvite, $"On first frame expected LanInvite, got {saved}.");
            Require(!File.ReadAllText(store.FilePath).Contains("RDM1-"), "Invitation persisted.");
            Require(ControlOf<DataGridView>(main)["status", 0].Value?.ToString() == "画面共有中",
                "Live share status missing.");
            CheckViewerControl(viewer, folder);
            UseModal<NoticeDialog>(main.Close, notice => ((Button)notice.CancelButton!).PerformClick());
            Require(viewer.Sharing && !main.IsDisposed, "Cancel exit cut session.");
            ButtonNamed(main, "切断").PerformClick();
            LanWait("viewer disconnect", () => viewer.IsDisposed);
            Require(main.ManagementStopBlockReason() == null, "Share still alive.");
            UseModal<LanConnectionDialog>(() => ButtonNamed(main, "接続").PerformClick(), dialog =>
            {
                Require(dialog.Method == ConnectionMethod.LanInvite && ControlOf<TextBox>(dialog).TextLength == 0,
                    "Successful mode was not restored.");
                ((Button)dialog.CancelButton!).PerformClick();
            });
            Console.WriteLine("PASS invitation, shared desktop, session status, exit cancel, disconnect and remembered mode");
        }
        main.Close();
    }

    private static void LanTestSurface(string folder)
    {
        using var form = new Form { Text = "Synthetic LAN input", StartPosition = FormStartPosition.Manual,
            ShowInTaskbar = false, TopMost = true, FormBorderStyle = FormBorderStyle.None };
        var monitor = Screen.PrimaryScreen!.Bounds;
        form.Bounds = new Rectangle(monitor.Width / 6, monitor.Height * 2 / 3, monitor.Width * 2 / 3, monitor.Height / 5);
        var text = new TextBox { Multiline = true, Dock = DockStyle.Fill, BackColor = Color.FromArgb(51, 196, 83),
            ForeColor = Color.Black, BorderStyle = BorderStyle.None };
        form.Controls.Add(text);
        string F(string name) => Path.Combine(folder, name);
        int clicks = 0;
        int focusReported = 0;
        bool updated = false;
        text.MouseDown += (_, e) =>
        {
            if (e.Button != MouseButtons.Left || e.X <= 0 || e.Y <= 0) return;
            if (++clicks > 1 && !File.Exists(F("restored"))) File.WriteAllText(F("unexpected"), "click");
            File.WriteAllText(F(clicks == 1 ? "clicked" : "clickedAgain"), "ok");
        };
        bool held = false;
        bool confirmed = false;
        form.Deactivate += (_, _) => { if (held) File.WriteAllText(F("inactive"), "ok"); };
        text.KeyDown += (_, e) =>
        {
            if (e.KeyCode != Keys.ShiftKey) return;
            held = true;
            File.WriteAllText(F("held"), "ok");
        };
        text.KeyUp += (_, e) =>
        {
            if (e.KeyCode != Keys.ShiftKey || !held) return;
            held = false;
            File.WriteAllText(F("released"), "ok");
        };
        text.TextChanged += (_, _) =>
        {
            if (text.Text == "a") File.WriteAllText(F("typed"), "ok");
            else File.WriteAllText(F("unexpected"), "rejected");
        };
        form.Show();
        form.Activate();
        form.Refresh();
        File.WriteAllText(F("surface"), LanAdminHost.IsElevated ? "elevated" : "standard");
        var budget = Stopwatch.StartNew();
        While(() =>
        {
            if (held && !confirmed && text.Focused && Control.ModifierKeys.HasFlag(Keys.Shift))
            {
                confirmed = true;
                File.WriteAllText(F("confirmed"), "ok");
            }
            if (!updated && clicks == 1 && File.Exists(F("restored")))
            {
                updated = true;
                if (File.Exists(F("support.check")))
                {
                    form.TopMost = false;
                    form.TopMost = true;
                    form.Activate();
                }
                text.BackColor = Color.FromArgb(161, 70, 213);
                text.Refresh();
                File.WriteAllText(F("updated"), "ok");
            }
            if (clicks > focusReported && text.Focused && NativeInput.GetForegroundWindow() == form.Handle)
            {
                focusReported = clicks;
                File.WriteAllText(F(clicks == 1 ? "focus" : "refocused"), "ok");
            }
            return !File.Exists(F("done")) && budget.Elapsed.TotalSeconds < 110;
        }, 112000);
        form.Close();
    }

    private static string LanCodeHash(string text)
    {
        var code = System.Text.RegularExpressions.Regex.Match(text, @"[A-F0-9]{4}(?:  [A-F0-9]{4}){3}");
        Require(code.Success, "No comparison displayed.");
        return Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes(code.Value)));
    }

    private static void LanHostTrial(string folder)
    {
        var session = Process.GetCurrentProcess().SessionId;
        string F(string name) => Path.Combine(folder, name);
        using var main = new MainForm(new ProfileStore(Path.Combine(folder, "owner", "profiles.json")), isTest: true);
        main.Show();
        ButtonNamed(main, "このPCを共有").PerformClick();
        using var host = Application.OpenForms.OfType<LanHostWindow>().Single();
        SelectDirectLan(host);
        host.Location = new Point(12, 12);
        var addresses = ControlOf<ComboBox>(host, c => c.AccessibleName == "共有元の LAN アドレス");
        Require(addresses.SelectedItem is IPAddress, "Missing private IPv4.");
        string ip = addresses.SelectedItem!.ToString()!;
        using var surface = StartLanSurface(folder);
        try
        {
            LanWait("test surface", () => File.Exists(F("surface")), 10000);
            ButtonNamed(host, "接続申請を受け付ける").PerformClick();
            Require(host.Listening, "Host failed to listen.");
            WriteFixture(F("private.address"), Encoding.UTF8.GetBytes(ip));
            Console.WriteLine("PASS restricted host waiting for a direct request");
            var read = ButtonNamed(host, "閲覧のみ許可");
            var allow = ButtonNamed(host, "画面と操作を許可");
            LanWait("request", () => read.Visible || File.Exists(F("client.error")), 46000);
            Require(read.Visible && !read.Enabled && !allow.Enabled && !host.Sharing, "Unverified requester.");
            LanWait("caller comparison", () => File.Exists(F("verify")));
            var request = ControlOf<Label>(host, c => c.AccessibleName == "申請元と確認番号");
            string first = LanCodeHash(request.Text);
            Require(first == File.ReadAllText(F("verify")), "Request code mismatch.");
            ControlOf<CheckBox>(host).Checked = true;
            Require(allow.Enabled && read.Enabled, "No decision after comparison.");
            read.PerformClick();
            CheckHostControl(main, host, folder, surface);
            // In a small Sandbox, the restored manager can cover the input window.
            // Never try to send input to the manager itself.
            ButtonNamed(main, "タスクトレイに格納").PerformClick();
            Require(!main.Visible && host.Visible && host.Sharing, "Second tray hide interrupted the share.");
            ButtonNamed(host, "操作を許可").PerformClick();
            LanWait("surface update", () => File.Exists(F("updated")));
            var bounds = Screen.PrimaryScreen!.Bounds;
            var sample = new Point(bounds.Width / 3 + 16, bounds.Height * 2 / 3 + 16);
            Console.WriteLine($"Probe test app visible={DesktopWindows.GetProcessId(NativeInput.WindowFromPoint(sample)) == surface.Id} sample={sample} coveredByBar={host.Bounds.Contains(sample)} bar={host.Bounds} screen={bounds}");
            LanWait("visible test input", () => DesktopWindows.GetProcessId(NativeInput.WindowFromPoint(sample)) == surface.Id);
            LanWait("target holding Shift", () => File.Exists(F("confirmed")), 16000);
            Require(DesktopWindows.GetProcessId(NativeInput.GetForegroundWindow()) == surface.Id,
                "Test input lost focus before disconnect.");
            File.WriteAllText(F("disconnect-now"), "ok");
            LanWait("client disconnected", () => !host.Sharing, 12000);
            LanWait("released Shift", () => File.Exists(F("released")), 5000);
            Require(DesktopWindows.GetProcessId(NativeInput.GetForegroundWindow()) == surface.Id &&
                (Control.ModifierKeys & Keys.Shift) == 0 && !File.Exists(F("inactive")),
                "Sharing window took focus or left a key held on disconnect.");
            Console.WriteLine("PASS viewer disconnect kept focus in the shared application and delivered Shift key-up");
            Require(host.Listening, "Explicit reception stopped after viewer left.");
            main.ShowManager();
            File.WriteAllText(F("again"), "ok");
            LanWait("second request", () => read.Visible && File.Exists(F("verify2")), 17000);
            Require(!read.Enabled && !allow.Enabled && !ControlOf<CheckBox>(host).Checked && !host.Sharing,
                "Old approval survived disconnection.");
            var second = LanCodeHash(request.Text);
            Require(first != second && second == File.ReadAllText(F("verify2")), "Comparison was reused.");
            ControlOf<CheckBox>(host).Checked = true;
            read.PerformClick();
            LanWait("second view", () => host.Sharing && File.Exists(F("readonly2")), 14000);
            Require(!File.Exists(F("unexpected")), "Unexpected additional input.");
            Console.WriteLine("PASS key released on disconnect, fresh approval and different comparison, second request view only");
            ButtonNamed(host, "共有と受付を停止").PerformClick();
            LanWait("stop", () => !host.Listening && !host.Sharing);
            Require(!surface.HasExited && LanDesktop.IsInteractiveDesktop() && Process.GetCurrentProcess().SessionId == session,
                "Disconnect changed the shared Windows session.");
            Console.WriteLine("PASS mouse focused target, A key received, revoke, same Windows session remained active and sharing stopped");
        }
        finally
        {
            File.WriteAllText(F("done"), "ok");
            surface.WaitForExit(2500);
            host.Close();
        }
    }

    private static void LanViewerTrial(string folder)
    {
        string F(string name) => Path.Combine(folder, name);
        var store = LanStore(folder, File.ReadAllText(F("private.address")));
        using var main = new MainForm(store, isTest: true);
        try
        {
            main.Show();
            Application.DoEvents();
            UseModal<LanConnectionDialog>(() => ButtonNamed(main, "接続").PerformClick(), dialog =>
            {
                ControlOf<RadioButton>(dialog, c => c.Text.Contains("接続を申請")).Checked = true;
                SelectDirectLan(dialog);
                ((Button)dialog.AcceptButton!).PerformClick();
            });
            using var viewer = Application.OpenForms.OfType<LanViewerWindow>().Single();
            Label? Comparison() => Children(viewer).OfType<Label>().FirstOrDefault(c => c.Text.Contains("確認番号"));
            LanWait("verification", () => Comparison() != null || viewer.Finished, 17000);
            if (viewer.Finished)
                throw new InvalidOperationException("Connect failed: " +
                    string.Join(" ", Children(viewer).OfType<Label>().Where(c => c.Visible).Select(c => c.Text)));
            Require(!viewer.Sharing, "Visible without approval.");
            File.WriteAllText(F("verify.temp"), LanCodeHash(Comparison()!.Text));
            File.Move(F("verify.temp"), F("verify"));
            LanWait("first picture", () => viewer.Sharing || viewer.Finished, 12000);
            Require(viewer.Sharing, "Session terminated before first picture.");
            Require(store.Load().Single().LastMethod == ConnectionMethod.LanRequest, "Request method was not saved.");
            var view = ControlOf<LanScreenView>(viewer);
            var click = CheckViewerControl(viewer, folder);
            LanWait("grant after revoke", () => LanControlGranted(viewer), 8000);
            int sent = 0;
            view.Send += input => { if (input.Kind == LanEvent.Down) sent++; };
            click();
            Require(sent == 1, "Second click was not sent.");
            LanWait("focus after tray restore", () => File.Exists(F("refocused")));
            SendMessage(view.Handle, 0x100, (int)Keys.ShiftKey, 0x002a0001);
            LanWait("held Shift", () => File.Exists(F("held")) && File.Exists(F("disconnect-now")), 10000);
            viewer.Close();
            LanWait("resumed reception", () => File.Exists(F("again")), 15000);
            UseModal<LanConnectionDialog>(() => ButtonNamed(main, "接続").PerformClick(), dialog =>
            {
                Require(dialog.Method == ConnectionMethod.LanRequest, "Request preference missing.");
                SelectDirectLan(dialog);
                ((Button)dialog.AcceptButton!).PerformClick();
            });
            using var second = Application.OpenForms.OfType<LanViewerWindow>().Single();
            Label? SecondComparison() => Children(second).OfType<Label>().FirstOrDefault(c => c.Text.Contains("確認番号"));
            LanWait("second comparison", () => SecondComparison() != null, 15000);
            File.WriteAllText(F("verify.temp"), LanCodeHash(SecondComparison()!.Text));
            File.Move(F("verify.temp"), F("verify2"));
            LanWait("reapproved received", () => second.Sharing, 12000);
            Require(Children(second).OfType<Label>().Any(c => c.Text.StartsWith("閲覧のみ")), "Unexpected control restoration.");
            File.WriteAllText(F("readonly2"), "ok");
            LanWait("disconnect", () => second.Finished);
            Require(!second.Sharing && !ControlOf<LanScreenView>(second).Visible && main.ManagementStopBlockReason() is null,
                "Stale picture or active connection after stopping.");
            second.Close();
            main.Close();
            Console.WriteLine("PASS mouse + key in isolated Windows target, no input after local revocation, stale picture removed");
        }
        catch
        {
            File.WriteAllText(F("client.error"), "stop");
            throw;
        }
    }
}
