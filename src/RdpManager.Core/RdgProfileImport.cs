using System.Xml;
using System.Xml.Linq;

namespace RdpManager.Core;

public static class RdgProfileImport
{
    public static CsvProfileImportResult Read(string path)
    {
        XDocument document;
        try
        {
            using var input = File.OpenRead(path);
            using var reader = XmlReader.Create(input, new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null,
                MaxCharactersInDocument = 16_000_000
            });
            document = XDocument.Load(reader, LoadOptions.SetLineInfo);
        }
        catch (XmlException ex)
        {
            throw new InvalidDataException($"RDGの XML が正しくありません（{ex.LineNumber} 行目）。", ex);
        }
        if (document.Root is not { Name.LocalName: "RDCMan" } root || !root.Elements("file").Any())
            throw new InvalidDataException("RDCMan の RDG ファイルを指定してください。");

        var profiles = new List<Profile>();
        var problems = new List<string>();
        foreach (XElement file in root.Elements("file"))
        {
            var credentials = file.Element("credentialsProfiles")?.Elements("credentialsProfile").ToLookup(
                element => ReadText(element, "profileName"), StringComparer.OrdinalIgnoreCase);
            var sections = new Stack<(XElement Element, string Parent, Settings Settings)>();
            sections.Push((file, "", new Settings()));
            while (sections.TryPop(out var node))
            {
                XElement element = node.Element;
                var settings = node.Settings.With(element);
                XElement? properties = element.Element("properties");
                string name = ReadText(properties, "name");
                if (element.Name.LocalName == "server")
                {
                    try
                    {
                        var (host, port) = RdpImport.ParseAddress(name, Optional(settings.Connection, "port"));
                        string caption = ReadText(properties, "displayName");
                        if (caption.Length == 0) caption = name;
                        XElement? account = settings.Logon;
                        XElement? reference = account?.Element("profileName");
                        if (reference?.Attribute("scope")?.Value.Equals("File", StringComparison.OrdinalIgnoreCase) == true)
                            account = credentials?[reference.Value.Trim()].FirstOrDefault();
                        string user = ReadText(account, "userName");
                        string domain = ReadText(account, "domain");
                        if (user.Length > 0 && domain.Length > 0 && !user.Contains('\\') && !user.Contains('@'))
                            user = $"{domain}\\{user}";
                        var options = SessionOptions.Default;
                        string size = ReadText(settings.Display, "desktopSize");
                        if (ResolutionPreset.TryParse(size.Replace(',', '×'), out var resolution))
                            options = options with { Width = resolution.Width, Height = resolution.Height };
                        var profile = new Profile
                        {
                            Name = caption, Host = host, Port = port, UserName = user, Group = node.Parent,
                            GatewayHost = bool.TryParse(ReadText(settings.Gateway, "enabled"), out bool gateway) && gateway
                                ? ReadText(settings.Gateway, "hostName") : "",
                            Options = options
                        };
                        profile.Validate();
                        profiles.Add(profile);
                    }
                    catch (InvalidDataException ex)
                    {
                        problems.Add($"{((IXmlLineInfo)element).LineNumber} 行目　{ex.Message}");
                    }
                    continue;
                }

                string segment = name.Replace('/', '／');
                string group = segment.Length == 0 ? node.Parent :
                    node.Parent.Length == 0 ? segment : $"{node.Parent}/{segment}";
                foreach (var child in element.Elements().Where(item => item.Name.LocalName is "server" or "group").Reverse())
                    sections.Push((child, group, settings));
            }
        }
        return new(profiles, problems);
    }

    private static string? Optional(XElement? element, string name) =>
        ReadText(element, name) is { Length: > 0 } value ? value : null;

    private static string ReadText(XElement? element, string name) => element?.Element(name)?.Value.Trim() ?? "";

    private sealed record Settings(XElement? Connection = null, XElement? Logon = null, XElement? Display = null, XElement? Gateway = null)
    {
        internal Settings With(XElement element) => new(
            Resolve(element.Element("connectionSettings"), Connection), Resolve(element.Element("logonCredentials"), Logon),
            Resolve(element.Element("remoteDesktopSettings"), Display), Resolve(element.Element("gatewaySettings"), Gateway));

        private static XElement? Resolve(XElement? current, XElement? previous) =>
            current is null || current.Attribute("inherit")?.Value.Equals("FromParent", StringComparison.OrdinalIgnoreCase) == true
                ? previous : current;
    }
}
