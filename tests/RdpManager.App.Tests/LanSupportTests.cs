using System.Reflection;
using RdpManager;
using RdpManager.Core;
using RdpManager.Sharing;

internal static partial class Program
{
    private static void CheckLanSupport(string directory)
    {
        using var sample = new Bitmap(1250, 775);
        using (Graphics g = Graphics.FromImage(sample))
        {
            g.Clear(Color.White);
            g.DrawString("原寸画面のテスト Aa 123", Ui.Body, Brushes.Black, 8, 8);
            for (int i = 0; i < 60; ++i)
                g.FillRectangle(i % 2 == 0 ? Brushes.Crimson : Brushes.LimeGreen, i, 50, 1, 20);
        }
        var png = LanDesktop.Encode(sample, lossless: true);
        var old = LanDesktop.Encode(sample);
        using var decoded = LanDesktop.Decode(png);
        using var legacy = LanDesktop.Decode(old);
        using var placeholder = LanDesktop.Decode(LanDesktop.PausePicture);
        Require(png[0] == 137 && old[0] == 255 && legacy.Size == sample.Size && decoded.Size == sample.Size &&
            placeholder.Width != sample.Width, "Expected lossless and legacy pictures.");
        for (int x = 0; x < 60; ++x)
            Require(decoded.GetPixel(x, 56) == sample.GetPixel(x, 56), "Text edge changed.");
        var invalid = png.ToArray();
        invalid[16] = 127;
        try { using var bad = LanDesktop.Decode(invalid); throw new Exception("Oversized PNG accepted."); }
        catch (InvalidDataException) { }
        var work = new Rectangle(-1400, -180, 1360, 900);
        var wanted = LanViewerWindow.FrameWindowBounds(new Rectangle(0, 60, 890, 510), work, sample.Size,
            new Size(16, 85), new Size(480, 300));
        Require(work.Contains(wanted) && wanted.Size == new Size(1266, 860), "Window chrome or work area ignored.");
        Require(LanScreenView.PictureBounds(sample.Size, new Size(1280, 920)) == new Rectangle(15, 72, 1250, 775),
            "Upscaled a native image.");
        using var viewer = new LanViewerWindow(new Profile { Name = "Local QA", Host = "127.0.0.1" }, null);
        // The loopback destination is rejected before opening a socket. Use the
        // resulting real WinForms surface for injected, non-personal frames.
        viewer.Show();
        While(() => !viewer.Finished, 1100);
        Require(viewer.Finished, "Expected loopback connection refusal.");
        viewer.ShowPicture(png, true, false);
        Application.DoEvents();
        var view = ControlOf<LanScreenView>(viewer);
        var area = Screen.FromControl(viewer).WorkingArea;
        var chrome = viewer.Size - view.Size;
        Require(view.Visible && (area.Width < sample.Width + chrome.Width || area.Height < sample.Height + chrome.Height ||
            view.Picture.Size == sample.Size && view.ClientSize == sample.Size),
            $"Window shrank original frame, {view.ClientSize}, chrome={chrome}, work={area}.");
        Console.WriteLine($"PASS PNG text edges and JPEG compatibility, 1250x775 client={view.ClientSize} work={area} chrome={chrome}");
        viewer.Size = new Size(830, 540);
        Application.DoEvents();
        var fit = view.Picture;
        Require(view.ClientRectangle.Contains(fit) && fit.Width < sample.Width, "Fitted frame clipped.");
        view.OriginalSize = true;
        Application.DoEvents();
        view.AutoScrollPosition = new Point(168, 122);
        Require(view.Picture == new Rectangle(-168, -122, 1250, 775), $"Scroll mismatch: {view.Picture}");
        CheckLanKeys(view);
        view.OriginalSize = false;
        Application.DoEvents();
        Require(view.Picture == fit && view.AutoScrollPosition == Point.Empty, "Scroll offset survived fit.");
        viewer.Size = viewer.MinimumSize;
        Application.DoEvents();
        foreach (var button in Children(viewer).OfType<Button>().Where(b => b.Visible))
            RequireInsideEditor(viewer, button);
        var status = ControlOf<Label>(viewer, c => c.Text.StartsWith("操作できます"));
        Require(status.Width > 100, $"Minimum viewer lacks input status: {status.Size}");
        viewer.ShowPicture([], false, true);
        Require(!view.Visible && view.FrameSize.IsEmpty && Children(viewer).Any(item => item.Visible &&
            item.Text.Contains("通常画面") && item.Text.Contains("RDP") && item.Text.Contains("UAC")),
            "Image remained or instructions missing during pause.");
        Require(LanDesktop.IsDisplaySuspended(6, true) && !LanDesktop.IsDisplaySuspended(6, false) &&
            !LanDesktop.IsDisplaySuspended(87, true) && !LanDesktop.IsDisplaySuspended(5, true),
            "Only a lost RDP display handle is a minimized capture.");
        viewer.ShowPicture(png, true, false);
        Require(view.Visible && view.FrameSize == sample.Size && !view.RouteWindowsKey(Keys.LWin, false),
            "Restored display did not require a fresh click.");
        Console.WriteLine("PASS RDP capture error 6, blank image during pause and restore with fresh input focus");
        viewer.ShowPicture(png, false, false);
        Require(view.Visible && !view.RouteWindowsKey(Keys.LWin, false), "Unexpected input after read-only resume.");
        Console.WriteLine($"PASS 1:1 scroll + back, minimum toolbar and protected pause/resume, dpi={viewer.DeviceDpi}");

        CheckLanBar();
        CheckLanAdvice();
        CheckCatalogInput(directory);
    }

    private static void CheckCatalogInput(string directory)
    {
        var store = new ProfileStore(Path.Combine(directory, "lan-catalog.json"));
        using var catalog = new MainForm(store, isTest: true);
        catalog.Show();
        Application.DoEvents();
        var query = ControlOf<TextBox>(catalog, c => c.AccessibleName == "接続先を検索");
        var button = ButtonNamed(catalog, "このPCを共有");
        Require(LanInputTargets.Allows(query.Handle) && LanInputTargets.Allows(catalog.Handle) &&
            LanInputTargets.Allows(catalog.Handle, query.Handle), "Catalog refused pointer or keyboard input.");
        Require(!LanInputTargets.Allows(button.Handle) && !LanInputTargets.Allows(catalog.Handle, button.Handle) &&
            !LanInputTargets.Allows(0), "Share launcher or invalid window is operable.");
        using var publisher = new LanHostWindow(isTest: true);
        publisher.Show(catalog);
        Application.DoEvents();
        Require(!LanInputTargets.Allows(publisher.Handle) &&
            !LanInputTargets.Allows(ButtonNamed(publisher, "接続申請を受け付ける").Handle) &&
            !LanInputTargets.Allows(catalog.Handle, publisher.Handle), "Approval UI received remote input.");
        publisher.Close();
        catalog.Enabled = false;
        Require(!LanInputTargets.Allows(query.Handle), "Disabled catalog received remote input.");
        catalog.Enabled = true;
        Require(LanInputTargets.Allows(query.Handle), "Catalog input not restored.");
        catalog.Close();
        Console.WriteLine("PASS catalog pointer and focused keys, share button, owned publisher and disabled catalog protected");
    }

    private static void CheckLanKeys(LanScreenView view)
    {
        const BindingFlags scope = BindingFlags.NonPublic | BindingFlags.Instance;
        var type = view.GetType();
        var events = new List<LanInput>();
        view.Send += events.Add;
        bool returned = false;
        view.ReturnFocus += () => returned = true;
        void Click()
        {
            var click = new MouseEventArgs(MouseButtons.Left, 1, 7, 9, 0);
            type.GetMethod("OnMouseDown", scope)!.Invoke(view, [click]);
            type.GetMethod("OnMouseUp", scope)!.Invoke(view, [click]);
        }
        bool Dispatch(Keys key, bool up, int scan)
        {
            var message = Message.Create(view.Handle, up ? 0x101 : 0x100, (nint)key, (nint)(scan << 16));
            return (bool)type.GetMethod("KeyMessage", scope)!.Invoke(view, [message])!;
        }
        Require(!view.RouteWindowsKey(Keys.LWin, false), "Unfocused Win captured.");
        Click();
        Require(events.Count >= 2 && events[0].Kind == LanEvent.Down &&
            LanDesktop.ScreenPoint(new Rectangle(0, 0, 1250, 775), events[0].X, events[0].Y) == new Point(175, 131),
            $"Scrolled click incorrect, focused={view.Focused}, events={events.Count}.");
        foreach ((Keys key, int scan) in new[] { (Keys.LWin, 0xe05b), (Keys.RWin, 0xe05c) })
        {
            int count = events.Count;
            Require(view.RouteWindowsKey(key, false) && view.RouteWindowsKey(key, false) &&
                Dispatch(key, false, scan & 0x7f) && Dispatch(Keys.E, false, 0x12) &&
                Dispatch(Keys.E, true, 0x12) && view.RouteWindowsKey(key, true) &&
                events.Skip(count).SequenceEqual(new[] { new LanInput(LanEvent.KeyDown, scan),
                    new LanInput(LanEvent.KeyDown, 0x12), new LanInput(LanEvent.KeyUp, 0x12),
                    new LanInput(LanEvent.KeyUp, scan) }), "Win+E duplicate or incorrect order.");
        }
        Require(LanDesktop.CanSendKey(0xe05b) && LanDesktop.CanSendKey(0xe05c) && !LanDesktop.CanSendKey(0x5b) &&
            !LanDesktop.CanSendKey(0x58) && !LanDesktop.CanSendKey(0xe058), "Win/F12 filter mismatch.");
        Require(view.RouteWindowsKey(Keys.RWin, false) && Dispatch(Keys.F12, false, 0x58) && returned &&
            events.Last().Kind == LanEvent.Release && !view.RouteWindowsKey(Keys.RWin, true), "F12 did not release.");
        Click();
        Require(view.RouteWindowsKey(Keys.LWin, false), "Win input didn't resume.");
        type.GetMethod("OnLostFocus", scope)!.Invoke(view, [EventArgs.Empty]);
        Require(events.Last().Kind == LanEvent.Release && !view.RouteWindowsKey(Keys.LWin, false), "Lock escaped focus.");
        Console.WriteLine("PASS scrolled click 7,9 -> 175,131, L/R Win+E once, F12, focus loss, read-only");
    }

    private static void CheckLanBar()
    {
        using var window = new LanHostWindow(isTest: true);
        window.Show();
        Application.DoEvents();
        var screen = Screen.FromControl(window);
        var type = window.GetType();
        const BindingFlags scope = BindingFlags.Instance | BindingFlags.NonPublic;
        void Set(string name, object value) => type.GetField(name, scope)!.SetValue(window, value);
        void Call(string name) => type.GetMethod(name, scope)!.Invoke(window, null);
        using var session = new LanSession(new MemoryStream());
        session.Grant(true);
        Set("_session", session);
        Set("_screen", screen);
        Set("_peer", System.Net.IPAddress.Loopback);
        Set("<Sharing>k__BackingField", true);
        ((Control)type.GetField("_settings", scope)!.GetValue(window)!).Visible = false;
        foreach (var name in new[] { "_stop", "_control" })
            ((Control)type.GetField(name, scope)!.GetValue(window)!).Visible = true;
        Call("ShowSharedBar");
        var positions = new HashSet<Point>();
        for (int i = 0; i < 4; ++i)
        {
            Application.DoEvents();
            Require(positions.Add(window.Location) && screen.WorkingArea.Contains(window.Bounds) &&
                !window.Bounds.Contains(new Point(screen.WorkingArea.Left + screen.WorkingArea.Width / 2,
                    screen.WorkingArea.Top + screen.WorkingArea.Height / 2)) &&
                window.Height <= 108 * window.DeviceDpi / 96 && window.Width < 488 * window.DeviceDpi / 96,
                $"Sharing bar size/position {window.Bounds}, work={screen.WorkingArea}");
            foreach (var button in Children(window).OfType<Button>().Where(b => b.Visible))
                RequireInsideEditor(window, button);
            Require(ButtonNamed(window, "操作を取り消す").Visible && ButtonNamed(window, "共有を停止").Visible, "Controls missing.");
            ButtonNamed(window, "移動").PerformClick();
        }
        Require(!LanInputTargets.Allows(window.Handle) &&
            !LanInputTargets.Allows(ButtonNamed(window, "操作を取り消す").Handle) &&
            !LanInputTargets.Allows(ButtonNamed(window, "共有を停止").Handle), "Remote access to publisher controls.");
        var size = window.Size;
        var reserve = type.GetMethod("ReservePublisher", BindingFlags.Static | BindingFlags.NonPublic)!;
        using (var single = (Mutex?)reserve.Invoke(null, null))
        {
            if (single is not null)
                Require(reserve.Invoke(null, null) == null, "Duplicate publisher was allowed.");
        }
        session.SetPaused(true);
        Call("UpdateSharedState");
        ButtonNamed(window, "操作を取り消す").PerformClick();
        session.SetPaused(false);
        Call("UpdateSharedState");
        Require(!session.CanControl && ButtonNamed(window, "操作を許可").Enabled, "Pause revocation failed.");
        Call("EndViewer");
        Require(!window.Sharing && window.Width >= 500 && window.Text.StartsWith("このPCを共有"), "Host not restored.");
        Console.WriteLine($"PASS compact bar size={size}, four corners, revoke during pause, host restored");
    }

    private static void CheckLanAdvice()
    {
        var local = LanSignInProbe.ReadSessions(0); // WTS_CURRENT_SERVER_HANDLE
        Console.WriteLine($"Local Windows WTS sign-in state (no user names): {local}");
        var target = new Profile { Name = "Local QA", Host = "192.0.2.1", LastMethod = ConnectionMethod.LanInvite };
        Require(LanSignInProbe.CheckAsync(target, default).GetAwaiter().GetResult() == LanSignIn.Unknown &&
            LanSignInProbe.CheckAsync(target with { Host = "192.168.81.5", GatewayHost = "gw.example.invalid" }, default)
                .GetAwaiter().GetResult() == LanSignIn.Unknown, "Non-LAN or gateway queried.");
        using var dialog = new LanConnectionDialog(target);
        dialog.Show();
        Application.DoEvents();
        var code = ControlOf<TextBox>(dialog);
        code.Text = "synthetic";
        foreach (var state in Enum.GetValues<LanSignIn>())
        {
            dialog.ShowSignInStatus(state);
            Application.DoEvents();
            var hint = ControlOf<Label>(dialog, x => x.AccessibleName == "接続先のサインイン状態");
            Require(hint.Visible && hint.Text == LanSignInProbe.Describe(state) && code.Text == "synthetic" &&
                dialog.Method == ConnectionMethod.LanInvite, "Sign-in answer replaced selection.");
            RequireInsideEditor(dialog, hint);
            RequireInsideEditor(dialog, code);
            RequireInsideEditor(dialog, (Button)dialog.AcceptButton!);
        }
        Require(LanDesktop.Classify(true, true, false) == LanSurfaceState.Protected &&
            LanDesktop.Classify(true, true, true) == LanSurfaceState.Ready &&
            LanDesktop.Classify(false, true, false) == LanSurfaceState.Ended &&
            LanDesktop.Classify(true, false, true) == LanSurfaceState.Ended, "Desktop transition policy.");
        const string path = @"C:\Test Path\RdpManager.exe";
        var options = LanAdminHost.LaunchOptions(path, false, false);
        Require(options.UseShellExecute && options.Verb == "runas" && options.Arguments == "--lan-admin-tray" &&
            LanAdminHost.LaunchOptions(path, true, true).Arguments == "--lan-admin-open --test" &&
            LanAdminHost.IsOurCommand(LanAdminHost.StartupCommand(path), path) &&
            !LanAdminHost.IsOurCommand(LanAdminHost.StartupCommand(path) + " --test", path) &&
            LanAdminHost.PrivilegeText(true).Contains("管理者アプリも") && LanAdminHost.PrivilegeText(false).Contains("通常アプリのみ"),
            "Elevation scope or registration mismatch.");
        Console.WriteLine("PASS session advice states, registration path isolation, explicit UAC launch plan, protected/ended states");
    }
}
