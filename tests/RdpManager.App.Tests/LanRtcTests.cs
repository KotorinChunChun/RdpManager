using System.Net;
using System.Security.Cryptography;
using RdpManager.Sharing;
using RdpManager.Core;

internal static partial class Program
{
    private static void CheckLanCodes()
    {
        var host = IPAddress.Parse("10.20.0.5");
        var client = IPAddress.Parse("10.20.0.6");
        string Sdp(IPAddress from) => "v=0\r\no=- 1 1 IN IP4 127.0.0.1\r\ns=-\r\nt=0 0\r\n" +
            $"m=application 9 UDP/DTLS/SCTP webrtc-datachannel\r\nc=IN IP4 0.0.0.0\r\na=candidate:1 1 udp 100 {from} 54897 typ host\r\n" +
            "a=ice-ufrag:abcde\r\na=ice-pwd:abcdefghijklmnopqrstuvwx\r\na=fingerprint:sha-256 " +
            string.Join(":", Enumerable.Repeat("A1", 32)) + "\r\na=setup:actpass\r\na=sctp-port:5000\r\n";
        static void Reject(Action invalid)
        {
            try { invalid(); } catch (FormatException) { return; }
            throw new Exception("Expected a WebRTC signaling failure.");
        }
        var offer = LanRtcCode.Offer(true, host, host, Sdp(host));
        var copied = LanRtcCode.Read(offer.Value, LanSignal.Invite);
        var answer = copied.Reply(client, Sdp(client));
        var accepted = LanRtcCode.Read(answer.Value, LanSignal.Reply);
        Require(offer.Verification(accepted) == copied.Verification(answer), "Confirmation did not match.");
        var request = LanRtcCode.Offer(false, client, host, Sdp(client));
        var returned = LanRtcCode.Read(request.Value, LanSignal.Request).Reply(host, Sdp(host));
        request.Match(LanRtcCode.Read(returned.Value, LanSignal.Reply));
        Reject(() => request.Match(accepted));
        Reject(() => offer.Match(returned));
        Reject(() => request.Reply(client, Sdp(host)));
        Reject(() => LanRtcCode.Read(offer.Value, LanSignal.Request));
        Reject(() => LanRtcCode.Read(offer.Value.Replace(offer.Expires.ToUnixTimeSeconds().ToString(), "1"), LanSignal.Invite));
        Reject(() => LanRtcCode.Read(offer.Value.Replace("10.20.0.5", "203.0.113.9"), LanSignal.Invite));
        Reject(() => LanRtcCode.Offer(true, host, host, Sdp(host) + "m=audio 9 RTP/AVP 0\r\n"));
        Reject(() => LanRtcCode.Offer(true, host, host, Sdp(host).Replace("typ host", "typ relay")));
        Reject(() => LanRtcCode.Offer(true, host, host, Sdp(host).Replace("10.20.0.5", "8.8.8.8")));
        Reject(() => LanRtcCode.Read(new string('x', LanRtcCode.Limit + 1), LanSignal.Request));
        Require(!offer.ToString()!.Contains(offer.Value), "Code in diagnostic text.");
        Console.WriteLine("PASS invite/request, reply binding, expiry, wrong address, media, public and relay rejection");
    }

    private static int LanRtcTrial()
    {
        Control.CheckForIllegalCrossThreadCalls = true;
        using var owner = new Form { ShowInTaskbar = false };
        int result = 1;
        owner.Shown += async (_, _) =>
        {
            try
            {
                CheckLanCodes();
                using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(115));
                if (Environment.UserName == "WDAGUtilityAccount")
                {
                    string? fixedRuntime = Environment.GetEnvironmentVariable("WEBVIEW2_BROWSER_EXECUTABLE_FOLDER");
                    foreach (string? path in new[] { null, fixedRuntime }.Distinct())
                    {
                        try
                        {
                            var version = Microsoft.Web.WebView2.Core.CoreWebView2Environment.GetAvailableBrowserVersionString(path);
                            Console.WriteLine($"Sandbox WebView2 explicit={path is not null}: {version}");
                        }
                        catch (Exception ex)
                        {
                            Console.WriteLine($"Sandbox WebView2 explicit={path is not null}: {ex.GetBaseException().HResult:X8}");
                        }
                    }
                }
                // Exercise the transport first so runtime errors retain their original HRESULT.
                await RunLanDataChannel(owner, guard.Token);
                await CheckWebRtcRequestPanel(guard.Token);
                await CheckWebRtcRefusal(owner, guard.Token);
                result = 0;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"{ex.GetType().Name} {ex.Message}");
                for (Exception? inner = ex; inner is not null; inner = inner.InnerException)
                    Console.Error.WriteLine($"{inner.GetType().Name} 0x{inner.HResult:X8} {inner.TargetSite?.Name}");
                Console.Error.WriteLine(ex.StackTrace);
            }
            finally { owner.Close(); }
        };
        Application.Run(owner);
        return result;
    }


    private static async Task CheckWebRtcRequestPanel(CancellationToken token)
    {
        // Creating a request gathers only local ICE candidates. No remote description is applied.
        string other = new[] { "10.102.103.99", "172.23.25.127", "192.168.0.90" }
            .First(ip => !LanInvitation.Addresses().Contains(IPAddress.Parse(ip)));
        using var viewer = new LanViewerWindow(new Profile { Host = other, Name = "QA" }, null, webRtc: true);
        viewer.Show();
        var panel = ControlOf<LanRtcExchange>(viewer);
        var outgoing = ControlOf<TextBox>(panel, x => x.ReadOnly);
        var incoming = ControlOf<TextBox>(panel, x => !x.ReadOnly);
        while (!viewer.Finished && outgoing.TextLength == 0) await Task.Delay(40, token);
        Require(!viewer.Finished, "WebRTC request panel failed before sending a request.");
        var offer = LanRtcCode.Read(outgoing.Text, LanSignal.Request);
        Require(offer.Host.ToString() == other && panel.Visible && incoming.Visible && outgoing.Visible,
            "Missing request or reply field.");
        foreach (var size in new[] { viewer.Size, viewer.MinimumSize })
        {
            viewer.Size = size;
            await Task.Delay(110, token);
            foreach (Control item in Children(panel).Where(c => c.Visible && c is TextBox or Button))
            {
                var bounds = viewer.RectangleToClient(item.RectangleToScreen(item.ClientRectangle));
                Require(bounds.Width >= 50 && bounds.Height >= 16 && viewer.ClientRectangle.Contains(bounds),
                    $"Clipped {item.GetType().Name} {bounds} in {viewer.ClientSize}.");
            }
        }
        string request = outgoing.Text;
        incoming.Text = request;
        ButtonNamed(panel, "応答を適用").PerformClick();
        Require(!viewer.Sharing && !viewer.Finished && outgoing.Text == request &&
            ControlOf<Label>(panel, l => l.AccessibleName == "コード交換の状態").Text.Contains("応答コード"),
            "Pasting an offer as a reply must permit correction.");
        viewer.Close();
        while (!viewer.Finished) await Task.Delay(40, token);
        Require(viewer.IsDisposed && !viewer.Sharing, "Request panel did not close.");
        Console.WriteLine("PASS WebRTC request panel, minimum width, invalid reply and cancellation");
    }

    private static async Task CheckWebRtcRefusal(Form owner, CancellationToken token)
    {
        using var first = new LanRtcStream();
        using var second = new LanRtcStream();
        var address = LanInvitation.Addresses().First();
        var request = LanRtcCode.Offer(true, address, address, await first.DescribeAsync(owner, null, token));
        string answer = await second.DescribeAsync(owner, request.Description, token);
        await Task.WhenAll(first.ConnectAsync(answer, token, request.Expires), second.ConnectAsync(null, token, request.Expires));
        using var viewer = new LanSession(first);
        bool captured = false, input = false, displayed = false;
        Task viewing = viewer.ViewAsync((_, _) => displayed = true, token);
        using (var host = new LanSession(second))
        {
            await host.PublishAsync(Task.FromResult(LanPermission.Denied), _ =>
            {
                captured = true;
                return Task.FromResult(new byte[64]);
            }, _ => input = true, token);
        }
        try
        {
            await viewing.WaitAsync(TimeSpan.FromSeconds(14), token);
            throw new Exception("Declined request was accepted.");
        }
        catch (InvalidOperationException ex) when (ex.Message.StartsWith("共有が承認されなかった"))
        {
            Console.WriteLine("PASS explicit WebRTC refusal received before close");
        }
        catch (EndOfStreamException)
        {
            Console.WriteLine("PASS refused WebRTC link closed before a frame");
        }
        Require(!captured && !displayed && !input && !viewer.CanControl, "Refused viewer accessed the desktop.");
    }

    private static async Task RunLanDataChannel(Form owner, CancellationToken cancel, string? guestFolder = null)
    {
        // Exercise the real browser transport on this computer with synthetic payloads.
        // Self-connection through the production address and invitation dialog remains forbidden.
        using var a = new LanRtcStream();
        using var b = new LanRtcStream();
        var ip = LanInvitation.Addresses().First();
        string first = await a.DescribeAsync(owner, null, cancel);
        Console.WriteLine($"Local offers origin candidates={first.Split("a=candidate:").Length - 1}, mDNS={first.Contains(".local")}");
        var offer = LanRtcCode.Offer(true, ip, ip, first);
        string second = await b.DescribeAsync(owner, offer.Description, cancel);
        var peer = LanRtcCode.Offer(true, ip, ip, second);
        Task responder = b.ConnectAsync(null, cancel, offer.Expires);
        if (Environment.GetEnvironmentVariable("RDP_LAN_SLOW_REPLY") == "1")
        {
            await Task.Delay(TimeSpan.FromSeconds(40), cancel);
            Require(!responder.IsFaulted && !responder.IsCanceled, "WebRTC disconnected during the manual reply.");
            Console.WriteLine("WAIT delayed answer by 40s");
        }
        await Task.WhenAll(a.ConnectAsync(peer.Description, cancel, offer.Expires), responder);
        Console.WriteLine("PASS WebView2 RTCDataChannel open (same Windows desktop)");
        byte[] sent = RandomNumberGenerator.GetBytes(420013);
        var received = new byte[sent.Length];
        await Task.WhenAll(a.WriteAsync(sent, cancel).AsTask(), b.ReadExactlyAsync(received, cancel).AsTask());
        Require(received.AsSpan().SequenceEqual(sent), "Data channel contents differ.");
        Console.WriteLine("PASS 420013 binary bytes split and reassembled");

        using var host = new LanSession(a);
        using var viewer = new LanSession(b);
        if (guestFolder is not null)
        {
            await CheckRtcInput(host, viewer, guestFolder, cancel);
            return;
        }
        var decision = new TaskCompletionSource<LanPermission>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pressed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int captured = 0, applied = 0;
        var view = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var grant = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var revoke = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var live = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        Task sharing = host.PublishAsync(decision.Task, _ =>
        {
            captured++;
            return Task.FromResult(sent);
        }, input =>
        {
            Require(input.Kind == LanEvent.KeyDown && input.Value == 0x1e, "Wrong command.");
            applied++;
            pressed.TrySetResult();
        }, live.Token);
        Task watching = viewer.ViewAsync((pixels, control) =>
        {
            if (viewer.Paused)
            {
                Require(!control && pixels.Length == 0, "Protected desktop leaked an image.");
                return;
            }
            Require(pixels.AsSpan().SequenceEqual(sent), "Image bytes changed.");
            if (control) grant.TrySetResult();
            else if (grant.Task.IsCompleted) revoke.TrySetResult();
            else view.TrySetResult();
        }, live.Token);
        await Task.Delay(170, cancel);
        Require(captured == 0 && !viewer.Send(new(LanEvent.KeyDown, 0x1e)), "Access before approval.");
        decision.SetResult(LanPermission.View);
        await view.Task.WaitAsync(TimeSpan.FromSeconds(7), cancel);
        Require(!viewer.Send(new(LanEvent.KeyDown, 0x1e)), "Read only.");
        host.Grant(true);
        await grant.Task.WaitAsync(TimeSpan.FromSeconds(7), cancel);
        Require(viewer.Send(new(LanEvent.KeyDown, 0x1e)), "Input blocked.");
        await pressed.Task.WaitAsync(TimeSpan.FromSeconds(7), cancel);
        Require(host.EnhancedViewer && viewer.EnhancedHost, "WebRTC extensions not negotiated.");
        int moved = 0;
        host.BarMoveRequested += () => moved++;
        Require(viewer.RequestBarMove(), "WebRTC move request refused.");
        while (moved != 1) await Task.Delay(10, cancel);
        host.SetPaused(true);
        while (!viewer.Paused) await Task.Delay(10, cancel);
        Require(!viewer.CanControl && !viewer.RequestBarMove() && !viewer.Send(new(LanEvent.KeyDown, 0x1e)),
            "WebRTC input on protected screen.");
        await Task.Delay(TimeSpan.FromSeconds(13), cancel);
        Require(!sharing.IsCompleted && !watching.IsCompleted && viewer.Paused, "Idle timeout while protected.");
        host.SetPaused(false);
        while (!viewer.CanControl) await Task.Delay(10, cancel);
        Require(applied == 1 && !viewer.Paused, "Unexpected WebRTC replay.");
        Console.WriteLine("PASS bar move and 13s simulated protection with no video/input, same WebRTC channel resumed");
        host.Grant(false);
        await revoke.Task.WaitAsync(TimeSpan.FromSeconds(7), cancel);
        Require(!viewer.Send(new(LanEvent.KeyDown, 0x1e)) && applied == 1, "Revoked input.");
        live.Cancel();
        await Task.WhenAll(sharing, watching).WaitAsync(TimeSpan.FromSeconds(6)).ConfigureAwait(
            ConfigureAwaitOptions.ContinueOnCapturedContext | ConfigureAwaitOptions.SuppressThrowing);
        Require(sharing.IsCompleted && watching.IsCompleted && !viewer.CanControl && !host.CanControl, "Lingering connection.");
        Console.WriteLine("PASS no capture until grant, read only, input, revocation and closure on real WebRTC");
    }
}
