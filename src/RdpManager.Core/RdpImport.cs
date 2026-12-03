using System.Globalization;
using System.Net;
using System.Text;

namespace RdpManager.Core;

public static class RdpImport
{
    private static readonly Encoding StrictUtf8 = new UTF8Encoding(false, true);

    public static Profile Read(string path)
    {
        string text;
        try
        {
            text = Decode(File.ReadAllBytes(path));
        }
        catch (DecoderFallbackException exception)
        {
            throw new InvalidDataException("RDPファイルの文字コードを読み取れませんでした。", exception);
        }

        using var lines = new StringReader(text);
        var fields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        while (lines.ReadLine() is { } line)
        {
            int keyEnd = line.IndexOf(':');
            if (keyEnd < 0 || keyEnd + 2 >= line.Length || line[keyEnd + 2] != ':')
                continue;

            string key = line[..keyEnd].Trim();
            if (IsSupportedField(key, char.ToLowerInvariant(line[keyEnd + 1])))
                fields[key] = line[(keyEnd + 3)..].Trim();
        }

        var defaults = SessionOptions.Default;
        if (!fields.TryGetValue("full address", out var address))
            throw new InvalidDataException("RDPファイルに接続先のアドレスがありません。");

        var (host, port) = ParseAddress(address, fields.GetValueOrDefault("server port"));
        var user = fields.GetValueOrDefault("username", "");
        var domain = fields.GetValueOrDefault("domain", "");
        if (user.Length > 0 && domain.Length > 0 && !user.Contains('\\') && !user.Contains('@'))
            user = $"{domain}\\{user}";

        var profile = new Profile
        {
            Name = Path.GetFileNameWithoutExtension(path),
            Host = host,
            Port = port,
            GatewayHost = fields.GetValueOrDefault("gatewayusagemethod") is "1" or "2"
                ? fields.GetValueOrDefault("gatewayhostname", "") : "",
            UserName = user,
            Clipboard = fields.GetValueOrDefault("redirectclipboard") == "0" ? ClipboardMode.Off : null,
            Monitors = fields.GetValueOrDefault("use multimon") == "1"
                ? string.IsNullOrWhiteSpace(fields.GetValueOrDefault("selectedmonitors"))
                    ? new MonitorSelection(MonitorMode.All)
                    : MonitorSelection.FromSelectedIds(fields["selectedmonitors"])
                : default,
            Options = defaults with
            {
                Width = ReadDimension(fields.GetValueOrDefault("desktopwidth"), defaults.Width),
                Height = ReadDimension(fields.GetValueOrDefault("desktopheight"), defaults.Height),
                ShortcutsToRemote = fields.GetValueOrDefault("keyboardhook") != "0",
                ShrinkToFit = fields.GetValueOrDefault("smart sizing") != "0",
                Microphone = fields.GetValueOrDefault("audiocapturemode") == "1"
                    ? AudioChoice.Default : defaults.Microphone,
                Speaker = fields.GetValueOrDefault("audiomode") switch
                {
                    "1" => AudioChoice.RemotePlayback,
                    "2" => AudioChoice.Disabled,
                    _ => defaults.Speaker
                }
            }
        };
        profile.Validate();
        return profile;
    }

    private static bool IsSupportedField(string key, char type) => (key.ToLowerInvariant(), type) switch
    {
        ("full address" or "username" or "domain" or "gatewayhostname" or "selectedmonitors", 's') => true,
        ("server port" or "desktopwidth" or "desktopheight" or "audiomode" or "audiocapturemode" or "keyboardhook" or "smart sizing" or "gatewayusagemethod" or "use multimon" or "redirectclipboard", 'i') => true,
        _ => false
    };

    public static (string Host, int Port) ParseAddress(string address, string? defaultPort = null)
    {
        if (address.StartsWith('['))
        {
            int close = address.IndexOf(']');
            if (close <= 1 ||
                !IPAddress.TryParse(address[1..close], out var ip) ||
                ip.AddressFamily != System.Net.Sockets.AddressFamily.InterNetworkV6)
                throw new InvalidDataException("IPv6アドレスの形式が正しくありません。");

            string host = address[1..close];
            if (close == address.Length - 1)
                return (host, ReadPort(defaultPort));
            if (address[close + 1] != ':')
                throw new InvalidDataException("IPv6アドレスの形式が正しくありません。");

            return (host, ReadPort(address[(close + 2)..]));
        }

        int separator = address.IndexOf(':');
        if (separator >= 0 && separator == address.LastIndexOf(':'))
            return (address[..separator], ReadPort(address[(separator + 1)..]));

        return (address, ReadPort(defaultPort));
    }

    private static int ReadPort(string? value)
    {
        if (value is null)
            return 3389;

        if (int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out int port) && port is >= 1 and <= 65535)
            return port;

        throw new InvalidDataException("有効なポート番号を指定してください。");
    }

    private static int ReadDimension(string? value, int fallback)
    {
        return int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out int pixels) &&
            pixels is >= SessionOptions.MinDimension and <= SessionOptions.MaxDimension ? pixels : fallback;
    }

    private static string Decode(byte[] bytes)
    {
        var content = bytes.AsSpan();
        if (content.StartsWith(Encoding.Unicode.Preamble))
            return Encoding.Unicode.GetString(content[2..]);
        if (content.StartsWith(Encoding.BigEndianUnicode.Preamble))
            return Encoding.BigEndianUnicode.GetString(content[2..]);
        if (content.StartsWith(Encoding.UTF8.Preamble))
            return StrictUtf8.GetString(content[3..]);
        if (content.Length >= 4 && content[1] == 0 && content[3] == 0)
            return Encoding.Unicode.GetString(content);
        if (content.Length >= 4 && content[0] == 0 && content[2] == 0)
            return Encoding.BigEndianUnicode.GetString(content);

        try
        {
            return StrictUtf8.GetString(content);
        }
        catch (DecoderFallbackException)
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            int codePage = CultureInfo.CurrentCulture.TextInfo.ANSICodePage;
            return Encoding.GetEncoding(codePage).GetString(content);
        }
    }
}
