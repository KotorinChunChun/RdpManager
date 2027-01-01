using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.InteropServices;
using RdpManager;
using RdpManager.Core;
using RdpManager.RemoteDesktop;
using RdpManager.Windows;

internal static partial class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        if (args is ["--lan-sandbox", var role, var folder])
            return LanSandbox(role, folder);
        if (args is ["--management-version", var expectedVersion])
            return VerifyManagementVersion(expectedVersion);
        if (args is ["--lan-webrtc"])
            return LanRtcTrial();
        if (args is ["--webrtc"])
            return WebRtcTests.Run();
        if (args is ["--webrtc-catalog-preview"])
            return WebRtcTests.RunCatalogPreview();
        if (args is ["--monitor-probe" or "--monitor-probe-check", var probe])
            return MonitorProbeForm.Run(probe, args[0] == "--monitor-probe-check");
        if (args is ["--live-embedded-recovery", var embeddedHost])
            return LiveEmbedded015Test.Run(embeddedHost);
        if (args is ["--embedded-monitor-check", var server])
            return DualMonitorTest.Run(server);
        if (args is ["--saved-monitor-display-check", var displayFixture])
            return DualMonitorTest.CheckSavedDisplayConfiguration(displayFixture);
        if (args is ["--system-monitor-map"])
        {
            var monitors = DesktopMonitorMap.Read();
            var ids = DesktopMonitorMap.StandardIds(monitors);
            foreach (var monitor in monitors)
                Console.WriteLine($"{monitor.Caption}: {monitor.Bounds} -> mstsc {ids[monitor.DeviceName]}");
            return 0;
        }
        if (args is ["--physical-monitor-fullscreen"])
            return DualMonitorTest.CheckPhysicalOutputs();
        if (args is ["--loopback"])
            return LoopbackRdpTests.Run();
        if (args is ["--live-import", var host, var user])
            return VerifyLiveImport(host, user);
        if (args is ["--live-resolution", var displayHost, var displayUser])
            return VerifyLiveResolution(displayHost, displayUser);
        if (args is ["--file-protocol", var helper])
            return VerifyFileProtocol(helper);
        if (args is ["--live-file-qa", var fileHost, var fileUser, var faultMarker])
            return VerifyLanFileTransfer(fileHost, fileUser, faultMarker);
        if (args is ["--live-reconnect-qa", var retryHost, var retryUser, var retryMarker])
            return VerifyLanFileTransfer(retryHost, retryUser, retryMarker, verifyTransfers: false);

        return RunApplicationChecks(args);
    }

    private static Profile[] CreateProfiles() => Enumerable.Range(0, 1000).Select(index => new Profile
    {
        Host = $"test-{index:D4}.invalid", Name = $"検証用 {index:D4}",
        Group = index < 500 ? "作業" : index < 750 ? "開発/検証" : "開発", Tags = index == 932 ? "音声" : "",
        Favorite = index == 932, LastConnectedAt = index == 842 ? DateTimeOffset.UtcNow : null
    }).ToArray();

    private static void VerifyLayout(MainForm manager)
    {
        DataGridView catalog = ControlOf<DataGridView>(manager);
        Require(catalog.Width > 700 && catalog.Height > 350, $"Expected catalog to fill workspace, got {catalog.Size}.");
        Require(catalog.RowCount == 1000, "Expected 1,000 seeded rows.");
        Require(catalog.Columns["resolution"]!.MinimumWidth > TextRenderer.MeasureText("8192 × 8192", Ui.Body).Width,
            "The catalog can clip the value in its resolution column.");
        Require(!Children(manager).OfType<Button>().Any(button => button.Text is "接続先一覧" or "接続中の画面" or "タブ表示" or "1:1" or "分離"),
            "Navigation or dock actions are still exposed as ordinary buttons.");
        var groups = ControlOf<TreeView>(manager, tree => tree.AccessibleName == "グループ");
        var listView = ViewButton(manager, "リスト");
        var thumbnailView = ViewButton(manager, "サムネ");
        var filter = ControlOf<ComboBox>(manager, control => control.AccessibleName == "絞り込み");
        var split = ControlOf<SplitContainer>(manager, control => control.AccessibleName == "左ペインの幅");
        Require(split.SplitterDistance == 190 && split.FixedPanel == FixedPanel.Panel1 && !split.IsSplitterFixed &&
                groups.Width > 150 && groups.Height > 200 && groups.Dock == DockStyle.Fill,
            $"Group navigation does not fill the sidebar: {groups.Size}.");
        Require(listView.Parent == thumbnailView.Parent && listView.Top == thumbnailView.Top &&
                listView.Width >= 35 && Math.Abs(listView.Width - thumbnailView.Width) <= 1 &&
                listView.Right <= thumbnailView.Left && listView.Parent!.Bottom < groups.Top && ViewSelected(manager, "リスト"),
            "The two view controls do not fit side by side above the group tree.");
        Require(filter.Parent == groups.Parent && filter.Height >= 19 &&
                listView.Parent!.Bottom < filter.Top && filter.Bottom <= groups.Top &&
                !Children(manager).OfType<Label>().Any(label => label.Text is "表示切替" or "グループ"),
            $"Filter {filter.Bounds}, view selector {listView.Parent!.Bounds}, tree {groups.Bounds}, labels {string.Join(",", Children(manager).OfType<Label>().Select(label => label.Text))}.");
        Require(Children(manager).OfType<TreeView>().Single() == groups &&
                !Children(manager).Any(item => item.Text == "端末" || item.Text.StartsWith("グループ操作", StringComparison.Ordinal)),
            "Removed terminal and group operations are still in the sidebar.");
        Size initial = manager.Size;
        manager.Width = manager.MinimumSize.Width;
        manager.PerformLayout();
        var output = ButtonNamed(manager, "出力");
        var templates = ButtonNamed(manager, "接続設定テンプレート");
        var add = ButtonNamed(manager, "追加");
        var edit = ButtonNamed(manager, "編集");
        var connect = ButtonNamed(manager, "接続");
        var reconnect = ButtonNamed(manager, "再接続");
        var settings = ButtonNamed(manager, "アプリ共通設定");
        var tray = ButtonNamed(manager, "タスクトレイに格納");
        var bottom = settings.Parent!;
        Require(templates.Parent == output.Parent && templates.Top == output.Top && templates.Right <= output.Left &&
                templates.Parent != add.Parent && templates.Parent!.Top >= groups.Bottom &&
                bottom.Parent == groups.Parent && bottom.Top - templates.Parent.Bottom is >= 0 and <= 5,
            "Templates and output are not side by side directly above the sidebar settings.");
        Require(settings.Left + bottom.Left == templates.Parent!.Left + templates.Left &&
                bottom == tray.Parent && settings.Right <= tray.Left && settings.Top == tray.Top &&
                tray.Right + bottom.Left == output.Parent!.Left + output.Right,
            "Settings and tray actions do not align with the button columns.");
        Require(add.Top == edit.Top && add.Right <= edit.Left && connect.Top == reconnect.Top &&
                connect.Left == add.Left && reconnect.Left == edit.Left && connect.Top > add.Top &&
                connect.BackColor == Color.White && !reconnect.Enabled,
            "The catalog connection buttons have the wrong positions or inactive state.");
        foreach (string name in new[] { "追加", "接続", "編集", "接続設定テンプレート", "出力" })
            Require(ButtonNamed(manager, name) is ToolbarButton button && button.Text.Length == 0 &&
                button.OpensMenu == (name is "追加" or "接続設定テンプレート") &&
                button.Parent!.Parent == groups.Parent && button.Width >= 35 &&
                button.Parent.ClientRectangle.Contains(button.Bounds), $"Invalid sidebar toolbar icon: {name}.");
        var search = ControlOf<TextBox>(manager, control => control.AccessibleName == "接続先を検索");
        Require(search.Width > 400 && split.Panel2.Contains(search.Parent!.Parent) &&
                split.Panel1.Contains(output.Parent!.Parent) && split.Panel1.Right <= split.Panel2.Left,
            $"The catalog search and sidebar commands do not fit in their respective panes. Search width: {search.Width}.");
        int oldTreeWidth = groups.Width;
        split.SplitterDistance = 300;
        manager.PerformLayout();
        Require(groups.Width >= oldTreeWidth + 100 && catalog.Width > 500,
            "Resizing the sidebar did not allocate space between the tree and catalog.");
        split.SplitterDistance = 190;
        manager.Size = initial;
    }

    private static void VerifySessionLayout()
    {
        var profile = new Profile { Name = "テスト", Host = "demo.invalid", UserName = "test" };
        using var window = new SessionWindow(profile, profile.Options, false, _ => {}, (_, _) => true, () => {});
        window.CreateControl();
        window.PerformLayout();
        Panel surface = ControlOf<Panel>(window, panel => panel.AccessibleName == "リモート表示領域");
        Require(surface.Width > 800 && surface.Height > 400, $"Expected the remote desktop to fill the window, got {surface.Size}.");
        var resolution = ControlOf<ComboBox>(window, control => control.AccessibleName == "解像度");
        var microphone = ControlOf<Button>(window, control => control.AccessibleName == "マイク");
        var speaker = ControlOf<Button>(window, control => control.AccessibleName == "スピーカー");
        var settings = ControlOf<Button>(window, control => control.AccessibleName == "設定");
        var fit = ButtonNamed(window, "原寸表示（1:1）");
        Require(microphone.Text.Length == 0 && speaker.Text.Length == 0, "The audio controls do not use icons.");
        Require(!Children(window).OfType<CheckBox>().Any(), "Display or input settings remain on the toolbar.");
        Require(!Children(window).OfType<Button>().Any(button => button.Text is "タブ表示へ" or "別ウィンドウへ" or "接続管理へ" or "音声"),
            "Removed navigation or audio buttons are still present in the session toolbar.");
        var camera = ControlOf<Button>(window, control => control.AccessibleName == "スクリーンショット");
        var keys = ButtonNamed(window, "キー送信");
        Require(!Children(window).OfType<Label>().Any(label => label.Text == profile.Name && label.AccessibleName != "全画面の接続先名"),
            "The connection name is duplicated in the session toolbar.");
        var hide = ButtonNamed(window, "最小化");
        var full = ButtonNamed(window, "全画面");
        var disconnect = ButtonNamed(window, "切断");
        Require(hide.Parent == full.Parent && full.Parent == disconnect.Parent && disconnect.Parent == settings.Parent &&
                window.DockGrip.Left < settings.Left && settings.Left < keys.Left &&
                hide.Left < full.Left && full.Left < disconnect.Left,
            "Settings and the right-hand window commands are not in the requested order.");
        Require(resolution.Parent == hide.Parent && fit.Parent == hide.Parent &&
            ButtonNamed(window, "縮小表示").Parent == hide.Parent && ButtonNamed(window, "拡大表示").Parent == hide.Parent,
            "Resolution and scaling are not grouped with the right-hand controls.");
        using var view = new RdpView();
        surface.Controls.Add(view);
        dynamic client = view.Configure(profile, profile.Options);
        const BindingFlags privateInstance = BindingFlags.NonPublic | BindingFlags.Instance;
        var hint = (ToolTip)typeof(SessionWindow).GetField("_hint", privateInstance)!.GetValue(window)!;
        Require(camera.Text.Length == 0 && hint.GetToolTip(camera) == "スクリーンショット",
            "The camera control is not an icon with the expected tooltip.");
        string? fitHint = hint.GetToolTip(fit);
        Require(settings.Text.Length == 0 && hint.GetToolTip(settings) == "設定" &&
                fit is ToolbarButton { Text: "1:1", OpensMenu: false } && fitHint is not null &&
                fitHint.Contains("原寸（1:1）", StringComparison.Ordinal) &&
                fitHint.Contains("サイズを固定", StringComparison.Ordinal) &&
                fit.Parent == resolution.Parent && fit.Parent!.Controls.GetChildIndex(fit) == fit.Parent.Controls.GetChildIndex(resolution) + 1,
            "The original-size label or settings icon is missing or misplaced.");
        Require(!keys.Enabled && keys.Parent == camera.Parent && hint.GetToolTip(keys) == "キー送信",
            "Key sending is enabled offline or cannot be identified in the session toolbar.");
        Require(new[] { keys, microphone, speaker, window.DockGrip }.All(button =>
                button is ToolbarButton { OpensMenu: true } && button.Text.Length == 0) &&
            new[] { camera, settings, full, disconnect, hide }.All(button =>
                button is ToolbarButton { OpensMenu: false } && button.Text.Length == 0),
            "The session toolbar has missing icons or incorrect menu indicators.");
        var status = typeof(SessionWindow).GetMethod("SetStatus", privateInstance)!;
        status.Invoke(window, ["接続中", null, false]);
        Require(surface.Bottom + surface.Margin.Bottom == surface.Parent!.ClientSize.Height,
            $"The connected desktop still reserves a bottom status row: {surface.Bounds} in {surface.Parent!.ClientSize}.");
        typeof(SessionWindow).GetField("_view", privateInstance)!.SetValue(window, view);
        typeof(SessionWindow).GetField("_smartSizingApplied", privateInstance)!.SetValue(window, true);
        // Apply a server-negotiated size different from the requested size.
        typeof(SessionWindow).GetMethod("DisplayChanged", privateInstance)!.Invoke(window, [1440, 900]);
        Require(resolution.Text == "1440 × 900", "The quick resolution does not show the negotiated size.");
        RequireFit(surface, view, 1440, 900);

        window.Size = window.MinimumSize;
        window.PerformLayout();
        var toolbar = (SessionToolRow)speaker.Parent!;
        Require(!toolbar.AutoScroll && !toolbar.HorizontalScroll.Visible && microphone.Parent == toolbar && microphone.Left < speaker.Left &&
                speaker.Top == microphone.Top && speaker.Top < toolbar.Height &&
                disconnect.Parent!.ClientRectangle.Contains(disconnect.Bounds),
            "The session commands do not fit in a single row.");
        Require(surface.Height > 160, "The toolbar clips the remote desktop region at the minimum window size.");
        RequireFit(surface, view, 1440, 900);
        var setting = typeof(SessionWindow).GetMethod("SetDisplayScaling", privateInstance)!;
        setting.Invoke(window, [false, false]);
        Require(view.Bounds == surface.ClientRectangle && !(bool)client.AdvancedSettings9.SmartSizing,
            "Original-size mode does not hand overflow to the RDP scrollbars.");
        setting.Invoke(window, [true, false]);
        Require((bool)client.AdvancedSettings9.SmartSizing, "Fit mode did not restore RDP scaling.");
        RequireFit(surface, view, 1440, 900);

        window.ClientSize = new Size(1650, 1100);
        window.PerformLayout();
        Require(view.Size == new Size(1440, 900), "Fit mode enlarged the remote desktop above its original size.");
        setting.Invoke(window, [true, true]);
        Require(view.SupportsEnlargement && view.Width > 1440 && view.Height > 900 && (bool)client.AdvancedSettings9.SmartSizing,
            "Explicit enlargement did not use the larger area with native ActiveX scaling enabled.");
        RequireFit(surface, view, 1440, 900);
        setting.Invoke(window, [false, true]);
        Require(view.Width > 1440 && (bool)client.AdvancedSettings9.SmartSizing, "Enlargement required the shrink setting.");
        window.Size = window.MinimumSize;
        window.PerformLayout();
        Require(view.Bounds == surface.ClientRectangle && !(bool)client.AdvancedSettings9.SmartSizing,
            "Enlargement-only mode shrank the desktop instead of preserving overflow.");
        window.ClientSize = new Size(1650, 1100);
        window.PerformLayout();
        setting.Invoke(window, [true, false]);
        Require(view.Size == new Size(1440, 900), "Disabling enlargement did not restore native size.");
        Require(!window.HasConnection, "Layout-only test started a connection.");

        using var manager = new Form { ClientSize = new Size(1000, 720) };
        var tabs = new TabControl { Dock = DockStyle.Fill };
        var page = new TabPage(profile.Name);
        tabs.TabPages.Add(page);
        manager.Controls.Add(tabs);
        manager.CreateControl();
        nint native = view.Handle;
        window.MoveToTab(page);
        Require(view.Handle == native && view.FindForm() == manager,
            "Tab display changed the RDP handle or left it in the detached window.");
        var tabBounds = manager.Bounds;
        var fitWindow = typeof(SessionWindow).GetMethod("ToggleFitWindow", privateInstance)!;
        fitWindow.Invoke(window, null);
        Require(manager.Bounds == tabBounds, "Fit changed the management window while the connection was tabbed.");
        window.MoveToTab(null);
        Require(view.Handle == native && view.FindForm() == window,
            "Detaching changed the RDP handle or left it in the tab.");
        typeof(SessionWindow).GetMethod("DisplayChanged", privateInstance)!.Invoke(window, [800, 600]);
        var previousBounds = window.Bounds;
        typeof(SessionWindow).GetField("_initialStarted", privateInstance)!.SetValue(window, true);
        window.ShowDetached();
        Require(window.Width < previousBounds.Width && manager.Bounds == tabBounds &&
            window.FormBorderStyle == FormBorderStyle.FixedSingle && !window.MaximizeBox &&
            surface.ClientSize == new Size(800, 600),
            $"Fit did not lock only the detached window at native size: {surface.ClientSize}.");
        fitWindow.Invoke(window, null);
        Require(window.FormBorderStyle == FormBorderStyle.Sizable && window.MaximizeBox,
            "Turning fit off did not restore resizing.");
        var freeSize = new Size(1030, 700);
        window.Size = freeSize;
        fitWindow.Invoke(window, null);
        fitWindow.Invoke(window, null);
        Require(window.Size == freeSize, "Turning fit off did not restore the previous free window size.");
        var exitFullScreen = ButtonNamed(window, "全画面解除");
        Require(exitFullScreen.Parent == disconnect.Parent &&
            exitFullScreen.Parent!.Controls.GetChildIndex(exitFullScreen) + 1 == disconnect.Parent!.Controls.GetChildIndex(disconnect),
            "Exit full screen is not immediately before disconnect.");
        Rectangle monitor = Screen.FromControl(surface).Bounds;
        Padding windowedMargin = surface.Margin;
        typeof(SessionWindow).GetMethod("DisplayChanged", privateInstance)!.Invoke(window, [monitor.Width, monitor.Height]);
        full.PerformClick();
        Require(window.IsFullScreen && window.FormBorderStyle == FormBorderStyle.None && window.Bounds == monitor &&
            surface.RectangleToScreen(surface.ClientRectangle) == monitor &&
            view.RectangleToScreen(view.ClientRectangle) == monitor && view.Handle == native,
            $"Full screen lost pixels to borders: monitor {monitor}, surface {surface.RectangleToScreen(surface.ClientRectangle)}.");
        var overlay = (FullScreenBar)typeof(SessionWindow).GetField("_fullScreenBar", privateInstance)!.GetValue(window)!;
        Require(!exitFullScreen.Visible, "The toolbar overlaps an edge-to-edge desktop on entering full screen.");
        int desktopHeight = monitor.Height - window.LogicalToDeviceUnits(160);
        var displayChanged = typeof(SessionWindow).GetMethod("DisplayChanged", privateInstance)!;
        displayChanged.Invoke(window, [monitor.Width, desktopHeight]);
        Rectangle desktopWithMargin = view.RectangleToScreen(view.ClientRectangle);
        var pin = ButtonNamed(window, "全画面バーのピン留め");
        Require(exitFullScreen.Visible && overlay.ReservedHeight == 0 &&
                desktopWithMargin.Size == new Size(monitor.Width, desktopHeight) &&
                desktopWithMargin.Top == monitor.Top + (monitor.Height - desktopHeight) / 2 &&
                pin.Parent!.RectangleToScreen(pin.Parent.ClientRectangle).Bottom <= desktopWithMargin.Top,
            "The toolbar did not stay in the upper margin without shifting or shrinking the desktop.");
        overlay.UpdatePointer(new Point(-1, -1), 600);
        overlay.UpdatePointer(new Point(-1, -1), 1200);
        Require(exitFullScreen.Visible, "The toolbar timed out despite having space above the remote desktop.");
        overlay.SetCapturing(true);
        overlay.UpdatePointer(new Point(10, 1), 1300);
        Require(!exitFullScreen.Visible, "The unpinned toolbar showed during capture.");
        overlay.SetCapturing(false);
        Require(exitFullScreen.Visible && view.RectangleToScreen(view.ClientRectangle) == desktopWithMargin,
            "The toolbar did not return to the margin after capture.");
        displayChanged.Invoke(window, [monitor.Width, monitor.Height]);
        Require(!exitFullScreen.Visible && view.RectangleToScreen(view.ClientRectangle) == monitor,
            "The toolbar did not return to hover mode when the upper margin disappeared.");
        overlay.MovePin(monitor.Width);
        overlay.UpdatePointer(new Point(10, window.LogicalToDeviceUnits(10)), 1400);
        var header = new Point(pin.Parent!.Left + pin.Left + pin.Width / 2, pin.Height / 2);
        overlay.UpdatePointer(header, 1500);
        overlay.UpdatePointer(header, 2000);
        Point pinOnScreen = pin.PointToScreen(Point.Empty);
        Require(exitFullScreen.Visible && exitFullScreen.Parent!.ClientRectangle.Contains(exitFullScreen.Bounds) &&
                exitFullScreen.RectangleToScreen(exitFullScreen.ClientRectangle).Right <= pinOnScreen.X &&
                settings.RectangleToScreen(settings.ClientRectangle).Right <= pinOnScreen.X,
            "The session's right-hand toolbar controls are cut off or on the wrong side of the pin.");
        exitFullScreen.PerformClick();
        Require(!window.IsFullScreen && surface.Margin == windowedMargin && window.Size == freeSize,
            "Leaving full screen did not restore the windowed layout.");
        window.Close();
    }

    private static void VerifyQuickResolution()
    {
        var store = new ResolutionPresetStore();
        ResolutionPreset? applied = null;
        int automatic = 0;
        using var field = new QuickResolutionField(store, choice => applied = choice, () => automatic++, _ => { });
        using var input = field.Input;
        const BindingFlags privateInstance = BindingFlags.NonPublic | BindingFlags.Instance;
        field.ShowCurrent(new ResolutionPreset(1440, 900));
        Require(input.DropDownStyle == ComboBoxStyle.DropDownList, "Toolbar resolution still allows direct text entry.");
        typeof(ComboBox).GetMethod("OnDropDown", privateInstance)!.Invoke(input, [EventArgs.Empty]);
        Require(Equals(input.Items[0], ResolutionComboBox.AutomaticChoice) && input.Items.Contains(new ResolutionPreset(800, 600)),
            "Automatic resolution is not first, or the 800×600 preset is missing.");
        input.SelectedIndex = 0;
        typeof(ComboBox).GetMethod("OnSelectionChangeCommitted", privateInstance)!.Invoke(input, [EventArgs.Empty]);
        Require(automatic == 1 && applied is null, "Automatic resolution did not run its own command.");
        field.ShowCurrent(new ResolutionPreset(1440, 900), automatic: true);
        input.SelectedItem = new ResolutionPreset(1440, 900);
        typeof(ComboBox).GetMethod("OnSelectionChangeCommitted", privateInstance)!.Invoke(input, [EventArgs.Empty]);
        Require(applied == new ResolutionPreset(1440, 900), "Selecting the current dimensions did not exit auto mode.");
        field.ShowCurrent(new ResolutionPreset(1440, 900));
        input.SelectedItem = new ResolutionPreset(1280, 720);
        typeof(ComboBox).GetMethod("OnSelectionChangeCommitted", privateInstance)!.Invoke(input, [EventArgs.Empty]);
        Require(applied == new ResolutionPreset(1280, 720), "Selecting a preset did not apply it.");

        var custom = new ResolutionPreset(1376, 784);
        field.ShowCurrent(custom);
        Require(Equals(input.SelectedItem, custom) && input.Text == custom.ToString() && !store.List().Contains(custom),
            "The custom current resolution is missing or was unexpectedly stored as a preset.");
        typeof(ComboBox).GetMethod("OnDropDown", privateInstance)!.Invoke(input, [EventArgs.Empty]);
        Require(Equals(input.Items[0], ResolutionComboBox.AutomaticChoice) && Equals(input.SelectedItem, custom),
            "Reopening the list discarded the current custom size.");
    }

    private static void RequireFit(Control surface, Control view, int desktopWidth, int desktopHeight)
    {
        Require(view.Width > 0 && view.Height > 0 && surface.ClientRectangle.Contains(view.Bounds),
            "Fit mode does not show the entire desktop.");
        Require(Math.Abs(view.Width - view.Height * (double)desktopWidth / desktopHeight) <= 1,
            $"Fit mode distorted the desktop to {view.Size}.");
        Require(view.Width == surface.ClientSize.Width || view.Height == surface.ClientSize.Height,
            "Fit mode leaves space in both dimensions while scaling the desktop.");
        Require(Math.Abs(2 * view.Left + view.Width - surface.ClientSize.Width) <= 1 &&
                Math.Abs(2 * view.Top + view.Height - surface.ClientSize.Height) <= 1,
            "Fit mode does not center the desktop.");
    }

    private static void VerifyRdpReachability()
    {
        string host = IPAddress.Loopback.ToString();
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int reachable = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var closedSocket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        closedSocket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        int closed = ((IPEndPoint)closedSocket.LocalEndPoint!).Port;
        using var monitor = new ReachabilityMonitor();
        Require(monitor.Get(host, reachable) == Reachability.Unknown, "Unchecked endpoints must be unknown.");
        monitor.RefreshAsync([(host, reachable), (host, closed)]).GetAwaiter().GetResult();
        Require(ConnectionBorder.Get(false, monitor.Get(host, reachable)).IsEmpty &&
                ConnectionBorder.Get(false, monitor.Get(host, closed)) == Color.Firebrick &&
                ConnectionBorder.Get(true, monitor.Get(host, closed)) == Color.ForestGreen,
            "Different ports on the same host did not produce the requested frames.");
        Require(monitor.GetResult((host, reachable)) is { Addresses: "127.0.0.1", PingMilliseconds: not null, TcpReachable: true },
            "The periodic probe did not return both the resolved address and a measured ping.");
        listener.Stop();
        monitor.RefreshAsync([(host, reachable)]).GetAwaiter().GetResult();
        var log = monitor.GetLog((host, reachable));
        Require(log is [_, { Retry: false, Result.TcpReachable: false }, { Retry: true, Result.TcpReachable: false }] &&
            log[2].Time - log[1].Time >= TimeSpan.FromMilliseconds(800) && monitor.GetLog((host, closed)).Length == 0,
            "Losing a reachable RDP endpoint did not trigger or log its expected retry.");
        var dns = ConnectionDiagnostics.CheckAsync(new Profile { Name = "DNS fixture", Host = "test.invalid" },
            CancellationToken.None).GetAwaiter().GetResult();
        Require(dns is { Addresses.Length: 0, Ping: "未実施", Tcp: "未実施" },
            "An unresolved name did not report its diagnostics without claiming an ICMP or TCP result.");
        Require(monitor.Get(host, reachable) == Reachability.Unreachable && monitor.Get(host, closed) == Reachability.Unknown,
            "A closed TCP port or a removed endpoint did not refresh correctly.");
    }

    private static void VerifySearchAndBoard(MainForm manager)
    {
        var catalog = ControlOf<DataGridView>(manager);
        var query = ControlOf<TextBox>(manager, control => control.AccessibleName == "接続先を検索");
        var filter = ControlOf<ComboBox>(manager, control => control.AccessibleName == "絞り込み");
        var groups = ControlOf<TreeView>(manager, tree => tree.AccessibleName == "グループ");
        var work = groups.Nodes.Cast<TreeNode>().Single(node => node.Text == "作業");
        Require(work.IsExpanded && work.Nodes.Count == 500 && work.Nodes[1].Text == "検証用 0001" &&
                groups.ImageList!.Images.ContainsKey(work.Nodes[1].ImageKey),
            "The group must start expanded with all of its registered PC names and status icons.");
        var latency = Stopwatch.StartNew();
        query.Text = "音声";
        While(() => catalog.RowCount != 1, 1000);
        latency.Stop();
        Require(catalog.RowCount == 1 && Equals(catalog[0, 0].Value, "★  検証用 0932"), "Search did not find tag match.");
        Console.WriteLine($"Catalog search including 140 ms debounce: {latency.ElapsedMilliseconds} ms");

        query.Clear();
        filter.SelectedIndex = 1;
        Require(catalog.RowCount == 1 && work.Nodes.Count == 500, "Favorites did not preserve the complete group tree.");
        filter.SelectedIndex = 2;
        Require(catalog.RowCount == 1 && Equals(catalog[0, 0].Value, "検証用 0842"), "Recent filter is wrong.");
        filter.SelectedIndex = 3;
        Require(catalog.RowCount == 0, "Unopened profiles are marked connected.");
        latency.Restart();
        filter.SelectedIndex = 0;
        SelectView(manager, "サムネ");
        groups.SelectedNode = groups.Nodes.Cast<TreeNode>().Single(node => node.Text == "開発");
        latency.Stop();
        Require(catalog.RowCount == 250 && catalog.Visible && ViewSelected(manager, "リスト"),
            "Selecting a flat group did not filter and open the list.");
        Console.WriteLine($"Catalog filter and group update: {latency.ElapsedMilliseconds} ms");
        groups.SelectedNode = groups.Nodes.Cast<TreeNode>().Single(node => node.Text == "開発/検証");
        Require(catalog.RowCount == 250, "Selecting the literal slash-separated group included sibling profiles.");
        groups.SelectedNode = work;
        groups.SelectedNode = work.Nodes[1];
        Require(catalog.RowCount == 500 && Equals(catalog.CurrentCell?.Value, "検証用 0001"),
            "Selecting a PC in the tree did not select the matching catalog entry.");
        VerifyF2(groups);
        VerifyF2(catalog);
        catalog.CurrentCell = catalog[0, 2];
        Require(groups.SelectedNode == work.Nodes[2] && catalog.RowCount == 500,
            "Selecting a catalog row did not select the same PC in the tree.");
        groups.SelectedNode = work.Nodes[1];
        SelectView(manager, "サムネ");
        VerifyF2(ControlOf<TileBoard>(manager));
        const BindingFlags privateInstance = BindingFlags.Instance | BindingFlags.NonPublic;
        TreeNode pc = work.Nodes[1];
        typeof(TreeView).GetMethod("OnNodeMouseClick", privateInstance)!.Invoke(groups,
            [new TreeNodeMouseClickEventArgs(pc, MouseButtons.Right, 1, pc.Bounds.Left, pc.Bounds.Top)]);
        var pcMenu = (ContextMenuStrip?)typeof(MainForm).GetField("_tileMenu", privateInstance)!.GetValue(manager);
        Require(pcMenu is { Visible: true } && new[] { "接続", "接続情報", "接続履歴", "接続診断", "所属グループを変更", "編集", "削除" }
            .All(name => pcMenu.Items.Cast<ToolStripItem>().Any(item => item.Text == name)) &&
            pcMenu.Items[0].Text == "接続" && pcMenu.Items[^1].Text == "削除" &&
            pcMenu.Items.Cast<ToolStripItem>().Zip(pcMenu.Items.Cast<ToolStripItem>().Skip(1))
                .All(pair => pair.First is not ToolStripSeparator || pair.Second is not ToolStripSeparator),
            "The tree context menu did not use the grouped catalog commands.");
        pcMenu!.Close();
        work.Collapse();
        groups.SelectedNode = groups.Nodes[0];

        SelectView(manager, "サムネ");
        TileBoard board = ControlOf<TileBoard>(manager);
        Require(board.Visible && !catalog.Visible && board.Width > 700 && board.Height > 350 && board.Dock == DockStyle.Fill,
            $"Expected board to fill workspace, got {board.Size}.");
        int originalWidth = manager.Width;
        int originalColumns = board.Columns;
        manager.Width = manager.MinimumSize.Width;
        manager.PerformLayout();
        Require(board.Columns < originalColumns, "Narrowing the window did not reduce the thumbnail columns.");
        manager.Width = originalWidth + 420;
        manager.PerformLayout();
        Require(board.Columns > originalColumns, "Widening the window did not add thumbnail columns.");
        manager.Width = originalWidth;
        manager.PerformLayout();
        var sizePicker = ControlOf<ComboBox>(manager, control => control.AccessibleName == "サムネの大きさ");
        Require(sizePicker.Visible && sizePicker.SelectedItem as string == "中" &&
                sizePicker.Items.Cast<string>().SequenceEqual(new[] { "小", "中", "大" }),
            "The thumbnail size picker does not offer small, medium and large.");
        var layout = (System.Collections.IList)typeof(TileBoard).GetField("_layout", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(board)!;
        int medium = CardWidth();
        int mediumColumns = board.Columns;
        sizePicker.SelectedIndex = 0;
        Require(CardWidth() < medium && board.Columns > mediumColumns, "Small did not shrink the thumbnail cards.");
        sizePicker.SelectedIndex = 2;
        Require(CardWidth() > medium && board.Columns < mediumColumns, "Large did not enlarge the thumbnail cards.");
        SelectView(manager, "リスト");
        Require(!sizePicker.Visible, "The size picker was shown in the list view.");
        SelectView(manager, "サムネ");
        Require(sizePicker.Visible && board.CardSize == ThumbnailSize.Large, "Changing views lost the selected thumbnail size.");
        sizePicker.SelectedIndex = 1;
        Require(!Children(manager).Any(control => control.AccessibleName == "列数" || control.Text == "クイック接続"),
            "The manual column selector or Quick Connect remains in the manager.");
        Require(groups.Enabled && filter.Enabled && query.Visible &&
            ButtonNamed(manager, "追加").Visible && ButtonNamed(manager, "編集").Visible &&
            ButtonNamed(manager, "接続設定テンプレート").Visible && ButtonNamed(manager, "出力").Visible,
            "The thumbnail view does not share the list commands or filtering.");
        VerifyThumbnailFiltering(manager, board, groups, query, filter);
        SelectView(manager, "リスト");
        Require(catalog.Visible && !board.Visible && ViewSelected(manager, "リスト"),
            "Catalog did not return to the foreground.");

        static void VerifyF2(Control control)
        {
            Require(control.Focus(), $"Could not focus {control.Name} to test F2.");
            UseModal<ProfileEditor>(() =>
            {
                var message = Message.Create(control.Handle, 0x100, (nint)Keys.F2, 0);
                Require(control.PreProcessMessage(ref message), "F2 was not handled.");
            }, editor =>
            {
                Require(ControlOf<TextBox>(editor, input => input.AccessibleName == "表示名").Text == "検証用 0001",
                    "F2 edited a different connection.");
                ButtonNamed(editor, "キャンセル").PerformClick();
            });
        }

        int CardWidth()
        {
            object item = layout[0]!;
            return ((Rectangle)item.GetType().GetProperty("Card")!.GetValue(item)!).Width;
        }
    }

    private static void VerifyThumbnailFiltering(MainForm manager, TileBoard board, TreeView groups, TextBox query, ComboBox filter)
    {
        const BindingFlags privateInstance = BindingFlags.Instance | BindingFlags.NonPublic;
        var profiles = (List<Profile>)typeof(MainForm).GetField("_profiles", privateInstance)!.GetValue(manager)!;
        var tiles = (List<SessionTile>)typeof(MainForm).GetField("_tiles", privateInstance)!.GetValue(manager)!;
        var refresh = typeof(MainForm).GetMethod("RefreshTiles", privateInstance)!;
        var catalog = ControlOf<DataGridView>(manager);
        using var first = new PreviewSource();
        using var second = new PreviewSource();
        using var third = new PreviewSource();
        var active = Tile(first, profiles[500]);
        var favorite = Tile(second, profiles[932]);
        var temporary = Tile(third);
        Require(board.CardCount == 1000 && board.Selection is { Profile: not null, Session: null } &&
            ButtonNamed(manager, "編集").Enabled && ButtonNamed(manager, "接続").Enabled,
            "The unfiltered board did not show unconnected registered profiles with their actions.");
        tiles.AddRange([active, favorite, temporary]);
        try
        {
            refresh.Invoke(manager, null);
            Require(board.CardCount == 1001 && catalog.RowCount == board.CardCount,
                "The two views do not share the registered and imported windows.");
            groups.SelectedNode = groups.Nodes.Cast<TreeNode>().Single(node => node.Text == "開発");
            Require(board.CardCount == 250 && catalog.RowCount == board.CardCount,
                "The views do not share the flat group filter.");
            groups.SelectedNode = groups.Nodes.Cast<TreeNode>().Single(node => node.Text == "開発/検証");
            Require(board.CardCount == 250, "A separate flat group exposed a sibling or unassigned thumbnail.");
            SelectView(manager, "サムネ");
            TreeNode activeNode = groups.SelectedNode.Nodes.Cast<TreeNode>().First(node => node.Text == profiles[500].Name);
            Require(activeNode.ImageKey == "接続中" && activeNode.ToolTipText.Contains("接続中", StringComparison.Ordinal),
                "The tree did not show the connected profile as active.");
            board.SelectProfile(profiles[501].Id);
            board.SelectProfile(profiles[500].Id);
            Require(board.Selection?.Session == active && groups.SelectedNode == activeNode &&
                ButtonNamed(manager, "切断").Enabled && ButtonNamed(manager, "再接続").Enabled,
                "The active thumbnail did not synchronize selection and connection actions.");
            tiles.Remove(active);
            refresh.Invoke(manager, null);
            Require(board.CardCount == 250 && board.Selection?.Profile?.Id == profiles[500].Id &&
                board.Selection.Session is null && ButtonNamed(manager, "接続").Enabled &&
                !ButtonNamed(manager, "再接続").Enabled && activeNode.ImageKey != "接続中",
                "Closing a session removed the registered card or lost its selection.");

            query.Text = profiles[500].Name;
            While(() => board.CardCount != 1, 1000);
            var firstCard = new Point(board.LogicalToDeviceUnits(16), board.LogicalToDeviceUnits(17));
            SendMouse(board, 0x0201, firstCard);
            SendMouse(board, 0x0202, firstCard);
            Require(!Application.OpenForms.OfType<AccountEditor>().Any(), "One click on an unconnected card started a connection.");
            SendMouse(board, 0x0204, firstCard);
            var menu = (ContextMenuStrip?)typeof(MainForm).GetField("_tileMenu", privateInstance)!.GetValue(manager);
            Require(menu is { Visible: true } && new[] { "接続", "編集", "公式RDPで開く", "複製" }
                .All(label => menu.Items.Cast<ToolStripItem>().Any(item => item.Text == label)),
                "The unconnected card did not open the registered profile menu.");
            menu!.Close();
            UseModal<AccountEditor>(() => SelectRdp(() =>
            {
                SendMouse(board, 0x0203, firstCard);
                SendMouse(board, 0x0202, firstCard);
            }), dialog => ButtonNamed(dialog, "キャンセル").PerformClick());
            UseModal<ProfileEditor>(() => ButtonNamed(manager, "編集").PerformClick(), dialog =>
            {
                Require(ControlOf<TextBox>(dialog, control => control.AccessibleName == "表示名").Text == profiles[500].Name,
                    "Edit from the board opened the wrong profile.");
                ButtonNamed(dialog, "キャンセル").PerformClick();
            });

            query.Clear();
            groups.SelectedNode = groups.Nodes[0];
            SelectView(manager, "サムネ");
            filter.SelectedIndex = 1;
            Require(board.CardCount == 1 && board.Selection?.Profile?.Id == profiles[932].Id,
                "Favorites did not filter the thumbnail view.");
            filter.SelectedIndex = 3;
            Require(board.CardCount == 2 && catalog.RowCount == board.CardCount,
                "The connected filter includes disconnected profiles or hides a temporary connection.");
            filter.SelectedIndex = 0;
            board.SelectProfile(profiles[932].Id);
            SelectView(manager, "リスト");
            Require(Equals(catalog.CurrentRow!.Cells[0].Value, $"★  {profiles[932].Name}"),
                "The list did not keep the card selection.");
            SelectView(manager, "サムネ");
            Require(board.Selection?.Profile?.Id == profiles[932].Id, "The thumbnail view did not keep the list selection.");
            query.Text = "一時接続の検証";
            While(() => board.CardCount != 1, 1000);
            Require(board.Selection?.Session == temporary && !ButtonNamed(manager, "編集").Enabled,
                "Search did not find the unregistered thumbnail or edit targets a hidden list selection.");
            SelectView(manager, "リスト");
            Require(catalog.RowCount == 1 && Equals(catalog.CurrentRow?.Cells[0].Value, temporary.Caption) &&
                Equals(catalog.Rows[0].Cells["tags"].Value, "RDP取込") && Equals(catalog.Rows[0].Cells["status"].Value, "接続中") &&
                !ButtonNamed(manager, "編集").Enabled && ButtonNamed(manager, "切断").Enabled &&
                !ButtonNamed(manager, "再接続").Enabled,
                "The list did not show the imported item, preserve selection or route its actions.");
            SelectView(manager, "サムネ");
            Require(board.Selection?.Session == temporary, "The imported row did not keep its thumbnail selected.");
        }
        finally
        {
            tiles.Clear();
            query.Clear();
            refresh.Invoke(manager, null);
        }

        static SessionTile Tile(Form source, Profile? profile = null) => new()
        {
            Handle = source.Handle, ProcessId = (uint)Environment.ProcessId,
            Caption = profile?.Name ?? "一時接続の検証", ProfileId = profile?.Id
        };
    }

    private static void VerifyProfileEditor(MainForm manager, ProfileStore store)
    {
        UseModal<ProfileEditor>(() => UseToolbarMenu(manager, "追加", "新規"), editor =>
        {
            RequireInsideEditor(editor, ControlOf<TextBox>(editor, control => control.AccessibleName == "PC名・IPアドレス"));
            ControlOf<TextBox>(editor, control => control.AccessibleName == "表示名").Text = "新規PC";
            ControlOf<TextBox>(editor, control => control.AccessibleName == "PC名・IPアドレス").Text = "added.invalid";
            ControlOf<ComboBox>(editor, box => box.Items.Contains("ZIP 一括")).SelectedIndex = (int)FileTransferMode.Zip + 1;
            ControlOf<TextBox>(editor, control => control.AccessibleName == "利用アカウント").Text = "LOCAL\\Test";
            ControlOf<NumericUpDown>(editor, control => control.AccessibleName == "横幅").Value = 1280;
            ControlOf<NumericUpDown>(editor, control => control.AccessibleName == "高さ").Value = 720;
            ButtonNamed(editor, "保存").PerformClick();
        });
        Profile saved = store.Load().Single(profile => profile.Host == "added.invalid");
        Require(saved is { Name: "新規PC", TransferMode: FileTransferMode.Zip, UserName: "LOCAL\\Test", Options: { Width: 1280, Height: 720 } },
            "Editor values did not persist.");
        Require(!Children(manager).OfType<Label>().Any(control => control.AccessibleName == "接続先の保存結果"),
            "The sidebar still shows a permanent save label.");
        foreach (var (host, expected) in new[] { ("192.0.2.87", "87"), ("pc-example.invalid", "pc-example.invalid"), ("2001:db8::19", "2001:db8::19") })
        {
            UseModal<ProfileEditor>(() => UseToolbarMenu(manager, "追加", "新規"), editor =>
            {
                var name = ControlOf<TextBox>(editor, control => control.AccessibleName == "表示名");
                Require(name.Text.Length == 0, "The new connection's name is prefilled.");
                ControlOf<TextBox>(editor, control => control.AccessibleName == "PC名・IPアドレス").Text = host;
                ButtonNamed(editor, "保存").PerformClick();
            });
            Require(store.Load().Single(profile => profile.Host == host).Name == expected,
                "The new connection got the wrong automatic name.");
        }
    }

    private static void VerifyStorageInformationAndFailedSave(string directory)
    {
        directory = Path.Combine(directory, "storage-settings");
        Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, "retry.json");
        var store = new ProfileStore(path);
        using var manager = new MainForm(store, isTest: true);
        manager.Show();
        Application.DoEvents();
        Require(manager.Text.StartsWith("［検証用］", StringComparison.Ordinal), "The testing window lacks an edition marker.");

        Directory.CreateDirectory(path);
        try
        {
            UseModal<ProfileEditor>(() => UseToolbarMenu(manager, "追加", "新規"), editor =>
            {
                var name = ControlOf<TextBox>(editor, control => control.AccessibleName == "表示名");
                name.Text = "再試行の確認";
                ControlOf<TextBox>(editor, control => control.AccessibleName == "PC名・IPアドレス").Text = "retry.invalid";
                ButtonNamed(editor, "保存").PerformClick();
                Require(editor.Visible && name.Text == "再試行の確認" && Children(editor).OfType<Label>().Any(label =>
                    label.Text.StartsWith("接続先を保存できませんでした。", StringComparison.Ordinal)),
                    "A failed save closed the editor or lost the entered values.");
                Require(ControlOf<Label>(manager, control => control.AccessibleName == "失敗通知").Text.StartsWith("接続先を保存できません", StringComparison.Ordinal),
                    "The catalog does not show the storage failure.");
                Directory.Delete(path);
                ButtonNamed(editor, "保存").PerformClick();
            });
        }
        finally
        {
            if (Directory.Exists(path))
                Directory.Delete(path);
        }

        Require(store.Load().Single().Name == "再試行の確認", "The preserved input could not be saved on retry.");
        UseModal<GlobalSettingsEditor>(() => ButtonNamed(manager, "アプリ共通設定").PerformClick(), editor =>
        {
            Require(!Application.OpenForms.OfType<StorageInfoDialog>().Any() &&
                !Children(editor).OfType<Button>().Any(button => button.Text == "バックアップを作成"),
                "The Settings button must initially show only common settings.");
            var backupButton = ButtonNamed(editor, "バックアップ・復元");
            RequireInsideEditor(editor, backupButton);
            UseModal<StorageInfoDialog>(() => backupButton.PerformClick(), page =>
            {
                page.Size = page.MinimumSize;
                page.PerformLayout();
                var field = ControlOf<TextBox>(page, control => control.AccessibleName == "接続先の保存先");
                Require(field.Width > 300 && field.Text == path && field.ReadOnly &&
                    page.ClientRectangle.Contains(page.RectangleToClient(field.RectangleToScreen(field.ClientRectangle))),
                    "The backup page does not show the full-width, read-only storage path.");
                foreach (string command in new[] { "戻る", "バックアップを作成", "バックアップから復元" })
                {
                    var button = ButtonNamed(page, command);
                    Require(page.ClientRectangle.Contains(page.RectangleToClient(button.RectangleToScreen(button.ClientRectangle))),
                        $"The command is clipped at minimum size: {command}.");
                }
                Require(Children(page).OfType<Label>().Any(label => label.Text == "検証版　登録 1 件"),
                    "The backup page lacks the edition or catalog count.");
                Require(ControlOf<Label>(page, control => control.AccessibleName == "保存結果の詳細").Text.StartsWith("保存しました", StringComparison.Ordinal),
                    "The backup page does not show the result of the retry.");
                ButtonNamed(page, "戻る").PerformClick();
            });
            Require(editor.Enabled && editor.Visible, "Returning from the backup page did not reactivate common settings.");
            ButtonNamed(editor, "キャンセル").PerformClick();
        });
        string backup = Path.Combine(directory, "output.json");
        UseModal<DataPathEditor>(() => ButtonNamed(manager, "出力").PerformClick(), dialog =>
        {
            ControlOf<TextBox>(dialog).Text = backup;
            ButtonNamed(dialog, "保存").PerformClick();
        });
        Require(ProfileStore.ReadBackup(backup).SequenceEqual(store.Load()), "Output did not write the registered profiles.");
        ButtonNamed(manager, "通知を閉じる").PerformClick();
        UseModal<DataPathEditor>(() => ButtonNamed(manager, "出力").PerformClick(), dialog =>
        {
            ControlOf<TextBox>(dialog).Text = backup;
            ButtonNamed(dialog, "保存").PerformClick();
        });
        var failure = ControlOf<Label>(manager, control => control.AccessibleName == "失敗通知");
        Require(failure.Visible && failure.Text.StartsWith("バックアップを保存できません。", StringComparison.Ordinal),
            "The export failure did not reach the shared notice.");
        string message = failure.Text;
        var query = ControlOf<TextBox>(manager, control => control.AccessibleName == "接続先を検索");
        query.Text = "該当なし";
        While(() => ControlOf<DataGridView>(manager).RowCount != 0, 1000);
        query.Clear();
        While(() => ControlOf<DataGridView>(manager).RowCount != 1, 1000);
        SelectView(manager, "サムネ");
        Require(failure.Visible && failure.Text == message, "Catalog refresh or the thumbnail view lost a failure notice.");
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        Profile profile = store.Load().Single();
        typeof(MainForm).GetMethod("ShowManaged", flags)!.Invoke(manager, [profile, profile.Options, false]);
        var active = (Dictionary<Guid, SessionWindow>)typeof(MainForm).GetField("_active", flags)!.GetValue(manager)!;
        SessionWindow window = active[profile.Id];
        typeof(SessionWindow).GetField("_initialStarted", flags)!.SetValue(window, true);
        var tabs = ControlOf<SessionPanes>(manager);
        manager.Size = manager.MinimumSize;
        manager.PerformLayout();
        Require(tabs.Visible && failure.Visible && failure.Text == message && failure.Width > 200 &&
            failure.Parent!.Width > 500 && tabs.Parent!.Bottom <= failure.Parent.Top,
            "The export failure is hidden or overlaps the desktop in the tab view.");
        ButtonNamed(manager, "通知を閉じる").PerformClick();
        Require(!failure.Visible && tabs.Parent!.Bottom == tabs.Parent.Parent!.ClientSize.Height,
            "Dismissing a failure did not give the workspace its full height.");
        window.DisconnectAndClose();
        var preferences = new GlobalPreferenceStore(Path.Combine(directory, "application-settings.json"));
        preferences.Save(new GlobalPreferences { ShowCatalogAccounts = true });
        string settingsBackup = Path.Combine(directory, "settings-navigation-backup.json");
        UseModal<GlobalSettingsEditor>(() => ButtonNamed(manager, "アプリ共通設定").PerformClick(), root =>
        {
            var showAccounts = ControlOf<CheckBox>(root, box => box.Text == "接続先一覧にアカウント名を表示する");
            UseModal<StorageInfoDialog>(() => ButtonNamed(root, "バックアップ・復元").PerformClick(), page =>
            {
                UseModal<DataPathEditor>(() =>
                    UseModal<BackupSelectionDialog>(() => ButtonNamed(page, "バックアップを作成").PerformClick(),
                        selection => ButtonNamed(selection, "続ける").PerformClick()), file =>
                {
                    ControlOf<TextBox>(file).Text = settingsBackup;
                    ButtonNamed(file, "保存").PerformClick();
                });
                Require(SettingsBackup.Read(settingsBackup, directory)!.Included.Contains("application-settings.json") &&
                    ControlOf<Label>(page, label => label.AccessibleName == "バックアップ・復元の結果").Text.Contains("保存しました", StringComparison.Ordinal),
                    "Creating a backup from the subpage did not preserve common settings or report the result.");
                UseModal<DataPathEditor>(() => ButtonNamed(page, "バックアップから復元").PerformClick(), file =>
                    ButtonNamed(file, "キャンセル").PerformClick());
                Require(page.Visible && page.Enabled && !root.Enabled,
                    "Canceling restore did not return to the backup page.");
                UseModal<BackupSelectionDialog>(() =>
                    UseModal<DataPathEditor>(() => ButtonNamed(page, "バックアップから復元").PerformClick(), file =>
                    {
                        ControlOf<TextBox>(file).Text = settingsBackup;
                        ButtonNamed(file, "読み込む").PerformClick();
                    }), selection => ButtonNamed(selection, "復元").PerformClick());
                Require(showAccounts.Checked && ControlOf<DataGridView>(manager).Columns["account"]!.Visible &&
                    ControlOf<Label>(page, label => label.AccessibleName == "バックアップ・復元の結果").Text.StartsWith("復元しました", StringComparison.Ordinal),
                    "Restoring settings did not update the open common settings page, catalog and result.");
                ButtonNamed(page, "戻る").PerformClick();
            });
            ButtonNamed(root, "保存").PerformClick();
        });
        Require(preferences.Load().ShowCatalogAccounts, "Saving after restore reapplied stale settings.");
        File.Delete(preferences.FilePath);
        manager.Close();
    }

    private static void VerifyGlobalSettingsLoadFailure(string directory)
    {
        string path = Path.Combine(directory, "application-settings.json");
        const string damaged = "{invalid";
        File.WriteAllText(path, damaged);
        try
        {
            using var manager = new MainForm(new ProfileStore(Path.Combine(directory, "empty.json")), isTest: true);
            manager.Show();
            Application.DoEvents();
            var notice = ControlOf<Label>(manager, label => label.AccessibleName == "失敗通知");
            Require(notice.Visible && notice.Text.Contains("共通設定を読み込めません", StringComparison.Ordinal),
                "A damaged preference file did not report a failure at startup.");
            UseModal<NoticeDialog>(() => ButtonNamed(manager, "詳細").PerformClick(), dialog =>
            {
                string text = ControlOf<Label>(dialog, label => label.Text.Contains("対象ファイル", StringComparison.Ordinal)).Text;
                Require(text.Contains(path, StringComparison.Ordinal) && text.Contains("理由　", StringComparison.Ordinal) &&
                    text.Contains("JSON 形式が正しくありません", StringComparison.Ordinal), "The notification lacks the source file or JSON error.");
                ButtonNamed(dialog, "閉じる").PerformClick();
            });
            ButtonNamed(manager, "通知を閉じる").PerformClick();
            UseModal<GlobalSettingsEditor>(() => ButtonNamed(manager, "アプリ共通設定").PerformClick(), editor =>
            {
                var error = ControlOf<TextBox>(editor, box => box.AccessibleName == "アプリ共通設定の読み込み失敗の詳細");
                Require(error.Visible && error.ReadOnly && error.Text.Contains(path, StringComparison.Ordinal) &&
                    error.Text.Contains("理由　", StringComparison.Ordinal) &&
                    ControlOf<ComboBox>(editor, combo => combo.AccessibleName == "クリップボード").SelectedItem as string == "同期しない",
                    "The common settings screen does not show the error and safe clipboard fallback.");
                ButtonNamed(editor, "キャンセル").PerformClick();
            });
            Require(File.ReadAllText(path) == damaged, "Merely viewing the common settings changed the damaged file.");
            manager.Close();
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static void VerifyCompactTree(MainForm manager)
    {
        var split = ControlOf<SplitContainer>(manager, control => control.AccessibleName == "左ペインの幅");
        var tree = ControlOf<TreeView>(manager);
        int oldWidth = split.SplitterDistance;
        TreeNode oldTop = tree.TopNode!;
        TreeNode? oldSelection = tree.SelectedNode;
        try
        {
            split.SplitterDistance = split.Panel1MinSize;
            var group = tree.Nodes.Cast<TreeNode>().Single(node => (string?)node.Tag == "開発");
            TreeNode nested = tree.Nodes.Cast<TreeNode>().Single(node => (string?)node.Tag == "開発/検証");
            Require(nested.Parent is null && group.Parent is null, "The existing slash-separated group is not flat.");
            TreeNode target = nested.Nodes[0];
            target.EnsureVisible();
            Require(target.Bounds.Height > 0 && tree.GetNodeAt(5, target.Bounds.Top + target.Bounds.Height / 2) == target,
                "The compact row is not selectable near its left edge.");
            using var image = new Bitmap(tree.ClientSize.Width, tree.ClientSize.Height);
            int y = target.Bounds.Top + target.Bounds.Height / 2;
            Require(tree.Width >= split.Panel1MinSize - tree.LogicalToDeviceUnits(6) &&
                    target.Bounds.Height <= tree.Font.Height + tree.LogicalToDeviceUnits(4),
                "The compact tree lost usable area to margins or tall rows.");
            string originalName = target.Text;
            string originalImageKey = target.ImageKey;
            string originalSelectedImageKey = target.SelectedImageKey;
            VerifyNarrowNames();
            nint point = (y << 16) | 8;
            Require(PostMessage(tree.Handle, 0x0201, 1, point) && PostMessage(tree.Handle, 0x0202, 0, point),
                "The test could not click the compact profile row.");
            While(() => tree.SelectedNode != target, 1000);
            Require(tree.SelectedNode == target, "Clicking the compact name does not select its profile.");

            bool otherExpanded = group.IsExpanded;
            group.Collapse();
            nested.Collapse();
            tree.SelectedNode = tree.Nodes[0];
            tree.TopNode = group;
            string nestedName = nested.Text;
            try
            {
                nested.Text = group.Text;
                tree.DrawToBitmap(image, tree.ClientRectangle);
                int left = FirstNamePixel(group);
                Require(left >= 0 && left <= tree.LogicalToDeviceUnits(25) && left == FirstNamePixel(nested),
                    "Group labels at different depths are not painted at the same left position.");
                int groupBand = RowBackground(group);
                int nestedBand = RowBackground(nested);
                if (!SystemInformation.HighContrast)
                    Require(groupBand != tree.BackColor.ToArgb() && nestedBand == groupBand,
                        "Flat group bands should share the same contrast and palette.");
                Require(image.GetPixel(image.Width - 2, group.Bounds.Top).ToArgb() != groupBand &&
                    image.GetPixel(image.Width - 2, nested.Bounds.Top).ToArgb() != nestedBand,
                    "The flat group separator is missing.");
                Require(target.ToolTipText.Contains("開発/検証", StringComparison.Ordinal),
                    "The profile tooltip does not identify its group.");
            }
            finally
            {
                nested.Text = nestedName;
                if (otherExpanded) group.Expand();
                nested.Expand();
                nested.EnsureVisible();
            }

            Click(nested, tree.LogicalToDeviceUnits(8));
            While(() => nested.IsExpanded, 1000);
            Require(!nested.IsExpanded && !target.IsVisible, "The left expander did not collapse the nested group.");
            Click(nested, tree.LogicalToDeviceUnits(8));
            While(() => !nested.IsExpanded, 1000);
            Require(nested.IsExpanded && target.IsVisible, "The left expander did not reopen the nested group.");
            group.Collapse();
            tree.SelectedNode = group;
            tree.TopNode = group;
            SelectView(manager, "サムネ");
            Click(nested, tree.LogicalToDeviceUnits(22));
            While(() => tree.SelectedNode != nested, 1000);
            Require(tree.SelectedNode == nested && ViewSelected(manager, "リスト") && nested.IsExpanded,
                $"Group click selected {tree.SelectedNode?.Text}, catalog {ViewSelected(manager, "リスト")}, expanded {nested.IsExpanded}, row {nested.Bounds}.");
            SendMessage(tree.Handle, 0x0100, (nint)Keys.Left, 0);
            Require(!nested.IsExpanded && tree.SelectedNode == nested, "The Left key did not collapse the selected group.");
            SendMessage(tree.Handle, 0x0100, (nint)Keys.Right, 0);
            Require(nested.IsExpanded && tree.SelectedNode == nested, "The Right key did not reopen the selected group.");
            if (otherExpanded) group.Expand();

            int FirstNamePixel(TreeNode node)
            {
                var bounds = node.Bounds;
                int background = RowBackground(node);
                for (int x = tree.LogicalToDeviceUnits(14); x < image.Width; x++)
                    for (int row = bounds.Top + tree.LogicalToDeviceUnits(2); row < bounds.Bottom - 1; row++)
                        if (image.GetPixel(x, row).ToArgb() != background)
                            return x;
                return -1;
            }

            int RowBackground(TreeNode node) => image.GetPixel(image.Width - 2, node.Bounds.Top + node.Bounds.Height / 2).ToArgb();

            void VerifyNarrowNames()
            {
                try
                {
                    target.Text = "PC-0042W-長い端末名";
                    target.ImageKey = target.SelectedImageKey = "接続中";
                    tree.DrawToBitmap(image, tree.ClientRectangle);
                    const TextFormatFlags measure = TextFormatFlags.NoPadding | TextFormatFlags.SingleLine;
                    int nameStart = tree.LogicalToDeviceUnits(4);
                    int eighthStart = nameStart + TextRenderer.MeasureText("PC-0042", Ui.CompactBody, Size.Empty, measure).Width;
                    int eighthEnd = nameStart + TextRenderer.MeasureText("PC-0042W", Ui.CompactBody, Size.Empty, measure).Width;
                    Require(eighthEnd <= image.Width, $"The first eight characters do not fit at the minimum width ({eighthEnd}>{image.Width}).");
                    using var comparison = new Bitmap(image.Width, image.Height);
                    target.Text = "PC-0042I-長い端末名";
                    tree.DrawToBitmap(comparison, tree.ClientRectangle);
                    Require(HasInk(image, eighthStart, eighthEnd,
                            (x, row, color) => color.ToArgb() != comparison.GetPixel(x, row).ToArgb()),
                        "The eighth character did not change visibly on the narrow row.");
                    if (!SystemInformation.HighContrast)
                    {
                        Require(HasInk(image, nameStart, eighthEnd, (_, _, color) => Green(color)) &&
                                !HasInk(image, 0, nameStart, (_, _, color) => Green(color)),
                            "The compact row still uses a dot or did not paint the connected name green.");
                        target.ImageKey = target.SelectedImageKey = "到達不可";
                        tree.DrawToBitmap(image, tree.ClientRectangle);
                        Require(HasInk(image, nameStart, eighthEnd, (_, _, color) => color.R > color.G + 45),
                            "The compact unreachable name did not use its status color.");
                    }
                    split.SplitterDistance = Math.Max(oldWidth, tree.LogicalToDeviceUnits(150));
                    target.ImageKey = target.SelectedImageKey = "接続中";
                    using var wide = new Bitmap(tree.ClientSize.Width, tree.ClientSize.Height);
                    tree.DrawToBitmap(wide, tree.ClientRectangle);
                    Require(HasInk(wide, 0, tree.LogicalToDeviceUnits(14), (_, _, color) => Green(color)),
                        "The status dot did not return at a wider pane width.");
                }
                finally
                {
                    target.Text = originalName;
                    target.ImageKey = originalImageKey;
                    target.SelectedImageKey = originalSelectedImageKey;
                    split.SplitterDistance = split.Panel1MinSize;
                    target.EnsureVisible();
                }
            }

            bool HasInk(Bitmap source, int left, int right, Func<int, int, Color, bool> match)
            {
                for (int row = target.Bounds.Top; row < target.Bounds.Bottom; row++)
                    for (int x = left; x < right; x++)
                        if (match(x, row, source.GetPixel(x, row)))
                            return true;
                return false;
            }

            static bool Green(Color color) => color.G > color.R + 35 && color.G > color.B + 30;

            void Click(TreeNode node, int x)
            {
                node.EnsureVisible();
                Application.DoEvents();
                nint location = ((node.Bounds.Top + node.Bounds.Height / 2) << 16) | x;
                Require(PostMessage(tree.Handle, 0x0201, 1, location) && PostMessage(tree.Handle, 0x0202, 0, location),
                    "The test could not click the compact group row.");
            }
        }
        finally
        {
            split.SplitterDistance = oldWidth;
            tree.SelectedNode = oldSelection;
            tree.TopNode = oldTop;
        }
    }

    private static void VerifyBulkProfileEditor(string directory)
    {
        var store = new ProfileStore(Path.Combine(directory, "bulk-profiles.json"));
        var profiles = new[]
        {
            new Profile
            {
                Name = "一括 A", Host = "bulk-a.invalid", Tags = "保持", UserName = "first",
                Options = SessionOptions.Default with { Speaker = AudioChoice.RemotePlayback, RemoteSpeaker = new AudioChoice("fixture-output", "接続先の機器") }
            },
            new Profile { Name = "一括 B", Host = "bulk-b.invalid", Port = 3391, UserName = "second" },
            new Profile { Name = "一括 C", Host = "bulk-c.invalid", Group = "対象外" }
        };
        store.Save(profiles);
        using var manager = new MainForm(store, isTest: true);
        manager.Show();
        Application.DoEvents();
        var grid = ControlOf<DataGridView>(manager);
        grid.CurrentCell = grid[0, 0];
        grid.Rows[0].Selected = grid.Rows[1].Selected = true;
        typeof(MainForm).GetMethod("RefreshCatalog", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(manager, [null]);
        UseModal<BulkProfileEditor>(() => ButtonNamed(manager, "編集").PerformClick(), editor =>
        {
            var targets = ControlOf<CheckedListBox>(editor);
            Require(targets.CheckedItems.Count == 2, "The catalog selection was not retained for bulk edit.");
            var group = ControlOf<TextBox>(editor, control => control.AccessibleName == "グループ");
            var size = ControlOf<ComboBox>(editor, control => control.AccessibleName == "解像度");
            Require(!group.Enabled && !size.Enabled && Children(editor).OfType<Label>()
                .Any(label => !label.Enabled && label.Text.Contains("アカウント", StringComparison.Ordinal)),
                "Unselected and individual-only settings are not disabled.");
            ControlOf<CheckBox>(editor, control => control.AccessibleName == "グループを変更").Checked = true;
            ControlOf<CheckBox>(editor, control => control.AccessibleName == "解像度を変更").Checked = true;
            group.Text = "一括設定";
            size.Text = "1280×960";
            ButtonNamed(editor, "保存").PerformClick();
        });
        var saved = store.Load().ToDictionary(profile => profile.Id);
        foreach (var profile in profiles.Take(2))
            Require(saved[profile.Id] == profile with
            {
                Group = "一括設定", Options = profile.Options with { Width = 1280, Height = 960 }
            }, "Bulk edit changed an unselected field or failed to persist a selected one.");
        Require(saved[profiles[2].Id] == profiles[2], "Bulk edit modified an unchecked connection.");
        SelectView(manager, "サムネ");
        var board = ControlOf<TileBoard>(manager);
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        typeof(MainForm).GetMethod("ShowEntryMenu", flags)!.Invoke(manager, [board.Selection, board, board.PointToScreen(new Point(10, 10))]);
        var menu = (ContextMenuStrip)typeof(MainForm).GetField("_tileMenu", flags)!.GetValue(manager)!;
        UseModal<BulkProfileEditor>(() => menu.Items.OfType<ToolStripMenuItem>().Single(item => item.Text == "一括編集").PerformClick(), editor =>
        {
            Require(ControlOf<CheckedListBox>(editor).CheckedItems.Count == 1, "The thumbnail did not preselect its connection.");
            ButtonNamed(editor, "キャンセル").PerformClick();
        });
        Require(store.Load().SequenceEqual(profiles.Select(profile => saved[profile.Id])),
            "Cancelling bulk edit changed the saved catalog.");
        manager.Close();
    }

    private static void VerifyDuplicateProfile(MainForm manager, ProfileStore store)
    {
        Profile original = store.Load().Single(item => item.LastConnectedAt.HasValue);
        var filter = ControlOf<ComboBox>(manager, control => control.AccessibleName == "絞り込み");
        filter.SelectedIndex = 2;
        try
        {
            UseModal<ProfileEditor>(() => UseToolbarMenu(manager, "追加", "複製"), editor =>
            {
                Require(ControlOf<TextBox>(editor, control => control.AccessibleName == "表示名").Text == $"{original.Name}_2",
                    "The editor did not open with a copy name.");
                ButtonNamed(editor, "保存").PerformClick();
            });
            UseModal<ProfileEditor>(() => UseToolbarMenu(manager, "追加", "複製"), editor =>
            {
                Require(ControlOf<TextBox>(editor, control => control.AccessibleName == "表示名").Text == $"{original.Name}_3",
                    "The second copy did not use the next available number.");
                ButtonNamed(editor, "キャンセル").PerformClick();
            });
        }
        finally
        {
            filter.SelectedIndex = 0;
        }
        var copy = store.Load().Single(item => item.Name == $"{original.Name}_2");
        Require(copy.Id != original.Id && copy.LastConnectedAt is null &&
            copy with { Id = original.Id, Name = original.Name, LastConnectedAt = original.LastConnectedAt } == original,
            "Duplicating a profile changed its settings or copied its identity/history.");
    }

    private static void VerifyTreeGroupDrop(string directory)
    {
        string path = Path.Combine(directory, "group-drop.json");
        var store = new ProfileStore(path);
        var moving = new Profile { Name = "移動する端末", Host = "move.invalid", Group = "作業", Favorite = true };
        var existing = new Profile { Name = "既存端末", Host = "existing.invalid", Group = "開発/検証" };
        store.Save([moving, existing]);
        string clipboard = "";
        using var manager = new MainForm(store, profileClipboard: (() => clipboard, value => clipboard = value));
        manager.Show();
        Application.DoEvents();
        var tree = ControlOf<TreeView>(manager);
        var catalog = ControlOf<DataGridView>(manager);
        var board = ControlOf<TileBoard>(manager);
        var dragId = typeof(MainForm).GetField("_draggedProfileId", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var highlight = typeof(MainForm).GetField("_groupDropTarget", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var data = new DataObject("RdpManager.ProfileGroup", moving.Id.ToString("D"));
        Require(tree.AllowDrop, "The group tree is not registered for drops.");
        tree.SelectedNode = Root("作業");
        SelectView(manager, "サムネ");
        TreeNode destination = Root("開発/検証");
        TreeNode member = destination.Nodes[0];
        tree.SelectedNode = member;
        Require(catalog.RowCount == 1 && board.Selection?.Profile?.Id == existing.Id && ViewSelected(manager, "サムネ"),
            "Selecting a member did not filter the shared catalog to its group.");
        tree.Nodes[0].Expand();
        tree.SelectedNode = tree.Nodes[0].Nodes.Cast<TreeNode>().Single(node => Equals(node.Tag, moving));
        Require(catalog.RowCount == 2 && board.Selection?.Profile?.Id == moving.Id,
            "A member selected under All did not remove the group filter.");
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var nameColumn = catalog.Columns["name"]!;
        var headerClick = typeof(DataGridView).GetMethod("OnColumnHeaderMouseClick", flags)!;
        var click = new DataGridViewCellMouseEventArgs(nameColumn.Index, -1, 10, 10,
            new MouseEventArgs(MouseButtons.Left, 1, 10, 10, 0));
        headerClick.Invoke(catalog, [click]);
        string[] ascending = [catalog[0, 0].Value!.ToString()!, catalog[0, 1].Value!.ToString()!];
        headerClick.Invoke(catalog, [click]);
        Require(Equals(catalog[0, 0].Value, ascending[1]) && Equals(catalog[0, 1].Value, ascending[0]),
            "The virtual catalog did not reverse the sorted rows.");
        tree.SelectedNode = Root("作業").Nodes[0];
        Require(nameColumn.HeaderCell.SortGlyphDirection == SortOrder.Descending && catalog.RowCount == 1 &&
            board.Selection?.Profile?.Id == moving.Id, "The header sort changed the selected group or device.");
        Require(Raise("OnDragEnter", destination, data) == DragDropEffects.None, "An unrelated drag was accepted.");
        dragId.SetValue(manager, moving.Id);
        Require(Raise("OnDragOver", tree.Nodes[0], data) == DragDropEffects.None &&
                Raise("OnDragOver", Root("作業"), data) == DragDropEffects.None &&
                Raise("OnDragOver", destination, new DataObject(DataFormats.Text, "text")) == DragDropEffects.None,
            "The entire catalog, the source group, or an unrelated format can accept a profile.");
        Require(Raise("OnDragEnter", destination, data) == DragDropEffects.Move && highlight.GetValue(manager) == destination,
            "The legacy group name did not appear as a flat drop destination.");
        typeof(Control).GetMethod("OnDragLeave", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(tree, [EventArgs.Empty]);
        Require(highlight.GetValue(manager) is null && store.Load().Contains(moving), "Cancelling changed the stored profile.");
        Require(Raise("OnDragDrop", member, data) == DragDropEffects.Move, "Dropping on a member did not move the profile into its group.");
        Require(store.Load().Contains(moving with { Group = existing.Group }) && store.Load().Contains(existing) &&
                tree.SelectedNode?.Parent?.Tag is string group && group == existing.Group &&
                ViewSelected(manager, "サムネ") && board.Selection?.Profile?.Id == moving.Id && catalog.RowCount == 2,
            "A drop did not update the store, group selection, or shared list and thumbnail data.");
        SelectView(manager, "リスト");
        Require(catalog.CurrentCell is not null && Equals(catalog.CurrentRow!.Cells[0].Value, $"★  {moving.Name}"),
            "The moved profile was not selected in the list.");

        string backup = path + ".test-backup";
        File.Move(path, backup);
        Directory.CreateDirectory(path);
        try
        {
            Require(Raise("OnDragDrop", Root(""), data) == DragDropEffects.None &&
                    Equals(tree.SelectedNode?.Parent?.Tag, existing.Group) && catalog.RowCount == 2 &&
                    ControlOf<Label>(manager, label => label.AccessibleName == "失敗通知").Visible,
                "A save failure changed the group or did not show a notice.");
        }
        finally
        {
            Directory.Delete(path);
            File.Move(backup, path);
        }
        Require(Raise("OnDragDrop", Root(""), data) == DragDropEffects.Move && store.Load().Contains(moving with { Group = "" }),
            "Dropping into the unassigned group did not clear the stored group.");
        dragId.SetValue(manager, null);

        var append = typeof(MainForm).GetMethod("AppendSessionNetworkLog", flags)!;
        append.Invoke(manager, [moving.Id, DateTimeOffset.Now, "接続失敗", "名前解決（RDP 260/0）"]);
        append.Invoke(manager, [existing.Id, DateTimeOffset.Now.AddSeconds(-1), "ログオン成功", ""]);
        var networkLog = typeof(MainForm).GetMethod("ShowNetworkLog", flags)!;
        VerifyLog([moving], includeBoth: false);
        VerifyLog([moving, existing], includeBoth: true);

        void VerifyLog(Profile[] targets, bool includeBoth)
        {
            UseModal<Form>(() => networkLog.Invoke(manager, ["確認用", targets]), dialog =>
            {
                var text = ControlOf<TextBox>(dialog, input => input.AccessibleName == "直近の通信ログ");
                Require(text.Width > 360 && text.Height > 200 && text.ReadOnly && text.Text.Contains("RDP 260/0") &&
                    text.Text.Contains(existing.Name) == includeBoth, "The communication log lost a failure or is not scoped to its targets.");
                ButtonNamed(dialog, "テキストをコピー").PerformClick();
                Require(clipboard == text.Text, "The communication log did not copy the displayed text.");
                ButtonNamed(dialog, "閉じる").PerformClick();
            });
        }

        TreeNode Root(string path) => tree.Nodes.Cast<TreeNode>().Single(node => Equals(node.Tag, path));

        DragDropEffects Raise(string eventName, TreeNode node, IDataObject payload)
        {
            node.EnsureVisible();
            Point point = tree.PointToScreen(new Point(tree.LogicalToDeviceUnits(24), node.Bounds.Top + node.Bounds.Height / 2));
            var args = new DragEventArgs(payload, 1, point.X, point.Y, DragDropEffects.Move, DragDropEffects.None);
            typeof(Control).GetMethod(eventName, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(tree, [args]);
            return args.Effect;
        }
    }

    private static void VerifyFullScreenBar()
    {
        using var host = new Form { ClientSize = new Size(900, 470) };
        var presentation = new Panel { Dock = DockStyle.Fill };
        var tools = Ui.Row(Ui.Button("接続メニュー"), Ui.Button("キー送信"), Ui.Button("表示設定"),
            Ui.Button("クリップボード"), Ui.Button("マイク"), Ui.Button("スピーカー"));
        host.Controls.Add(presentation);
        bool exited = false;
        bool popupOpen = false;
        Point? draggedTo = null;
        using var overlay = new FullScreenBar(presentation, tools, "LAN-A", () => exited = true, () => popupOpen,
            point => draggedTo = point);
        host.Show();
        host.PerformLayout();
        overlay.Enter();
        var poll = (System.Windows.Forms.Timer)typeof(FullScreenBar)
            .GetField("_clock", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(overlay)!;
        Require(poll.Enabled && poll.Interval == 20, "The edge-pin polling interval was not halved.");
        var pin = ControlOf<Button>(host, control => control.AccessibleName == "全画面バーのピン留め");
        var connectionName = ControlOf<Label>(host, control => control.AccessibleName == "全画面の接続先名");
        var leave = ButtonNamed(host, "全画面解除");
        overlay.UpdatePointer(new Point(10, 190), 1000);
        Require(!pin.Visible && !leave.Visible && !connectionName.Visible, "Full screen opens with controls visible.");
        popupOpen = true;
        overlay.UpdatePointer(new Point(5, host.LogicalToDeviceUnits(10)), 1100);
        popupOpen = false;
        Require(pin.Visible && !leave.Visible && pin.Width == pin.Height && pin.Width >= 40 && pin.Text.Length == 0 &&
                connectionName.Visible && connectionName.Left == pin.Right && connectionName.Text == "LAN-A" &&
                connectionName.Right <= pin.Parent!.Width && connectionName.Width >= 45 && overlay.ReservedHeight == 0,
            "The pin and connection name did not appear together at the top edge before pinning.");
        Point onName = new(pin.Parent!.Left + connectionName.Left + 4, pin.Parent.Top + pin.Top + 4);
        overlay.UpdatePointer(new Point(5, 190), 1150);
        Require(pin.Visible, "The pin disappeared while moving towards it.");
        overlay.UpdatePointer(onName, 1200);
        overlay.UpdatePointer(onName, 1699);
        Require(!leave.Visible, "The toolbar appeared too early.");
        overlay.UpdatePointer(onName, 1700);
        Require(leave.Visible && leave.Height > 25 && pin.Left == 0 && leave.Right <= pin.Parent.ClientSize.Width &&
                leave.Left >= tools.Parent!.Right,
            "The toolbar is hidden or clipped after the half-second hover.");
        popupOpen = true;
        overlay.UpdatePointer(new Point(10, 190), 2250);
        Require(leave.Visible && overlay.ReservedHeight == 0, "An open popup closes or reserves space on an unpinned toolbar.");
        popupOpen = false;
        pin.PerformClick();
        overlay.UpdatePointer(new Point(10, 190), 2300);
        Require(leave.Visible && connectionName.Visible && overlay.ReservedHeight == pin.Parent.Height,
            "Clicking the pin hid the connection name or did not reserve the toolbar's height.");
        overlay.MovePin(40);
        Require(pin.Parent.Left == 40 && overlay.ReservedHeight > 0, "Moving the pin did not move the pinned bar.");
        int midpoint = (presentation.Width + 1) / 2;
        foreach (int requested in new[] { midpoint - 1, midpoint, presentation.Width })
        {
            overlay.MovePin(requested);
            bool rightHalf = requested >= midpoint;
            Require(presentation.ClientRectangle.Contains(pin.Parent.Bounds) &&
                    ((pin.Parent.Left + pin.Left >= midpoint) == rightHalf) &&
                    tools.Width == tools.GetPreferredSize(Size.Empty).Width &&
                    tools.Controls.Cast<Control>().All(button => tools.ClientRectangle.Contains(button.Bounds)) &&
                    (rightHalf ? leave.Right <= pin.Left && tools.Parent!.Right <= leave.Left
                        : tools.Parent!.Left >= connectionName.Right && leave.Left >= tools.Parent.Right),
                $"The toolbar lost controls or appeared on the wrong side at x={requested}, {pin.Parent.Bounds}.");
        }
        int rightPinLeft = pin.Parent.Left + pin.Left;
        pin.PerformClick();
        overlay.SetCapturing(true);
        overlay.SetCapturing(false);
        overlay.UpdatePointer(new Point(10, 1), 2310);
        Require(!leave.Visible && pin.Parent.Left + pin.Left == rightPinLeft, "Collapsing shifted the pin to the left.");
        Point rightName = new(pin.Parent.Left + connectionName.Left + 4, 4);
        overlay.UpdatePointer(rightName, 2320);
        overlay.UpdatePointer(rightName, 2820);
        Require(leave.Visible && pin.Parent.Left + pin.Left == rightPinLeft, "The right-hand name cannot reveal the toolbar.");
        pin.PerformClick();
        overlay.MovePin(40);
        leave.PerformClick();
        Require(exited, "The far-right exit command was not routed to the session.");
        pin.PerformClick();
        overlay.UpdatePointer(new Point(10, 190), 2900);
        overlay.UpdatePointer(new Point(10, 190), 3399);
        Require(leave.Visible && overlay.ReservedHeight == 0, "Unpinned controls disappeared before the grace period.");
        overlay.UpdatePointer(new Point(pin.Parent.Left + 4, 4), 3400);
        overlay.UpdatePointer(new Point(10, 190), 3500);
        overlay.UpdatePointer(new Point(10, 190), 3999);
        Require(leave.Visible, "Returning to the controls did not restart the grace period.");
        overlay.UpdatePointer(new Point(10, 190), 4000);
        Require(!leave.Visible && !pin.Visible && !connectionName.Visible && overlay.ReservedHeight == 0,
            "Unpinning did not restore the desktop area.");
        overlay.UpdatePointer(new Point(15, 1), 4100);
        SendMouse(connectionName, 0x0201, new Point(5, 5));
        SendMouse(connectionName, 0x0202, new Point(5, 5));
        Require(leave.Visible, "Clicking the connection name did not immediately expand the controls.");
        SendMouse(pin, 0x0201, new Point(5, 5));
        SendMouse(pin, 0x0200, new Point(10, host.LogicalToDeviceUnits(105)));
        Require(draggedTo.HasValue, "Dragging the pin down did not hand off to the window.");
        overlay.Exit();
        host.Close();
    }

    private static void VerifyTabIntegration(MainForm manager)
    {
        const BindingFlags privateInstance = BindingFlags.Instance | BindingFlags.NonPublic;
        using var first = NewWindow("試験A");
        using var second = NewWindow("試験B");
        var drop = typeof(MainForm).GetMethod("DropSessionTab", privateInstance)!;
        var tearOff = typeof(MainForm).GetMethod("TearOffSessionTab", privateInstance)!;
        var tabs = ControlOf<TabControl>(manager);
        var groups = ControlOf<TreeView>(manager, tree => tree.AccessibleName == "グループ");
        try
        {
            SelectView(manager, "サムネ");
            drop.Invoke(manager, [first, Point.Empty]);
            Require(first.DockGrip.Visible && first.DockGrip.Parent!.Controls.GetChildIndex(first.DockGrip) == 0,
                "The connection menu was lost after integrating into the manager.");
            drop.Invoke(manager, [second, Point.Empty]);
            Require(tabs.TabCount == 2 && tabs.SelectedTab?.Tag == second && first.PrefersTab && second.PrefersTab,
                "Dropping onto the main window did not integrate both sessions.");
            ButtonNamed(tabs.SelectedTab!, "最小化").PerformClick();
            Require(manager.WindowState == FormWindowState.Minimized && tabs.TabCount == 2,
                "Minimizing a main-window tab removed its tab or left the host unchanged.");
            manager.WindowState = FormWindowState.Normal;
            Require(groups.Visible && groups.Enabled, "The common group tree was lost in the tab view.");
            Require(ButtonNamed(manager, "追加").Visible && ButtonNamed(manager, "出力").Visible,
                "Catalog commands disappeared while a session tab was visible.");
            SelectView(manager, "リスト");
            Require(!tabs.Visible && tabs.TabCount == 2, "Going back to the list dropped a session tab.");
            var activate = typeof(MainForm).GetMethod("ActivateSession", privateInstance)!;
            activate.Invoke(manager, [first]);
            Require(tabs.Visible && tabs.SelectedTab?.Tag == first && tabs.TabCount == 2 &&
                !ViewSelected(manager, "リスト") && !ViewSelected(manager, "サムネ"),
                "Activating a session did not select its existing tab.");
            Size original = manager.Size;
            var connection = typeof(SessionWindow).GetProperty(nameof(SessionWindow.HasConnection), privateInstance)!;
            var setStatus = typeof(SessionWindow).GetMethod("SetStatus", privateInstance)!;
            try
            {
                connection.SetValue(first, true);
                setStatus.Invoke(first, ["接続中", null, false]);
                manager.Size = manager.MinimumSize;
                manager.PerformLayout();
                var speaker = ControlOf<Button>(tabs.SelectedTab!, control => control.AccessibleName == "スピーカー");
                var keys = ButtonNamed(tabs.SelectedTab!, "キー送信");
                Require(speaker.Enabled && speaker.Visible && speaker.Parent!.ClientRectangle.Contains(speaker.Bounds),
                    $"The active speaker selector is cut off at the minimum management width: {speaker.Bounds}, {speaker.Parent!.ClientSize}.");
                Require(keys.Enabled && keys.Visible && keys.Parent!.ClientRectangle.Contains(keys.Bounds),
                    "The keys menu is not available on a connected tab at the minimum management width.");
                keys.PerformClick();
                var keyMenu = (ContextMenuStrip)typeof(SessionWindow).GetField("_keyMenu", privateInstance)!.GetValue(first)!;
                string[] expected =
                [
                    "Alt+Ctrl+Deleteを送信", "Windowsキーを送信", "Alt+Tabを送信", "Windows+Rを送信", "Ctrl+Shift+Escを送信",
                    "接続先のアクティブウィンドウをコピー（Alt+PrintScreen）", "接続先で範囲を切り取る（Win+Shift+S）"
                ];
                Require(keyMenu.Visible && keyMenu.Items.OfType<ToolStripMenuItem>().Select(item => item.Text).SequenceEqual(expected),
                    "The keys menu does not offer the requested shortcuts.");
                setStatus.Invoke(first, ["再接続の準備中", null, false]);
                Require(!keys.Enabled && !keyMenu.Visible, "Keys can be selected while replacing the active connection.");
            }
            finally
            {
                manager.Size = original;
                connection.SetValue(first, false);
            }
            TabPage secondPage = tabs.TabPages[1];
            Rectangle firstHeader = tabs.GetTabRect(0);
            Point overFirst = tabs.PointToScreen(new Point(firstHeader.Left + 4, firstHeader.Top + 4));
            drop.Invoke(manager, [second, overFirst]);
            Require(tabs.TabPages[0] == secondPage && tabs.SelectedTab == secondPage,
                "Reordering replaced or lost the same presentation page.");
            Rectangle selectedHeader = tabs.GetTabRect(0);
            SendMouse(tabs, 0x0205, new Point(selectedHeader.Left + 4, selectedHeader.Top + 4));
            var menu = (ContextMenuStrip?)typeof(MainForm).GetField("_tileMenu", privateInstance)!.GetValue(manager);
            Require(menu?.Items[0].Text == "切断(&D)" && menu.Items.Cast<ToolStripItem>().Any(item => item.Text == "公式RDPで開く(&O)") &&
                !menu.Items.Cast<ToolStripItem>().Any(item => item.Text is "非表示" or "メインウィンドウに格納(&G)"),
                "The tab menu lost its first command or lacks the official client command.");
            menu!.Close();
            tearOff.Invoke(manager, [first, new Point(manager.Right + 25, manager.Top + 15)]);
            Require(tabs.TabCount == 1 && tabs.TabPages[0] == secondPage && !first.PrefersTab && first.Visible,
                "Tearing off a tab did not restore the original individual window.");
        }
        finally
        {
            CloseFixtureTab(manager, first);
            CloseFixtureTab(manager, second);
            SelectView(manager, "リスト");
        }

        static SessionWindow NewWindow(string name) => new(new Profile { Name = name, Host = "127.0.0.1", Port = 1 },
            SessionOptions.Default, false, _ => { }, (_, _) => false, () => { }, hideHost: _ => { });
    }

    private static void VerifyCompressionSettingsLayout()
    {
        using var dialog = new CompressionSettingsWindow("検証", _ => Task.FromResult("未設定"));
        dialog.CreateControl();
        dialog.PerformLayout();
        var report = ControlOf<TextBox>(dialog);
        var actions = Children(dialog).OfType<Button>().ToArray();
        Require(report.ReadOnly && report.ClientSize.Width > 500 && report.ClientSize.Height > 220 &&
            actions.Select(button => button.Text).SequenceEqual(["現在値を確認", "帯域節約を適用", "変更前に戻す", "閉じる"]) &&
            actions.All(button => button.Parent!.ClientRectangle.Contains(button.Bounds)),
            "The remote compression report or action row is clipped.");
    }

    private static void CloseFixtureTab(MainForm manager, SessionWindow window)
    {
        if (!window.IsDisposed)
            window.DisconnectAndClose();
        typeof(MainForm).GetMethod("RemoveTab", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(manager, [window]);
    }

    private static void VerifyWindowMerging(MainForm manager)
    {
        const BindingFlags privateInstance = BindingFlags.Instance | BindingFlags.NonPublic;
        using var first = Window("LAN-A");
        using var second = Window("LAN-B");
        var active = (Dictionary<Guid, SessionWindow>)typeof(MainForm).GetField("_active", privateInstance)!.GetValue(manager)!;
        var groups = (List<SessionGroupWindow>)typeof(MainForm).GetField("_floatingGroups", privateInstance)!.GetValue(manager)!;
        var menuField = typeof(MainForm).GetField("_tileMenu", privateInstance)!;
        var drop = typeof(MainForm).GetMethod("DropSessionTab", privateInstance)!;
        var dropOnHost = typeof(MainForm).GetMethod("DropOnHost", privateInstance)!;
        var activate = typeof(MainForm).GetMethod("ActivateSession", privateInstance)!;
        var mainTabs = ControlOf<TabControl>(manager);
        active.Add(first.ProfileId, first);
        active.Add(second.ProfileId, second);
        try
        {
            drop.Invoke(manager, [first, Point.Empty]);
            second.ShowDetached();
            Require(second.DockGrip is ToolbarButton { OpensMenu: true } && second.DockGrip.Text.Length == 0,
                "The standalone handle is not an icon with a menu indicator.");
            Rectangle destinationBounds = second.Bounds;
            TabPage pageA = mainTabs.SelectedTab!;
            using var child = new Panel();
            ControlOf<Panel>(pageA, control => control.AccessibleName == "リモート表示領域").Controls.Add(child);
            nint originalHandle = child.Handle;
            ToolStripMenuItem destinations = Destinations(mainTabs, pageA);
            Require(destinations.DropDownItems.Cast<ToolStripItem>().Select(item => item.Text)
                .SequenceEqual(new[] { "新規ウィンドウ", "LAN-B" }), "The detached LAN-B is missing from the destination menu.");
            SelectDestination(destinations, "LAN-B");
            var shared = groups.Single();
            Require(shared.Visible && shared.Bounds == destinationBounds && shared.Tabs.TabCount == 2 &&
                shared.Tabs.TabPages[0].Tag == second && shared.Tabs.SelectedTab == pageA && child.Handle == originalHandle &&
                mainTabs.TabCount == 0 && !second.Visible, "Moving LAN-A did not preserve the page in LAN-B's window.");
            Require(first.DockGrip.Visible, "The connection menu was lost in the floating group.");
            TabPage pageB = shared.Tabs.TabPages[0];
            UseModal<SessionCloseDialog>(() => shared.Close(), dialog => ButtonNamed(dialog, "キャンセル").PerformClick());
            Require(shared.Visible && !shared.IsDisposed && shared.Tabs.TabCount == 2,
                "Cancelling the close changed the merged window or its sessions.");
            activate.Invoke(manager, [second]);
            Require(shared.Visible && shared.Tabs.SelectedTab == pageB, "Activating a member did not reopen its group.");

            SelectDestination(Destinations(shared.Tabs, pageB), "新規ウィンドウ");
            var split = groups.Single(group => group != shared);
            Require(split.Tabs.TabCount == 1 && split.Tabs.SelectedTab == pageB && shared.Tabs.SelectedTab == pageA,
                "The new window did not receive just the selected existing page.");
            var groupDestination = Destinations(split.Tabs, pageB);
            Require(groupDestination.DropDownItems.Cast<ToolStripItem>().Any(item => item.Text == "LAN-A"),
                "The other floating window is missing from the destination menu.");
            ((ContextMenuStrip)menuField.GetValue(manager)!).Close();
            dropOnHost.Invoke(manager, [shared.Tabs, second, Point.Empty]);
            Require(split.IsDisposed && shared.Tabs.TabCount == 2 && shared.Tabs.SelectedTab == pageB,
                "Dropping into the floating window did not move the existing page or remove the empty host.");

            SelectDestination(Destinations(shared.Tabs, pageA), "メインウィンドウ");
            Require(mainTabs.SelectedTab == pageA && shared.Tabs.TabCount == 1, "Moving back to the manager replaced the page.");
            _ = Destinations(shared.Tabs, pageB);
            var menu = (ContextMenuStrip)menuField.GetValue(manager)!;
            menu.Items.OfType<ToolStripMenuItem>().Single(item => item.Text == "分離(&T)").PerformClick();
            menu.Close();
            Require(shared.IsDisposed && groups.Count == 0 && second.Visible && !second.PrefersTab,
                "Separating the final page did not restore its independent window.");
        }
        finally
        {
            active.Remove(first.ProfileId);
            active.Remove(second.ProfileId);
            CloseFixtureTab(manager, first);
            CloseFixtureTab(manager, second);
            SelectView(manager, "リスト");
        }

        SessionWindow Window(string name)
        {
            var window = new SessionWindow(new Profile { Name = name, Host = "127.0.0.1", Port = 1 },
                SessionOptions.Default, false, _ => { }, (_, _) => false, () => { }, hideHost: _ => { });
            typeof(SessionWindow).GetField("_initialStarted", privateInstance)!.SetValue(window, true);
            return window;
        }

        ToolStripMenuItem Destinations(TabControl host, TabPage page)
        {
            var header = host.GetTabRect(host.TabPages.IndexOf(page));
            SendMouse(host, 0x0205, new Point(header.Left + 4, header.Top + 4));
            var menu = (ContextMenuStrip)menuField.GetValue(manager)!;
            Require(menu.Visible && menu.Items[0].Text == "切断(&D)" &&
                !menu.Items.OfType<ToolStripMenuItem>().Any(item => item.Text?.Contains("タブ", StringComparison.Ordinal) == true),
                "The session menu layout or labels are wrong.");
            return menu.Items.OfType<ToolStripMenuItem>().Single(item => item.Text == "結合先(&M)");
        }

        void SelectDestination(ToolStripMenuItem destinations, string name)
        {
            destinations.DropDownItems.OfType<ToolStripMenuItem>().Single(item => item.Text == name).PerformClick();
            ((ContextMenuStrip)menuField.GetValue(manager)!).Close();
        }
    }

    private static void VerifyNativeWindowMerging(MainForm manager)
    {
        const BindingFlags privateInstance = BindingFlags.Instance | BindingFlags.NonPublic;
        using var native = new NativeRdpFixture();
        var tile = new SessionTile { Caption = "標準RDPの検証", Handle = native.Handle, ProcessId = (uint)Environment.ProcessId };
        var tiles = (List<SessionTile>)typeof(MainForm).GetField("_tiles", privateInstance)!.GetValue(manager)!;
        var restore = typeof(MainForm).GetMethod("RestoreExternalTab", privateInstance)!;
        var menuField = typeof(MainForm).GetField("_tileMenu", privateInstance)!;
        var groups = (List<SessionGroupWindow>)typeof(MainForm).GetField("_floatingGroups", privateInstance)!.GetValue(manager)!;
        var mainTabs = ControlOf<TabControl>(manager);
        var catalog = ControlOf<DataGridView>(manager);
        var board = ControlOf<TileBoard>(manager);
        var query = ControlOf<TextBox>(manager, control => control.AccessibleName == "接続先を検索");
        var refresh = typeof(MainForm).GetMethod("RefreshTiles", privateInstance)!;
        var rowMenu = typeof(DataGridView).GetMethod("OnCellMouseClick", privateInstance)!;
        tiles.Add(tile);
        try
        {
            query.Text = tile.Caption;
            refresh.Invoke(manager, null);
            Require(catalog.Visible && catalog.RowCount == 1 && board.CardCount == 1 && Equals(catalog[0, 0].Value, tile.Caption),
                "The imported native window did not appear as a row and a thumbnail.");
            typeof(DataGridView).GetMethod("OnCellDoubleClick", privateInstance)!.Invoke(catalog, [new DataGridViewCellEventArgs(0, 0)]);
            Require(mainTabs.SelectedTab is ExternalRdpPage && tile.IsHosted && native.Parent != 0,
                "The native window was not embedded in the manager.");
            var page = mainTabs.SelectedTab!;
            nint parent = native.Parent;
            var grip = ((ExternalRdpPage)page).DockGrip;
            Require(grip.Visible && grip.Width >= 30, "The embedded native window has no connection menu.");
            grip.PerformClick();
            var menu = (ContextMenuStrip)menuField.GetValue(manager)!;
            menu.Items.OfType<ToolStripMenuItem>().Single(item => item.Text == "結合先").DropDownItems
                .OfType<ToolStripMenuItem>().Single(item => item.Text == "新規ウィンドウ").PerformClick();
            menu.Close();
            var group = groups.Single();
            Require(mainTabs.TabCount == 0 && group.Tabs.SelectedTab == page && tile.IsHosted && native.Parent == parent &&
                tile.IsAlive, "Changing hosts replaced or detached the embedded native window.");
            Require(Equals(restore.Invoke(manager, [tile, false]), true) && tile.IsAlive && !tile.IsHosted &&
                native.Parent == 0 && group.IsDisposed, "Separating it did not restore the original native window.");
            typeof(MainForm).GetMethod("ActivateTile", privateInstance)!.Invoke(manager, [tile]);
            Require(!tile.IsHosted && native.Parent == 0 && mainTabs.TabCount == 0,
                "Reactivating an explicitly detached native window silently attached it again.");
            var move = typeof(MainForm).GetMethod("MoveSessionToHost", privateInstance)!;
            Require((bool)move.Invoke(manager, [tile, mainTabs, null])! && tile.IsHosted && native.Parent != 0 &&
                !tile.DetachedByUser, "An explicit move did not reattach the detached native window.");
            Require(Equals(restore.Invoke(manager, [tile, false]), true), "Releasing the imported window failed.");
            UseModal<ListPicker<Profile>>(() => RowMenu("接続先を関連付け").PerformClick(), dialog =>
            {
                var list = ControlOf<ListBox>(dialog);
                list.SelectedIndex = Enumerable.Range(0, list.Items.Count)
                    .Single(index => list.Items[index]!.ToString()!.Contains("test-0050.invalid", StringComparison.Ordinal));
                ButtonNamed(dialog, "選択").PerformClick();
            });
            query.Text = "test-0050.invalid";
            refresh.Invoke(manager, null);
            Require(tile.ProfileId.HasValue && catalog.RowCount == 1 && board.CardCount == 1 &&
                Equals(catalog.Rows[0].Cells["status"].Value, "接続中"), "Associating the imported window left an extra row or lost its status.");
            RowMenu("一覧から分離").PerformClick();
            Require(tile.IsAlive && !tiles.Contains(tile) && catalog.RowCount == 1 && board.CardCount == 1 &&
                catalog.Rows[0].Cells["status"].Value is "未接続" or "到達不可",
                "Detaching from the list did not preserve the disconnected entry and native window.");
        }
        finally
        {
            restore.Invoke(manager, [tile, false]);
            tiles.Remove(tile);
            query.Clear();
            refresh.Invoke(manager, null);
            SelectView(manager, "リスト");
        }

        ToolStripMenuItem RowMenu(string action)
        {
            var e = new DataGridViewCellMouseEventArgs(0, 0, 0, 0, new MouseEventArgs(MouseButtons.Right, 1, 0, 0, 0));
            rowMenu.Invoke(catalog, [e]);
            var menu = (ContextMenuStrip)menuField.GetValue(manager)!;
            return menu.Items.OfType<ToolStripMenuItem>().Single(item => item.Text == action);
        }
    }

    private static void VerifyDesktopFocusGate()
    {
        using var surface = new DesktopFocusPanel();
        int requests = 0;
        surface.EnterRemote += () => requests++;
        const BindingFlags privateInstance = BindingFlags.Instance | BindingFlags.NonPublic;
        var keyDown = typeof(DesktopFocusPanel).GetMethod("OnKeyDown", privateInstance)!;
        var mouseDown = typeof(DesktopFocusPanel).GetMethod("OnMouseDown", privateInstance)!;
        keyDown.Invoke(surface, [new KeyEventArgs(Keys.A)]);
        mouseDown.Invoke(surface, [new MouseEventArgs(MouseButtons.Right, 1, 0, 0, 0)]);
        Require(requests == 0, "Ordinary local keys or a right click requested remote focus.");
        var enter = new KeyEventArgs(Keys.Enter);
        keyDown.Invoke(surface, [enter]);
        mouseDown.Invoke(surface, [new MouseEventArgs(MouseButtons.Left, 1, 0, 0, 0)]);
        Require(requests == 2 && enter.Handled && enter.SuppressKeyPress,
            "Enter or a click did not transfer focus while consuming the local Enter.");
    }

    private static void VerifyFocusRelease(MainForm manager)
    {
        var gesture = new AltCtrlGesture();
        Require(!gesture.Observe(Keys.LMenu, false) && !gesture.Observe(Keys.LControlKey, false) &&
            !gesture.Observe(Keys.LMenu, true) && gesture.Observe(Keys.LControlKey, true),
            "Alt+Ctrl should release only after both keys are up.");
        Require(!gesture.Observe(Keys.RControlKey, false) && !gesture.Observe(Keys.LMenu, false) &&
            !gesture.Observe(Keys.End, false) && !gesture.Observe(Keys.End, true) &&
            !gesture.Observe(Keys.RControlKey, true) && !gesture.Observe(Keys.LMenu, true),
            "Alt+Ctrl must not intercept Ctrl+Alt+End.");
        Require(!gesture.Observe(Keys.LControlKey, false, otherKeyDown: true) &&
            !gesture.Observe(Keys.LMenu, false) && !gesture.Observe(Keys.LMenu, true) &&
            !gesture.Observe(Keys.LControlKey, true), "A key already held before Ctrl must disqualify the gesture.");
        Require(!gesture.Observe(Keys.LControlKey, false) && !gesture.Observe(Keys.LMenu, false) &&
            !gesture.Observe(Keys.A, true) && !gesture.Observe(Keys.LMenu, true) &&
            !gesture.Observe(Keys.LControlKey, true), "Another key's release must disqualify the gesture.");
        Require(!gesture.Observe(Keys.LControlKey, false) && !gesture.Observe(Keys.LMenu, false) &&
            !gesture.Observe(Keys.LMenu, true) && !gesture.Observe(Keys.B, false) &&
            !gesture.Observe(Keys.LControlKey, true) && !gesture.Observe(Keys.B, true),
            "A key pressed after one modifier was released must disqualify the gesture.");
        Require(!gesture.Observe(Keys.LControlKey, false) && !gesture.Observe(Keys.LMenu, false) &&
            !gesture.Observe(Keys.RMenu, false) && !gesture.Observe(Keys.RMenu, true) &&
            !gesture.Observe(Keys.LControlKey, true) && !gesture.Observe(Keys.LMenu, true),
            "The other physical Alt key counts as a third key.");
        Require(!gesture.Observe(Keys.LControlKey, false) && !gesture.Observe(Keys.LMenu, false) &&
            !gesture.Observe(Keys.F10, false) && !gesture.Observe(Keys.LControlKey, true) &&
            !gesture.Observe(Keys.LMenu, true) && !gesture.Observe(Keys.F10, true),
            "Full-screen exit must not schedule a second focus release.");
        Require(!gesture.Observe(Keys.RControlKey, false) && !gesture.Observe(Keys.RMenu, false) &&
            !gesture.Observe(Keys.RMenu, false) && !gesture.Observe(Keys.RControlKey, true) &&
            gesture.Observe(Keys.RMenu, true), "A clean Ctrl+Alt gesture still works after a canceled gesture.");
        Require(!gesture.Observe(Keys.LControlKey, false) && !gesture.Observe(Keys.LMenu, false) &&
            !gesture.Observe(Keys.LControlKey, true) && !gesture.Observe(Keys.LControlKey, true) &&
            gesture.Observe(Keys.LMenu, true) && !gesture.Observe(Keys.LMenu, true),
            "Repeated modifier releases from ActiveX must lead to one focus release.");

        using var editor = new SessionOptionsEditor("検証用PC", SessionOptions.Default,
            display: new SessionDisplaySettings(true, false, true, SessionOptions.Default.ReleaseFocusWithAltCtrl));
        UseModal<SessionOptionsEditor>(() => editor.ShowDialog(manager), form =>
        {
            var release = ControlOf<CheckBox>(form, check => check.Text == "Alt+Ctrlで手元に戻る");
            Require(release.Checked, "The Alt+Ctrl checkbox is not on by default.");
            RequireInsideEditor(form, release);
            release.Checked = false;
            ButtonNamed(form, "適用").PerformClick();
        });
        Require(editor.DialogResult == DialogResult.OK && !editor.Display.ReleaseFocusWithAltCtrl,
            "Turning off the Alt+Ctrl checkbox was not applied.");
    }

    private static void VerifyLiveThumbnailLayout(MainForm manager)
    {
        var board = ControlOf<TileBoard>(manager);
        Size original = manager.Size;
        var sources = Enumerable.Range(1, 9).Select(index => new PreviewSource
        {
            Text = $"検証 {index}",
            Size = new Size(390, 230),
            StartPosition = FormStartPosition.Manual,
            Location = new Point(manager.Left + 240, manager.Top + 180),
            BackColor = index % 2 == 0 ? Color.MidnightBlue : Color.Teal
        }).ToArray();
        var previews = (Dictionary<SessionTile, DwmThumbnail>)typeof(TileBoard)
            .GetField("_previews", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(board)!;
        try
        {
            foreach (Form source in sources)
                source.Show();
            var tiles = sources.Select(source => new SessionTile
            {
                Caption = source.Text, Handle = source.Handle, ProcessId = DesktopWindows.GetProcessId(source.Handle)
            }).ToArray();
            SelectView(manager, "サムネ");
            manager.Size = new Size(1560, original.Height);
            manager.PerformLayout();
            Application.DoEvents();
            // 一覧タイマーを先に処理してから、試験用カードを設定する。
            board.SetCards(tiles.Select(tile => new ConnectionEntry(null, tile)).ToArray());
            // A display narrower than the requested width clamps the window to fewer columns; give the extra row room.
            int missing = board.AutoScrollMinSize.Height - board.ClientSize.Height;
            if (missing > 0)
            {
                manager.Height += missing;
                manager.PerformLayout();
                Application.DoEvents();
            }
            board.RefreshPreviews();
            Require(previews.Count == 9, $"Expected nine DWM thumbnails in the viewport, got {previews.Count}. " +
                $"View {board.ClientSize}, scroll {board.AutoScrollPosition}, columns {board.Columns}, cards {board.CardCount}, " +
                $"visible {board.Visible}, state {manager.WindowState}.");
            board.SetCards(tiles.Skip(1).Select(tile => new ConnectionEntry(null, tile)).ToArray());
            Require(previews.Count == 8 && tiles.All(tile => tile.IsAlive), "Removing a tile affected its source window.");
        }
        finally
        {
            manager.Size = original;
            typeof(MainForm).GetMethod("RefreshTiles", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(manager, null);
            foreach (Form source in sources)
                source.Dispose();
            SelectView(manager, "リスト");
        }
    }

    private static void VerifyTileSelectionAndDetach(MainForm manager)
    {
        const int leftDown = 0x0201;
        const int leftUp = 0x0202;
        const int rightDown = 0x0204;
        const int showMinimizedWithoutActivation = 7;
        using var first = new PreviewSource { Text = "切り替え先" };
        using var second = new PreviewSource { Text = "隣のウィンドウ" };
        first.Show();
        second.Show();
        ShowWindow(first.Handle, showMinimizedWithoutActivation);
        Application.DoEvents();
        if (first.WindowState != FormWindowState.Minimized)
            first.WindowState = FormWindowState.Minimized;
        var firstTile = new SessionTile
        {
            Caption = first.Text, Handle = first.Handle, ProcessId = (uint)Environment.ProcessId
        };
        var secondTile = new SessionTile
        {
            Caption = second.Text, Handle = second.Handle, ProcessId = (uint)Environment.ProcessId
        };
        const BindingFlags privateInstance = BindingFlags.Instance | BindingFlags.NonPublic;
        var tiles = (List<SessionTile>)typeof(MainForm).GetField("_tiles", privateInstance)!.GetValue(manager)!;
        var refresh = typeof(MainForm).GetMethod("RefreshTiles", privateInstance)!;
        var groups = ControlOf<TreeView>(manager, tree => tree.AccessibleName == "グループ");
        groups.SelectedNode = groups.Nodes.Cast<TreeNode>().Single(node => node.Text == "グループ未設定");
        tiles.AddRange([firstTile, secondTile]);
        refresh.Invoke(manager, null);
        var board = ControlOf<TileBoard>(manager);
        var raised = new List<ConnectionEntry>();
        Action<ConnectionEntry> trackActivation = raised.Add;
        board.Activated += trackActivation;
        int sourceMouseEvents = 0;
        first.MouseDown += (_, _) => sourceMouseEvents++;
        first.MouseUp += (_, _) => sourceMouseEvents++;
        try
        {
            SendMessage(manager.Handle, GlobalHotKey.WmHotKey, 1, 0);
            Require(board.Visible, "The dashboard did not open through its shortcut message.");
            Require(firstTile.IsMinimized, $"The preview fixture did not minimize ({first.WindowState}).");
            var tilePoint = new Point(board.LogicalToDeviceUnits(16), board.LogicalToDeviceUnits(17));
            SendMouse(board, leftDown, Point.Empty);
            SendMouse(board, leftUp, tilePoint);
            Require(raised.Count == 0 && firstTile.IsMinimized,
                $"A press outside the tile changed the source on release (activations={raised.Count}, state={first.WindowState}).");

            SendMouse(board, leftDown, tilePoint);
            Require(raised.Count == 0 && firstTile.IsMinimized, "The tile activated before release.");
            SendMouse(board, leftUp, tilePoint);
            Application.DoEvents();
            Require(raised.Count == 0 && board.Selection?.Session == firstTile && firstTile.IsMinimized,
                "A single click opened the source instead of selecting its card.");
            SendMouse(board, 0x0203, tilePoint);
            SendMouse(board, leftUp, tilePoint);
            Application.DoEvents();
            Require(raised.Count == 1 && raised[0].Session == firstTile && !firstTile.IsMinimized,
                "The correct source window was not selected and restored.");
            Require(sourceMouseEvents == 0, "The tile click was forwarded to the source.");

            SendMessage(manager.Handle, GlobalHotKey.WmHotKey, 1, 0);
            SendMouse(board, rightDown, tilePoint);
            var menu = (ContextMenuStrip?)typeof(MainForm).GetField("_tileMenu", privateInstance)!.GetValue(manager);
            Require(menu is { Visible: true }, "The tile did not open its context menu.");
            var detach = menu!.Items.Cast<ToolStripItem>().Single(item => item.Text == "一覧から分離");
            var itemPoint = new Point(detach.Bounds.Left + detach.Bounds.Width / 2, detach.Bounds.Top + detach.Bounds.Height / 2);
            Exception? clickFailure = null;
            ThreadExceptionEventHandler observeFailure = (_, args) => clickFailure = args.Exception;
            Application.ThreadException += observeFailure;
            try
            {
                SendMouse(menu, leftDown, itemPoint);
                SendMouse(menu, leftUp, itemPoint);
            }
            finally
            {
                Application.ThreadException -= observeFailure;
            }

            Require(clickFailure is null, $"The detach menu raised a UI exception: {clickFailure}");
            Require(!menu.IsDisposed && !menu.Visible, "The menu did not close and survive the synchronous click dispatch.");
            Application.DoEvents();
            Require(tiles.SequenceEqual([secondTile]), "Detach did not remove exactly the selected tile.");
            Require(firstTile.IsAlive && firstTile.IsMinimized && secondTile.IsAlive,
                "Detach closed a window or failed to restore its original minimized placement.");
        }
        finally
        {
            board.Activated -= trackActivation;
            tiles.Clear();
            groups.SelectedNode = groups.Nodes[0];
            refresh.Invoke(manager, null);
            SelectView(manager, "リスト");
        }
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShowWindow(nint window, int command);

    private static void SendMouse(Control control, int message, Point point)
    {
        var lParam = (point.Y << 16) | (point.X & 0xffff);
        int buttons = message switch { 0x0201 or 0x0203 => 1, 0x0204 => 2, _ => 0 };
        SendMessage(control.Handle, message, buttons, lParam);
    }

    private static void VerifyExternalPicker()
    {
        using var picker = new ListPicker<string>("RDP取込", [], value => value, () => ["LAN-A", "LAN-B"]);
        picker.Show();
        Application.DoEvents();
        var list = ControlOf<ListBox>(picker);
        var attach = ButtonNamed(picker, "取り込む");
        Require(!attach.Enabled, "The empty picker can submit an invalid selection.");
        ButtonNamed(picker, "候補を更新").PerformClick();
        list.SetSelected(1, true);
        Require(attach.Enabled && picker.Selection.SequenceEqual(["LAN-A", "LAN-B"]), "Both windows cannot be selected together.");
        picker.Close();
    }

    private static void VerifyAddMenu(MainForm manager)
    {
        Point position = ButtonNamed(manager, "追加").PointToScreen(Point.Empty);
        foreach (string view in new[] { "リスト", "サムネ" })
        {
            SelectView(manager, view);
            Require(ButtonNamed(manager, "追加").PointToScreen(Point.Empty) == position,
                "The common Add menu moved when switching views.");
            var menu = OpenToolbarMenu(manager, "追加");
            Require(menu.Items.OfType<ToolStripMenuItem>().Select(item => item.Text)
                .SequenceEqual(new[] { "新規", "複製", "接続先をコピー", "接続先を貼り付け", "RDP取込", "RDPファイル登録",
                    "CSV一括取込", "RDCManファイル取込" }),
                "The Add commands or their order differ from the requested menu.");
            menu.Close();
            UseModal<ListPicker<ExternalWindow>>(() => UseToolbarMenu(manager, "追加", "RDP取込"), dialog =>
            {
                Require(dialog.Text.StartsWith("RDP取込", StringComparison.Ordinal), "Add did not open the running RDP picker.");
                ButtonNamed(dialog, "キャンセル").PerformClick();
            });
        }
        SelectView(manager, "リスト");
    }

    private static ContextMenuStrip OpenToolbarMenu(MainForm manager, string button)
    {
        ButtonNamed(manager, button).PerformClick();
        return (ContextMenuStrip)typeof(MainForm).GetField("_tileMenu", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(manager)!;
    }

    private static void UseToolbarMenu(MainForm manager, string button, string action) =>
        OpenToolbarMenu(manager, button).Items.OfType<ToolStripMenuItem>().Single(item => item.Text == action).PerformClick();

    [DllImport("user32.dll", EntryPoint = "SendMessageW")]
    private static extern nint SendMessage(nint handle, int message, nint wParam, nint lParam);

    [DllImport("user32.dll", EntryPoint = "PostMessageW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostMessage(nint handle, int message, nint wParam, nint lParam);

    private static void VerifyImport(MainForm manager, ProfileStore store, string directory)
    {
        string first = Path.Combine(directory, "one.rdp");
        string second = Path.Combine(directory, "two.rdp");
        File.WriteAllText(first, "full address:s:import-one.invalid\r\ndesktopwidth:i:1280\r\ndesktopheight:i:720\r\n");
        File.WriteAllText(second, "full address:s:import-two.invalid\r\nusername:s:Test\r\n");
        UseModal<RdpFilePicker>(() => UseToolbarMenu(manager, "追加", "RDPファイル登録"), picker =>
        {
            ControlOf<TextBox>(picker, control => control.AccessibleName == "ファイルパス").Text = $"{first}\r\n{second}";
            ButtonNamed(picker, "登録").PerformClick();
        });
        Require(store.Load().Count(profile => profile.Host.StartsWith("import-", StringComparison.Ordinal)) == 2,
            "Expected both paths to be imported.");
        string csv = Path.Combine(directory, "fixture.csv");
        File.WriteAllText(csv, "host,name\r\nimport-csv.invalid,CSV登録試験\r\n");
        UseModal<NoticeDialog>(() =>
            UseModal<DataPathEditor>(() => UseToolbarMenu(manager, "追加", "CSV一括取込"), form =>
            {
                ControlOf<TextBox>(form).Text = csv;
                ButtonNamed(form, "読み込む").PerformClick();
            }), dialog => ButtonNamed(dialog, "続ける").PerformClick());
        Require(store.Load().Any(profile => profile.Host == "import-csv.invalid"), "Add did not import and persist the CSV profile.");
        Require(!Application.OpenForms.OfType<SessionWindow>().Any(), "Import opened an RDP connection.");
    }

    private static void VerifyTemplateCommands(MainForm manager, ProfileStore store)
    {
        const string toolbar = "接続設定テンプレート";
        const string name = "HD・録音なし";
        var templates = new SettingsTemplateStore(Path.Combine(store.DataDirectory, "templates.json"));
        var query = ControlOf<TextBox>(manager, control => control.AccessibleName == "接続先を検索");
        var catalog = ControlOf<DataGridView>(manager);
        Profile source = store.Load().Single(profile => profile.Host == "added.invalid");
        Profile target = store.Load().Single(profile => profile.Host == "test-0240.invalid");
        SelectView(manager, "リスト");
        try
        {
            Select(source);
            UseModal<NameEditor>(() => UseToolbarMenu(manager, toolbar, "選択先の設定をテンプレートに保存"), form =>
            {
                ControlOf<TextBox>(form).Text = name;
                ButtonNamed(form, "保存").PerformClick();
            });
            var saved = templates.Load().Single();
            Require(saved.Name == name && saved.Options.Width == 1280 && saved.Options.Height == 720,
                "The selected profile's connection settings were not saved.");

            Select(target);
            Choose("テンプレートを選択先の次回接続に適用", $"{target.Name}」の次回接続設定");
            Require(store.Load().Single(profile => profile.Id == target.Id) == target with { Options = saved.Options },
                "Applying the template did not update exactly the selected profile's settings.");
            Choose("保存済みテンプレートを削除", $"保存済みの接続設定テンプレート「{name}」");
            Require(templates.Load().Count == 0 &&
                    store.Load().Single(profile => profile.Id == target.Id).Options == saved.Options,
                "Deleting the saved template affected a profile that had used it.");
        }
        finally
        {
            query.Clear();
            While(() => catalog.RowCount == 1, 1000);
        }

        void Select(Profile profile)
        {
            query.Text = profile.Host;
            While(() => catalog.RowCount != 1 || !Equals(catalog[0, 0].Value, profile.Name), 1200);
            Require(catalog.RowCount == 1 && Equals(catalog[0, 0].Value, profile.Name), "Could not select the profile for the template.");
            catalog.CurrentCell = catalog[0, 0];
        }

        void Choose(string action, string confirmation)
        {
            UseModal<NoticeDialog>(() =>
                UseModal<ListPicker<SettingsTemplate>>(() => UseToolbarMenu(manager, toolbar, action), form =>
                {
                    var item = ControlOf<ListBox>(form).Items.Cast<object>().Single().ToString()!;
                    Require(item.Contains(name) && item.Contains("1280 × 720") && item.Contains("録音なし"),
                        "The picker does not disclose the settings in the saved template.");
                    ButtonNamed(form, "選択").PerformClick();
                }), dialog =>
                {
                    Require(Children(dialog).OfType<Label>().Any(label => label.Text.Contains(confirmation)),
                        "The confirmation does not identify what will be changed.");
                    ButtonNamed(dialog, "続ける").PerformClick();
                });
        }
    }

    private static void VerifyOfficialRdpConfiguration(string directory)
    {
        var profile = new Profile { Name = "Native", Host = "2001:db8::12", Port = 3390,
            UserName = @"LAB\viewer", Options = new SessionOptions(1280, 800, AudioChoice.Disabled, AudioChoice.RemotePlayback) };
        string document = OfficialRdpLaunch.MakeConfiguration(profile);
        Require(!document.Contains("password", StringComparison.OrdinalIgnoreCase) &&
            document.Contains("full address:s:[2001:db8::12]:3390", StringComparison.Ordinal) &&
            document.Contains("audiocapturemode:i:0", StringComparison.Ordinal), "The official client settings are missing or unsafe.");
        string path = Path.Combine(directory, "official.rdp");
        File.WriteAllText(path, document, System.Text.Encoding.Unicode);
        Profile read = RdpImport.Read(path);
        Require(read.Host == profile.Host && read.Port == profile.Port && read.UserName == profile.UserName && read.Options == profile.Options,
            "The official client document changes the target, account or options.");
        try
        {
            OfficialRdpLaunch.MakeConfiguration(profile with { UserName = "viewer\r\naudiocapturemode:i:1" });
            throw new InvalidOperationException("The official document accepted multiple account lines.");
        }
        catch (InvalidDataException)
        {
        }
    }

    private static void VerifyMonitorSelection(MainForm manager, string directory)
    {
        var monitors = new DesktopMonitor[]
        {
            new("left", new Rectangle(-1080, -320, 1080, 1920), false, 1),
            new("main", new Rectangle(0, 0, 2560, 1440), true, 2),
            new("right", new Rectangle(2560, 160, 1920, 1080), false, 3)
        };
        var favorites = new ResolutionPresetStore();
        var preferred = new ResolutionPreset(1600, 900);
        favorites.SaveChoices(favorites.List(), [preferred], true);
        var initialOptions = SessionOptions.Default with { Width = preferred.Width, Height = preferred.Height };
        using (var unchanged = new FullScreenDestinationEditor(default(MonitorSelection), initialOptions, favorites, monitors))
        {
            UseModal<FullScreenDestinationEditor>(() => unchanged.ShowDialog(manager), form =>
                ((Button)form.AcceptButton!).PerformClick());
            Require(unchanged.SelectionResult.Matches(default), "Opening an old one-screen profile changed its connection type.");
        }
        using (var gateway = new FullScreenDestinationEditor(default(MonitorSelection), initialOptions, favorites, monitors) { GatewayConfigured = true })
        {
            UseModal<FullScreenDestinationEditor>(() => gateway.ShowDialog(manager), form =>
            {
                var engine = ControlOf<ComboBox>(form, item => item.AccessibleName == "接続エンジン");
                Require(!engine.Enabled && engine.SelectedIndex == 0, "Gateway allowed IronRDP");
                form.Close();
            });
        }
        using (var recording = new FullScreenDestinationEditor(default(MonitorSelection), initialOptions, favorites, monitors))
        {
            UseModal<FullScreenDestinationEditor>(() => recording.ShowDialog(manager), form =>
            {
                ControlOf<ComboBox>(form, item => item.AccessibleName == "接続エンジン").SelectedIndex = 1;
                ((Button)form.AcceptButton!).PerformClick();
            });
            Require(recording.SelectionResult is { Mode: MonitorMode.EmbeddedDual, Layout.Screens.Length: 1 },
                "Recording can no longer use one remote screen.");
        }
        using var editor = new FullScreenDestinationEditor(default(MonitorSelection), initialOptions, favorites, monitors);
        UseModal<FullScreenDestinationEditor>(() => editor.ShowDialog(manager), form =>
        {
            var mode = ControlOf<ComboBox>(form, box => box.AccessibleName == "開き方");
            var count = ControlOf<NumericUpDown>(form, input => input.AccessibleName == "リモート画面の枚数");
            var left = ButtonNamed(form, "モニター 1");
            var main = ButtonNamed(form, "モニター 2（主）");
            var right = ButtonNamed(form, "モニター 3");
            Require(mode.Items.Count == 2 && mode.SelectedIndex == 0 && count.Value == 1 &&
                main.AccessibleDescription == "画面 1" && left.AccessibleDescription == "未使用",
                "Creating a profile did not default to one remote screen on the primary local monitor.");
            foreach (var tile in new[] { left, main, right })
                RequireInsideEditor(form, tile);
            Require(left.Right <= main.Left && main.Right <= right.Left && left.Top < main.Top && right.Top > main.Top,
                "Monitor tiles do not represent the negative and vertically offset coordinates.");
            mode.SelectedIndex = 1;
            var scope = ControlOf<ComboBox>(form, box => box.AccessibleName == "標準RDPの表示先");
            Require(scope.SelectedIndex == 0 && !left.Enabled && !count.Visible, "Standard all-monitor mode was not shown.");
            scope.SelectedIndex = 1;
            left.PerformClick();
            right.PerformClick();
            Require(!((Button)form.AcceptButton!).Enabled &&
                Children(form).OfType<Label>().Any(label => label.Visible && label.Text.Contains("辺が接する", StringComparison.Ordinal)),
                "Non-adjacent standard RDP selection did not show the reason immediately.");
            main.PerformClick();
            Require(((Button)form.AcceptButton!).Enabled, "An adjacent standard selection was refused.");
            mode.SelectedIndex = 0;
            count.Value = 2;
            ButtonNamed(form, "画面 1").PerformClick();
            left.PerformClick();
            ButtonNamed(form, "画面 2").PerformClick();
            right.PerformClick();
            var resolution = ControlOf<ResolutionComboBox>(form);
            Require(resolution.Items.OfType<ResolutionPreset>().SequenceEqual([preferred]) &&
                resolution.Items.Contains(ResolutionComboBox.ShowAllChoice) &&
                main.AccessibleDescription == "未使用" && count.Value == 2 &&
                Children(form).OfType<Label>().Any(label => label.Text == "2 枚"),
                "Local selection changed the remote count or did not expose unused monitors.");
            var width = ControlOf<NumericUpDown>(form, input => input.AccessibleName == "横幅");
            var height = ControlOf<NumericUpDown>(form, input => input.AccessibleName == "高さ");
            var aspect = ControlOf<CheckBox>(form, check => check.Text == "縦横比を固定");
            Require(width.Visible && !width.Enabled && aspect.Left < width.Left &&
                resolution.PointToScreen(Point.Empty).X < aspect.PointToScreen(Point.Empty).X &&
                Math.Abs(resolution.PointToScreen(Point.Empty).Y - width.PointToScreen(Point.Empty).Y) < 12,
                "The monitor resolution selector, ratio lock and numeric inputs are not in order.");
            resolution.SelectedItem = ResolutionComboBox.CustomChoice;
            typeof(ComboBox).GetMethod("OnSelectionChangeCommitted", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(resolution, [EventArgs.Empty]);
            Require(width.Enabled && height.Enabled && resolution.Items.OfType<ResolutionPreset>().Contains(new(1920, 1080)) &&
                !resolution.Items.Contains(ResolutionComboBox.ShowAllChoice),
                "Custom did not enable numeric input and temporarily expand the candidate list.");
            aspect.Checked = false;
            width.Value = 900;
            height.Value = 1500;
            ((Button)form.AcceptButton!).PerformClick();
        });
        var saved = new Profile { Name = "モニター検証", Host = "127.0.0.1", Options = initialOptions, Monitors = editor.SelectionResult };
        var store = new ProfileStore(Path.Combine(directory, "monitors", "profiles.json"));
        store.Save([saved]);
        var reloaded = store.Load().Single();
        var configured = reloaded.Monitors.Layout!;
        Require(reloaded.Monitors.Matches(saved.Monitors) && configured.Destinations.SequenceEqual(["left", "right"]) &&
            configured.Screens.Select(screen => screen.Resolution).SequenceEqual([preferred, new ResolutionPreset(900, 1500)]),
            "The remote sizes, order or independent output assignments were not saved.");
        var savedLayout = EmbeddedMonitorLayout.FromSession(reloaded.Monitors, new Size(800, 600), null, monitors);
        Require(savedLayout.Resolutions.SequenceEqual(configured.Screens.Select(screen => screen.Resolution)),
            "Starting the session would lose the saved resolutions.");
        var outputs = SessionWindow.BuildFullScreenOutputs([monitors[0], monitors[2]], -1);
        var origin = Rectangle.Union(outputs[0].Bounds, outputs[1].Bounds).Location;
        using var region = SessionWindow.BuildFullScreenRegion(outputs, origin);
        bool Visible(Point point) => region.IsVisible(new Point(point.X - origin.X, point.Y - origin.Y));
        Require(Visible(new Point(-600, 400)) && Visible(new Point(3000, 400)) && !Visible(new Point(1200, 400)),
            "The unassigned middle monitor is not free in the fullscreen window region.");

        using var reopened = new FullScreenDestinationEditor(reloaded.Monitors, initialOptions, favorites, monitors);
        UseModal<FullScreenDestinationEditor>(() => reopened.ShowDialog(manager), form =>
        {
            Require(ButtonNamed(form, "モニター 3").AccessibleDescription == "画面 2" &&
                ButtonNamed(form, "モニター 2（主）").AccessibleDescription == "未使用",
                "Reopening lost the physical monitor assignments.");
            ButtonNamed(form, "画面 2").PerformClick();
            Require(ControlOf<NumericUpDown>(form, input => input.AccessibleName == "横幅").Value == 900,
                "Reopening lost the second remote resolution.");
            ButtonNamed(form, "キャンセル").PerformClick();
        });
        using var oneOutput = new FullScreenDestinationEditor(reloaded.Monitors, initialOptions, favorites, [monitors[1]]);
        UseModal<FullScreenDestinationEditor>(() => oneOutput.ShowDialog(manager), form =>
        {
            Require(ButtonNamed(form, "モニター 2（主）").AccessibleDescription == "画面 1、画面 2" &&
                ControlOf<NumericUpDown>(form, input => input.AccessibleName == "リモート画面の枚数").Value == 2 &&
                Children(form).OfType<Label>().Any(label => label.Text == "1 枚"),
                "One physical monitor could not keep both independent remote screens.");
            ((Button)form.AcceptButton!).PerformClick();
        });
        Require(oneOutput.SelectionResult.Layout?.Destinations.SequenceEqual(["main", "main"]) == true &&
            oneOutput.SelectionResult.Layout.Screens.SequenceEqual(configured.Screens),
            "Changing to one physical destination incorrectly changed the remote layout.");
        using var official = new FullScreenDestinationEditor(new MonitorSelection(MonitorMode.All), initialOptions, favorites, monitors);
        UseModal<FullScreenDestinationEditor>(() => official.ShowDialog(manager), form =>
            ((Button)form.AcceptButton!).PerformClick());
        Require(official.SelectionResult.Mode == MonitorMode.All, "Standard full-screen with all monitors did not round-trip.");
        var standardIds = DesktopMonitorMap.MatchStandardIds(monitors,
            "7: 1080 x 1920; (-1080, -320, -1, 1599)\r\n4: 2560 x 1440; (0, 0, 2559, 1439)\r\n8: 1920 x 1080; (2560, 160, 4479, 1239)");
        Require(standardIds["left"] == 7 && standardIds["main"] == 4 && standardIds["right"] == 8,
            "Standard RDP IDs were not matched via physical bounds.");
        foreach (var selection in new[] { default(MonitorSelection), new(MonitorMode.All), MonitorSelection.FromSelectedIds("2,1,0") })
        {
            string document = OfficialRdpLaunch.MakeConfiguration(saved with { Monitors = selection });
            var fields = document.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
            Require(fields.Contains(selection.UsesStandardFullScreen ? "use multimon:i:1" : "use multimon:i:0") &&
                fields.SingleOrDefault(field => field.StartsWith("selectedmonitors:", StringComparison.Ordinal)) ==
                    (selection.Mode == MonitorMode.Selected ? $"selectedmonitors:s:{selection.Ids}" : null),
                "Legacy profile generated incorrect standard RDP settings.");
            string path = Path.Combine(directory, $"monitor-{selection.Mode}.rdp");
            File.WriteAllText(path, document);
            Require(RdpImport.Read(path).Monitors.Matches(selection), "Importing the RDP file lost its monitor selection.");
        }
        Console.WriteLine("PASS Physical monitor diagram, mixed resolutions, count, favorites, persistence and standard RDP compatibility");
    }

    private static void VerifyConnectionOptionsEditor(MainForm manager)
    {
        var resolutions = new ResolutionPresetStore();
        var custom = new ResolutionPreset(1376, 784);
        using var editor = new SessionOptionsEditor("検証用PC", SessionOptions.Default, resolutions: resolutions);
        UseModal<SessionOptionsEditor>(() => editor.ShowDialog(manager), form =>
        {
            RequireInsideEditor(form, ControlOf<ComboBox>(form, control => control.AccessibleName == "スピーカー"));
            RequireInsideEditor(form, ButtonNamed(form, "適用"));
            var width = ControlOf<NumericUpDown>(form, control => control.AccessibleName == "横幅");
            var height = ControlOf<NumericUpDown>(form, control => control.AccessibleName == "高さ");
            Require(!width.ReadOnly && !height.ReadOnly, "Settings no longer let the user enter arbitrary dimensions.");
            var aspect = ControlOf<CheckBox>(form, check => check.Text == "縦横比を固定");
            Require(aspect.Checked, "Aspect lock was not enabled for an existing profile.");
            aspect.Checked = false;
            width.Value = custom.Width;
            height.Value = custom.Height;
            ControlOf<ComboBox>(form, control => control.AccessibleName == "マイク").SelectedIndex = 1;
            ControlOf<ComboBox>(form, control => control.AccessibleName == "スピーカー").SelectedIndex = 0;
            var add = ControlOf<CheckBox>(form, check => check.Text == "解像度の候補に追加する");
            Require(!add.Checked, "Custom resolutions should be added only by request.");
            add.Checked = true;
            ControlOf<CheckBox>(form, check => check.Text.Contains("次回", StringComparison.Ordinal)).Checked = true;
            ButtonNamed(form, "適用").PerformClick();
        });
        Require(editor.DialogResult == DialogResult.OK && editor.SaveDefault && resolutions.List().Contains(custom) &&
            editor.Result is { Width: 1376, Height: 784, Microphone.Id: "default", Speaker.Id: "none" },
            "The custom resolution was not applied or added to the preset list.");

        using var remoteAudioEditor = new SessionOptionsEditor("検証用PC", editor.Result);
        UseModal<SessionOptionsEditor>(() => remoteAudioEditor.ShowDialog(manager), form =>
        {
            var microphone = ControlOf<ComboBox>(form, control => control.AccessibleName == "マイク");
            var speaker = ControlOf<ComboBox>(form, control => control.AccessibleName == "スピーカー");
            int noRecording = microphone.FindStringExact("録音しない");
            int remotePlayback = speaker.FindStringExact("リモート コンピューターで再生する");
            Require(noRecording >= 0 && remotePlayback >= 0, "The remote playback or no recording option is missing.");
            Require(microphone.FindStringExact("リモート コンピューターで再生する") < 0, "Playback mode is shown as a microphone.");
            microphone.SelectedIndex = noRecording;
            speaker.SelectedIndex = remotePlayback;
            ButtonNamed(form, "適用").PerformClick();
        });
        Require(remoteAudioEditor.DialogResult == DialogResult.OK &&
            remoteAudioEditor.Result.Microphone == AudioChoice.Disabled &&
            remoteAudioEditor.Result.Speaker == AudioChoice.RemotePlayback, "Remote playback with no recording was not applied.");
    }

    private static void VerifyAccountChoice(MainForm manager)
    {
        var catalog = ControlOf<DataGridView>(manager);
        catalog.CurrentCell = catalog[0, 0];
        UseModal<AccountEditor>(() => SelectRdp(() => ButtonNamed(manager, "接続").PerformClick()), dialog =>
        {
            RequireInsideEditor(dialog, ControlOf<TextBox>(dialog, control => control.AccessibleName == "利用アカウント"));
            ButtonNamed(dialog, "接続").PerformClick();
            Require(dialog.Visible && dialog.DialogResult == DialogResult.None, "Empty account started a connection.");
            ButtonNamed(dialog, "キャンセル").PerformClick();
        });
        Require(!Application.OpenForms.OfType<SessionWindow>().Any(), "Cancelled account selection started a connection.");
    }

    private static void VerifyRemoteEndpointEditor(MainForm manager)
    {
        var first = new AudioChoice("fixture-render-a", "CABLE Input");
        var second = new AudioChoice("fixture-render-b", "CABLE In 16ch");
        var options = SessionOptions.Default with { Speaker = AudioChoice.RemotePlayback, RemoteSpeaker = first };
        var snapshot = new RemoteAudioSnapshot([first, second], first.Id);
        using var editor = new SessionOptionsEditor("検証先", options, () => Task.FromResult(snapshot));
        UseModal<SessionOptionsEditor>(() => editor.ShowDialog(manager), form =>
        {
            var remote = ControlOf<ComboBox>(form, control => control.AccessibleName == "接続先の再生機器");
            RequireInsideEditor(form, remote);
            Require(remote.Text == "CABLE Input（現在の既定）", "The saved remote device did not select the live item.");
            int choice = remote.FindStringExact(second.Name);
            Require(choice >= 0, "A remote endpoint did not appear.");
            remote.SelectedIndex = choice;
            ControlOf<CheckBox>(form, check => check.Text.Contains("次回", StringComparison.Ordinal)).Checked = true;
            ButtonNamed(form, "適用").PerformClick();
        });
        Require(editor.DialogResult == DialogResult.OK && editor.SaveDefault &&
            editor.Result.Speaker == AudioChoice.RemotePlayback && editor.Result.RemoteSpeaker == second &&
            editor.Result.Microphone == AudioChoice.Disabled, "Selecting a remote device changed the wrong setting.");
    }

    private static void VerifyQuickAudioControls()
    {
        const BindingFlags privateInstance = BindingFlags.NonPublic | BindingFlags.Instance;
        var first = new AudioChoice("fixture-render-a", "CABLE Input");
        var second = new AudioChoice("fixture-render-b", "CABLE In 16ch");
        var response = new TaskCompletionSource<RemoteAudioSnapshot>();
        SessionOptions current = SessionOptions.Default;
        using var host = new Form();
        using var desktop = new Panel { Dock = DockStyle.Fill };
        using var audio = new QuickAudioControls(desktop, () => current, () => response.Task, updated => current = updated);
        var menuField = typeof(QuickAudioControls).GetField("_menu", privateInstance)!;
        var microphone = audio.Microphone;
        var speaker = audio.Speaker;
        host.Controls.Add(desktop);
        var toolbar = Ui.Row(microphone, speaker);
        toolbar.Dock = DockStyle.Top;
        host.Controls.Add(toolbar);
        host.Show();
        audio.Sync(enabled: true);
        Choose(microphone, "Windowsの既定");
        Require(current.Microphone == AudioChoice.Default, "The selected microphone was not applied.");
        Choose(microphone, "録音しない");
        Choose(speaker, AudioChoice.RemotePlayback.Name);
        Require(current.Speaker == AudioChoice.RemotePlayback && current.Microphone == AudioChoice.Disabled,
            "Remote playback and no recording were not applied independently.");
        speaker.PerformClick();
        var menu = CurrentMenu();
        response.SetResult(new RemoteAudioSnapshot([first, second], first.Id));
        While(() => !menu.Items.OfType<ToolStripMenuItem>().Any(item => item.Text == "接続先の CABLE In 16ch"), 1200);
        Item("接続先の CABLE In 16ch").PerformClick();
        Require(current.RemoteSpeaker == second && current.Speaker == AudioChoice.RemotePlayback,
            "The remote device selection changed the playback route.");
        speaker.PerformClick();
        Require(Item("接続先の CABLE In 16ch").Checked, "The menu did not mark the applied device.");
        Item("再生しない").PerformClick();
        audio.Sync(enabled: false);
        Require(!speaker.Enabled && !microphone.Enabled && !audio.IsOpen && current.RemoteSpeaker is null,
            "Audio menus stayed available with the connection unavailable.");

        ContextMenuStrip CurrentMenu() => (ContextMenuStrip)menuField.GetValue(audio)!;
        ToolStripMenuItem Item(string name) => CurrentMenu().Items.OfType<ToolStripMenuItem>().Single(item => item.Text == name);
        void Choose(Button button, string item)
        {
            button.PerformClick();
            Item(item).PerformClick();
            CurrentMenu().Close();
        }
    }

    private static void VerifyDisconnectConfirmation()
    {
        var profile = new Profile { Name = "切断の試験用", Host = "test.invalid" };
        using var owner = new Form();
        var tabs = new TabControl { Dock = DockStyle.Fill };
        var page = new TabPage(profile.Name);
        tabs.TabPages.Add(page);
        owner.Controls.Add(tabs);
        using var session = new SessionWindow(profile, profile.Options, false, _ => { }, (_, _) => true, () => { });
        _ = session.Handle;
        session.MoveToTab(page);
        owner.Show();

        var disconnect = ButtonNamed(page, "切断");
        UseModal<NoticeDialog>(disconnect.PerformClick, dialog =>
        {
            Require(dialog.Owner == owner && Children(dialog).OfType<Label>().Any(label => label.Text.Contains(profile.Name)),
                "The confirmation is not associated with the correct connection and owner.");
            var cancel = ButtonNamed(dialog, "キャンセル");
            var confirm = ButtonNamed(dialog, "切断");
            Require(dialog.AcceptButton == confirm && dialog.ActiveControl == confirm && dialog.CancelButton == cancel &&
                Children(dialog).OfType<Label>().Any(label => label.Text.Contains("シャットダウンはされません")),
                "The initial focus, defaults, or shutdown note is incorrect.");
            cancel.PerformClick();
        });
        Require(!session.IsDisposed && disconnect.Visible, "Cancelling closed or hid the session.");
        UseModal<NoticeDialog>(disconnect.PerformClick, dialog =>
        {
            var key = Message.Create(dialog.Handle, 0x100, (nint)Keys.Enter, 0);
            Require(dialog.PreProcessMessage(ref key), "Enter did not activate the disconnect button.");
        });
        Require(session.IsDisposed, "Confirming did not close the session.");
    }

    private static void VerifyScreenshotPreferences(MainForm manager, string directory)
    {
        string path = Path.Combine(directory, "screenshots.json");
        string output = Path.Combine(directory, "capture");
        var preferences = new ScreenshotPreferences(path);
        Require(preferences.Folder() == "", "PNG saving was enabled without a folder.");
        using var editor = new ScreenshotFolderEditor(preferences);
        UseModal<ScreenshotFolderEditor>(() => editor.ShowDialog(manager), dialog =>
        {
            var folder = ControlOf<TextBox>(dialog);
            folder.Text = "relative";
            ButtonNamed(dialog, "保存").PerformClick();
            Require(dialog.Visible && !File.Exists(path), "The screenshot settings accepted a relative path.");
            folder.Text = output;
            ButtonNamed(dialog, "保存").PerformClick();
        });
        var reopened = new ScreenshotPreferences(path);
        Require(reopened.Folder() == output, "Opening a new settings instance lost the saved folder.");
        using var sample = new Bitmap(24, 16);
        sample.SetPixel(6, 4, Color.CornflowerBlue);
        string png = SessionCapture.SavePng(sample, "端末:test", reopened.Folder());
        try
        {
            using var saved = new Bitmap(png);
            Require(Path.GetDirectoryName(png) == output && saved.Size == sample.Size &&
                saved.GetPixel(6, 4).ToArgb() == Color.CornflowerBlue.ToArgb(),
                "The optional PNG did not preserve the supplied image and folder.");
        }
        finally
        {
            File.Delete(png);
            Directory.Delete(output);
        }
        reopened.Save("");
        Require(preferences.Folder() == "", "Clearing the folder did not restore clipboard-only mode.");
    }

    internal static void UseModal<T>(Action open, Action<T> use, int timeoutMs = 3000) where T : Form
    {
        Exception? error = null;
        bool seen = false;
        using var timer = new System.Windows.Forms.Timer { Interval = 40 };
        using var watchdog = new System.Windows.Forms.Timer { Interval = timeoutMs };
        watchdog.Tick += (_, _) =>
        {
            watchdog.Stop();
            error ??= new InvalidOperationException($"Dialog {typeof(T).Name} did not finish.");
            Application.OpenForms.Cast<Form>().LastOrDefault(form => form.Modal)?.Close();
        };
        timer.Tick += (_, _) =>
        {
            if (Application.OpenForms.OfType<T>().LastOrDefault(form => form.Visible) is not T dialog)
                return;
            timer.Stop();
            seen = true;
            try
            {
                use(dialog);
            }
            catch (Exception exception)
            {
                error = exception;
                dialog.Close();
            }
        };
        timer.Start();
        watchdog.Start();
        open();
        if (!seen && Application.OpenForms.OfType<T>().LastOrDefault(form => form.Visible) is T modeless)
        {
            timer.Stop();
            seen = true;
            try { use(modeless); }
            catch
            {
                modeless.Close();
                throw;
            }
        }
        if (error is not null)
            throw error;
        Require(seen, $"Dialog {typeof(T).Name} did not open.");
    }

    private static void While(Func<bool> pending, int timeoutMs)
    {
        var budget = Stopwatch.StartNew();
        while (pending() && budget.ElapsedMilliseconds < timeoutMs)
        {
            Application.DoEvents();
            Thread.Sleep(10);
        }
    }

    private static void RequireInsideEditor(Form editor, Control field)
    {
        Rectangle bounds = editor.RectangleToScreen(editor.ClientRectangle);
        Rectangle fieldBounds = field.RectangleToScreen(field.ClientRectangle);
        Require(bounds.Contains(fieldBounds), $"The editor clips {field.AccessibleName ?? field.Text}.");
    }

    private static Button ButtonNamed(Control root, string name) =>
        ControlOf<Button>(root, control => control.AccessibleName == name || control.Text == name);

    private static ToolbarButton ViewButton(MainForm manager, string name) =>
        ControlOf<ToolbarButton>(manager, control => control.AccessibleName == name);

    private static bool ViewSelected(MainForm manager, string name) => ViewButton(manager, name).AccessibleDescription == "オン";

    private static void SelectView(MainForm manager, string name) => ViewButton(manager, name).PerformClick();

    private static T ControlOf<T>(Control root, Func<T, bool>? when = null) where T : Control =>
        Children(root).OfType<T>().First(control => when is null || when(control));

    private static IEnumerable<Control> Children(Control parent)
    {
        foreach (Control child in parent.Controls)
        {
            yield return child;
            foreach (Control descendant in Children(child))
                yield return descendant;
        }
    }

    private static void Require(bool value, string message)
    {
        if (!value)
            throw new InvalidOperationException(message);
    }

    private sealed class PreviewSource : Form
    {
        protected override bool ShowWithoutActivation => true;
    }
}
