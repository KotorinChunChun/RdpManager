using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using RdpManager.Sharing;
using RdpManager.Windows;

internal static partial class Program
{
    // Invoked only by the opt-in, WDAGUtilityAccount-only guest harness.
    // Do not switch the operator's desktop, change UAC settings or show a real credential prompt.
    private static void ProbeSandboxTransitions(string folder, LanHostWindow host, Process surface)
    {
        string F(string name) => Path.Combine(folder, name);
        void Mark(string name) => File.WriteAllText(F(name), "ok");
        Require(Environment.UserName.Equals("WDAGUtilityAccount", StringComparison.OrdinalIgnoreCase) &&
            folder.StartsWith(@"C:\ae\", StringComparison.OrdinalIgnoreCase) &&
            LanDesktop.IsInteractiveDesktop() && File.Exists(F("fixture.ready")) && host.Sharing &&
            DesktopWindows.GetProcessId(NativeInput.GetForegroundWindow()) == surface.Id, "Requires the QA guest and its synthetic app.");
        Console.WriteLine($"Host elevated={LanAdminHost.IsElevated}; input app={File.ReadAllText(F("surface"))}");
        var position = host.Location;
        if (File.Exists(F("start.check")))
        {
            // The Windows 11 shell may briefly have no HWND visible to this
            // desktop. Check that Start obscures the green test area as well.
            var work = Screen.PrimaryScreen!.Bounds;
            var probe = new Point(work.Width / 3 + 16, work.Height * 2 / 3 + 16);
            bool MarkerVisible()
            {
                using var sample = new Bitmap(1, 1);
                using var g = Graphics.FromImage(sample);
                g.CopyFromScreen(probe, Point.Empty, sample.Size);
                Color c = sample.GetPixel(0, 0);
                return c.G - c.R > 80 && c.G - c.B > 80;
            }
            bool StartIsActive() => !MarkerVisible() && SandboxStartFocused(surface);
            Require(MarkerVisible(), "Test area already obscured.");
            Mark("start.ready");
            LanWait("RWin press in guest", () => NativeInput.KeyWasAlreadyDown(Keys.RWin));
            Mark("start.pressed");
            LanWait("RWin release in guest", () => !NativeInput.KeyWasAlreadyDown(Keys.RWin));
            LanWait("Start menu opened by RWin", StartIsActive, 10000);
            Console.WriteLine($"PASS RWin down, up and visible Start over synthetic marker, shell pid={DesktopWindows.GetProcessId(NativeInput.GetForegroundWindow())}");
            Mark("start.open");
            LanWait("Start menu closed by RWin", () => MarkerVisible() &&
                DesktopWindows.GetProcessId(NativeInput.GetForegroundWindow()) == surface.Id);
            Console.WriteLine("PASS RWin alone opened and dismissed the guest Start menu");
        }
        Mark("win.ready");
        LanWait("Windows key arrived", () => NativeInput.KeyWasAlreadyDown(Keys.LWin));
        Mark("win.down");
        LanWait("Windows key released", () => !NativeInput.KeyWasAlreadyDown(Keys.LWin));
        var cls = new StringBuilder(128);
        nint explorer = 0;
        LanWait("Win+E opened Explorer in guest", () =>
        {
            explorer = NativeInput.GetForegroundWindow();
            return GetClassNameW(explorer, cls, cls.Capacity) > 0 && cls.ToString() == "CabinetWClass";
        }, 10000);
        Console.WriteLine("PASS guest LWin down/up and Win+E opened Windows Explorer");
        // Keep the Explorer we just opened in this empty Sandbox out of the
        // follow-up test's target area. Never send a close to the operator.
        SendMessage(explorer, 0x0010, 0, 0);
        LanWait("test Explorer closed", () => NativeInput.GetForegroundWindow() != explorer);
        Mark("win.received");
        LanWait("moving bar from remote", () => host.Location != position);
        Require(host.Sharing && Screen.FromControl(host).WorkingArea.Contains(host.Bounds), "Bar moved off-screen.");
        Console.WriteLine($"PASS moved remote bar {position} to {host.Location} size={host.Size}");
        Mark("bar.moved");

        nint normal = GetThreadDesktop(GetCurrentThreadId());
        nint alternate = CreateDesktopW("RdmIsolated" + Guid.NewGuid().ToString("N"), 0, 0, 0, 0x1ff, 0);
        Require(alternate != 0 && normal != 0, "Test desktop unavailable.");
        try
        {
            Require(SwitchDesktop(alternate), $"Switch to test desktop failed: {Marshal.GetLastWin32Error()}.");
            LanWait("private desktop pause", () => host.Text.Contains("一時停止") && File.Exists(F("saw.pause")));
            Require(!LanDesktop.IsInteractiveDesktop() && host.Sharing && !surface.HasExited, "Sharing ended on test desktop.");
        }
        finally
        {
            bool back = SwitchDesktop(normal);
            CloseDesktop(alternate);
            Require(back, "Cannot restore synthetic desktop in Sandbox.");
        }
        LanWait("same share resumed", () => host.Sharing && !host.Text.Contains("一時停止") && File.Exists(F("resumed")));
        Require(LanDesktop.IsInteractiveDesktop() && !surface.HasExited, "Target or the signed-in session changed.");
        Console.WriteLine("PASS Sandbox desktop switch and return, same test surface and share; not a UAC prompt");
    }

    private static void CheckSharingTransitions(string folder, LanViewerWindow viewer, LanScreenView view)
    {
        string F(string name) => Path.Combine(folder, name);
        if (File.Exists(F("start.check")))
        {
            void Tap(bool first)
            {
                Require(!LanDesktop.IsInteractiveDesktop() && view.Focused && view.RouteWindowsKey(Keys.RWin, false),
                    "Hidden viewer could not send RWin alone.");
                try
                {
                    if (first) LanWait("RWin down in guest", () => File.Exists(F("start.pressed")));
                }
                finally { Require(view.RouteWindowsKey(Keys.RWin, true), "RWin up not routed."); }
            }
            LanWait("ready for RWin", () => File.Exists(F("start.ready")));
            Tap(true);
            LanWait("Start menu", () => File.Exists(F("start.open")), 11500);
            Tap(false);
        }
        LanWait("ready for Win+E", () => File.Exists(F("win.ready")));
        Require(!LanDesktop.IsInteractiveDesktop() && view.Focused && view.RouteWindowsKey(Keys.LWin, false),
            "Hidden viewer could not relay Win down.");
        try
        {
            LanWait("Win down in guest", () => File.Exists(F("win.down")));
            SendMessage(view.Handle, 0x100, (int)Keys.E, 0x00120001);
            SendMessage(view.Handle, 0x101, (int)Keys.E, unchecked((int)0xc0120001));
        }
        finally { Require(view.RouteWindowsKey(Keys.LWin, true), "Win up not routed."); }
        LanWait("shortcut in guest", () => File.Exists(F("win.received")), 12000);
        ButtonNamed(viewer, "共有バーを移動").PerformClick();
        LanWait("bar acknowledged", () => File.Exists(F("bar.moved")));
        LanWait("no old image", () => viewer.Sharing && !view.Visible && view.FrameSize.IsEmpty &&
            Children(viewer).Any(c => c.Visible && c.Text.Contains("通常画面")));
        Require(!view.RouteWindowsKey(Keys.RWin, false), "Accepted Win while paused.");
        File.WriteAllText(F("saw.pause"), "ok");
        LanWait("restored", () => viewer.Sharing && view.Visible && !view.FrameSize.IsEmpty && LanControlGranted(viewer));
        Require(!view.RouteWindowsKey(Keys.RWin, false), "Key input before another explicit click.");
        File.WriteAllText(F("resumed"), "ok");
        Console.WriteLine("PASS same viewer, bar position command and desktop transition cleared and restored image");
    }

    private static bool SandboxStartFocused(Process target)
    {
        uint id = DesktopWindows.GetProcessId(NativeInput.GetForegroundWindow());
        if (id == 0 || id == target.Id) return false;
        try
        {
            using var shell = Process.GetProcessById((int)id);
            return shell.SessionId == target.SessionId && shell.ProcessName is "StartMenuExperienceHost" or "SearchHost";
        }
        catch (ArgumentException) { return false; }
    }

    private static void CheckSandboxRtcDesktop(string folder)
    {
        using var owner = new Form { FormBorderStyle = FormBorderStyle.None, BackColor = Color.White,
            StartPosition = FormStartPosition.Manual, Bounds = Screen.PrimaryScreen!.Bounds, ShowInTaskbar = false };
        owner.Show();
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(55));
        Task trial = RunLanDataChannel(owner, limit.Token, folder);
        LanWait("WebRTC guest desktop trial", () => trial.IsCompleted, 62000);
        trial.GetAwaiter().GetResult();
    }

    // Only the opt-in WDAG fixture is allowed to capture the live desktop or send
    // real input here. Both WebRTC endpoints are in the guest; no network peer.
    private static async Task CheckRtcInput(LanSession host, LanSession viewer, string folder, CancellationToken cancel)
    {
        string F(string name) => Path.Combine(folder, name);
        Require(Environment.UserName.Equals("WDAGUtilityAccount", StringComparison.OrdinalIgnoreCase) &&
            folder.StartsWith(@"C:\ae\", StringComparison.OrdinalIgnoreCase) && File.Exists(F("fixture.ready")) &&
            LanDesktop.IsInteractiveDesktop(), "Isolated guest required.");
        using var target = StartLanSurface(folder);
        using var live = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        var screen = Screen.PrimaryScreen!;
        var area = screen.Bounds;
        var desktop = new LanDesktop(screen);
        var point = new Point(area.Width / 3 + 16, area.Height * 2 / 3 + 16);
        ushort x = (ushort)LanDesktop.Normalize(point.X, area.Width);
        ushort y = (ushort)LanDesktop.Normalize(point.Y, area.Height);
        // Mouse injection paints the pointer over the click. Compare the decoded
        // color well inside the same text field but outside that pointer.
        var sample = new Point(area.Width / 2, point.Y);
        bool marker = false;
        int received = 0;
        Task? publishing = null, viewing = null;
        async Task Until(string name, Func<bool> check)
        {
            var time = Stopwatch.StartNew();
            while (!check())
            {
                if (publishing?.IsCompleted == true) await publishing;
                if (viewing?.IsCompleted == true) await viewing;
                Require(time.Elapsed.TotalSeconds < 9, "WebRTC guest: " + name);
                await Task.Delay(24, cancel);
            }
        }
        bool IsTarget() => DesktopWindows.GetProcessId(NativeInput.GetForegroundWindow()) == target.Id;
        void Send(LanInput input) => Require(viewer.Send(input), "Input rejected: " + input.Kind);
        try
        {
            await Until("surface", () => File.Exists(F("surface")));
            Require(DesktopWindows.GetProcessId(NativeInput.WindowFromPoint(point)) == target.Id,
                "Synthetic test window is covered.");
            host.ReleaseInput += desktop.Release;
            publishing = host.PublishAsync(Task.FromResult(LanPermission.View),
                token => desktop.CaptureAsync(token, host.EnhancedViewer), desktop.Apply, live.Token);
            viewing = viewer.ViewAsync((frame, _) =>
            {
                using var image = LanDesktop.Decode(frame);
                Require(image.Size == area.Size, "Unexpected guest image size.");
                var color = image.GetPixel(sample.X, sample.Y);
                if (++received <= 2)
                    Console.WriteLine($"Guest sample {color}, PNG={frame[0] == 137}");
                marker = color.ToArgb() == Color.FromArgb(51, 196, 83).ToArgb();
            }, live.Token);
            await Until("exact marker", () => marker && viewer.EnhancedHost);
            Require(!viewer.Send(new(LanEvent.Down, 0, x, y)), "Unexpected read-only input.");
            host.Grant(true);
            await Until("grant", () => viewer.CanControl);
            Send(new(LanEvent.Down, 0, x, y));
            Send(new(LanEvent.Up, 0, x, y));
            await Until("focused synthetic edit", () => File.Exists(F("focus")) && IsTarget());
            Send(new(LanEvent.KeyDown, 0x1e));
            Send(new(LanEvent.KeyUp, 0x1e));
            await Until("guest letter", () => File.Exists(F("typed")));
            Console.WriteLine($"PASS WebRTC guest: exact {area.Width}x{area.Height} marker, click and A in {File.ReadAllText(F("surface"))} app");
            Send(new(LanEvent.KeyDown, 0xe05b));
            await Until("LWin down", () => NativeInput.KeyWasAlreadyDown(Keys.LWin));
            Send(new(LanEvent.KeyUp, 0xe05b));
            await Until("Start displayed", () => !marker && SandboxStartFocused(target) && !NativeInput.KeyWasAlreadyDown(Keys.LWin));
            Console.WriteLine("PASS WebRTC guest: received Start image and shell focus");
            Send(new(LanEvent.KeyDown, 0xe05b));
            await Until("LWin down in Start", () => NativeInput.KeyWasAlreadyDown(Keys.LWin));
            Send(new(LanEvent.KeyUp, 0xe05b));
            await Until("Start dismissed", () => marker && IsTarget());
            host.Grant(false);
            await Until("revoke", () => !viewer.CanControl);
            Require(!viewer.Send(new(LanEvent.KeyDown, 0xe05b)) && !File.Exists(F("unexpected")), "Unexpected input.");
            Console.WriteLine("PASS WebRTC guest: LWin alone, Start open/close, revocation");
        }
        finally
        {
            live.Cancel();
            desktop.Release();
            File.WriteAllText(F("done"), "ok");
            if (publishing != null && viewing != null)
                await Task.WhenAll(publishing, viewing).WaitAsync(TimeSpan.FromSeconds(6)).ConfigureAwait(
                    ConfigureAwaitOptions.ContinueOnCapturedContext | ConfigureAwaitOptions.SuppressThrowing);
            target.WaitForExit(2500);
        }
    }

    private static void CheckSandboxHotkeys()
    {
        Require(Environment.UserName.Equals("WDAGUtilityAccount", StringComparison.OrdinalIgnoreCase) &&
            LanDesktop.IsInteractiveDesktop(), "Requires interactive Sandbox.");
        using var owner = new Form { ClientSize = new Size(520, 350), StartPosition = FormStartPosition.CenterScreen, TopMost = true };
        using var view = new LanScreenView();
        using var image = new Bitmap(520, 350);
        view.Display(LanDesktop.Encode(image), true);
        var events = new List<LanInput>();
        view.Send += events.Add;
        bool returned = false;
        view.ReturnFocus += () => returned = true;
        owner.Controls.Add(view);
        using var shortcut = new FocusReleaseShortcut(() => null, owner, () => null, _ => { });
        shortcut.LanWindowsKey = (key, up) => Form.ActiveForm == owner && view.Focused &&
            NativeInput.GetForegroundWindow() == owner.Handle && view.RouteWindowsKey(key, up);
        view.Engaged += shortcut.Refresh;
        owner.Show();
        owner.Activate();
        view.Focus();
        Application.DoEvents();
        var point = view.PointToScreen(new Point(32, 32));
        Require(NativeInput.WindowFromPoint(point) == view.Handle, "Test focus target obscured.");
        Cursor.Position = point;
        mouse_event(2, 0, 0, 0, 0);
        mouse_event(4, 0, 0, 0, 0);
        LanWait("dedicated input focus", () => NativeInput.GetForegroundWindow() == owner.Handle && view.Focused);
        Application.DoEvents();
        SendMessage(view.Handle, 0x201, 1, 0x00200020);
        SendMessage(view.Handle, 0x202, 0, 0x00200020);
        foreach (var (win, scan) in new[] { (Keys.LWin, 0xe05b), (Keys.RWin, 0xe05c) })
        {
            events.Clear();
            Require(NativeInput.GetForegroundWindow() == owner.Handle && view.Focused, "Sandbox test lost focus.");
            keybd_event((byte)win, (byte)scan, 1, 0);
            keybd_event((byte)win, (byte)scan, 3, 0);
            LanWait("tap up", () => events.Any(i => i == new LanInput(LanEvent.KeyUp, scan)));
            Require(events.Where(e => e.Kind != LanEvent.Move).SequenceEqual(
                new[] { new LanInput(LanEvent.KeyDown, scan), new LanInput(LanEvent.KeyUp, scan) }) &&
                NativeInput.GetForegroundWindow() == owner.Handle, "Bare Windows key was not exclusively relayed.");
            Console.WriteLine($"PASS {win} alone relayed once without opening local Start");
            events.Clear();
            keybd_event((byte)win, (byte)scan, 1, 0);
            try
            {
                LanWait("hook down", () => events.Any(i => i == new LanInput(LanEvent.KeyDown, scan)));
                keybd_event((byte)Keys.E, 0x12, 0, 0);
                keybd_event((byte)Keys.E, 0x12, 2, 0);
                LanWait("normal E message", () => events.Any(i => i == new LanInput(LanEvent.KeyUp, 0x12)));
            }
            finally { keybd_event((byte)win, (byte)scan, 3, 0); }
            LanWait("hook up", () => events.Any(i => i == new LanInput(LanEvent.KeyUp, scan)));
            Console.WriteLine($"Win+E check {win}, foreground={NativeInput.GetForegroundWindow() == owner.Handle}, events=" +
                string.Join(",", events.Select(k => k.Kind.ToString() + (k.Value == scan ? "/Win" : k.Value == 0x12 ? "/E" : ""))));
            Require(events.Where(e => e.Kind != LanEvent.Move).SequenceEqual(new[] { new LanInput(LanEvent.KeyDown, scan), new LanInput(LanEvent.KeyDown, 0x12),
                new LanInput(LanEvent.KeyUp, 0x12), new LanInput(LanEvent.KeyUp, scan) }) &&
                NativeInput.GetForegroundWindow() == owner.Handle, "Win+E was not exclusively relayed.");
        }
        keybd_event((byte)Keys.F12, 0x58, 0, 0);
        keybd_event((byte)Keys.F12, 0x58, 2, 0);
        LanWait("release to viewer", () => returned);
        Require(events.Last().Kind == LanEvent.Release, "F12 not kept local.");
        Console.WriteLine("PASS isolated Windows input through installed keyboard hook, LWin/RWin + E, F12 release");
    }

    [DllImport("user32.dll")]
    private static extern void mouse_event(uint flags, int x, int y, uint data, nuint extra);
    [DllImport("user32.dll")]
    private static extern void keybd_event(byte key, byte scan, uint flags, nuint extra);

    [DllImport("user32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern int GetClassNameW(nint handle, StringBuilder name, int length);
    [DllImport("user32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint CreateDesktopW(string name, nint device, nint mode, int flags, int access, nint attributes);
    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();
    [DllImport("user32.dll")]
    private static extern nint GetThreadDesktop(uint threadId);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SwitchDesktop(nint desktop);
    [DllImport("user32.dll")]
    private static extern bool CloseDesktop(nint desktop);
}
