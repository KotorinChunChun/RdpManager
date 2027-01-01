using System.Diagnostics;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32;
using RdpManager;
using RdpManager.Core;
using RdpManager.RemoteDesktop;
using RdpManager.Recording;
using RdpManager.Windows;

internal static class DualMonitorTest
{
    internal static int CheckPhysicalOutputs()
    {
        try
        {
            var current = DesktopMonitorMap.Read().OrderBy(monitor => monitor.Bounds.Left).ToArray();
            Ensure(current.Length >= 3, "Connect three physical monitors for this test.");
            var selected = new[] { current[0], current[^1] };
            MonitorDisplay[] configured = [new(selected[0].DeviceName, new(640, 800)), new(selected[1].DeviceName, new(800, 600))];
            var profile = new Profile { Host = "127.0.0.1", Name = "モニター全画面検証", Monitors = new(MonitorMode.EmbeddedDual, Displays: configured) };
            using var session = new SessionWindow(profile, profile.Options, false, _ => { }, (_, _) => true, () => { },
                preferences: () => new GlobalPreferences(FullScreenOnMaximize: true));
            const BindingFlags privateInstance = BindingFlags.Instance | BindingFlags.NonPublic;
            typeof(SessionWindow).GetField("_initialStarted", privateInstance)!.SetValue(session, true);
            session.ShowDetached();
            using var view = new DualMonitorView(EmbeddedMonitorLayout.FromSelection(configured, current));
            ((Panel)typeof(SessionWindow).GetField("_surface", privateInstance)!.GetValue(session)!).Controls.Add(view);
            typeof(SessionWindow).GetField("_dualView", privateInstance)!.SetValue(session, view);
            typeof(SessionWindow).GetProperty(nameof(SessionWindow.HasConnection), privateInstance)!.SetValue(session, true);
            var assigned = typeof(SessionWindow).GetMethod("ChooseScreenMode", privateInstance)!;
            typeof(SessionWindow).GetMethod("UpdateDualDesktopSize", privateInstance)!.Invoke(session, null);
            typeof(SessionWindow).GetMethod("SetStatus", privateInstance)!.Invoke(session, ["接続中", null, false]);
            assigned.Invoke(session, [true]);
            Application.DoEvents();
            Rectangle occupied = DesktopMonitorMap.BoundsOf(selected.Select(monitor => monitor.Bounds));
            Ensure(session.IsFullScreen && session.Bounds == occupied && session.Region is not null &&
                selected.All(monitor => session.Region.IsVisible(session.PointToClient(Center(monitor.Bounds)))) &&
                current.Except(selected).All(monitor => !session.Region.IsVisible(session.PointToClient(Center(monitor.Bounds)))),
                "The fullscreen window covered an unselected monitor or missed a selected monitor.");
            var projections = view.Projections().ToArray();
            Ensure(projections.Length == 2 && projections.Select((item, index) =>
                selected[index].Bounds.Contains(view.RectangleToScreen(item.Destination))).All(fits => fits),
                "The physical output rectangles were not mapped to the chosen monitors.");
            var choices = (ContextMenuStrip)typeof(SessionWindow).GetField("_dualLayoutMenu", privateInstance)!.GetValue(session)!;
            VerifyBars();
            OpenSwitch(selected[0]);
            choices.Items.OfType<ToolStripMenuItem>().ElementAt(2).PerformClick();
            VerifySingleOutput(selected[0], 1);
            OpenSwitch(selected[0]);
            choices.Items.OfType<ToolStripMenuItem>().ElementAt(0).PerformClick();
            VerifyBars();
            OpenSwitch(selected[1]);
            choices.Items.OfType<ToolStripMenuItem>().ElementAt(1).PerformClick();
            VerifySingleOutput(selected[1], 0);
            OpenSwitch(selected[1]);
            choices.Items.OfType<ToolStripMenuItem>().ElementAt(2).PerformClick();
            VerifySingleOutput(selected[1], 1);

            DesktopMonitor unused = current[1];
            MoveInDialog(1, unused);
            VerifySingleOutput(unused, 1);
            choices.Items.OfType<ToolStripMenuItem>().ElementAt(0).PerformClick();
            Ensure(session.Bounds == Rectangle.Union(selected[0].Bounds, unused.Bounds) &&
                !session.Region!.IsVisible(session.PointToClient(Center(selected[1].Bounds))) && view.Projections().Count() == 2,
                "Returning to both screens occupied the released display or lost the moved assignment.");
            MoveInDialog(0, unused);
            var grouped = view.Projections().ToArray();
            Ensure(session.Bounds == unused.Bounds && grouped.Length == 2 &&
                !grouped[0].Destination.IntersectsWith(grouped[1].Destination) &&
                grouped.All(item => unused.Bounds.Contains(view.RectangleToScreen(item.Destination))),
                "Two screens assigned to one monitor did not fit independently.");
            session.LeaveFullScreen();
            Ensure(!session.IsFullScreen && session.Region is null && view.Projections().Count() == 2,
                "Leaving fullscreen did not restore the windowed layout.");
            session.PlaceAt(Center(selected[1].Bounds));
            session.WindowState = FormWindowState.Maximized;
            Application.DoEvents();
            Ensure(session.IsFullScreen && session.Bounds == selected[1].Bounds && view.Projections().Count() == 2,
                "The automatic fullscreen jumped to the saved fullscreen monitor.");
            session.LeaveFullScreen();
            assigned.Invoke(session, [true]);
            Ensure(session.Bounds == unused.Bounds && view.Projections().Count() == 2,
                "An explicit fullscreen did not use the updated destination settings.");
            session.LeaveFullScreen();
            Console.WriteLine($"PASS On {current.Length} physical displays: choose, move, release unselected screens, share one output, restore and maximize again");
            return 0;

            void OpenSwitch(DesktopMonitor monitor)
            {
                var button = Descendants(session).OfType<ToolbarButton>().Single(item =>
                    item.Visible && item.AccessibleName == "リモート画面を切り替える" &&
                    Screen.FromControl(item).DeviceName == monitor.DeviceName);
                button.PerformClick();
                Ensure(choices.Visible, "The per-monitor screen-switch menu did not open.");
            }

            void VerifyBars()
            {
                var bars = Descendants(session).OfType<SessionToolRow>().Where(bar => bar.Visible).ToArray();
                Ensure(bars.Length == 2, "Every active physical display must have a toolbar.");
                for (int index = 0; index < selected.Length; index++)
                {
                    var bar = bars.Single(candidate => Screen.FromControl(candidate).DeviceName == selected[index].DeviceName);
                    var change = Descendants(bar).Single(control => control.AccessibleName == "リモート画面を切り替える");
                    var destination = Descendants(bar).Single(control => control.AccessibleName == "画面構成・表示先");
                    var resolution = Descendants(bar).OfType<ResolutionComboBox>().Single(control => control.Visible);
                    Ensure(change.Visible && destination.Visible && change.Right <= destination.Left &&
                        resolution.AccessibleName == $"画面 {index + 1} の解像度" &&
                        selected[index].Bounds.Contains(resolution.RectangleToScreen(resolution.ClientRectangle)),
                        "The toolbar order or monitor-specific resolution control is wrong.");
                }
                var pin = Descendants(session).OfType<Button>().Single(button => button.Visible &&
                    button.AccessibleName == "全画面バーのピン留め" && Screen.FromControl(button).DeviceName == selected[1].DeviceName);
                pin.PerformClick();
                var projected = view.Projections().ToArray();
                Ensure(view.RectangleToScreen(projected[0].Clip).Top == selected[0].Bounds.Top &&
                    view.RectangleToScreen(projected[1].Clip).Top > selected[1].Bounds.Top,
                    "Pinning the second bar reserved space on the wrong output.");
                pin.PerformClick();
            }

            void VerifySingleOutput(DesktopMonitor monitor, int index)
            {
                var single = view.Projections().Single();
                Ensure(session.Bounds == monitor.Bounds && monitor.Bounds.Contains(view.RectangleToScreen(single.Destination)) &&
                    single.Source == view.MonitorLayout.Source(index) && current.Where(item => item != monitor).All(item =>
                        !session.Region!.IsVisible(session.PointToClient(Center(item.Bounds)))),
                    "Single screen mode did not release every unassigned monitor, or showed the wrong remote screen.");
            }

            void MoveInDialog(int index, DesktopMonitor destination)
            {
                var edit = typeof(SessionWindow).GetMethod("EditFullScreenDestination", privateInstance)!;
                Program.UseModal<FullScreenDestinationEditor>(() => edit.Invoke(session, [null]), dialog =>
                {
                    Descendants(dialog).OfType<Button>().Single(button => button.AccessibleName == $"画面 {index + 1}").PerformClick();
                    var tile = Descendants(dialog).OfType<Button>().Single(button =>
                        button.AccessibleName is { } name && (name == destination.Caption || name == destination.Caption + "（主）"));
                    Ensure(tile.Visible && tile.Width >= 40 && tile.Height >= 40 &&
                        dialog.ClientRectangle.Contains(dialog.RectangleToClient(tile.RectangleToScreen(tile.ClientRectangle))),
                        "The selected monitor is not a usable tile in the output diagram.");
                    tile.PerformClick();
                    ((Button)dialog.AcceptButton!).PerformClick();
                });
                Application.DoEvents();
            }
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine(exception);
            return 1;
        }
    }

    private static IEnumerable<Control> Descendants(Control parent)
    {
        foreach (Control child in parent.Controls)
        {
            yield return child;
            foreach (var descendant in Descendants(child))
                yield return descendant;
        }
    }

    internal static int CheckSavedDisplayConfiguration(string serverExecutable)
    {
        using var form = new Form { Text = WindowTitle.Create("保存した画面構成の検証") };
        int exit = 1;
        form.Shown += async (_, _) =>
        {
            try
            {
                await CheckSavedDisplayConfigurationAsync(serverExecutable);
                exit = 0;
            }
            catch (Exception ex) { Console.Error.WriteLine(ex); }
            finally { form.Close(); }
        };
        Application.Run(form);
        return exit;
    }

    private static async Task CheckSavedDisplayConfigurationAsync(string serverExecutable)
    {
        using var fixture = Process.Start(new ProcessStartInfo(Path.GetFullPath(serverExecutable), "--serve-tools")
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true
        })!;
        var directory = Directory.CreateTempSubdirectory("RdpManager-display-fixture-");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(24));
        try
        {
            string[] ready = (await fixture.StandardOutput.ReadLineAsync(deadline.Token))!.Split(' ');
            var monitors = DesktopMonitorMap.Read().OrderBy(monitor => monitor.Bounds.Left).ToArray();
            var primary = monitors.First(monitor => monitor.Primary);
            string[] onOne = [primary.DeviceName, primary.DeviceName];
            var remote = EmbeddedMonitorLayout.FromGeometry([new(0, 0, 800, 600), new(-640, 0, 640, 800)], [true, true]);
            var profile = new Profile
            {
                Host = "127.0.0.1", Name = "保存した画面構成の検証", Port = int.Parse(ready[0]), UserName = "monitor-fixture",
                Monitors = remote.WithDestinations(["DISPLAY-with-previous-session-id", "DISPLAY-with-previous-session-id"])
                    with { Positions = [primary.Position, primary.Position] },
                Options = new(800, 600, AudioChoice.Disabled, AudioChoice.Disabled)
            };
            var store = new ProfileStore(Path.Combine(directory.FullName, "profiles.json"));
            store.Save([profile]);
            profile = store.Load().Single();
            var restored = EmbeddedMonitorLayout.FromSession(profile.Monitors, new Size(800, 600), null, monitors);
            var history = new List<string>();
            var screenshots = new ScreenshotPreferences(Path.Combine(directory.FullName, "screenshot-settings.json"));
            screenshots.Save(Path.Combine(directory.FullName, "screenshots"));
            using var session = new SessionWindow(profile, profile.Options, false, _ => { }, (_, _) => true, () => { },
                screenshots: screenshots, preferences: () => new GlobalPreferences(FullScreenOnMaximize: false),
                recordHistory: (operation, _) => history.Add(operation));
            const BindingFlags hidden = BindingFlags.NonPublic | BindingFlags.Instance;
            typeof(SessionWindow).GetField("_initialStarted", hidden)!.SetValue(session, true);
            session.ShowDetached();
            var credentials = Activator.CreateInstance(typeof(SessionWindow).GetNestedType("DualConnection", BindingFlags.NonPublic)!,
                Convert.FromHexString(ready[1]), Encoding.UTF8.GetBytes("fixture-test"), restored, false, false, null);
            var request = typeof(SessionWindow).GetField("_request", hidden)!.GetValue(session);
            var connection = (Task)typeof(SessionWindow).GetMethod("StartDualConnectionAsync", hidden)!.Invoke(session, [request, credentials])!;
            while (!session.HasConnection && !connection.IsCompleted)
                await Task.Delay(60, deadline.Token);
            Ensure(session.HasConnection, "The loopback fixture did not establish the saved monitor layout.");
            var active = (DualMonitorView)typeof(SessionWindow).GetField("_dualView", hidden)!.GetValue(session)!;
            var helper = (Process)typeof(DualMonitorView).GetField("_process", hidden)!.GetValue(active)!;
            int processId = helper.Id;
            await VerifyReceivedShortcutsAsync(active, fixture.StandardError, deadline.Token);
            var outputs = WindowMonitor.Read().Select((m, i) => m with { DevicePath = $"panel-{i}" }).ToArray();
            var home = outputs.Single(m => m.Name == primary.DeviceName);
            var away = outputs.FirstOrDefault(m => m != home && m.WorkArea.Width >= 850 && m.WorkArea.Height >= 500) ?? home;
            var visible = outputs;
            bool temporarilyEmpty = false;
            using var positions = new DetachedWindowRecovery(session, () =>
            {
                if (!temporarilyEmpty) return visible;
                temporarilyEmpty = false;
                return [];
            });
            session.Bounds = SessionWindow.CenteredBounds(away.WorkArea, new Size(850, 500));
            positions.Watch(session);
            session.WindowState = FormWindowState.Maximized;
            positions.Reconcile();
            var previousBounds = session.WorkspaceBounds;
            var handle = active.Handle;
            var marker = Color.FromArgb(0xee, 0xb9, 0x38);
            while (true)
            {
                using var before = active.CopyDisplayedFrame();
                Ensure(before.Size == new Size(1440, 800) && !CloseColor(before.GetPixel(16, 16), marker),
                    "Missing initial frame or unexpected marker before display recovery.");
                if (CloseColor(before.GetPixel(320, 400), Color.FromArgb(0x92, 0x36, 0x7b)) &&
                    CloseColor(before.GetPixel(1040, 300), Color.FromArgb(0x14, 0x68, 0x70))) break;
                await Task.Delay(35, deadline.Token);
            }
            int dpi = session.DeviceDpi;
            Ensure(Screen.FromControl(session).DeviceName == away.Name, "The initial window did not maximize on the selected display.");
            visible = outputs.Where(m => m != away).ToArray();
            positions.TopologyChanged();
            session.WindowState = FormWindowState.Normal;
            session.Bounds = SessionWindow.CenteredBounds(home.WorkArea, new Size(890, 520));
            positions.Reconcile();
            Ensure(session.WindowState == FormWindowState.Normal && Screen.FromControl(session).DeviceName == home.Name,
                "The missing monitor was restored before returning.");
            session.WindowState = FormWindowState.Maximized;
            positions.Reconcile();
            Ensure(Screen.FromControl(session).DeviceName == home.Name, "Temporary maximize was on the wrong screen.");
            positions.TopologyChanged(true);
            visible = outputs;
            positions.TopologyChanged(false);
            positions.Reconcile();
            Ensure(session.WindowState == FormWindowState.Maximized && session.WorkspaceBounds == previousBounds &&
                Screen.FromControl(session).DeviceName == away.Name && session.DeviceDpi == dpi &&
                session.HasConnection && active.Handle == handle && !connection.IsCompleted,
                $"Restoring the detached window changed the RDP transport or position: {session.WorkspaceBounds} vs {previousBounds}, {session.Bounds} vs {away.Bounds}.");
            Console.WriteLine($"PASS Simulated unplug, displayed at {away.Bounds} -> {home.Bounds} -> {away.Bounds}, {dpi} DPI, normal {previousBounds}");
            var projection = active.Projections().First();
            Click(active, Center(projection.Destination));
            CheckClick(await fixture.StandardOutput.ReadLineAsync(deadline.Token), Center(projection.Source));
            while (true)
            {
                using var response = active.CopyDisplayedFrame();
                if (CloseColor(response.GetPixel(16, 16), marker)) break;
                Ensure(!connection.IsCompleted && !helper.HasExited, "Session closed before the repaint marker.");
                await Task.Delay(35, deadline.Token);
            }
            Ensure(history.Count(action => action == "ログオン成功") == 1 && !helper.HasExited && helper.Id == processId &&
                !connection.IsCompleted && session.HasConnection, "A new logon or process replaced the original session.");
            Console.WriteLine($"PASS Recovered maximized window, 1 logon, same RDP process and view, click {Center(projection.Source)}, fresh frame marker on 1440x800");
            session.WindowState = FormWindowState.Normal;
            session.Bounds = SessionWindow.CenteredBounds(home.WorkArea, new Size(850, 500));
            positions.Reconcile();
            var toggle = typeof(SessionWindow).GetMethod("ToggleFullScreen", hidden)!;
            toggle.Invoke(session, null);
            Ensure(active.MonitorLayout.Monitors.SequenceEqual(remote.Monitors) && session.IsFullScreen,
                "The connected session did not open the saved remote layout.");
            Ensure(session.Bounds == primary.Bounds && active.Projections().Count() == 2,
                "Two remote screens stored with a stale Windows device name did not recover to one physical monitor.");

            if (outputs.Length >= 2)
            {
                var second = outputs.First(m => m != home);
                session.ApplyDisplayConfiguration(restored, restored, [home.Name, second.Name], destinationsChanged: true);
                positions.Reconcile();
                // The real window manager still limits form sizes to this test machine's virtual desktop.
                var desktop = SystemInformation.VirtualScreen;
                Console.WriteLine($"Local desktop {desktop.Size}, max track {SystemInformation.MaxWindowTrackSize}");
                int span = Math.Min(desktop.Width, 2760), height = Math.Min(desktop.Height, 1020);
                int width = Math.Min(960, span / 3), gap = Math.Min(720, span - width * 2);
                var left = home with { Name = second.Name, Bounds = new(-width, -40, width, height - 170),
                    WorkArea = new(-width, -40, width, height - 210) };
                var center = new WindowMonitor("unused", new(0, 0, gap, height - 40), new(0, 0, gap, height - 80), "center");
                var right = second with { Name = home.Name, Bounds = new(gap, 60, width, height - 100),
                    WorkArea = new(gap, 60, width, height - 140) };
                visible = [left, center, right];
                // Exercise coalescing on the UI thread. Do not change the host's real display settings.
                temporarilyEmpty = true;
                var displayChanged = typeof(DetachedWindowRecovery).GetMethod("DisplayChanged", hidden)!;
                await Task.Run(() => displayChanged.Invoke(positions, [null, EventArgs.Empty]), deadline.Token);
                positions.TopologyChanged();
                var expected = Rectangle.Union(left.Bounds, right.Bounds);
                for (int i = 0; i < 75 && session.Bounds != expected; i++)
                    await Task.Delay(40, deadline.Token);
                Ensure(!temporarilyEmpty, "The simulated empty monitor list was not queried.");
                Ensure(session.Bounds == expected && session.Region is not null &&
                    !session.Region.IsVisible(session.PointToClient(Center(center.Bounds))),
                    $"Changed full-screen outputs covered the center or kept stale bounds: {session.Bounds} vs {expected}.");
                var areas = new[] { left.Bounds, right.Bounds };
                var changed = active.Projections().ToArray();
                Ensure(changed.Length == 2, "Output count changed after a display mode change.");
                for (int i = 0; i < 2; i++)
                {
                    var item = changed[i];
                    var clip = active.RectangleToScreen(item.Clip);
                    Ensure(item.Source == remote.Source(i) && clip.Width == areas[i].Width &&
                        clip.Height >= areas[i].Height - 100 && areas[i].Contains(clip),
                        $"Output {i} mapped to {clip} instead of {areas[i]}.");
                    Click(active, Center(item.Destination));
                    CheckClick(await fixture.StandardOutput.ReadLineAsync(deadline.Token), Center(item.Source));
                }
                visible = [center, right];
                positions.TopologyChanged();
                positions.Reconcile();
                Ensure(session.Bounds == right.Bounds && active.Projections().Count() == 2,
                    $"Disconnected output failed to move to remaining assigned display: {session.Bounds}.");
                visible = outputs;
                positions.TopologyChanged();
                positions.Reconcile();
                Ensure(session.Bounds == Rectangle.Union(home.Bounds, second.Bounds) && active.Handle == handle &&
                    session.HasConnection && history.Count(action => action == "ログオン成功") == 1 &&
                    helper.Id == processId && !helper.HasExited && !connection.IsCompleted,
                    "Restoring outputs changed bindings, RDP connection, or input view.");
                Console.WriteLine($"PASS Full screen {expected}, center unused, both remote clicks verified, unplug and restore, same process / one logon");
            }

            string[] destinations = monitors.Length >= 3 ? [monitors[0].DeviceName, monitors[^1].DeviceName] : onOne;
            session.ApplyDisplayConfiguration(restored, restored, destinations);
            session.LeaveFullScreen();
            typeof(SessionWindow).GetMethod("ChooseScreenMode", hidden)!.Invoke(session, [true]);
            Ensure(session.IsFullScreen && session.HasConnection && history.Count(action => action == "ログオン成功") == 1 &&
                !helper.HasExited && helper.Id == processId && !connection.IsCompleted,
                "A host-only display change replaced or disconnected the RDP session.");
            if (monitors.Length >= 3)
            {
                Ensure(!session.Region!.IsVisible(session.PointToClient(Center(monitors[1].Bounds))),
                    "The real middle monitor was not left available.");
                await VerifyCrossOutputCaptureAsync(session, monitors[0], monitors[^1], directory.FullName, deadline.Token);
                var choices = (ContextMenuStrip)typeof(SessionWindow).GetField("_dualLayoutMenu", hidden)!.GetValue(session)!;
                void SelectFrom(DesktopMonitor monitor, int item)
                {
                    Descendants(session).OfType<ToolbarButton>().Single(button => button.Visible &&
                        button.AccessibleName == "リモート画面を切り替える" && Screen.FromControl(button).DeviceName == monitor.DeviceName)
                        .PerformClick();
                    choices.Items.OfType<ToolStripMenuItem>().ElementAt(item).PerformClick();
                }

                SelectFrom(monitors[^1], 1);
                Ensure(session.Bounds == monitors[^1].Bounds && active.Projections().Single().Source == active.MonitorLayout.Source(0),
                    "Selecting remote screen 1 from the right left the monitor where the user was working.");
                SelectFrom(monitors[^1], 0);
                SelectFrom(monitors[0], 2);
                Ensure(session.Bounds == monitors[0].Bounds && active.Projections().Single().Source == active.MonitorLayout.Source(1) &&
                    history.Count(action => action == "ログオン成功") == 1 && helper.Id == processId && !connection.IsCompleted,
                    "Selecting remote screen 2 from the left moved or reconnected the session.");
                Console.WriteLine("PASS A live RDP session swapped screens on the initiating physical monitor without reconnecting.");
            }
            session.DisconnectAndClose();
            await connection.WaitAsync(deadline.Token);
            Console.WriteLine($"PASS on {monitors.Length} Windows display(s): saved mixed remote layout, two screens on one output, and no reconnect on host-only apply.");
        }
        finally
        {
            if (!fixture.HasExited)
                fixture.Kill(entireProcessTree: true);
            directory.Delete(recursive: true);
        }
    }

    internal static int RunSingleScreenKeys(string serverExecutable)
    {
        using var form = new Form { Text = WindowTitle.Create("接続バーのキー送信の検証") };
        int exit = 1;
        form.Shown += async (_, _) =>
        {
            try
            {
                await CheckSingleScreenKeysAsync(form, serverExecutable);
                exit = 0;
            }
            catch (Exception ex) { Console.Error.WriteLine(ex); }
            finally { form.Close(); }
        };
        Application.Run(form);
        return exit;
    }

    private static async Task CheckSingleScreenKeysAsync(Form form, string serverExecutable)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var fixture = Process.Start(new ProcessStartInfo(Path.GetFullPath(serverExecutable), "--serve-tools-single")
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true
        })!;
        try
        {
            string[] ready = (await fixture.StandardOutput.ReadLineAsync(deadline.Token))!.Split(' ');
            var profile = new Profile { Name = "キー入力の検証", Host = "127.0.0.1", Port = int.Parse(ready[0]),
                UserName = "monitor-fixture", Options = new(800, 600, AudioChoice.Disabled, AudioChoice.Disabled) };
            using var view = new DualMonitorView(EmbeddedMonitorLayout.FromGeometry([new(0, 0, 800, 600)], [true]))
            { Dock = DockStyle.Fill };
            form.Controls.Add(view);
            var connected = new TaskCompletionSource();
            var run = view.RunAsync(profile, Convert.FromHexString(ready[1]), Encoding.UTF8.GetBytes("fixture-test"),
                () => connected.TrySetResult());
            await Task.WhenAny(run, connected.Task).WaitAsync(deadline.Token);
            Ensure(connected.Task.IsCompleted, "The single-screen embedded connection did not receive a frame.");
            await VerifyReceivedShortcutsAsync(view, fixture.StandardError, deadline.Token);
            view.Dispose();
            await run.WaitAsync(deadline.Token);
        }
        finally
        {
            if (!fixture.HasExited) fixture.Kill(entireProcessTree: true);
        }
    }

    private static async Task VerifyReceivedShortcutsAsync(DualMonitorView view, StreamReader received, CancellationToken token)
    {
        var shortcuts = new (RemoteShortcut Action, string[] Keys)[]
        {
            (RemoteShortcut.SecureAttention, ["1d false", "38 false", "53 true"]),
            (RemoteShortcut.Windows, ["5b true"]),
            (RemoteShortcut.SwitchApps, ["38 false", "0f false"]),
            (RemoteShortcut.Run, ["5b true", "13 false"]),
            (RemoteShortcut.TaskManager, ["1d false", "2a false", "01 false"]),
            (RemoteShortcut.CopyActiveWindow, ["38 false", "37 true"]),
            (RemoteShortcut.SnipRegion, ["5b true", "2a false", "1f false"])
        };
        foreach (var (action, keys) in shortcuts)
        {
            view.SendShortcut(action);
            await VerifyKeyEventsAsync(keys, received, token);
        }
        Console.WriteLine("PASS Embedded RDP server received all seven shortcut press and release sequences.");
        await VerifyHeldKeysAsync(view, received, token);
    }

    private static async Task VerifyHeldKeysAsync(DualMonitorView view, StreamReader received, CancellationToken token)
    {
        void Queue(int scan, bool released = false) =>
            Ensure(view.QueueKeyboardInput(scan, released), "The focused view did not accept keyboard input.");

        Ensure(view.Focus(), "The embedded desktop did not acquire focus.");
        foreach (int scan in new[] { 0xe04d, 0xe04b, 0xe048, 0xe050, 0x11 })
        {
            string key = $"{scan & 0xff:x2} {(scan > 0xff ? "true" : "false")}";
            for (int i = 0; i < 32; i++)
                Queue(scan);
            Queue(scan, released: true);
            await ExpectKeyEventsAsync(Enumerable.Repeat($"KEY down {key}", 32).Append($"KEY up {key}"), received, token);
        }

        // Transfer focus while Shift and Right are still held, then press Right again.
        Queue(0x36);
        Queue(0xe04d);
        Queue(0xe04d);
        await ExpectKeyEventsAsync(["KEY down 36 false", "KEY down 4d true", "KEY down 4d true"], received, token);
        using var other = new Button { TabStop = false };
        view.FindForm()!.Controls.Add(other);
        Ensure(other.Focus() && !view.Focused, "Focus did not leave the remote display.");
        await ExpectKeyEventsAsync(["KEY up 36 false", "KEY up 4d true"], received, token);
        Ensure(view.Focus(), "Focus did not return to the remote display.");
        Queue(0xe04d);
        Queue(0xe04d, released: true);
        await VerifyKeyEventsAsync(["4d true"], received, token);
        Console.WriteLine("PASS Held arrows and W: 32 downs / one up each. Shift+Right released on focus loss, next press OK.");
    }

    private static Task VerifyKeyEventsAsync(string[] keys, StreamReader received, CancellationToken token) =>
        ExpectKeyEventsAsync(keys.Select(key => $"KEY down {key}")
            .Concat(keys.Reverse().Select(key => $"KEY up {key}")), received, token);

    private static async Task ExpectKeyEventsAsync(IEnumerable<string> expectedEvents, StreamReader received, CancellationToken token)
    {
        foreach (string expected in expectedEvents)
        {
            string? actual;
            do { actual = await received.ReadLineAsync(token); }
            while (actual is not null && !actual.StartsWith("KEY ", StringComparison.Ordinal));
            Ensure(actual == expected, $"The receiver expected {expected}, observed {actual}.");
        }
    }

    private static async Task VerifyCrossOutputCaptureAsync(SessionWindow session, DesktopMonitor first,
        DesktopMonitor second, string directory, CancellationToken token)
    {
        ToolbarButton Command(DesktopMonitor monitor, string name) => Descendants(session).OfType<ToolbarButton>()
            .Single(button => button.AccessibleName == name &&
                Screen.FromControl(button).DeviceName == monitor.DeviceName);
        ToolbarButton firstRecord = Command(first, "録画");
        ToolbarButton secondRecord = Command(second, "録画");
        ToolbarButton secondCapture = Command(second, "スクリーンショット");

        IDataObject? previousClipboard = Clipboard.GetDataObject();
        try
        {
            secondCapture.PerformClick();
            string screenshots = Path.Combine(directory, "screenshots");
            await Until(() => Directory.Exists(screenshots) && Directory.EnumerateFiles(screenshots, "*.png").Any());
            using var png = Image.FromFile(Directory.EnumerateFiles(screenshots, "*.png").Single());
            Ensure(png.Width > 0 && png.Height > 0, "The additional monitor did not save a PNG.");
        }
        finally
        {
            if (previousClipboard is null) Clipboard.Clear();
            else Clipboard.SetDataObject(previousClipboard, true);
            foreach (var toast in Application.OpenForms.OfType<CaptureToast>().ToArray())
                toast.Close();
        }

        await Record(firstRecord, secondRecord, "from-first");
        await Record(secondRecord, firstRecord, "from-second");
        Console.WriteLine("PASS Additional-output screenshot, and two-screen recording started and stopped in both bar directions.");

        async Task Record(ToolbarButton start, ToolbarButton stop, string name)
        {
            start.PerformClick();
            await Until(() => Application.OpenForms.OfType<RecordingEditor>().Any(form => form.Visible));
            var editor = Application.OpenForms.OfType<RecordingEditor>().Single(form => form.Visible);
            string folder = Path.Combine(directory, name);
            Descendants(editor).OfType<TextBox>().Single(box => box.AccessibleName == "保存先").Text = folder;
            Descendants(editor).OfType<ComboBox>().Single(box => box.AccessibleName == "形式")
                .SelectedIndex = (int)RecordingFormat.Apng;
            ((Button)editor.AcceptButton!).PerformClick();
            await Until(() => firstRecord.ToggleState == true && secondRecord.ToggleState == true);
            stop.PerformClick();
            await Until(() => firstRecord.Enabled && secondRecord.Enabled && firstRecord.ToggleState == false &&
                secondRecord.ToggleState == false && Directory.Exists(folder) &&
                Directory.EnumerateFiles(folder, "*.apng", SearchOption.AllDirectories).Count() == 2);
        }

        async Task Until(Func<bool> predicate)
        {
            while (!predicate())
                await Task.Delay(35, token);
        }
    }

    internal static int RunCredentialRecovery(string serverExecutable)
    {
        using var folder = new TemporaryRecordingFolder();
        using var manager = new MainForm(new ProfileStore(Path.Combine(folder.Path, "profiles.json")), isTest: true);
        int result = 1;
        manager.Shown += async (_, _) =>
        {
            try
            {
                await CheckCredentialRecoveryAsync(manager, serverExecutable);
                result = 0;
            }
            catch (Exception ex) { Console.Error.WriteLine(ex); }
            finally { manager.Close(); }
        };
        Application.Run(manager);
        return result;
    }

    private static async Task CheckCredentialRecoveryAsync(MainForm manager, string serverExecutable)
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        using var fixture = Process.Start(new ProcessStartInfo(Path.GetFullPath(serverExecutable), "--serve-reboot")
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true,
            RedirectStandardError = true, RedirectStandardInput = true
        })!;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(24));
        var settings = new GlobalPreferences { AutoReconnect = true };
        var vault = new RdpPasswordStore(isTest: true);
        Guid profileId = Guid.NewGuid();
        using var servers = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Terminal Server Client\Servers")!;
        string? ownedKey = null;
        SessionWindow? session = null;
        try
        {
            string[] ready = (await fixture.StandardOutput.ReadLineAsync(deadline.Token))!.Split(' ');
            string display = DesktopMonitorMap.Read()[0].DeviceName;
            var layout = new MonitorLayoutPreference(
                [new(0, 0, new(800, 600)), new(800, 0, new(800, 600))], [display, display]);
            var profile = new Profile { Id = profileId, Name = "再認証の模擬試験", Host = "127.0.0.1",
                Port = int.Parse(ready[0]), UserName = "monitor-fixture", Monitors = new(MonitorMode.EmbeddedDual, Layout: layout),
                Options = new(800, 600, AudioChoice.Disabled, AudioChoice.Disabled) };
            using (var existing = servers.OpenSubKey(profile.Address))
                Ensure(existing is null, "The fixture endpoint already has a saved certificate.");
            using (var certificate = servers.CreateSubKey(profile.Address)!)
            {
                ownedKey = profile.Address;
                certificate.SetValue("CertHash", Convert.FromHexString(ready[1]), RegistryValueKind.Binary);
            }
            SaveDummy("fixture-test");
            Ensure(vault.GetStatus(profile) == SavedRdpPassword.CurrentTarget, "The fixture password could not be staged.");
            typeof(MainForm).GetField("_global", flags)!.SetValue(manager, settings);
            var history = (ConnectionHistoryStore)typeof(MainForm).GetField("_history", flags)!.GetValue(manager)!;
            typeof(MainForm).GetMethod("ShowManaged", flags)!.Invoke(manager, [profile, profile.Options, false]);
            session = ((Dictionary<Guid, SessionWindow>)typeof(MainForm).GetField("_active", flags)!.GetValue(manager)!)[profile.Id];
            var pages = (Dictionary<SessionWindow, TabPage>)typeof(MainForm).GetField("_pages", flags)!.GetValue(manager)!;
            TabPage page = pages[session];
            session.StartInitialConnection();
            await Until(() => session.HasConnection);
            SaveDummy("fixture-test-invalid");
            await fixture.StandardInput.WriteLineAsync("reboot");
            await fixture.StandardInput.FlushAsync(deadline.Token);
            await Until(() => session.IsRestarting);
            await Until(() => session.IsAwaitingCredentials);
            var timer = (System.Windows.Forms.Timer)typeof(SessionWindow).GetField("_networkRetryTimer", flags)!.GetValue(session)!;
            var prompt = typeof(SessionWindow).GetField("_promptForPassword", flags)!;
            Ensure(!timer.Enabled && (bool)prompt.GetValue(session)! && pages[session] == page &&
                history.ForProfile(profileId).Count(item => item.Action == "自動再接続") == 1,
                "The rejected password was not suppressed or the session lost its original tab.");
            var previousDeadline = typeof(SessionWindow).GetField("_restartDeadline", flags)!;
            previousDeadline.SetValue(session, Environment.TickCount64 - 1);
            typeof(SessionWindow).GetMethod("TickNetworkRetry", flags)!.Invoke(session, null);
            Ensure(session.IsAwaitingCredentials && pages[session] == page, "The previous deadline closed the credential tab.");
            previousDeadline.SetValue(session, 0L);

            Program.UseModal<DualMonitorPasswordDialog>(session.ReconnectFromMenu, dialog =>
                ((Button)dialog.CancelButton!).PerformClick());
            Ensure(session.IsAwaitingCredentials && pages[session] == page, "Cancel did not return to credential wait.");
            Enter("fixture-test-invalid");
            await Until(() => session.IsAwaitingCredentials);
            Ensure(pages[session] == page && !timer.Enabled, "A second rejection resumed automatic retry.");
            Enter("fixture-test", "different-fixture-account");
            await Until(() => session.IsAwaitingCredentials);
            Ensure(pages[session] == page && !timer.Enabled, "A different manually entered account was not sent to NLA.");
            Enter("fixture-test", profile.UserName, "different-fixture-account");
            await Until(() => session.HasConnection);
            var view = (DualMonitorView)typeof(SessionWindow).GetField("_dualView", flags)!.GetValue(session)!;
            Ensure(pages[session] == page && !session.IsAwaitingCredentials && !timer.Enabled &&
                view.MonitorLayout.Resolutions.SequenceEqual([new(800, 600), new(800, 600)]),
                "The resumed dual-monitor session lost the original tab or layout.");
            var disconnected = typeof(SessionWindow).GetMethod("Disconnected", flags)!;
            disconnected.Invoke(session, [new RdpDisconnectInfo(3, 0x1a, null)]);
            disconnected.Invoke(session, [new RdpDisconnectInfo(2055, 0, "fixture", LogonUnconfirmed: true)]);
            Descendants(page).OfType<Button>().Single(button => button.Text == "中止").PerformClick();
            Ensure(session.IsDisposed && !pages.ContainsKey(session) && !timer.Enabled,
                "Stopping credential recovery did not close its original tab or cancel its timer.");
            Console.WriteLine("PASS Loopback NLA: reboot, refused auto-retry, expired deadline, cancel, changed user name, repeated denial, same-tab recovery and explicit stop.");

            async Task Until(Func<bool> ready)
            {
                while (!ready() && !deadline.IsCancellationRequested)
                    await Task.Delay(40);
                Ensure(ready(), $"Credential test was waiting while status was {session.Status}. " +
                    string.Join(" | ", history.ForProfile(profileId).Select(item => $"{item.Action}: {item.Detail}")));
            }

            void SaveDummy(string value)
            {
                byte[] password = Encoding.UTF8.GetBytes(value);
                try { vault.Save(profile, password); }
                finally { CryptographicOperations.ZeroMemory(password); }
            }

            void Enter(string dummy, string? enteredAccount = null, string? expectedAccount = null) =>
                Program.UseModal<DualMonitorPasswordDialog>(session.ReconnectFromMenu, dialog =>
            {
                var user = Descendants(dialog).OfType<TextBox>().Single(box => !box.UseSystemPasswordChar);
                Ensure(user.Text == (expectedAccount ?? profile.UserName), "The retry dialog did not identify the user name.");
                if (enteredAccount is not null)
                    user.Text = enteredAccount;
                Descendants(dialog).OfType<TextBox>().Single(box => box.UseSystemPasswordChar).Text = dummy;
                ((Button)dialog.AcceptButton!).PerformClick();
            });
        }
        finally
        {
            if (session is { IsDisposed: false }) session.DisconnectAndClose();
            vault.Delete(profileId);
            if (ownedKey is not null) servers.DeleteSubKey(ownedKey, throwOnMissingSubKey: false);
            if (!fixture.HasExited) fixture.Kill(entireProcessTree: true);
        }
    }

    internal static int Run(string serverExecutable)
    {
        int result = 1;
        using var form = new Form { ClientSize = new Size(1000, 600), Text = WindowTitle.Create("2画面の回帰試験") };
        form.Shown += async (_, _) =>
        {
            try
            {
                CheckFailedRetryPreparation();
                await CheckFixtureAsync(form, serverExecutable, mixed: false);
                await CheckFixtureAsync(form, serverExecutable, mixed: true);
                await CheckMonitorCountTransportAsync(form, serverExecutable, 1);
                await CheckMonitorCountTransportAsync(form, serverExecutable, 4);
                await CheckPasswordSaveAsync(serverExecutable, correctPassword: true);
                await CheckPasswordSaveAsync(serverExecutable, correctPassword: false);
                await CheckAutomaticRecoveryAsync(serverExecutable, stopBeforeDrop: false);
                await CheckAutomaticRecoveryAsync(serverExecutable, stopBeforeDrop: true);
                result = 0;
            }
            catch (Exception ex) { Console.Error.WriteLine(ex); }
            finally { form.Close(); }
        };
        Application.Run(form);
        return result;
    }

    private static void CheckFailedRetryPreparation()
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var profile = new Profile { Host = "127.0.0.1", GatewayHost = "gateway.example", Monitors = new(MonitorMode.EmbeddedDual) };
        using var session = new SessionWindow(profile, profile.Options, false, _ => { }, (_, _) => true, () => { }, isTest: true);
        var timer = (System.Windows.Forms.Timer)typeof(SessionWindow).GetField("_networkRetryTimer", flags)!.GetValue(session)!;
        timer.Start();
        typeof(SessionWindow).GetMethod("TickNetworkRetry", flags)!.Invoke(session, null);
        Ensure(!timer.Enabled && session.Status == "接続できません" && !session.IsAutomaticReconnectPending,
            "A failed retry prerequisite left an automatic retry running.");
        Console.WriteLine("PASS A failed embedded retry prerequisite stops the timer");
    }

    private static async Task CheckMonitorCountTransportAsync(Form form, string serverExecutable, int count)
    {
        using var fixture = Process.Start(new ProcessStartInfo(Path.GetFullPath(serverExecutable), count == 1 ? "--serve-single" : "--serve-four")
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true
        })!;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(22));
        try
        {
            string[] ready = (await fixture.StandardOutput.ReadLineAsync(deadline.Token))!.Split(' ');
            var profile = new Profile { Host = "127.0.0.1", Port = int.Parse(ready[0]), UserName = "monitor-fixture" };
            var layout = EmbeddedMonitorLayout.Legacy(new Size(800, 600))
                .WithResolutions(Enumerable.Repeat(new ResolutionPreset(800, 600), count).ToArray());
            using var view = new DualMonitorView(layout);
            form.Controls.Add(view);
            var accepted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var connection = view.RunAsync(profile, Convert.FromHexString(ready[1]), Encoding.UTF8.GetBytes("fixture-test"),
                () => accepted.TrySetResult());
            if (await Task.WhenAny(accepted.Task, connection).WaitAsync(deadline.Token) == connection)
                throw new InvalidOperationException((await connection)?.Detail ?? $"{count}-screen fixture disconnected.");
            Point[] centers = Enumerable.Range(0, count).Select(index => Center(layout.Source(index))).ToArray();
            Color left = Color.FromArgb(0x14, 0x68, 0x70);
            Color right = Color.FromArgb(0x92, 0x36, 0x7b);
            while (true)
            {
                using Bitmap frame = view.CopyDisplayedFrame();
                Ensure(frame.Size == new Size(800 * count, 600), "The server did not accept the new desktop size.");
                if (centers.Select((point, index) => CloseColor(frame.GetPixel(point.X, point.Y), index % 2 == 0 ? left : right))
                    .All(matches => matches))
                    break;
                if (connection.IsCompleted)
                    throw new InvalidOperationException((await connection)?.Detail ?? $"{count}-screen fixture disconnected before rendering all screens.");
                await Task.Delay(50, deadline.Token);
            }
            view.SelectMonitor(count - 1);
            var projection = view.Projections().Single();
            Click(view, Center(projection.Destination));
            CheckClick(await fixture.StandardOutput.ReadLineAsync(deadline.Token), new Point(800 * (count - 1) + 400, 300));
            view.Dispose();
            await connection.WaitAsync(deadline.Token);
            await fixture.WaitForExitAsync(deadline.Token);
            if (fixture.ExitCode != 0)
                throw new InvalidOperationException($"The {count}-screen fixture exited with code {fixture.ExitCode}: " +
                    await fixture.StandardError.ReadToEndAsync(deadline.Token));
            Console.WriteLine($"PASS {count}-screen RDP negotiation and last-screen pointer coordinates");
        }
        finally
        {
            if (!fixture.HasExited)
                fixture.Kill(entireProcessTree: true);
        }
    }

    private static async Task CheckPasswordSaveAsync(string serverExecutable, bool correctPassword)
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        using var fixture = Process.Start(new ProcessStartInfo(Path.GetFullPath(serverExecutable), "--serve")
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true
        })!;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var vault = new RdpPasswordStore(isTest: true);
        Guid profileId = Guid.NewGuid();
        try
        {
            string[] ready = (await fixture.StandardOutput.ReadLineAsync(deadline.Token))!.Split(' ');
            var profile = new Profile { Id = profileId, Name = "パスワード保存試験", Host = "127.0.0.1", Port = int.Parse(ready[0]),
                UserName = "monitor-fixture", Monitors = new(MonitorMode.EmbeddedDual),
                Options = new(800, 600, AudioChoice.Disabled, AudioChoice.Disabled) };
            string? failure = null;
            using var session = new SessionWindow(profile, profile.Options, false, _ => { }, (_, _) => true, () => { },
                recordHistory: (operation, detail) => { if (operation == "認証失敗") failure = detail; }, isTest: true);
            typeof(SessionWindow).GetField("_initialStarted", flags)!.SetValue(session, true);
            session.ShowDetached();
            byte[] pin = Convert.FromHexString(ready[1]);
            var layout = EmbeddedMonitorLayout.Legacy(new Size(800, 600));
            var read = typeof(SessionWindow).GetMethod("ReadDualConnection", flags)!;
            object? credentials = null;
            Program.UseModal<DualMonitorPasswordDialog>(() => credentials = read.Invoke(session, [pin, layout]), dialog =>
            {
                var password = Descendants(dialog).OfType<TextBox>().Single();
                var save = Descendants(dialog).OfType<CheckBox>().Single();
                Ensure(password.UseSystemPasswordChar && !save.Checked && save.Visible &&
                    dialog.ClientRectangle.Contains(dialog.RectangleToClient(save.RectangleToScreen(save.ClientRectangle))),
                    "The credential dialog did not offer a visible, opt-in save checkbox and masked entry.");
                password.Text = correctPassword ? "fixture-test" : "fixture-test-invalid";
                save.Checked = true;
                ((Button)dialog.AcceptButton!).PerformClick();
            });
            Ensure(credentials is not null && vault.GetStatus(profile) == SavedRdpPassword.None,
                "The credential was persisted before authentication succeeded.");

            var request = typeof(SessionWindow).GetField("_request", flags)!.GetValue(session);
            var start = typeof(SessionWindow).GetMethod("StartDualConnectionAsync", flags)!;
            Task connection = (Task)start.Invoke(session, [request, credentials])!;
            while (!session.HasConnection && !connection.IsCompleted)
                await Task.Delay(60, deadline.Token);
            if (!correctPassword)
            {
                Ensure(!session.HasConnection && vault.GetStatus(profile) == SavedRdpPassword.None,
                    "A password was persisted even though the RDP logon failed.");
                await connection.WaitAsync(deadline.Token);
                Ensure(failure?.Contains("RDP 2055/0", StringComparison.Ordinal) == true,
                    $"An invalid password was not reported as a logon failure: {failure}");
                Console.WriteLine("PASS Unsuccessful NLA logon did not save the selected dummy password");
                return;
            }
            Ensure(session.HasConnection && vault.GetStatus(profile) == SavedRdpPassword.CurrentTarget,
                "A successful RDP connection did not persist the opted-in test credential.");
            object? reused = read.Invoke(session, [pin, layout]);
            Ensure(reused is not null && Equals(reused.GetType().GetProperty("FromStore")!.GetValue(reused), true),
                "The same profile did not reuse the saved password without a prompt.");
            var reusedPassword = (byte[])reused!.GetType().GetProperty("Password")!.GetValue(reused)!;
            try { Ensure(reusedPassword.AsSpan().SequenceEqual("fixture-test"u8), "The reused dummy password was invalid."); }
            finally { CryptographicOperations.ZeroMemory(reusedPassword); }
            var view = (DualMonitorView)typeof(SessionWindow).GetField("_dualView", flags)!.GetValue(session)!;
            VerifyWindowedScaling(session, view);
            Ensure(session.HasConnection && !connection.IsCompleted, "Switching the toolbar scaling mode reconnected the session.");
            using var recordingFolder = new TemporaryRecordingFolder();
            string savedRecording = session.StartRecording(new RecordingOptions(recordingFolder.Path, RecordingFormat.Apng, 5, false));
            session.Hide();
            await Task.Delay(250, deadline.Token);
            fixture.Kill();
            await connection.WaitAsync(deadline.Token);
            Ensure(!session.IsDisposed && session.IsAutomaticReconnectPending && session.Status == "自動再接続待ち",
                "An unexpected loss of the embedded transport closed the session instead of scheduling a retry.");
            session.DisconnectAndClose();
            foreach (var file in Directory.GetFiles(savedRecording, "*.apng"))
            {
                using var image = Image.FromFile(file);
                Ensure(image.Size == new Size(800, 600), "The unobstructed fallback or scaled view was used as the recording source.");
            }
            Ensure(Directory.GetFiles(savedRecording, "*.apng").Length == 2, "Recording was not finalized after transport loss and close.");
            using var retryView = new DualMonitorView(layout);
            var retry = await retryView.RunAsync(profile, pin, Encoding.UTF8.GetBytes("fixture-test"),
                () => throw new InvalidOperationException("The stopped fixture accepted a connection.")).WaitAsync(deadline.Token);
            Ensure(retry is { Retryable: true, LogonUnconfirmed: false },
                $"The offline endpoint was classified as a logon failure: {retry?.Detail}");
            Console.WriteLine("PASS Saved credentials survive transport loss; a refused retry is classified as a network failure");
        }
        finally
        {
            vault.Delete(profileId);
            if (!fixture.HasExited)
                fixture.Kill(entireProcessTree: true);
        }
    }

    private static async Task CheckAutomaticRecoveryAsync(string serverExecutable, bool stopBeforeDrop)
    {
        using var fixture = Process.Start(new ProcessStartInfo(Path.GetFullPath(serverExecutable), "--serve-recover")
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true,
            RedirectStandardError = true, RedirectStandardInput = true
        })!;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(26));
        var vault = new RdpPasswordStore(isTest: true);
        var profileId = Guid.NewGuid();
        using var folder = new TemporaryRecordingFolder();
        using var servers = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Terminal Server Client\Servers")!;
        string? ownedKey = null;
        try
        {
            string[] ready = (await fixture.StandardOutput.ReadLineAsync(deadline.Token))!.Split(' ');
            byte[] pin = Convert.FromHexString(ready[1]);
            var profile = new Profile { Id = profileId, Name = "再接続の模擬試験", Host = "127.0.0.1", Port = int.Parse(ready[0]),
                UserName = "monitor-fixture", Monitors = new(MonitorMode.EmbeddedDual),
                Options = new(800, 600, AudioChoice.Disabled, AudioChoice.Disabled),
                AutoRecording = new RecordingPreference(folder.Path, RecordingFormat.Apng, 5, false) };
            var lastRecordings = new LastRecordingStore(System.IO.Path.Combine(folder.Path, "last-recordings"));
            using (var existing = servers.OpenSubKey(profile.Address))
                Ensure(existing is null, "The fixture endpoint already has a saved certificate.");
            using (var certificate = servers.CreateSubKey(profile.Address)!)
            {
                ownedKey = profile.Address;
                certificate.SetValue("CertHash", pin, RegistryValueKind.Binary);
            }
            byte[] password = Encoding.UTF8.GetBytes("fixture-test");
            try { vault.Save(profile, password); }
            finally { CryptographicOperations.ZeroMemory(password); }
            var events = new List<string>();
            using var session = new SessionWindow(profile, profile.Options, false, _ => { }, (_, _) => true, () => { },
                isTest: true, recordHistory: (operation, _) => events.Add(operation), lastRecordings: lastRecordings);
            session.ShowDetached();
            session.StartInitialConnection();
            await WaitUntil(() => session.HasConnection && RecordingButton().ToggleState == true, deadline.Token);
            string output = Directory.GetDirectories(folder.Path, $"*_{profileId:N}").Single();
            Ensure(lastRecordings.ExistingFiles(profileId).Length == 0, "An in-progress recording became browsable before it was saved.");
            if (stopBeforeDrop)
            {
                RecordingButton().PerformClick();
                await WaitUntil(() => lastRecordings.ExistingFiles(profileId).Length == 2, deadline.Token);
            }
            fixture.StandardInput.WriteLine("cut");
            await fixture.StandardInput.FlushAsync(deadline.Token);
            await WaitUntil(() => session.IsAutomaticReconnectPending, deadline.Token);
            await WaitUntil(() => session.HasConnection && events.Count(name => name == "ログオン成功") == 2, deadline.Token);
            await Task.Delay(250, deadline.Token);
            Ensure(RecordingButton().ToggleState == !stopBeforeDrop, "Manual stop did not carry across the automatic reconnect.");
            session.DisconnectAndClose();
            Ensure(events.Count(name => name == "自動再接続") == 1 &&
                Directory.GetFiles(output, "*.apng").Length == (stopBeforeDrop ? 2 : 4) &&
                lastRecordings.ExistingFiles(profileId).Length == 2 &&
                lastRecordings.ExistingFiles(profileId).All(path =>
                    stopBeforeDrop ? !Path.GetFileName(path).Contains("_区間", StringComparison.Ordinal)
                        : path.EndsWith("_区間02.apng", StringComparison.Ordinal)),
                "The connection did not recover once with the expected completed recording intervals.");
            Console.WriteLine(stopBeforeDrop
                ? "PASS The auto-started recording stayed off after manual stop and transport recovery."
                : "PASS Auto recording started after login, recovered after transport loss and saved both intervals.");

            if (stopBeforeDrop)
                await VerifyFreshConnectionAsync(profile, folder.Path, vault, servers, deadline.Token);

            ToolbarButton RecordingButton() => Descendants(session).OfType<ToolbarButton>().Single(button =>
                button.AccessibleName is "録画" or "録画を保存中" ||
                button.AccessibleName?.StartsWith("録画を停止", StringComparison.Ordinal) == true ||
                button.AccessibleName?.StartsWith("録画再開待ち", StringComparison.Ordinal) == true);
        }
        finally
        {
            vault.Delete(profileId);
            if (ownedKey is not null) servers.DeleteSubKey(ownedKey, throwOnMissingSubKey: false);
            if (!fixture.HasExited) fixture.Kill(entireProcessTree: true);
        }

        async Task VerifyFreshConnectionAsync(Profile sameProfile, string outputRoot, RdpPasswordStore passwords,
            RegistryKey registry, CancellationToken token)
        {
            using var freshFixture = Process.Start(new ProcessStartInfo(Path.GetFullPath(serverExecutable), "--serve")
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true
            })!;
            string? newKey = null;
            try
            {
                string[] server = (await freshFixture.StandardOutput.ReadLineAsync(token))!.Split(' ');
                sameProfile = sameProfile with { Port = int.Parse(server[0]) };
                using (var existing = registry.OpenSubKey(sameProfile.Address))
                    Ensure(existing is null, "The second fixture endpoint already had a certificate.");
                using (var cert = registry.CreateSubKey(sameProfile.Address)!)
                {
                    newKey = sameProfile.Address;
                    cert.SetValue("CertHash", Convert.FromHexString(server[1]), RegistryValueKind.Binary);
                }
                byte[] dummy = Encoding.UTF8.GetBytes("fixture-test");
                try { passwords.Save(sameProfile, dummy); }
                finally { CryptographicOperations.ZeroMemory(dummy); }
                using var fresh = new SessionWindow(sameProfile, sameProfile.Options, false, _ => { }, (_, _) => true,
                    () => { }, isTest: true);
                fresh.ShowDetached();
                fresh.StartInitialConnection();
                await WaitUntil(() => fresh.HasConnection && Descendants(fresh).OfType<ToolbarButton>().Any(button =>
                    button.AccessibleName?.StartsWith("録画を停止", StringComparison.Ordinal) == true), token);
                fresh.DisconnectAndClose();
                Ensure(Directory.GetFiles(outputRoot, "*.apng", SearchOption.AllDirectories).Length == 4,
                    "A fresh connection for the same profile did not start and save the configured recording.");
                Console.WriteLine("PASS Explicit disconnect ended the previous recording lifetime; a new connection for the same profile auto-started.");
            }
            finally
            {
                if (newKey is not null) registry.DeleteSubKey(newKey, throwOnMissingSubKey: false);
                if (!freshFixture.HasExited) freshFixture.Kill(entireProcessTree: true);
            }
        }

        static async Task WaitUntil(Func<bool> ready, CancellationToken token)
        {
            while (!ready()) await Task.Delay(50, token);
        }
    }

    private sealed class TemporaryRecordingFolder : IDisposable
    {
        private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("RdpManager-recording-fixture-");
        internal string Path => _folder.FullName;
        public void Dispose() => _folder.Delete(recursive: true);
    }

    private static void VerifyWindowedScaling(SessionWindow session, DualMonitorView view)
    {
        session.ClientSize = new Size(900, 550);
        var original = Descendants(session).OfType<ToolbarButton>().Single(button => button.AccessibleName == "原寸表示（1:1）");
        var shrink = Descendants(session).OfType<ToolbarButton>().Single(button => button.AccessibleName == "縮小表示");
        var enlarge = Descendants(session).OfType<ToolbarButton>().Single(button => button.AccessibleName == "拡大表示");
        Size ProjectedSize() => DesktopMonitorMap.BoundsOf(view.Projections().Select(item => item.Destination)).Size;
        Ensure(original.Enabled && shrink.Enabled && enlarge.Enabled && ProjectedSize().Width < view.DisplayedSize.Width,
            "The windowed two-screen view did not expose the scaling controls or shrink the content.");
        original.InvokeFromMenu(session);
        Ensure(original.ToggleState == true && !shrink.Enabled && !enlarge.Enabled &&
            ProjectedSize() == view.DisplayedSize && session.FormBorderStyle == FormBorderStyle.FixedSingle,
            "The original-size toggle did not fit the detached window and display the desktop at native size.");
        original.InvokeFromMenu(session);
        Ensure(original.ToggleState == false && shrink.Enabled && enlarge.Enabled &&
            ProjectedSize().Width < view.DisplayedSize.Width,
            "Turning off original size did not restore shrink-to-fit.");
        shrink.InvokeFromMenu(session);
        Ensure(ProjectedSize() == view.DisplayedSize &&
            view.Controls.OfType<HScrollBar>().Single().Visible && session.FormBorderStyle == FormBorderStyle.Sizable,
            "Disabling shrink should show a scrollbar at native size in a resizable window.");
        Console.WriteLine("PASS Two-screen toolbar toggles original size and shrink in the same RDP connection");
    }

    private static async Task CheckFixtureAsync(Form form, string serverExecutable, bool mixed)
    {
        using Process fixture = Process.Start(new ProcessStartInfo(Path.GetFullPath(serverExecutable), mixed ? "--serve-mixed-audio" : "--serve")
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true
        })!;
        Task<string> fixtureErrors = fixture.StandardError.ReadToEndAsync();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        try
        {
            string[] ready = (await fixture.StandardOutput.ReadLineAsync(deadline.Token))!.Split(' ');
            var profile = new Profile { Host = "127.0.0.1", Port = int.Parse(ready[0]), UserName = "monitor-fixture" };
            var layout = mixed ? EmbeddedMonitorLayout.FromSession(new(MonitorMode.EmbeddedDual, Displays: [new("main"), new("left")]),
                new Size(800, 600), [null, new(640, 800)],
                [new("main", new(0, 0, 800, 600), true, 1), new("left", new(-620, 0, 620, 780), false, 2)]) :
                EmbeddedMonitorLayout.Legacy(new Size(800, 600));
            using var view = new DualMonitorView(layout);
            form.Controls.Add(view);
            var loggedIn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Task<RdpDisconnectInfo?> connection = view.RunAsync(profile, Convert.FromHexString(ready[1]),
                Encoding.UTF8.GetBytes("fixture-test"), () => loggedIn.TrySetResult());
            if (await Task.WhenAny(loggedIn.Task, connection).WaitAsync(deadline.Token) == connection)
                throw new InvalidOperationException((await connection)?.Detail ?? "RDP fixture disconnected.");
            Color left = Color.FromArgb(0x14, 0x68, 0x70);
            Color right = Color.FromArgb(0x92, 0x36, 0x7b);
            Point first = Center(layout.Source(0));
            Point second = Center(layout.Source(1));
            while (true)
            {
                using Bitmap image = view.CopyDisplayedFrame();
                if (CloseColor(image.GetPixel(first.X, first.Y), left) && CloseColor(image.GetPixel(second.X, second.Y), right))
                    break;
                if (connection.IsCompleted)
                    throw new InvalidOperationException((await connection)?.Detail ?? "RDP fixture disconnected.");
                await Task.Delay(100, deadline.Token);
            }
            if (mixed)
            {
                while (!view.CanRecordRemoteAudio && !connection.IsCompleted)
                    await Task.Delay(50, deadline.Token);
                Ensure(view.CanRecordRemoteAudio, "The fixture audio channel did not negotiate PCM.");
                var recordingAudio = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
                void ReceiveAudio(byte[] bytes) => recordingAudio.TrySetResult(bytes);
                view.RecordingAudio += ReceiveAudio;
                await Task.Delay(100, deadline.Token);
                Ensure(!recordingAudio.Task.IsCompleted, "The helper sent audio before recording was requested.");
                view.EnableRecordingAudio(true);
                byte[] samples = await recordingAudio.Task.WaitAsync(deadline.Token);
                view.EnableRecordingAudio(false);
                view.RecordingAudio -= ReceiveAudio;
                Ensure(samples.AsSpan(0, 4).SequenceEqual(new byte[] { 0x34, 0x12, 0x78, 0x56 }),
                    "The connection's recording channel did not deliver the fixture's PCM.");
                Console.WriteLine("PASS Only the opted-in RDP connection's synthetic audio reached the recording pipe");
            }
            using (Bitmap unmarked = view.CopyRecordingFrame(0, pointer: false))
            using (Bitmap marked = view.CopyRecordingFrame(0, first))
            using (Bitmap other = view.CopyRecordingFrame(1, first))
            using (Bitmap otherUnmarked = view.CopyRecordingFrame(1, pointer: false))
                Ensure(!RecordingSegment.ReadPixels(unmarked).AsSpan().SequenceEqual(RecordingSegment.ReadPixels(marked)) &&
                    RecordingSegment.ReadPixels(other).AsSpan().SequenceEqual(RecordingSegment.ReadPixels(otherUnmarked)),
                    "The pointer did not belong solely to its recorded remote screen.");
            CheckProjection(view, 0, left);
            CheckClick(await fixture.StandardOutput.ReadLineAsync(deadline.Token), first);
            CheckProjection(view, 1, right);
            CheckClick(await fixture.StandardOutput.ReadLineAsync(deadline.Token), second);
            view.SetLayout(DualMonitorLayout.Both);
            using (Bitmap image = view.CopyDisplayedFrame())
                Ensure(image.Size == layout.Frame.Size && CloseColor(image.GetPixel(second.X, second.Y), right),
                    "Both-screen view was lost.");
            if (mixed)
            {
                // Two nonadjacent physical output areas with different aspect ratios inside this test window.
                Rectangle landscape = new(460, 10, 500, 375);
                Rectangle portrait = new(30, 45, 320, 400);
                view.SetOutputs([new(view.RectangleToScreen(landscape), [0]), new(view.RectangleToScreen(portrait), [1])], 0);
                var projections = view.Projections().ToArray();
                Ensure(projections[0].Destination == landscape && projections[1].Destination == portrait,
                    "Each monitor must fill its matching physical output and leave the gap untouched.");
                using var painted = new Bitmap(view.Width, view.Height);
                view.DrawToBitmap(painted, view.ClientRectangle);
                Point primaryOutput = Center(landscape);
                Point secondaryOutput = Center(portrait);
                Ensure(CloseColor(painted.GetPixel(primaryOutput.X, primaryOutput.Y), left) &&
                    CloseColor(painted.GetPixel(secondaryOutput.X, secondaryOutput.Y), right), "Mixed display pixels were swapped.");
                Click(view, primaryOutput);
                CheckClick(await fixture.StandardOutput.ReadLineAsync(deadline.Token), first);
                Click(view, secondaryOutput);
                CheckClick(await fixture.StandardOutput.ReadLineAsync(deadline.Token), second);
                view.SetOutputs([new(view.RectangleToScreen(portrait), [0])], 0);
                var moved = view.Projections().Single();
                Ensure(portrait.Contains(moved.Destination) && moved.Source == layout.Source(0), "Moving a screen changed its source.");
                Click(view, Center(moved.Destination));
                CheckClick(await fixture.StandardOutput.ReadLineAsync(deadline.Token), first);
                view.SetOutputs(null, 0);
                Ensure(view.Projections().Count() == 2 &&
                    view.Projections().All(item => item.Clip == view.ClientRectangle),
                    "Leaving fullscreen did not restore the shared viewport.");

                view.SetScaling(shrink: false, enlarge: false);
                var horizontal = view.Controls.OfType<HScrollBar>().Single();
                var vertical = view.Controls.OfType<VScrollBar>().Single();
                Ensure(horizontal.Visible && vertical.Visible &&
                    DesktopMonitorMap.BoundsOf(view.Projections().Select(item => item.Destination)).Size == layout.Frame.Size,
                    "The two-screen native-size viewport did not expose both scrollbars.");
                horizontal.Value = Math.Min(350, horizontal.Maximum - horizontal.LargeChange + 1);
                vertical.Value = Math.Min(160, vertical.Maximum - vertical.LargeChange + 1);
                var scrolled = view.Projections().First(item => item.Destination.IntersectsWith(item.Clip));
                Point click = Center(Rectangle.Intersect(scrolled.Destination, scrolled.Clip));
                Click(view, click);
                CheckClick(await fixture.StandardOutput.ReadLineAsync(deadline.Token),
                    new Point(scrolled.Source.X + click.X - scrolled.Destination.X,
                        scrolled.Source.Y + click.Y - scrolled.Destination.Y));

                view.SelectMonitor(0);
                view.SetScaling(shrink: false, enlarge: true);
                var enlargedOutput = new Rectangle(10, 15, 960, 720);
                view.SetOutputs([new(view.RectangleToScreen(enlargedOutput), [0])], 0);
                Ensure(view.Projections().Single().Destination == enlargedOutput && !horizontal.Visible && !vertical.Visible,
                    "Enlarging a remote display did not fill the proportional output area.");
                view.SetScaling(shrink: true, enlarge: false);
                var unscaled = view.Projections().Single();
                Ensure(unscaled.Destination.Size == layout.Source(0).Size && enlargedOutput.Contains(unscaled.Destination),
                    "Shrink-only mode enlarged a display that already fit.");
                view.SetScaling(shrink: false, enlarge: false);
                view.SetOutputs([new(view.RectangleToScreen(landscape), [0]), new(view.RectangleToScreen(portrait), [1])], 0);
                var separate = view.Projections().ToArray();
                Ensure(separate[0].Destination.Size == layout.Source(0).Size && separate[1].Destination.Size == layout.Source(1).Size &&
                    landscape.Contains(separate[0].Clip) && portrait.Contains(separate[1].Clip) &&
                    view.Controls.OfType<HScrollBar>().Count(bar => bar.Visible) == 2,
                    "Native-size fullscreen view leaked across outputs or lost individual scrolling.");
            }
            Ensure(!connection.IsCompleted, "Switching views closed the session.");
            view.Dispose();
            await connection.WaitAsync(deadline.Token);
            await fixture.WaitForExitAsync(deadline.Token);
            Ensure(fixture.ExitCode == 0, await fixtureErrors);
            Console.WriteLine(mixed ? "PASS Mixed RDP layout, native size, shrink/enlarge, separate output scrolling and pointer offsets" :
                "PASS Embedded two-monitor NLA session, distinct screen pixels, mouse mapping, persistent connection and disconnect");
        }
        finally
        {
            if (!fixture.HasExited)
                fixture.Kill(entireProcessTree: true);
        }
    }

    private static Point Center(Rectangle area) => new(area.X + area.Width / 2, area.Y + area.Height / 2);

    private static void CheckProjection(DualMonitorView view, int index, Color expected)
    {
        view.SelectMonitor(index);
        Size expectedSize = view.MonitorLayout.Source(index).Size;
        using Bitmap snapshot = view.CopyDisplayedFrame();
        Ensure(snapshot.Size == expectedSize && CloseColor(snapshot.GetPixel(expectedSize.Width / 2, expectedSize.Height / 2), expected),
            "The selected view displays the wrong monitor.");
        using var painted = new Bitmap(view.Width, view.Height);
        view.DrawToBitmap(painted, view.ClientRectangle);
        Ensure(CloseColor(painted.GetPixel(view.Width / 2, view.Height / 2), expected),
            "The selected monitor is not visible in the session view.");
        Click(view, Center(view.ClientRectangle));
    }

    private static void Click(DualMonitorView view, Point point)
    {
        typeof(DualMonitorView).GetMethod("OnMouseDown", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(view, [new MouseEventArgs(MouseButtons.Left, 1, point.X, point.Y, 0)]);
        typeof(DualMonitorView).GetMethod("OnMouseUp", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(view, [new MouseEventArgs(MouseButtons.Left, 1, point.X, point.Y, 0)]);
    }

    private static void CheckClick(string? value, Point expected)
    {
        Ensure(value?.Split(' ') is [var x, var y] && int.TryParse(x, out int actualX) && int.TryParse(y, out int actualY) &&
            Math.Abs(actualX - expected.X) <= 1 && Math.Abs(actualY - expected.Y) <= 1,
            $"Monitor input position was {value} instead of {expected}.");
    }

    private static bool CloseColor(Color actual, Color expected) =>
        Math.Abs(actual.R - expected.R) < 8 &&
        Math.Abs(actual.G - expected.G) < 8 &&
        Math.Abs(actual.B - expected.B) < 8;

    private static void Ensure(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
