using System.Net;
using RdpManager.Sharing;

internal static partial class Program
{
    // CLI only. Never open a window, capture a desktop or inject input into Windows.
    private static void CheckLanReconnect(bool rtc)
    {
        // Use the thread's WinForms message pump. Disposing an extra context would
        // destroy the shared marshaling window for the next check on this thread.
        using var pump = new Control { Visible = false };
        _ = pump.Handle;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(80));
        var check = rtc ? ReturnRtcAsync(timeout.Token) : ReturnTransportAsync(timeout.Token);
        While(() => !check.IsCompleted, 83_000);
        Require(check.IsCompleted, "Reconnect test timeout.");
        check.GetAwaiter().GetResult();
    }

    private static async Task ReturnRtcAsync(CancellationToken cancel)
    {
        using var owner = new Control { Visible = false };
        _ = owner.Handle;
        using var host = new LanRtcStream();
        using var viewer = new LanRtcStream();
        await ConnectSamePcRtcAsync(owner, host, viewer, cancel);
        Console.WriteLine("PASS real WebRTC data channel (same PC, no visible window, synthetic data)");
        await CheckReturnSequence(host, viewer, true, cancel);

        // The two links share one invisible owner, as they would on one publisher.
        // Verify both directions of channel setup independently of the permission roles.
        using var a = new LanRtcStream();
        using var b = new LanRtcStream();
        using var remoteA = new LanRtcStream();
        using var remoteB = new LanRtcStream();
        await ConnectSamePcRtcAsync(owner, a, remoteA, cancel);
        await ConnectSamePcRtcAsync(owner, remoteB, b, cancel);
        await VerifyTwoPeers(a, remoteA, b, remoteB, cancel);
    }

    private static async Task ConnectSamePcRtcAsync(Control owner, LanRtcStream initiator, LanRtcStream respondent,
        CancellationToken cancel)
    {
        // The product rejects self-pairing. Use the local SDP filter on both
        // descriptions here. Code matching is tested separately by lan-rtc-code.
        IPAddress local = LanInvitation.Addresses().First();
        var offer = LanRtcCode.Offer(true, local, local, await initiator.DescribeAsync(owner, null, cancel));
        var answer = LanRtcCode.Offer(true, local, local, await respondent.DescribeAsync(owner, offer.Description, cancel));
        await Task.WhenAll(initiator.ConnectAsync(answer.Description, cancel, offer.Expires),
            respondent.ConnectAsync(null, cancel, offer.Expires));
    }

    private static void VerifyLocalRdpSelection()
    {
        // Pure title filtering. No calls to enumerate, activate or modify actual windows.
        var target = new RdpManager.Core.Profile { Name = "QA", Host = "pc-qa", Port = 3389 };
        var entry = new RdpManager.ConnectionEntry(target, null) { LanConnected = false, LanReturnWaiting = true };
        Require(!entry.IsConnected && entry.Status == "再接続待ち" &&
            (entry with { LanReturnWaiting = false }).Status == "共有の承認待ち" &&
            (entry with { LanConnected = true, LanReturnWaiting = false }).Status == "画面共有中" &&
            (entry with { LanConnected = null, LanReturnWaiting = false }).Status == "未接続",
            "Standby, new request and live share cannot be distinguished in the catalog.");
        Console.WriteLine("PASS catalog statuses distinguish standby, approval pending, live and disconnected");
        var peer = IPAddress.Parse("192.168.200.81");
        var named = new RdpManager.Windows.ExternalWindow(123, 41, "PC-QA - リモート デスクトップ接続");
        var numeric = new RdpManager.Windows.ExternalWindow(345, 76, $"{peer} - Remote Desktop Connection");
        var other = new RdpManager.Windows.ExternalWindow(567, 93, "192.168.200.8 - Remote Desktop Connection");
        var port = new RdpManager.Windows.ExternalWindow(789, 110, $"{peer}:3391 - Remote Desktop Connection");
        Require(LanRdpPlacement.Match([named, other], target, peer) == named &&
            LanRdpPlacement.Match([numeric, other], target, peer) == numeric &&
            LanRdpPlacement.Match([port, other], target with { Port = 3391 }, peer) == port,
            "Exact window lookup failed.");
        Require(LanRdpPlacement.Match([other, port], target, peer) is null &&
            LanRdpPlacement.Match([named, numeric], target, peer) is null &&
            LanRdpPlacement.Match([numeric], target, null) is null &&
            LanRdpPlacement.Match([numeric with { Title = peer + " - 未知の形式" }], target, peer) is null,
            "Ambiguous or wrong client selected.");
        Console.WriteLine("PASS mstsc match by name/address and port, ambiguous/missing clients excluded (synthetic)");
    }

    private static async Task ReturnTransportAsync(CancellationToken cancel)
    {
        VerifyLocalRdpSelection();
        await VerifyTwoTlsPeers(cancel);
        foreach (var (publisher, client) in new[] { (true, true), (true, false), (false, true) })
        {
            using var listener = new LanListener(IPAddress.Loopback);
            var accepting = listener.AcceptAsync(cancel);
            using var peer = await listener.Invitation.ConnectAsync(cancel);
            using var stream = (await accepting).Stream;
            if (publisher && client)
            {
                await CheckReturnSequence(stream, peer, false, cancel);
                continue;
            }
            using var host = new LanSession(stream) { EnableReturn = publisher };
            using var viewer = new LanSession(peer) { EnableReturn = client };
            using var end = CancellationTokenSource.CreateLinkedTokenSource(cancel);
            int shown = 0;
            var publish = host.PublishAsync(Task.FromResult(LanPermission.View),
                _ => Task.FromResult<byte[]>([123]), _ => throw new Exception("Input without control."), end.Token);
            var view = viewer.ViewAsync((_, _) => ++shown, end.Token);
            while (shown < 2) await Task.Delay(25, cancel);
            Require(!viewer.SupportsReconnect && !host.SupportsReconnect && !viewer.LeaveSharing() &&
                !viewer.RequestReconnect(), "One-sided upgrade was accepted.");
            end.Cancel();
            await ObserveLanEnd(publish, view);
            Console.WriteLine($"PASS compatibility publisher={publisher} viewer={client}");
        }
    }

    private static async Task VerifyTwoTlsPeers(CancellationToken cancel)
    {
        using var first = new LanListener(IPAddress.Loopback);
        using var second = new LanListener(IPAddress.Loopback);
        var acceptA = first.AcceptAsync(cancel);
        var acceptB = second.AcceptAsync(cancel);
        using var remoteA = await first.Invitation.ConnectAsync(cancel);
        using var remoteB = await second.Invitation.ConnectAsync(cancel);
        using var a = (await acceptA).Stream;
        using var b = (await acceptB).Stream;
        await VerifyTwoPeers(a, remoteA, b, remoteB, cancel);
    }

    private static async Task VerifyTwoPeers(Stream a, Stream remoteA, Stream b, Stream remoteB, CancellationToken cancel)
    {
        // Two different authenticated links from the same address. Neither permission nor
        // a pending request can migrate to the other link, even if its address matches.
        using var clientA = new LanSession(remoteA) { EnableReturn = true };
        using var clientB = new LanSession(remoteB) { EnableReturn = true };
        using var hostA = new LanSession(a) { EnableReturn = true };
        using var hostB = new LanSession(b) { EnableReturn = true };
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        LanSession? selected = hostA;
        bool editing = false;
        var surface = LanSurfaceState.Ready;
        int receivedA = 0, receivedB = 0, auto = 0, deferrals = 0;
        async Task Wait(Func<bool> ready)
        {
            while (!ready()) await Task.Delay(20, cancel);
        }
        void Changed(LanSession peer)
        {
            if (peer.ReturnState != LanReturnState.Requesting) return;
            if (!peer.TryClaimReturn(selected, editing, surface)) { ++deferrals; return; }
            selected = peer;
            if (peer.AutomaticPermission is { } answer)
            {
                ++auto;
                peer.AnswerReconnect(answer);
            }
        }
        hostA.ReturnChanged += () => Changed(hostA);
        hostB.ReturnChanged += () => Changed(hostB);
        static Task<byte[]> Picture(CancellationToken _) => Task.FromResult<byte[]>([3, 7, 9]);
        Task sendA = hostA.PublishAsync(Task.FromResult(LanPermission.Control), Picture, _ => ++receivedA, stop.Token);
        Task viewA = clientA.ViewAsync((_, _) => { }, stop.Token);
        await Wait(() => clientA.CanControl && clientA.SupportsReconnect);
        Require(hostA.SetReturnMode(LanReturnMode.Control) && clientA.LeaveSharing(), "Cannot park A.");
        await Wait(() => clientA.CanReconnect);
        Require(!hostB.SetReturnMode(LanReturnMode.View) && hostB.AutomaticPermission == null, "Fresh peer inherited A.");
        selected = hostB;
        var manual = new TaskCompletionSource<LanPermission>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task sendB = hostB.PublishAsync(manual.Task, Picture, _ => ++receivedB, stop.Token);
        Task viewB = clientB.ViewAsync((_, _) => { }, stop.Token);
        Require(clientA.RequestReconnect(), "A request failed.");
        await Wait(() => clientA.CanReconnect && clientA.PublisherBusy);
        Require(deferrals == 1 && auto == 0 && selected == hostB && !clientB.CanControl,
            "A interrupted first approval of B.");
        manual.SetResult(LanPermission.View);
        await Wait(() => clientB.SupportsReconnect);
        Require(!clientB.CanControl && hostB.SetReturnMode(LanReturnMode.View), "B inherited control.");
        Require(clientA.RequestReconnect(), "A retry failed.");
        await Wait(() => clientA.CanReconnect && deferrals == 2);
        Require(!hostA.CanControl && !hostA.CanSelect(hostB) && clientB.LeaveSharing(), "A interrupted B.");
        await Wait(() => clientB.CanReconnect);
        await Task.Delay(250, cancel);
        Require(auto == 0 && !clientA.CanControl && hostA.CanSelect(hostB), "Busy request replayed itself.");
        editing = true;
        Require(clientB.RequestReconnect(), "B retry failed.");
        await Wait(() => clientB.CanReconnect && deferrals == 3);
        editing = false;
        surface = LanSurfaceState.Protected;
        Require(clientA.RequestReconnect(), "A cannot send an explicit request.");
        await Wait(() => clientA.CanReconnect && clientA.PublisherBusy && deferrals == 4);
        surface = LanSurfaceState.Ready;
        await Task.Delay(250, cancel);
        Require(auto == 0 && !clientA.CanControl && clientA.CanReconnect && selected == hostB,
            "Retry during secure desktop started automatically.");
        Require(clientA.RequestReconnect(), "A approval failed.");
        await Wait(() => clientA.CanControl);
        var input = new LanInput(LanEvent.KeyDown, 0x2c);
        Require(selected == hostA && auto == 1 && clientA.Send(input) && !clientB.Send(input), "Control crossed links.");
        await Wait(() => receivedA == 1);
        Require(clientA.LeaveSharing(), "A cannot leave.");
        await Wait(() => clientA.CanReconnect);
        Require(clientB.RequestReconnect(), "B approval failed.");
        await Wait(() => clientB.IsLive);
        Require(selected == hostB && auto == 2 && !clientB.Send(input) && receivedB == 0 &&
            hostA.ReturnMode == LanReturnMode.Control && hostB.ReturnMode == LanReturnMode.View, "B policy changed.");
        hostA.Dispose();
        await ObserveLanEnd(sendA, viewA);
        Require(!clientA.RequestReconnect() && hostA.AutomaticPermission == null && hostB.IsLive &&
            hostB.AutomaticPermission == LanPermission.View, "Forgetting A invalidated B or left A usable.");
        hostB.Grant(true);
        await Wait(() => clientB.CanControl);
        Require(clientB.Send(input), "B could not send after A was removed.");
        await Wait(() => receivedB == 1);
        Require(receivedA == 1 && !clientA.CanControl, "Removed peer received input.");
        stop.Cancel();
        await ObserveLanEnd(sendB, viewB);
        Require(!clientB.RequestReconnect() && hostB.AutomaticPermission is null,
            "Stopping reception kept the Auto setting.");
        Console.WriteLine("PASS independent same-IP peers, busy during approval/live/edit/secure desktop (simulated), explicit retry, remove one, stop all");
    }

    private static async Task ObserveLanEnd(params Task[] tasks)
    {
        foreach (Task task in tasks)
        {
            try { await task; }
            catch (Exception error) when (error is OperationCanceledException or IOException or ObjectDisposedException) { }
        }
    }

    private static async Task CheckReturnSequence(Stream a, Stream b, bool rtc, CancellationToken cancel)
    {
        using var host = new LanSession(a) { EnableReturn = true };
        using var viewer = new LanSession(b) { EnableReturn = true };
        var approval = new TaskCompletionSource<LanPermission>(TaskCreationOptions.RunContinuationsAsynchronously);
        int captured = 0, shown = 0, applied = 0, released = 0, prompts = 0, automatic = 0;
        TaskCompletionSource<byte[]>? blockedCapture = null;
        bool capturing = false;
        host.ReleaseInput += () => ++released;
        host.ReturnChanged += () =>
        {
            if (host.ReturnState != LanReturnState.Requesting) return;
            if (host.AutomaticPermission is { } permission)
            {
                automatic++;
                Require(host.AnswerReconnect(permission), "Automatic approval unavailable.");
            }
            else ++prompts;
        };
        var key = new LanInput(LanEvent.KeyDown, 0x1e);
        var publish = host.PublishAsync(approval.Task, _ =>
        {
            ++captured;
            if (blockedCapture != null) { capturing = true; return blockedCapture.Task; }
            return Task.FromResult<byte[]>([12, 34, 56]);
        }, _ => ++applied, cancel);
        var view = viewer.ViewAsync((pixels, _) =>
        {
            if (viewer.Paused) { Require(pixels.Length == 0, "Pause leak."); return; }
            Require(pixels.AsSpan().SequenceEqual(new byte[] { 12, 34, 56 }), "Stale or invalid frame.");
            ++shown;
        }, cancel);

        async Task Until(Func<bool> condition)
        {
            while (!condition())
            {
                if (publish.IsCompleted || view.IsCompleted)
                {
                    if (publish.IsFaulted) await publish;
                    if (view.IsFaulted) await view;
                    throw new InvalidOperationException("Unexpected end of the channel.");
                }
                await Task.Delay(20, cancel);
            }
        }
        async Task LeaveLink()
        {
            int releases = released;
            Require(viewer.LeaveSharing() && !viewer.LeaveSharing() && !viewer.Send(key), "Double leave/input.");
            await Until(() => viewer.CanReconnect);
            Require(!host.CanControl && !host.ControlAllowed && !viewer.CanControl &&
                !viewer.RequestBarMove() && released > releases, "Grant or held keys survived.");
        }

        await Task.Delay(150, cancel);
        Require(captured == 0 && !host.SetReturnMode(LanReturnMode.Control) && !viewer.RequestReconnect(),
            "First connection must be manually approved.");
        approval.SetResult(LanPermission.Control);
        await Until(() => viewer.SupportsReconnect && shown > 0 && viewer.CanControl);
        Require(host.ReturnMode == LanReturnMode.Ask && !viewer.SetReturnMode(LanReturnMode.Control), "Default not manual.");
        Require(viewer.Send(key), "Live key failed.");
        await Until(() => applied == 1);

        blockedCapture = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await Until(() => capturing);
        int visible = shown;
        Require(viewer.LeaveSharing(), "Cannot leave.");
        await Until(() => host.ReturnState == LanReturnState.Waiting);
        blockedCapture.SetResult([255]);
        blockedCapture = null;
        await Until(() => viewer.CanReconnect);
        int atRest = captured;
        await Task.Delay(rtc ? 13_200 : 400, cancel);
        Require(captured == atRest && shown == visible && applied == 1 &&
            !host.CanControl && !viewer.Send(key), "Standby transmitted a frame or input.");
        Console.WriteLine($"PASS leave during capture, idle {(rtc ? 13200 : 400)} ms: capture=0 display=0 input=0");
        Require(viewer.RequestReconnect() && !viewer.RequestReconnect(), "Duplicate request.");
        await Until(() => prompts == 1);
        await Task.Delay(260, cancel);
        Require(!viewer.Send(key) && captured == atRest && shown == visible && applied == 1,
            "Data before renewed consent.");
        Require(host.AnswerReconnect(LanPermission.View) && !host.AnswerReconnect(LanPermission.Control),
            "Duplicate decision.");
        await Until(() => shown > visible);
        Require(!viewer.CanControl && !host.SetReturnMode(LanReturnMode.Control), "View became control.");
        Console.WriteLine("PASS manual consent once, no frames or input before consent, fresh view-only grant");

        Require(host.SetReturnMode(LanReturnMode.View), "Cannot configure view.");
        await LeaveLink();
        Require(viewer.RequestReconnect(), "View-only return failed.");
        await Until(() => viewer.IsLive);
        Require(prompts == 1 && automatic == 1 && !viewer.CanControl && !viewer.Send(key), "View-only return leaked.");
        host.Grant(true);
        await Until(() => viewer.CanControl);
        Require(host.SetReturnMode(LanReturnMode.Control), "Cannot configure control.");
        await LeaveLink();
        Require(viewer.RequestReconnect(), "Control return failed.");
        await Until(() => viewer.CanControl);
        Require(automatic == 2 && prompts == 1 && viewer.Send(key), "Wrong automatic grants.");
        await Until(() => applied == 2);
        host.SetPaused(true);
        await Until(() => viewer.Paused);
        host.Grant(false);
        Require(!viewer.Send(key) && host.AutomaticPermission is null, "Revoke did not clear auto approval.");
        await LeaveLink();
        Require(viewer.RequestReconnect(), "Manual return failed.");
        await Until(() => prompts == 2);
        Require(!viewer.Send(key) && applied == 2 && automatic == 2 && !host.CanControl, "Old control restored.");
        Console.WriteLine("PASS automatic view and control, grant revocation during pause, no stale input");
        if (rtc) Require(host.AnswerReconnect(LanPermission.Denied), "Refusal failed.");
        else host.CheckReturnDeadline(Environment.TickCount64 + 60_001);
        Require(host.ReturnState == LanReturnState.Refused && !host.AnswerReconnect(LanPermission.Control), "Late consent.");
        bool rejected = false;
        try { await view; }
        catch (InvalidOperationException e) when (e.Message.StartsWith("再接続が拒否")) { rejected = true; }
        await ObserveLanEnd(publish);
        Require(rejected && !viewer.CanControl && !viewer.RequestReconnect() && !host.CanControl &&
            !host.SetReturnMode(LanReturnMode.View) && captured > 0 && applied == 2, "Closed channel reused.");
        Console.WriteLine($"PASS {(rtc ? "explicit refusal" : "approval timeout (clock advanced)")} ends association");
    }
}
