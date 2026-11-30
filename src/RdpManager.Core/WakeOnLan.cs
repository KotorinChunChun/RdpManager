using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace RdpManager.Core;

public static class WakeOnLan
{
    public static byte[] CreatePacket(string mac)
    {
        if (!PhysicalAddress.TryParse(mac, out var parsed) || parsed.GetAddressBytes() is not { Length: 6 } address ||
            (address[0] & 1) != 0 || address.All(value => value == 0))
            throw new InvalidDataException("起動するPCのMACアドレスを6バイトで入力してください（例　00-11-22-33-44-55）。");
        var packet = new byte[6 + address.Length * 16];
        packet.AsSpan(0, 6).Fill(0xff);
        for (int offset = 6; offset < packet.Length; offset += address.Length)
            address.CopyTo(packet, offset);
        return packet;
    }

    public static IPEndPoint GetDestination(string value)
    {
        if (value.Length == 0)
            return new(IPAddress.Broadcast, 9);
        if (!IPAddress.TryParse(value, out var ip) || ip.AddressFamily != AddressFamily.InterNetwork ||
            ip.Equals(IPAddress.Any) || ip.GetAddressBytes()[0] is >= 224 and < 240)
            throw new InvalidDataException("Wake-on-LAN の送信先にはIPv4アドレスを入力してください。");
        return new(ip, 9);
    }

    public static async Task SendAsync(string mac, string destination, CancellationToken cancellation)
    {
        using var udp = new UdpClient(AddressFamily.InterNetwork) { EnableBroadcast = true };
        await udp.SendAsync(CreatePacket(mac), GetDestination(destination), cancellation).ConfigureAwait(false);
    }
}
