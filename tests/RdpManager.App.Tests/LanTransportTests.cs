using System.Net;
using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using RdpManager.Sharing;

internal static partial class Program
{
    private static void CheckLanTransport()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(24));
        var execution = VerifyLanTransportAsync(guard.Token);
        While(() => !execution.IsCompleted, 26000);
        Require(execution.IsCompleted, "LAN tests did not finish.");
        execution.GetAwaiter().GetResult();
    }

    private static async Task VerifyLanTransportAsync(CancellationToken cancel)
    {
        foreach (string ip in new[] { "0.0.0.0", "8.8.8.8", "127.0.0.1", "172.15.10.1", "172.32.0.1", "ff02::1", "224.0.0.1" })
            Require(!LanInvitation.IsLan(IPAddress.Parse(ip)), "Non-LAN address allowed.");
        foreach (string ip in new[] { "10.0.0.1", "192.168.1.1", "172.16.1.1", "172.31.1.1", "169.254.8.1" })
            Require(LanInvitation.IsLan(IPAddress.Parse(ip)), "LAN address rejected.");

        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=fixture", key, HashAlgorithmName.SHA256);
        using var other = request.CreateSelfSigned(DateTimeOffset.Now.AddMinutes(-1), DateTimeOffset.Now.AddHours(1));
        var valid = new LanInvitation(new IPEndPoint(IPAddress.Parse("192.168.1.99"), 41005), other);
        var decoded = LanInvitation.Parse("  " + valid.Code + "\r\n");
        Require(valid.Endpoint.Equals(decoded.Endpoint) && decoded.Secret.Span.SequenceEqual(valid.Secret.Span),
            "Invitation did not round trip.");
        await decoded.CheckTargetAsync("192.168.1.99", cancel);
        bool blocked = false;
        try { await decoded.CheckTargetAsync("192.168.1.98", cancel); }
        catch (InvalidOperationException) { blocked = true; }
        Require(blocked && !valid.ToString()!.Contains(valid.Code), "Target mismatch accepted or invitation disclosed.");
        if (LanInvitation.Addresses().FirstOrDefault() is { } local)
        {
            var self = new LanInvitation(new IPEndPoint(local, 60000), other);
            bool stopped = false;
            try { await self.CheckTargetAsync(local.ToString(), cancel); }
            catch (InvalidOperationException) { stopped = true; }
            Require(stopped, "LAN self target was accepted.");
        }
        using var listener = new LanListener(IPAddress.Loopback);
        foreach (string value in new[] { "", "RDM1-", valid.Code[1..], listener.Invitation.Code,
            new LanInvitation(new IPEndPoint(IPAddress.Parse("192.168.1.99"), 80), other).Code,
            new LanInvitation(new IPEndPoint(IPAddress.Parse("192.0.2.8"), 41005), other).Code })
        {
            bool invalid = false;
            try { LanInvitation.Parse(value); }
            catch (FormatException) { invalid = true; }
            Require(invalid, "Invalid invitation was accepted.");
        }

        var accept = listener.AcceptAsync(cancel);
        var mismatch = new LanInvitation(listener.Invitation.Endpoint, other);
        bool failed = false;
        try { using var unused = await mismatch.ConnectAsync(cancel); }
        catch (AuthenticationException) { failed = true; }
        Require(failed && !accept.IsCompleted, "TLS server pin mismatch was accepted.");
        var wrong = listener.Invitation.Secret.ToArray();
        wrong[0] ^= 1;
        using (var peer = new System.Net.Sockets.TcpClient())
        {
            await peer.ConnectAsync(listener.Invitation.Endpoint, cancel);
            using var tls = new SslStream(peer.GetStream(), false, (_, cert, _, _) =>
                cert != null && cert.GetCertHash(HashAlgorithmName.SHA256).SequenceEqual(
                    Convert.FromBase64String(listener.Invitation.Code[5..].Replace('-', '+').Replace('_', '/'))[6..38]));
            await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = "localhost" }, cancel);
            await tls.WriteAsync(wrong, cancel);
            Require(await tls.ReadAsync(new byte[1], cancel) == 0 && !accept.IsCompleted, "Wrong token reached approval.");
        }
        using var clientStream = await listener.Invitation.ConnectAsync(cancel);
        var (serverStream, ipAddress) = await accept;
        using var host = new LanSession(serverStream);
        using var viewer = new LanSession(clientStream);
        Require(serverStream.IsEncrypted && serverStream.IsSigned && clientStream.IsEncrypted && IPAddress.IsLoopback(ipAddress),
            "LAN transport must be authenticated and encrypted.");
        bool reused = false;
        try { await listener.AcceptAsync(cancel); }
        catch (InvalidOperationException) { reused = true; }
        Require(reused, "Invitation was reusable.");
        Console.WriteLine("PASS private addresses, invitation, expected host, TLS pin, token and one-time acceptance");

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        var answer = new TaskCompletionSource<LanPermission>(TaskCreationOptions.RunContinuationsAsynchronously);
        var captured = 0;
        var shown = 0;
        var received = new List<LanInput>();
        var released = 0;
        host.ReleaseInput += () => released++;
        Task<byte[]> Picture(CancellationToken _) { captured++; return Task.FromResult<byte[]>([8, 9, 10]); }
        Task publish = host.PublishAsync(answer.Task, Picture, received.Add, stop.Token);
        Task view = viewer.ViewAsync((bytes, _) =>
        {
            Require(viewer.Paused ? bytes.Length == 0 : bytes.SequenceEqual(new byte[] { 8, 9, 10 }), "Payload mismatch.");
            shown++;
        }, stop.Token);
        await Task.Delay(150, cancel);
        var press = new LanInput(LanEvent.KeyDown, 0x1e);
        Require(shown == 0 && captured == 0 && !viewer.Send(press), "Disclosure before approval.");
        answer.SetResult(LanPermission.View);
        await Until(() => shown > 0);
        Require(!viewer.Send(press) && received.Count == 0, "Read-only client took control.");
        await Task.Delay(420, cancel);
        Require(captured >= 2 && shown == 1, "Unchanged desktop was sent continuously.");
        await Until(() => shown >= 2);
        Console.WriteLine("PASS idle frame suppression and heartbeat");
        host.Grant(true);
        await Until(() => viewer.CanControl);
        Require(!viewer.Send(new LanInput(LanEvent.Down, 9)) && !viewer.Send(new LanInput(LanEvent.KeyDown, 700)),
            "Invalid input allowed.");
        Require(viewer.Send(press), "Approved input rejected.");
        await Until(() => received.Count == 1);
        Require(received.Single() == press, "Key changed.");
        int before = released;
        host.Grant(false);
        Require(released > before && !host.CanControl, "Did not release held keys.");
        viewer.Send(press);
        host.Grant(true);
        int index = shown;
        await Until(() => shown > index && viewer.CanControl);
        Require(received.Count == 1 && viewer.CanControl, "Old grant replayed after renewal.");
        host.Grant(false);
        await Until(() => !viewer.CanControl);
        Require(!viewer.Send(press), "Revocation not visible.");
        Require(viewer.EnhancedHost && host.EnhancedViewer && !viewer.RequestBarMove(), "Feature or access mismatch.");
        int moves = 0;
        host.BarMoveRequested += () => moves++;
        host.Grant(true);
        await Until(() => viewer.CanControl);
        Require(viewer.RequestBarMove(), "Bar move refused.");
        await Until(() => moves == 1);
        Require(received.Count == 1, "Control message became desktop input.");
        foreach (int code in new[] { 0xe05b, 0xe05c })
        {
            int start = received.Count;
            Require(viewer.Send(new(LanEvent.KeyDown, code)) && viewer.Send(new(LanEvent.KeyUp, code)), "Win send failed.");
            await Until(() => received.Count == start + 2);
            Require(received[start] == new LanInput(LanEvent.KeyDown, code) &&
                received[start + 1] == new LanInput(LanEvent.KeyUp, code), "Win key pair changed.");
        }
        int applied = received.Count;
        int held = released;
        host.SetPaused(true);
        viewer.Send(press); // in flight under old permission
        await Until(() => viewer.Paused);
        Require(!viewer.Send(press) && !viewer.RequestBarMove() && !host.CanControl && host.ControlAllowed &&
            released > held, "Protected desktop accepted input.");
        host.SetPaused(false);
        await Until(() => viewer.CanControl);
        Require(received.Count == applied && !viewer.Paused && !publish.IsCompleted, "Stale keys replayed or reconnect.");
        host.SetPaused(true);
        await Until(() => viewer.Paused);
        host.Grant(false);
        host.SetPaused(false);
        await Until(() => !viewer.Paused);
        Require(!viewer.CanControl && !host.ControlAllowed, "Regranted despite revocation.");
        host.Grant(false, blocked: true);
        await Until(() => viewer.Blocked);
        Require(!viewer.CanControl && received.Count == applied, "Restricted input should be view only.");
        host.Grant(true);
        await Until(() => viewer.CanControl && !viewer.Blocked);
        Require(viewer.Send(press), "Manual regrant failed.");
        await Until(() => received.Count == applied + 1);
        Console.WriteLine("PASS TLS Win L/R, permitted bar movement only, protected desktop, resume, no replay, revocation and input restriction");
        stop.Cancel();
        try { await Task.WhenAll(publish, view); }
        catch (Exception e) when (e is OperationCanceledException or IOException or ObjectDisposedException) { }
        Require(!viewer.CanControl && !host.CanControl && received.Count == applied + 1, "Activity after shutdown.");
        Console.WriteLine("PASS no capture until approval, viewer-only, control, revocation, no stale input and shutdown");

        using var deny = new LanListener(IPAddress.Loopback);
        var pending = deny.AcceptAsync(cancel);
        using var guest = new LanSession(await deny.Invitation.ConnectAsync(cancel));
        using var refusing = new LanSession((await pending).Stream);
        int beforeDeny = captured;
        var end = refusing.PublishAsync(Task.FromResult(LanPermission.Denied), Picture, received.Add, cancel);
        bool refused = false;
        try { await guest.ViewAsync((_, _) => throw new Exception("Unexpected image."), cancel); }
        catch (InvalidOperationException) { refused = true; }
        await end;
        Require(refused && beforeDeny == captured, "Refusal failed.");

        using (var expired = new LanListener(IPAddress.Loopback, invitationLifetime: TimeSpan.FromMilliseconds(200)))
        {
            bool expiredAsExpected = false;
            try { using var unused = (await expired.AcceptAsync(cancel)).Stream; }
            catch (TimeoutException) { expiredAsExpected = true; }
            Require(expiredAsExpected, "Invitation expiry failed.");
        }
        using (var gone = new LanListener(IPAddress.Loopback))
        {
            var opening = gone.AcceptAsync(cancel);
            using var client = await gone.Invitation.ConnectAsync(cancel);
            using var server = new LanSession((await opening).Stream);
            var abandoned = new TaskCompletionSource<LanPermission>();
            Task requestTask = server.PublishAsync(abandoned.Task, Picture, received.Add, cancel);
            client.Dispose();
            bool closed = false;
            try { await requestTask.WaitAsync(TimeSpan.FromSeconds(3), cancel); }
            catch (IOException) { closed = true; }
            abandoned.SetResult(LanPermission.Control);
            Require(closed && !server.CanControl && beforeDeny == captured, "Abandoned approval was actionable.");
        }
        Console.WriteLine("PASS expired invitation and caller cancellation before local approval");
        string? previous = null;
        for (int i = 0; i < 2; i++)
        {
            using var direct = new LanListener(IPAddress.Loopback, requests: true);
            string? shownCode = null;
            Task<(SslStream Stream, IPAddress Peer)> waiting = direct.AcceptAsync(cancel);
            using var caller = await LanInvitation.OpenAsync(direct.Invitation.Endpoint, null, code => shownCode = code, cancel);
            using var recipient = (await waiting).Stream;
            Require(shownCode == direct.Invitation.Verification && shownCode != previous && caller.IsEncrypted,
                "Direct request failed to bind a fresh comparison to TLS.");
            previous = shownCode;
        }
        bool publicBlocked = false;
        try { using var unused = await LanInvitation.RequestAsync("192.0.2.5", _ => { }, cancel); }
        catch (InvalidOperationException) { publicBlocked = true; }
        Require(publicBlocked, "Non-LAN request was not blocked.");
        Console.WriteLine("PASS refusal, listener restart and per-request TLS verification code");
        async Task Until(Func<bool> condition)
        {
            while (!condition()) await Task.Delay(20, cancel);
        }
    }
}
