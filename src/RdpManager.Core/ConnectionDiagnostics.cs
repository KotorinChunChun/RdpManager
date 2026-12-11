using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace RdpManager.Core;

public sealed record ConnectionDiagnosticsResult(string NameResolution, string Ping, string Tcp,
    string Addresses = "", long? PingMilliseconds = null, bool TcpReachable = false);

public static class ConnectionDiagnostics
{
    public static Task<ConnectionDiagnosticsResult> CheckAsync(Profile target, CancellationToken cancellationToken)
    {
        target.Validate();
        var (host, port) = target.ProbeEndpoint;
        return ObserveAsync(host, port, TimeSpan.FromSeconds(3), cancellationToken);
    }

    public static async Task<ConnectionDiagnosticsResult> ObserveAsync(string host, int port, TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        bool directAddress = IPAddress.TryParse(host, out IPAddress? parsed);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout);
        IPAddress[] addresses;
        try
        {
            addresses = parsed is null ? await Dns.GetHostAddressesAsync(host, deadline.Token).ConfigureAwait(false) : [parsed];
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

        var pingTask = CheckPingAsync(addresses, timeout, cancellationToken);
        var tcpTask = CheckTcpAsync(addresses, port, timeout, cancellationToken);
        await Task.WhenAll(pingTask, tcpTask).ConfigureAwait(false);
        var ping = await pingTask.ConfigureAwait(false);
        var tcp = await tcpTask.ConfigureAwait(false);
        string resolved = string.Join(", ", addresses.OrderBy(address => address.AddressFamily != AddressFamily.InterNetwork)
            .Select(address => address.ToString()));
        return new(directAddress ? $"直接指定　{resolved}" : resolved, ping.Result, tcp.Result,
            resolved, ping.Milliseconds, tcp.Reachable);
    }

    private static async Task<(string Result, long? Milliseconds)> CheckPingAsync(IPAddress[] addresses, TimeSpan limit,
        CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(limit);
        using var client = new Ping();
        foreach (IPAddress address in addresses)
        {
            try
            {
                var reply = await client.SendPingAsync(address, TimeSpan.FromSeconds(1),
                    cancellationToken: timeout.Token).ConfigureAwait(false);
                if (reply.Status == IPStatus.Success)
                    return ($"応答あり　{reply.RoundtripTime} ms　{address}", reply.RoundtripTime);
            }
            catch (PingException) when (addresses.Length > 1) { }
            catch (PingException) { return ("Pingを実行できません", null); }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                return ("タイムアウト", null);
            }
        }
        return ("応答なし", null);
    }

    private static async Task<(string Result, bool Reachable)> CheckTcpAsync(IPAddress[] addresses, int port, TimeSpan limit,
        CancellationToken cancellationToken)
    {
        using var client = new TcpClient();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(limit);
        try
        {
            await client.ConnectAsync(addresses, port, timeout.Token).ConfigureAwait(false);
            return ($"到達可能　TCP {port}", true);
        }
        catch (SocketException ex) when (ex.SocketErrorCode == SocketError.ConnectionRefused)
        {
            return ($"接続を拒否されました　TCP {port}", false);
        }
        catch (SocketException)
        {
            return ($"到達できません　TCP {port}", false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return ($"タイムアウト　TCP {port}", false);
        }
    }
}
