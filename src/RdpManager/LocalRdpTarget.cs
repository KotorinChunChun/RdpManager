using System.Net;
using System.Net.NetworkInformation;
using Microsoft.Win32;
using RdpManager.Core;

namespace RdpManager;

internal sealed class LocalRdpTarget
{
    internal const string Message = "この接続先は現在使用中のPCです";
    private readonly HashSet<string> _names = new(StringComparer.OrdinalIgnoreCase) { "localhost", Environment.MachineName };
    private readonly HashSet<IPAddress> _addresses = [];
    private readonly int _port = 3389;

    internal LocalRdpTarget()
    {
        try
        {
            if (Registry.GetValue(@"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Control\Terminal Server\WinStations\RDP-Tcp",
                    "PortNumber", null) is int port and > 0 and <= 65535)
                _port = port;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
        try
        {
            var ip = IPGlobalProperties.GetIPGlobalProperties();
            _names.Add(ip.HostName);
            if (ip.DomainName.Length > 0) _names.Add($"{ip.HostName}.{ip.DomainName}");
            foreach (var adapter in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (adapter.OperationalStatus != OperationalStatus.Up) continue;
                try
                {
                    foreach (var item in adapter.GetIPProperties().UnicastAddresses)
                        _addresses.Add(item.Address);
                }
                catch (NetworkInformationException) { }
            }
        }
        catch (NetworkInformationException) { }
    }

    internal bool Matches(Profile profile, string? resolved = null)
    {
        // A gateway resolves on another network. A different port can be a forwarded service.
        if (profile.GatewayHost.Length != 0 || profile.Port != _port) return false;
        string host = profile.Host.Trim().TrimEnd('.');
        if (host.Length == 0) return false;
        if (_names.Contains(host)) return true;
        if (IPAddress.TryParse(host, out var literal)) return Local(literal);
        if (string.IsNullOrWhiteSpace(resolved)) return false;
        var addresses = resolved.Split(',', StringSplitOptions.TrimEntries);
        return addresses.All(value => IPAddress.TryParse(value, out var address) && Local(address));
    }

    private bool Local(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        return IPAddress.IsLoopback(address) || _addresses.Contains(address);
    }
}
