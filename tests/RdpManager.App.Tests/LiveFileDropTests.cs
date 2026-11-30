using System.Diagnostics;
using System.Reflection;
using RdpManager;
using RdpManager.Core;
using RdpManager.RemoteDesktop;

internal static partial class Program
{
    private static int VerifyLanFileTransfer(string host, string user, string faultMarker, bool verifyTransfers = true)
    {
        var directory = Directory.CreateTempSubdirectory("rdp-live-files-");
        string path = Path.Combine(directory.FullName, "profiles.json");
        var store = new ProfileStore(path);
        var profile = new Profile { Name = "無音ファイル転送試験", Host = host, UserName = user,
            Options = new SessionOptions(1024, 768, AudioChoice.Disabled, AudioChoice.Disabled) };
        store.Save([profile]);
        new GlobalPreferenceStore(Path.Combine(directory.FullName, "application-settings.json"))
            .Save(new GlobalPreferences(ClipboardMode.Off, FullScreenOnMaximize: false, ConfirmReconnect: false));
        using var form = new MainForm(store, isTest: true);
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var active = (Dictionary<Guid, SessionWindow>)typeof(MainForm).GetField("_active", flags)!.GetValue(form)!;
        Exception? failure = null;
        form.Shown += async (_, _) =>
        {
            try
            {
                typeof(MainForm).GetMethod("ShowManaged", flags)!.Invoke(form, [profile, profile.Options, false]);
                var window = active[profile.Id];
                await WaitUntil(() => window.HasConnection, "The designated PC did not authenticate.");
                var getView = typeof(SessionWindow).GetField("_view", flags)!;
                var view = (RdpView)getView.GetValue(window)!;
                if (verifyTransfers)
                    await ProveLanFilesAsync(view, directory.FullName);
                if (faultMarker != "-")
                    await ProveTransportRecoveryAsync(faultMarker, host, directory.FullName, profile.Id, window, getView, view);
            }
            catch (Exception ex) { failure = ex; Console.Error.WriteLine(ex); }
            finally
            {
                foreach (var window in active.Values.ToArray())
                    window.DisconnectAndClose();
                form.Close();
            }
        };
        try { Application.Run(form); }
        finally { directory.Delete(recursive: true); }
        return failure is null ? 0 : 1;
    }

    private static async Task ProveLanFilesAsync(RdpView view, string directory)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        RemoteHelperStatus helper;
        do
        {
            helper = await view.CheckRemoteHelperAsync();
            timeout.Token.ThrowIfCancellationRequested();
            if (!helper.Send || !helper.Receive)
                await Task.Delay(500, timeout.Token);
        } while (!helper.Send || !helper.Receive);
        Console.WriteLine("PASS LAN helper allows both file directions.");

        string source = Path.Combine(directory, "upload-fixture.bin");
        byte[] upload = Enumerable.Range(0, 65111).Select(i => (byte)(i * 19 % 251)).ToArray();
        File.WriteAllBytes(source, upload);
        string downloaded = Path.Combine(directory, "downloaded");
        var transfer = new RdpFileTransfer(view.TransferFileAsync, downloaded);
        var ticket = Guid.NewGuid();
        await CancelOnceAsync((token, report) => transfer.SendAsync(source, token, report, ticket));
        Require(await transfer.SendAsync(source, timeout.Token, ticket: ticket) == "upload-fixture.bin",
        "Retry after cancellation did not save the requested filename.");
        Console.WriteLine("PASS Cancelled and retried upload.");

        await CancelOnceAsync((token, report) => transfer.ReceiveAsync(token, report));
        Require(!Directory.EnumerateFiles(downloaded).Any(), "The cancelled download left a partial file.");
        string fromRemote = (await transfer.ReceiveAsync(timeout.Token))!;
        string echo = (await transfer.ReceiveAsync(timeout.Token))!;
        byte[] remote = Enumerable.Range(0, 65543).Select(i => (byte)(i * 17 % 251)).ToArray();
        Require(Path.GetFileName(fromRemote) == "remote-fixture.bin" &&
        File.ReadAllBytes(fromRemote).SequenceEqual(remote) && File.ReadAllBytes(echo).SequenceEqual(upload),
        "The copied bytes differed in one or both directions.");
        Console.WriteLine("PASS Cancelled and retried download; both directions match the fixture bytes.");
        await Task.Delay(2400);
    }

    private static async Task ProveTransportRecoveryAsync(string faultMarker, string host, string directory, Guid profileId,
        SessionWindow window, FieldInfo getView, RdpView view)
    {
        await Task.Delay(3200);
        File.WriteAllText(faultMarker, $"{Environment.ProcessId}\n{host}");
        Console.WriteLine("READY Scoped transport interruption.");
        var duration = Stopwatch.StartNew();
        while (ReferenceEquals(view, getView.GetValue(window)) || !window.HasConnection)
        {
            Require(duration.Elapsed < TimeSpan.FromSeconds(110) && !window.IsDisposed,
                "The established window did not reconnect after transport interruption.");
            await Task.Delay(150);
        }
        var history = new ConnectionHistoryStore(Path.Combine(directory, "connection-history.json"));
        Require(history.ForProfile(profileId).Any(entry => entry.Action == "自動再接続"),
            "The connection returned without using automatic retry.");
        Console.WriteLine("PASS Automatic reconnect authenticated again in the same tab.");
    }

    private static async Task CancelOnceAsync(Func<CancellationToken, Action<string, long, long>, Task> transfer)
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        bool inProgress = false;
        try
        {
            await transfer(stop.Token, (_, done, total) =>
            {
                if (done > 0 && done < total)
                {
                    inProgress = true;
                    stop.Cancel();
                }
            });
        }
        catch (OperationCanceledException) when (inProgress) { return; }
        throw new InvalidOperationException("The transfer was not cancelled after partial progress.");
    }
}
