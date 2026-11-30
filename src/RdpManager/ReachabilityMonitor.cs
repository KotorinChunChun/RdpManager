using System.Net;
using System.Net.Sockets;

namespace RdpManager;

internal enum Reachability
{
    Unknown,
    Reachable,
    Unreachable
}

internal static class ConnectionBorder
{
    internal static Color Get(bool connected, Reachability reachability) =>
        connected ? Color.ForestGreen : reachability == Reachability.Unreachable ? Color.Firebrick : Color.Empty;
}

internal sealed class ReachabilityMonitor : IDisposable
{
    private const int MaximumConcurrentProbes = 16;
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(1);
    private readonly object _gate = new();
    private readonly Dictionary<(string Host, int Port), Reachability> _states = [];
    private readonly CancellationTokenSource _stop = new();
    private bool _refreshing;
    private bool _disposed;
    private bool _cancellationCompleted;

    internal Reachability Get(string host, int port)
    {
        lock (_gate)
        {
            return _states.GetValueOrDefault(Normalize((host, port)));
        }
    }

    internal async Task RefreshAsync(IEnumerable<(string Host, int Port)> endpoints)
    {
        var targets = endpoints.Where(endpoint => !string.IsNullOrWhiteSpace(endpoint.Host) && endpoint.Port is > 0 and <= 65535)
            .Select(Normalize).ToHashSet();
        CancellationToken stopToken;
        lock (_gate)
        {
            if (_disposed || _refreshing)
                return;

            _refreshing = true;
            stopToken = _stop.Token;
            foreach (var endpoint in _states.Keys.Where(endpoint => !targets.Contains(endpoint)).ToArray())
                _states.Remove(endpoint);
        }

        try
        {
            await Parallel.ForEachAsync(targets,
                new ParallelOptions { MaxDegreeOfParallelism = MaximumConcurrentProbes, CancellationToken = stopToken },
                async (endpoint, cancellationToken) =>
                {
                    Reachability state = await ProbeAsync(endpoint, cancellationToken).ConfigureAwait(false);
                    lock (_gate)
                    {
                        if (!_disposed)
                            _states[endpoint] = state;
                    }
                }).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stopToken.IsCancellationRequested)
        {
            // The application is closing.
        }
        finally
        {
            lock (_gate)
            {
                _refreshing = false;
                if (_cancellationCompleted)
                    _stop.Dispose();
            }
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;
            _states.Clear();
        }
        try
        {
            _stop.Cancel();
        }
        finally
        {
            lock (_gate)
            {
                _cancellationCompleted = true;
                if (!_refreshing)
                    _stop.Dispose();
            }
        }
    }

    private static (string Host, int Port) Normalize((string Host, int Port) endpoint)
    {
        string name = endpoint.Host.Trim();
        string host = IPAddress.TryParse(name, out var address) ? address.ToString() : name.ToUpperInvariant();
        return (host, endpoint.Port);
    }

    internal static async Task<Reachability> ProbeAsync((string Host, int Port) endpoint, CancellationToken cancellationToken)
    {
        using var client = new TcpClient();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(ProbeTimeout);
        try
        {
            await client.ConnectAsync(endpoint.Host, endpoint.Port, timeout.Token).ConfigureAwait(false);
            return Reachability.Reachable;
        }
        catch (Exception exception) when (exception is SocketException or ArgumentException)
        {
            return Reachability.Unreachable;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return Reachability.Unreachable;
        }
    }
}
