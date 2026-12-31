using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace RdpManager.Sharing;

internal enum LanSignal { Request, Invite, Reply }

// A short-lived WebRTC description, exchanged outside the connection. Never save it in a profile.
// Both sides compare the same offer/answer (including the DTLS fingerprints) before sharing.
internal sealed class LanRtcCode
{
    internal const int Limit = 24576;
    private const string Version = "RDW1";
    internal LanSignal Kind { get; }
    internal IPAddress Source { get; }
    internal IPAddress Host { get; }
    internal DateTimeOffset Expires { get; }
    internal string Description { get; }
    internal string Value { get; }
    private readonly string _pair;
    private string Id => Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes(Value)));

    private LanRtcCode(LanSignal kind, IPAddress source, IPAddress host, DateTimeOffset expires,
        string pair, string sdp)
    {
        Kind = kind;
        Source = source;
        Host = host;
        Expires = expires;
        _pair = pair;
        Description = sdp;
        string type = kind switch { LanSignal.Request => "Q", LanSignal.Invite => "I", _ => "A" };
        string body = Convert.ToBase64String(Encoding.ASCII.GetBytes(sdp)).Replace('+', '-').Replace('/', '_');
        Value = FormattableString.Invariant($"{Version}|{type}|{source}|{host}|{expires.ToUnixTimeSeconds()}|{pair}|{body}");
    }

    internal static LanRtcCode Offer(bool invite, IPAddress local, IPAddress host, string sdp)
    {
        if (invite != local.Equals(host)) throw new FormatException("共有元のアドレスを確認してください。");
        return Create(invite ? LanSignal.Invite : LanSignal.Request, local, host,
            DateTimeOffset.UtcNow.AddMinutes(5), "-", sdp);
    }

    internal LanRtcCode Reply(IPAddress local, string sdp)
    {
        if (Kind == LanSignal.Reply || local.Equals(Source) || local.Equals(Host) != (Kind == LanSignal.Request))
            throw new FormatException("この PC 用の接続コードではありません。");
        return Create(LanSignal.Reply, local, Host, Expires, Id, sdp);
    }

    private static LanRtcCode Create(LanSignal kind, IPAddress source, IPAddress host, DateTimeOffset expires,
        string pair, string description)
    {
        if (!LanInvitation.IsLan(source) || !LanInvitation.IsLan(host))
            throw new FormatException("LAN 内の IPv4 アドレスを選んでください。");
        CheckTime(expires);
        var result = new LanRtcCode(kind, source, host, expires, pair, Validate(description, source, local: true));
        if (result.Value.Length > Limit) throw new FormatException("接続情報が長すぎます。");
        return result;
    }

    private static void CheckTime(DateTimeOffset expires)
    {
        var now = DateTimeOffset.UtcNow;
        if (expires <= now || expires > now.AddMinutes(6))
            throw new FormatException("コードの期限が切れているか、PC の時刻が異なります。再発行してください。");
    }

    internal static LanRtcCode Read(string text, LanSignal expected)
    {
        var code = text.Trim();
        const string invalid = "WebRTC のコードを最後まで貼り付けてください。";
        if (code.Length > Limit || code.Any(c => c < '!' || c > '~'))
            throw new FormatException(invalid);
        var fields = code.Split('|');
        if (fields.Length != 7 || fields[0] != Version ||
            !IPAddress.TryParse(fields[2], out var source) || !LanInvitation.IsLan(source) ||
            !IPAddress.TryParse(fields[3], out var host) || !LanInvitation.IsLan(host) ||
            !long.TryParse(fields[4], out long seconds) || seconds is < 1 or > 253402300799)
            throw new FormatException(invalid);
        var kind = fields[1] switch
        {
            "Q" => LanSignal.Request, "I" => LanSignal.Invite, "A" => LanSignal.Reply,
            _ => throw new FormatException(invalid)
        };
        if (kind != expected)
            throw new FormatException(expected switch
            {
                LanSignal.Invite => "共有元から受け取った招待コードを貼り付けてください。",
                LanSignal.Request => "操作側から受け取った申請コードを貼り付けてください。",
                _ => "相手から返ってきた応答コードを貼り付けてください。"
            });
        if (kind != LanSignal.Reply && (fields[5] != "-" || source.Equals(host) != (kind == LanSignal.Invite)) ||
            kind == LanSignal.Reply && (fields[5].Length != 64 || !fields[5].All(char.IsAsciiHexDigitUpper)))
            throw new FormatException(invalid);
        var expires = DateTimeOffset.FromUnixTimeSeconds(seconds);
        CheckTime(expires);
        byte[] bytes;
        try { bytes = Convert.FromBase64String(fields[6].Replace('-', '+').Replace('_', '/')); }
        catch (FormatException) { throw new FormatException(invalid); }
        string sdp = Validate(Encoding.ASCII.GetString(bytes), source, local: false);
        var result = new LanRtcCode(kind, source, host, expires, fields[5], sdp);
        if (result.Value != code) throw new FormatException(invalid);
        return result;
    }

    internal void Match(LanRtcCode reply)
    {
        CheckTime(Expires);
        if (Kind == LanSignal.Reply || reply.Kind != LanSignal.Reply || reply._pair != Id ||
            !reply.Host.Equals(Host) || reply.Source.Equals(Source) ||
            reply.Expires.ToUnixTimeSeconds() != Expires.ToUnixTimeSeconds() ||
            reply.Source.Equals(Host) != (Kind == LanSignal.Request))
            throw new FormatException("この接続への応答ではありません。相手と最新のコードを確認してください。");
    }

    internal string Verification(LanRtcCode reply)
    {
        Match(reply);
        string hex = Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes(Id + reply.Id)));
        return $"{hex[..4]}  {hex[4..8]}  {hex[8..12]}  {hex[12..16]}";
    }

    // One reliable data channel; no media, server-reflexive or relay candidates.
    private static string Validate(string description, IPAddress source, bool local)
    {
        const string invalid = "LAN 画面共有の WebRTC 情報が無効です。";
        if (description.Length > Limit || description.Any(c => c is not ('\r' or '\n') && (c < ' ' || c > '~')))
            throw new FormatException(invalid);
        var lines = description.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (lines.Length < 8 || lines[0] != "v=0" || lines.Any(s => s.Length > 1024) ||
            lines.Count(s => s.StartsWith("m=")) != 1 ||
            !lines.Any(s => Regex.IsMatch(s, @"^m=application [0-9]{1,5} UDP/DTLS/SCTP webrtc-datachannel$")) ||
            lines.Count(s => s.StartsWith("a=fingerprint:", StringComparison.OrdinalIgnoreCase)) != 1 ||
            !lines.Any(s => Regex.IsMatch(s, @"^a=fingerprint:sha-256 ([0-9A-Fa-f]{2}:){31}[0-9A-Fa-f]{2}$")) ||
            lines.Count(s => s.StartsWith("a=ice-ufrag:")) != 1 || lines.Count(s => s.StartsWith("a=ice-pwd:")) != 1 ||
            lines.Any(s => s.StartsWith("a=remote-candidates:", StringComparison.OrdinalIgnoreCase)))
            throw new FormatException(invalid);
        var filtered = new List<string>();
        int accepted = 0;
        foreach (string line in lines)
        {
            if (line.StartsWith("a=candidate:", StringComparison.OrdinalIgnoreCase))
            {
                var pieces = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (pieces.Length < 8 || pieces[1] != "1" || !pieces[2].Equals("udp", StringComparison.OrdinalIgnoreCase) ||
                    !ushort.TryParse(pieces[5], out ushort port) || port < 1024 || pieces[6] != "typ" || pieces[7] != "host" ||
                    (pieces[4] != source.ToString() && !Regex.IsMatch(pieces[4], @"^[a-zA-Z0-9-]{1,63}\.local$")))
                {
                    if (local) continue;
                    throw new FormatException(invalid);
                }
                if (++accepted > 32) throw new FormatException(invalid);
            }
            else if (line.StartsWith("c=") && line != "c=IN IP4 0.0.0.0" && line != $"c=IN IP4 {source}")
            {
                if (!local) throw new FormatException(invalid);
                filtered.Add("c=IN IP4 0.0.0.0");
                continue;
            }
            filtered.Add(line);
        }
        if (accepted == 0) throw new FormatException("WebRTC で利用できる LAN の通信経路がありません。");
        return string.Join("\r\n", filtered) + "\r\n";
    }
}
