using System.Reflection;
using RdpManager;
using RdpManager.Core;

internal static partial class Program
{
    private static void VerifyExternalExit(string directory)
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var store = new ProfileStore(Path.Combine(directory, "external-exit.json"));
        using var manager = new MainForm(store);
        manager.Show();
        var tiles = (List<SessionTile>)typeof(MainForm).GetField("_tiles", flags)!.GetValue(manager)!;
        using var closedWindow = new Form();
        using var failedWindow = new Form();
        SessionTile closed = Tile(closedWindow, "試験用 A");
        SessionTile failed = Tile(failedWindow, "試験用 B");
        tiles.AddRange([closed, failed]);

        UseModal<NoticeDialog>(() => manager.CloseAfterExternalSessionsAsync(null, disconnect: tile =>
        {
            if (tile != closed) return Task.FromResult(false);
            closedWindow.Dispose();
            return Task.FromResult(true);
        }).GetAwaiter().GetResult(), dialog =>
        {
            string text = ControlOf<Label>(dialog).Text;
            Require(text.Contains("切断済み\n・試験用 A", StringComparison.Ordinal) &&
                text.Contains("残っている接続\n・試験用 B", StringComparison.Ordinal),
                "Successful and failed closes are not distinguished.");
            ((Button)dialog.AcceptButton!).PerformClick();
        });
        Require(!manager.IsDisposed && failed.IsAlive && !closed.IsAlive,
            "A failed external close ended the manager or shut down the remaining connection.");

        var pending = (Dictionary<(string Host, int Port), (Profile Profile, uint ProcessId)>)
            typeof(MainForm).GetField("_launchingOfficial", flags)!.GetValue(manager)!;
        using var lateWindow = new Form();
        var profile = new Profile { Name = "起動待ち", Host = "fixture.invalid" };
        pending.Add((profile.Host, profile.Port), (profile, uint.MaxValue));
        int polls = 0, disconnected = 0;
        Task closing = manager.CloseAfterExternalSessionsAsync(null, collect: () =>
        {
            if (++polls != 2) return;
            pending.Clear();
            tiles.Add(Tile(lateWindow, profile.Name));
        }, disconnect: tile =>
        {
            if (tile == failed) failedWindow.Dispose();
            else if (tile.Caption == profile.Name) lateWindow.Dispose();
            else throw new InvalidOperationException("Already closed session was retried.");
            disconnected++;
            return Task.FromResult(true);
        });
        long deadline = Environment.TickCount64 + 4000;
        while (!closing.IsCompleted && Environment.TickCount64 < deadline)
        {
            Application.DoEvents();
            Thread.Sleep(10);
        }
        Require(closing.IsCompleted, "The pending external launch prevented shutdown.");
        closing.GetAwaiter().GetResult();
        Require(manager.IsDisposed && failedWindow.IsDisposed && lateWindow.IsDisposed && disconnected == 2 && polls == 2,
            "The late external window or failed connection did not close on retry.");
        Console.WriteLine("PASS A pending official window is collected and no completed external disconnect is retried.");

        static SessionTile Tile(Form window, string caption) =>
            new() { Handle = window.Handle, ProcessId = (uint)Environment.ProcessId, Caption = caption };
    }
}
