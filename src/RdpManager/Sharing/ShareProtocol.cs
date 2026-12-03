using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace RdpManager.Sharing;

internal static class ShareProtocol
{
    internal const int CodeLimit = 65536;

    internal static string DecodeOffer(string code)
    {
        if (code.Length == 0 || code.Length > CodeLimit)
            throw new FormatException("申請コードの長さが無効です。");
        string sdp = Encoding.ASCII.GetString(Convert.FromBase64String(code));
        return LocalDescription(sdp);
    }

    internal static string EncodeAnswer(string description) =>
        Convert.ToBase64String(Encoding.ASCII.GetBytes(LocalDescription(description)));

    private static string LocalDescription(string sdp)
    {
        var lines = sdp.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (sdp.Length > CodeLimit * 3 / 4 || lines.Length < 3 || lines[0] != "v=0" ||
            lines.Count(line => line.StartsWith("m=video ", StringComparison.Ordinal)) != 1 ||
            lines.Count(line => line.StartsWith("m=application ", StringComparison.Ordinal)) != 1 ||
            lines.Count(line => line.StartsWith("m=", StringComparison.Ordinal)) != 2)
        {
            throw new FormatException("映像と操作用のWebRTC接続コードを入力してください。");
        }

        // Keep the ICE candidates in their original media sections.
        var local = lines.Where(line => !line.StartsWith("a=candidate:", StringComparison.OrdinalIgnoreCase) ||
            IsLocalCandidate(line)).ToList();
        if (!local.Any(line => line.StartsWith("a=candidate:", StringComparison.OrdinalIgnoreCase)))
            throw new FormatException("LAN内で使える接続先アドレスがありません。");
        return string.Join("\r\n", local) + "\r\n";
    }

    private static bool IsLocalCandidate(string line)
    {
        string[] fields = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (fields.Length < 8 || !fields[2].Equals("udp", StringComparison.OrdinalIgnoreCase) ||
            fields[6] != "typ" || fields[7] != "host")
            return false;
        string host = fields[4];
        if (IPAddress.TryParse(host, out IPAddress? address))
        {
            if (address.IsIPv4MappedToIPv6)
                address = address.MapToIPv4();
            if (IPAddress.IsLoopback(address))
                return true;
            byte[] bytes = address.GetAddressBytes();
            return address.AddressFamily == AddressFamily.InterNetwork ?
                bytes[0] == 10 || bytes[0] == 172 && bytes[1] is >= 16 and <= 31 ||
                bytes[0] == 192 && bytes[1] == 168 || bytes[0] == 169 && bytes[1] == 254 :
                address.IsIPv6LinkLocal || (bytes[0] & 0xfe) == 0xfc;
        }
        return host.EndsWith(".local", StringComparison.OrdinalIgnoreCase) &&
            host.Length is > 6 and <= 70 && host[..^6].All(ch => char.IsAsciiLetterOrDigit(ch) || ch == '-');
    }
}

internal readonly record struct SharedInput(string Kind, double X = 0, double Y = 0, int Button = 0,
    bool Pressed = false, int Delta = 0, bool Horizontal = false, string? Code = null)
{
    internal static SharedInput? Parse(JsonElement message)
    {
        if (message.ValueKind != JsonValueKind.Object || StringValue(message, "kind") is not string kind)
            return null;
        if (kind == "release")
            return new SharedInput(kind);
        bool? pressed = BooleanValue(message, "pressed");
        if (kind == "key")
        {
            return pressed is bool down && StringValue(message, "code") is { Length: > 0 and <= 24 } code ?
                new SharedInput(kind, Pressed: down, Code: code) : null;
        }
        if (!Coordinate(message, "x", out double x) || !Coordinate(message, "y", out double y))
            return null;
        return kind switch
        {
            "move" => new SharedInput(kind, x, y),
            "button" when pressed is bool down && Integer(message, "button") is >= 0 and <= 2 and int button =>
                new SharedInput(kind, x, y, button, down),
            "wheel" when Integer(message, "delta") is int delta && delta is 120 or -120 &&
                BooleanValue(message, "horizontal") is bool horizontal =>
                new SharedInput(kind, x, y, Delta: delta, Horizontal: horizontal),
            _ => null
        };
    }

    private static bool Coordinate(JsonElement element, string key, out double coordinate)
    {
        coordinate = 0;
        return element.TryGetProperty(key, out JsonElement value) && value.ValueKind == JsonValueKind.Number &&
            value.TryGetDouble(out coordinate) && coordinate is >= 0 and < 1;
    }

    internal static string? StringValue(JsonElement element, string key) =>
        element.TryGetProperty(key, out JsonElement value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static int? Integer(JsonElement element, string key) =>
        element.TryGetProperty(key, out JsonElement value) && value.ValueKind == JsonValueKind.Number &&
        value.TryGetInt32(out int result) ? result : null;

    private static bool? BooleanValue(JsonElement element, string key) =>
        element.TryGetProperty(key, out JsonElement value) && value.ValueKind is JsonValueKind.True or JsonValueKind.False ?
            value.GetBoolean() : null;
}
