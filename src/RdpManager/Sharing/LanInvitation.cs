using System.Buffers.Binary;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace RdpManager.Sharing;

// No Windows credentials, discovery broadcasts, trusted-root installation or external relay.
// The invitation pins a fresh TLS certificate and contains a separate single-use access token.
internal sealed class LanInvitation
{
    private const string Prefix = "RDM1-";
    private const int Size = 4 + 2 + 32 + 16;
    private readonly byte[] _data;
    internal IPEndPoint Endpoint { get; }
    internal ReadOnlyMemory<byte> Secret => _data.AsMemory(38);
    internal string Code => Prefix + Convert.ToBase64String(_data).Replace('+', '-').Replace('/', '_');

    internal LanInvitation(IPEndPoint endpoint, X509Certificate2 certificate)
    {
        Endpoint = endpoint;
        _data = new byte[Size];
        endpoint.Address.GetAddressBytes().CopyTo(_data, 0);
        BinaryPrimitives.WriteUInt16BigEndian(_data.AsSpan(4), checked((ushort)endpoint.Port));
        certificate.GetCertHash(HashAlgorithmName.SHA256).CopyTo(_data, 6);
        RandomNumberGenerator.Fill(_data.AsSpan(38));
    }

    private LanInvitation(byte[] data)
    {
        _data = data;
        Endpoint = new(new IPAddress(data.AsSpan(0, 4)), BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(4)));
    }

    internal static LanInvitation Parse(string text)
    {
        string code = text.Trim();
        const string invalid = "招待コードを確認してください。接続先の「このPCを共有」で発行できます。";
        if (code.Length != Prefix.Length + 72 || !code.StartsWith(Prefix, StringComparison.Ordinal))
            throw new FormatException(invalid);
        byte[] data = new byte[Size];
        if (!Convert.TryFromBase64String(code[Prefix.Length..].Replace('-', '+').Replace('_', '/'), data, out int n) || n != Size)
            throw new FormatException(invalid);
        var invitation = new LanInvitation(data);
        if (invitation.Code != code || invitation.Endpoint.Port < 1024 || !IsLan(invitation.Endpoint.Address))
            throw new FormatException(invalid);
        return invitation;
    }

    internal static bool IsLan(IPAddress address) => address.GetAddressBytes() is
        [10, _, _, _] or [172, >= 16 and <= 31, _, _] or [192, 168, _, _] or [169, 254, _, _];

    internal static IPAddress[] Addresses() =>
        NetworkInterface.GetAllNetworkInterfaces().Where(n => n.OperationalStatus == OperationalStatus.Up)
            .SelectMany(n => n.GetIPProperties().UnicastAddresses)
            .Select(u => u.Address).Where(IsLan).Distinct().ToArray();

    // Direct requests have no invitation. Display a fresh TLS fingerprint at both ends.
    // The sharing user must compare it with the caller before permitting any screen data.
    internal const int RequestPort = 47654;
    internal string Verification => VerificationOf(_data.AsSpan(6, 32));

    private static string VerificationOf(ReadOnlySpan<byte> hash)
    {
        string hex = Convert.ToHexString(hash[..8]);
        return $"{hex[..4]}  {hex[4..8]}  {hex[8..12]}  {hex[12..]}";
    }

    internal async Task CheckTargetAsync(string host, CancellationToken cancel)
    {
        var addresses = await ResolveAsync(host, cancel);
        RequireOtherComputer(Endpoint.Address);
        if (!addresses.Contains(Endpoint.Address))
            throw new InvalidOperationException("招待されたPCと登録した接続先が一致しません。共有元で選んだLANアドレスを確認してください。");
    }

    // LAN sharing is direct and ignores the RDP port and RD Gateway.
    internal static void RequireOtherComputer(IPAddress address)
    {
        if (Addresses().Contains(address))
            throw new InvalidOperationException("この PC 自身の画面共有には接続できません。別の PC を選んでください。");
    }

    internal static async Task<IPAddress[]> ResolveAsync(string host, CancellationToken cancel)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        deadline.CancelAfter(TimeSpan.FromSeconds(8));
        return IPAddress.TryParse(host, out IPAddress? ip)
            ? [ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip]
            : await Dns.GetHostAddressesAsync(host, AddressFamily.InterNetwork, deadline.Token);
    }

    internal static async Task<SslStream> RequestAsync(string host, Action<string> compare, CancellationToken cancel)
    {
        var addresses = await ResolveAsync(host, cancel);
        var address = addresses.FirstOrDefault(IsLan) ??
            throw new InvalidOperationException("接続先にLAN内のIPv4アドレスがありません。PC名またはアドレスを確認してください。");
        RequireOtherComputer(address);
        return await OpenAsync(new IPEndPoint(address, RequestPort), null, compare, cancel);
    }

    internal Task<SslStream> ConnectAsync(CancellationToken cancel) => OpenAsync(Endpoint, this, null, cancel);

    internal static async Task<SslStream> OpenAsync(IPEndPoint remote, LanInvitation? invitation,
        Action<string>? compare, CancellationToken cancel)
    {
        if (!IsLan(remote.Address) && !remote.Address.Equals(IPAddress.Loopback))
            throw new InvalidOperationException("LAN内の接続先を指定してください。");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        deadline.CancelAfter(TimeSpan.FromSeconds(12));
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        SslStream? channel = null;
        try
        {
            await socket.ConnectAsync(remote, deadline.Token);
            var network = new NetworkStream(socket, ownsSocket: true);
            var pin = new byte[32];
            if (invitation is null)
            {
                // This is a public certificate hash, not a shared secret or a trusted identity.
                await network.ReadExactlyAsync(pin, deadline.Token);
            }
            else
                invitation._data.AsSpan(6, 32).CopyTo(pin);
            channel = new SslStream(network, false, (_, certificate, _, _) =>
                certificate is not null && CryptographicOperations.FixedTimeEquals(
                    certificate.GetCertHash(HashAlgorithmName.SHA256), pin));
            await channel.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = remote.Address.ToString(), AllowRenegotiation = false, AllowTlsResume = false,
                EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13
            }, deadline.Token);
            if (invitation is not null)
                await channel.WriteAsync(invitation.Secret, deadline.Token);
            else
            {
                await channel.WriteAsync("RDM1"u8.ToArray(), deadline.Token);
                compare!(VerificationOf(pin));
            }
            return channel;
        }
        catch
        {
            channel?.Dispose();
            socket.Dispose();
            throw;
        }
    }
}

internal sealed class LanListener : IDisposable
{
    private readonly TcpListener _listener;
    private readonly X509Certificate2 _certificate;
    private readonly CancellationTokenSource _expiry;
    private readonly bool _requests;
    private int _claimed;

    internal LanInvitation Invitation { get; }
    internal DateTimeOffset Expires { get; }

    internal LanListener(IPAddress address, bool requests = false, TimeSpan? invitationLifetime = null)
    {
        _requests = requests;
        TimeSpan duration = invitationLifetime ?? TimeSpan.FromMinutes(5);
        if (duration <= TimeSpan.Zero || duration > TimeSpan.FromMinutes(5))
            throw new ArgumentOutOfRangeException(nameof(invitationLifetime));
        if (!LanInvitation.IsLan(address) && !address.Equals(IPAddress.Loopback))
            throw new ArgumentException("待ち受けにはLANのIPv4アドレスを選択してください。");
        _listener = new TcpListener(address, requests ? LanInvitation.RequestPort : 0) { ExclusiveAddressUse = true };
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=RdpManager LAN", key, HashAlgorithmName.SHA256);
        var now = DateTimeOffset.UtcNow;
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
            new OidCollection { new("1.3.6.1.5.5.7.3.1") }, false));
        // Schannel requires an OS-backed key. Do not persist the certificate or add it to a trust store.
        using var ephemeral = request.CreateSelfSigned(now.AddMinutes(-2), now.AddHours(1));
        byte[] exported = ephemeral.Export(X509ContentType.Pkcs12);
        try { _certificate = X509CertificateLoader.LoadPkcs12(exported, null); }
        finally { CryptographicOperations.ZeroMemory(exported); }
        Expires = DateTimeOffset.Now + duration;
        _expiry = new CancellationTokenSource(requests ? Timeout.InfiniteTimeSpan : duration);
        try
        {
            _listener.Start(2);
            Invitation = new LanInvitation((IPEndPoint)_listener.LocalEndpoint, _certificate);
        }
        catch { Dispose(); throw; }
    }

    internal async Task<(SslStream Stream, IPAddress Peer)> AcceptAsync(CancellationToken cancel)
    {
        if (Interlocked.Exchange(ref _claimed, 1) != 0)
            throw new InvalidOperationException("この招待はすでに使用されています。");
        using var waiting = CancellationTokenSource.CreateLinkedTokenSource(cancel, _expiry.Token);
        try
        {
            while (true)
            {
                Socket socket = await _listener.AcceptSocketAsync(waiting.Token);
                bool accepted = false;
                SslStream? channel = null;
                try
                {
                    var peer = ((IPEndPoint)socket.RemoteEndPoint!).Address;
                    if (!LanInvitation.IsLan(peer) &&
                        !(Invitation.Endpoint.Address.Equals(IPAddress.Loopback) && peer.Equals(IPAddress.Loopback)))
                        continue;
                    socket.NoDelay = true;
                    var network = new NetworkStream(socket, ownsSocket: true);
                    channel = new SslStream(network);
                    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(waiting.Token);
                    deadline.CancelAfter(TimeSpan.FromSeconds(8));
                    if (_requests) await network.WriteAsync(_certificate.GetCertHash(HashAlgorithmName.SHA256), deadline.Token);
                    await channel.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                    {
                        ServerCertificate = _certificate, AllowRenegotiation = false, AllowTlsResume = false,
                        EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13
                    }, deadline.Token);
                    ReadOnlyMemory<byte> expected = _requests ? "RDM1"u8.ToArray() : Invitation.Secret;
                    byte[] proof = new byte[expected.Length];
                    await channel.ReadExactlyAsync(proof, deadline.Token);
                    if (!CryptographicOperations.FixedTimeEquals(expected.Span, proof))
                        continue;
                    waiting.Token.ThrowIfCancellationRequested();
                    accepted = true;
                    return (channel, peer);
                }
                catch (Exception e) when (!waiting.IsCancellationRequested &&
                    e is IOException or AuthenticationException or SocketException or OperationCanceledException)
                {
                    // A stale invitation or a failed handshake must not trigger an approval prompt.
                }
                finally
                {
                    if (!accepted)
                    {
                        channel?.Dispose();
                        socket.Dispose();
                    }
                }
            }
        }
        catch (OperationCanceledException) when (_expiry.IsCancellationRequested && !cancel.IsCancellationRequested)
        {
            throw new TimeoutException("招待は5分で期限切れになります。共有を開始し直してください。");
        }
        finally { _listener.Stop(); }
    }

    public void Dispose()
    {
        _listener.Stop();
        _certificate.Dispose();
        _expiry.Dispose();
    }
}
