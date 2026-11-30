using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace RdpManager.Core;

public sealed record ConnectionDiagnosticsResult(string NameResolution, string Ping, string Tcp);

public static class ConnectionDiagnostics
{
    public static async Task<ConnectionDiagnosticsResult> CheckAsync(Profile target, CancellationToken cancellationToken)
    {
        target.Validate();
        var (host, port) = target.ProbeEndpoint;
        bool directAddress = IPAddress.TryParse(host, out IPAddress? parsed);
        IPAddress[] addresses;
        using var lookup = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        lookup.CancelAfter(TimeSpan.FromSeconds(3));
        try
        {
            addresses = parsed is null ? await Dns.GetHostAddressesAsync(host, lookup.Token).ConfigureAwait(false) : [parsed];
        }
        catch (SocketException)
        {
            return new("名前を解決できません", "未実施", "未実施");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new("名前解決がタイムアウトしました", "未実施", "未実施");
        }
        if (addresses.Length == 0)
            return new("IPアドレスが見つかりません", "未実施", "未実施");

        var ping = CheckPingAsync(addresses, cancellationToken);
        var tcp = CheckTcpAsync(addresses, port, cancellationToken);
        await Task.WhenAll(ping, tcp).ConfigureAwait(false);
        string resolution = directAddress ? $"直接指定　{addresses[0]}" : string.Join(", ", addresses.Select(address => address.ToString()));
        return new(resolution, await ping.ConfigureAwait(false), await tcp.ConfigureAwait(false));
    }

    private static async Task<string> CheckPingAsync(IPAddress[] addresses, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(3));
        using var client = new Ping();
        try
        {
            foreach (IPAddress address in addresses)
            {
                var reply = await client.SendPingAsync(address, TimeSpan.FromSeconds(1), cancellationToken: timeout.Token).ConfigureAwait(false);
                if (reply.Status == IPStatus.Success)
                    return $"応答あり　{reply.RoundtripTime} ms　{address}";
            }
            return "応答なし";
        }
        catch (PingException)
        {
            return "Pingを実行できません";
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return "タイムアウト";
        }
    }

    private static async Task<string> CheckTcpAsync(IPAddress[] addresses, int port, CancellationToken cancellationToken)
    {
        using var client = new TcpClient();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(3));
        try
        {
            await client.ConnectAsync(addresses, port, timeout.Token).ConfigureAwait(false);
            return $"到達可能　TCP {port}";
        }
        catch (SocketException ex) when (ex.SocketErrorCode == SocketError.ConnectionRefused)
        {
            return $"接続を拒否されました　TCP {port}";
        }
        catch (SocketException)
        {
            return $"到達できません　TCP {port}";
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return $"タイムアウト　TCP {port}";
        }
    }
}
