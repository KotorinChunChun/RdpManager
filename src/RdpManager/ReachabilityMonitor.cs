using System.Net;
using System.Net.Sockets;
using RdpManager.Core;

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

internal sealed record ProbeLog(DateTimeOffset Time, ConnectionDiagnosticsResult Result, bool Retry);

internal sealed class ReachabilityMonitor : IDisposable
{
    private const int MaximumConcurrentProbes = 16;
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(1);
    private readonly object _gate = new();
    private static readonly TimeSpan ObservationTimeout = TimeSpan.FromMilliseconds(1500);
    private static readonly TimeSpan QuickRetryDelay = TimeSpan.FromSeconds(1);
    private readonly Dictionary<(string Host, int Port), ConnectionDiagnosticsResult> _states = [];
    private readonly Dictionary<(string Host, int Port), Queue<ProbeLog>> _log = [];
    private readonly CancellationTokenSource _stop = new();
    private bool _refreshing;
    private bool _disposed;
    private bool _cancellationCompleted;

    internal Reachability Get(string host, int port) => GetResult((host, port))?.TcpReachable switch
    {
        true => Reachability.Reachable,
        false => Reachability.Unreachable,
        _ => Reachability.Unknown
    };

    internal ConnectionDiagnosticsResult? GetResult((string Host, int Port) endpoint)
    {
        lock (_gate)
            return _states.GetValueOrDefault(Normalize(endpoint));
    }

    internal ProbeLog[] GetLog((string Host, int Port) endpoint)
    {
        lock (_gate)
            return _log.GetValueOrDefault(Normalize(endpoint))?.ToArray() ?? [];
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
            {
                _states.Remove(endpoint);
                _log.Remove(endpoint);
            }
        }

        try
        {
            await Parallel.ForEachAsync(targets,
                new ParallelOptions { MaxDegreeOfParallelism = MaximumConcurrentProbes, CancellationToken = stopToken },
                async (endpoint, cancellationToken) =>
                {
                    bool wasReachable = GetResult(endpoint)?.TcpReachable == true;
                    var result = await ObserveAsync(endpoint, retry: false, cancellationToken).ConfigureAwait(false);
                    if (wasReachable && !result.TcpReachable)
                    {
                        await Task.Delay(QuickRetryDelay, cancellationToken).ConfigureAwait(false);
                        result = await ObserveAsync(endpoint, retry: true, cancellationToken).ConfigureAwait(false);
                    }
                    lock (_gate)
                        if (!_disposed) _states[endpoint] = result;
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
            _log.Clear();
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

    private async Task<ConnectionDiagnosticsResult> ObserveAsync((string Host, int Port) endpoint, bool retry,
        CancellationToken cancellationToken)
    {
        var result = await ConnectionDiagnostics.ObserveAsync(endpoint.Host, endpoint.Port, ObservationTimeout, cancellationToken)
            .ConfigureAwait(false);
        lock (_gate)
        {
            if (_disposed) return result;
            if (!_log.TryGetValue(endpoint, out var items)) _log.Add(endpoint, items = new());
            if (items.Count == 24) items.Dequeue();
            items.Enqueue(new(DateTimeOffset.Now, result, retry));
        }
        return result;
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
