using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using RdpManager;
using RdpManager.Core;
using RdpManager.RemoteDesktop;

internal static class LoopbackRdpTests
{
    internal static int Run()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        try
        {
            listener.Start();
            var endpoint = (IPEndPoint)listener.LocalEndpoint;
            var profile = new Profile
            {
                Name = "ローカル接続試験", Host = endpoint.Address.ToString(),
                Port = endpoint.Port, UserName = "rdp-test"
            };
            int successfulLogins = 0;
            using var window = new SessionWindow(profile, profile.Options, false, _ => successfulLogins++,
                (_, _) => throw new InvalidOperationException("A failed connection persisted settings."), () => { });

            using var firstTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
            var firstConnection = AcceptAndClose(listener, firstTimeout.Token);
            window.Show();
            WaitForDisconnect(window, firstConnection, firstTimeout.Token);
            Console.WriteLine("PASS ActiveX transport failure changed the window to disconnected");

            using var retryTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
            var retryConnection = AcceptAndClose(listener, retryTimeout.Token);
            Button retry = FindRetryButton(window);
            if (!retry.Enabled || !retry.Visible)
                throw new InvalidOperationException("The disconnected window does not offer a retry.");
            retry.PerformClick();
            WaitForDisconnect(window, retryConnection, retryTimeout.Token);
            if (successfulLogins != 0)
                throw new InvalidOperationException("A closed socket was reported as authenticated.");
            Console.WriteLine("PASS Retry started a second connection to the same loopback listener");
            VerifyStopActiveReconnect(window, listener);
            Console.WriteLine("PASS Stopping automatic reconnect closes its in-flight TCP transport");
            VerifyDefaultTab(listener, profile);
            Console.WriteLine("PASS Moving a connection to another window preserves the live ActiveX control and TCP transport");
            return 0;
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine(exception);
            return 1;
        }
    }

    private static void VerifyStopActiveReconnect(SessionWindow window, TcpListener listener)
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        typeof(SessionWindow).GetProperty(nameof(SessionWindow.HasConnection), flags)!.SetValue(window, true);
        typeof(SessionWindow).GetMethod("Disconnected", flags)!.Invoke(window, [new RdpDisconnectInfo(1028, 0, null)]);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var accepted = listener.AcceptTcpClientAsync(timeout.Token).AsTask();
        typeof(SessionWindow).GetField("_retryAt", flags)!.SetValue(window, Environment.TickCount64);
        typeof(SessionWindow).GetMethod("TickNetworkRetry", flags)!.Invoke(window, null);
        PumpUntil(accepted, timeout.Token);
        using TcpClient transport = accepted.GetAwaiter().GetResult();
        if (window.Status != "自動再接続中")
            throw new InvalidOperationException("The retry is not in flight.");
        Descendants(window).OfType<Button>().Single(button => button.AccessibleName == SessionWindow.StopReconnectCommand).PerformClick();
        var closed = ReadUntilClosed(transport, timeout.Token);
        PumpUntil(closed, timeout.Token);
        closed.GetAwaiter().GetResult();
        if (!window.IsDisposed || listener.Pending())
            throw new InvalidOperationException("Stopping the retry left a session or another transport.");
    }

    private static void PumpUntil(Task task, CancellationToken cancellationToken)
    {
        while (!task.IsCompleted && !cancellationToken.IsCancellationRequested)
        {
            Application.DoEvents();
            Thread.Sleep(15);
        }
    }

    private static async Task ReadUntilClosed(TcpClient client, CancellationToken cancellationToken)
    {
        var buffer = new byte[4096];
        try
        {
            while (await client.GetStream().ReadAsync(buffer, cancellationToken).ConfigureAwait(false) != 0)
            {
            }
        }
        catch (IOException ex) when (ex.InnerException is SocketException { SocketErrorCode: SocketError.ConnectionReset })
        {
            // Closing during negotiation can reset the TCP transport.
        }
    }

    private static void VerifyDefaultTab(TcpListener listener, Profile profile)
    {
        var directory = Directory.CreateTempSubdirectory("RdpManager-tabs-");
        string path = Path.Combine(directory.FullName, "profiles.json");
        try
        {
            var store = new ProfileStore(path);
            store.Save([profile]);
            using var manager = new MainForm(store);
            manager.Show();
            Application.DoEvents();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
            using (TcpClient probe = listener.AcceptTcpClientAsync(timeout.Token).AsTask().GetAwaiter().GetResult())
            {
                int received = probe.GetStream().ReadAsync(new byte[1], timeout.Token).AsTask().GetAwaiter().GetResult();
                if (received != 0)
                    throw new InvalidOperationException("The reachability probe sent application data.");
            }
            var accepted = listener.AcceptTcpClientAsync(timeout.Token).AsTask();
            var controls = Descendants(manager).ToArray();
            var views = controls.OfType<ToolbarButton>().Where(button => button.AccessibleName is "リスト" or "サムネ").ToArray();
            var thumbnailView = views.Single(button => button.AccessibleName == "サムネ");
            thumbnailView.PerformClick();
            var board = controls.OfType<TileBoard>().Single();
            if (!board.Visible || board.Selection?.Profile?.Id != profile.Id || board.Selection.Session is not null)
                throw new InvalidOperationException("The registered target is missing from the thumbnail view before connection.");
            Program.SelectRdp(() => controls.OfType<Button>().Single(button => button.AccessibleName == "接続").PerformClick());
            var panes = controls.OfType<SessionPanes>().Single();
            var tabs = panes.LeftTabs;
            var groups = controls.OfType<TreeView>().Single();
            if (tabs.SelectedTab?.Tag is not SessionWindow window || !tabs.Visible || window.Visible ||
                views.Length != 2 || views.Any(button => button.AccessibleDescription == "オン" || !button.Visible) ||
                !groups.Visible || groups.AccessibleName != "グループ")
                throw new InvalidOperationException("The catalog did not open the connection in the selected tab view.");

            PumpUntil(accepted, timeout.Token);
            using TcpClient transport = accepted.GetAwaiter().GetResult();
            TabPage page = tabs.SelectedTab!;
            RdpView view = Descendants(page).OfType<RdpView>().Single();
            nint handle = view.Handle;
            controls.OfType<Button>().Single(b => b.AccessibleName == "タスクトレイに格納").PerformClick();
            if (manager.Visible || view.IsDisposed || view.Handle != handle)
                throw new InvalidOperationException("Hiding the manager destroyed the connection.");
            manager.ShowManager();
            if (!manager.Visible || tabs.SelectedTab != page || view.Handle != handle || view.IsDisposed ||
                listener.Pending() || window.Status != "接続処理中")
                throw new InvalidOperationException("Restoring the tray replaced the tab or its transport.");
            Console.WriteLine("PASS Tray preserved selected tab, live ActiveX handle and original connection");
            const BindingFlags privateInstance = BindingFlags.Instance | BindingFlags.NonPublic;
            var create = typeof(MainForm).GetMethod("CreateFloatingGroup", privateInstance)!;
            var move = typeof(MainForm).GetMethod("MoveSessionToHost", privateInstance)!;
            using var second = new SessionWindow(profile, profile.Options, false, _ => { }, (_, _) => false, () => { });
            typeof(SessionWindow).GetField("_initialStarted", privateInstance)!.SetValue(second, true);
            move.Invoke(manager, [second, tabs, null]);
            if (move.Invoke(manager, [window, panes.RightTabs, null]) is not true ||
                !panes.RightTabs.Visible || !tabs.Visible || panes.RightTabs.SelectedTab != page ||
                view.Handle != handle || listener.Pending())
                throw new InvalidOperationException("Splitting the tab replaced its ActiveX control or started another connection.");
            second.DisconnectAndClose();
            typeof(MainForm).GetMethod("RemoveTab", privateInstance)!.Invoke(manager, [second]);
            move.Invoke(manager, [window, tabs, null]);
            var menuField = typeof(MainForm).GetField("_tileMenu", privateInstance)!;
            window.DockGrip.PerformClick();
            var mainMenu = (ContextMenuStrip?)menuField.GetValue(manager);
            if (!window.DockGrip.Visible || mainMenu is not { Visible: true } ||
                !mainMenu.Items.OfType<ToolStripMenuItem>().Any(item => item.Text == "結合先"))
                throw new InvalidOperationException("The left menu is unavailable in the main window.");
            mainMenu.Close();
            var floating = (SessionGroupWindow)create.Invoke(manager, [null])!;
            if (move.Invoke(manager, [window, floating.Tabs, null]) is not true ||
                floating.Tabs.SelectedTab != page || view.Handle != handle || view.IsDisposed || listener.Pending() ||
                window.Status != "接続処理中")
                throw new InvalidOperationException("Moving to another window replaced the original ActiveX control or transport.");
            window.DockGrip.PerformClick();
            var floatingMenu = (ContextMenuStrip?)menuField.GetValue(manager);
            var returnTarget = floatingMenu?.Items.OfType<ToolStripMenuItem>().Single(item => item.Text == "結合先")
                .DropDownItems.OfType<ToolStripMenuItem>().SingleOrDefault(item => item.Text == "メインウィンドウ");
            if (!window.DockGrip.Visible || floatingMenu is not { Visible: true } || returnTarget is null)
                throw new InvalidOperationException("Returning to the main window is unavailable from the left menu.");
            returnTarget.PerformClick();
            floatingMenu.Close();
            if (!floating.IsDisposed || tabs.SelectedTab != page ||
                view.Handle != handle || view.IsDisposed || listener.Pending() || window.Status != "接続処理中")
                throw new InvalidOperationException("Returning to the manager failed to keep the original connection.");

            manager.WindowState = FormWindowState.Maximized;
            Rectangle header = tabs.GetTabRect(tabs.SelectedIndex);
            var doubleClick = typeof(Control).GetMethod("OnMouseDoubleClick", privateInstance)!;
            var onHeader = new MouseEventArgs(MouseButtons.Left, 2, header.Left + header.Width / 2, header.Top + header.Height / 2, 0);
            doubleClick.Invoke(tabs, [onHeader]);
            Application.DoEvents();
            if (!window.Visible || tabs.TabCount != 0 ||
                view.Handle != handle || view.IsDisposed || listener.Pending() || window.Status != "接続処理中")
                throw new InvalidOperationException("Double-clicking the tab did not separate the original ActiveX control and TCP transport.");
            Console.WriteLine("PASS Double-clicking a session tab detaches it without replacing its connection");
            typeof(MainForm).GetMethod("ActivateSession", privateInstance)!.Invoke(manager, [window]);
            if (manager.WindowState != FormWindowState.Maximized || tabs.SelectedTab?.Tag != window || window.Visible ||
                view.Handle != handle || view.IsDisposed || listener.Pending() || window.Status != "接続処理中")
                throw new InvalidOperationException("Automatic app activation did not tab the same transport into the maximized window.");
            Console.WriteLine("PASS Automatic tab merging keeps the maximized manager and the original ActiveX transport");

            Program.UseModal<NoticeDialog>(manager.Close, dialog =>
            {
                if (!Descendants(dialog).OfType<Label>().Any(label => label.Text.Contains(profile.Name, StringComparison.Ordinal)))
                    throw new InvalidOperationException("The exit confirmation did not list the in-flight RDP session.");
                Descendants(dialog).OfType<Button>().Single(button => button.Text == "キャンセル").PerformClick();
            });
            if (!manager.Visible || view.IsDisposed || view.Handle != handle || window.Status != "接続処理中")
                throw new InvalidOperationException("Cancelling app exit disturbed the in-flight RDP session.");

            transport.Close();
            WaitForDisconnect(window, accepted, timeout.Token);
            window.DisconnectAndClose();
            if (tabs.TabCount != 0 || thumbnailView.AccessibleDescription != "オン" || board.CardCount != 1 || board.Selection?.Session is not null)
                throw new InvalidOperationException("Closing the last tab did not restore the offline registered card.");
            manager.Close();
        }
        finally
        {
            File.Delete(path);
            File.Delete(Path.Combine(directory.FullName, "connection-history.json"));
            directory.Delete();
        }
    }

    private static async Task AcceptAndClose(TcpListener listener, CancellationToken cancellationToken)
    {
        using TcpClient client = await listener.AcceptTcpClientAsync(cancellationToken).ConfigureAwait(false);
    }

    private static void WaitForDisconnect(SessionWindow window, Task accepted, CancellationToken cancellationToken)
    {
        var elapsed = Stopwatch.StartNew();
        while (!cancellationToken.IsCancellationRequested &&
               (!accepted.IsCompletedSuccessfully || window.Status != "切断済み"))
        {
            Application.DoEvents();
            Thread.Sleep(15);
        }
        if (!accepted.IsCompletedSuccessfully || window.Status != "切断済み" || window.HasConnection ||
            Descendants(window).OfType<RdpView>().Any())
        {
            throw new InvalidOperationException(
                $"Expected an accepted socket and a disconnected window. TCP: {accepted.Status}, window: {window.Status}, elapsed: {elapsed.ElapsedMilliseconds} ms.");
        }
    }

    private static Button FindRetryButton(Control root)
    {
        return Descendants(root).OfType<Button>().Single(button => button.AccessibleName == "再接続");
    }

    private static IEnumerable<Control> Descendants(Control root)
    {
        foreach (Control child in root.Controls)
        {
            yield return child;
            foreach (Control descendant in Descendants(child))
                yield return descendant;
        }
    }
}
