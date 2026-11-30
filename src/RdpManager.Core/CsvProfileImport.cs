using System.Text;
using Microsoft.VisualBasic.FileIO;

namespace RdpManager.Core;

public sealed record CsvProfileImportResult(IReadOnlyList<Profile> Profiles, IReadOnlyList<string> Problems);

public static class CsvProfileImport
{
    public static CsvProfileImportResult Read(string path)
    {
        try
        {
            using var csv = new TextFieldParser(path, new UTF8Encoding(false, true), detectEncoding: true)
            {
                TextFieldType = FieldType.Delimited,
                HasFieldsEnclosedInQuotes = true,
                TrimWhiteSpace = true
            };
            csv.SetDelimiters(",");
            string[] headers = csv.ReadFields() ?? [];
            var columns = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            for (int index = 0; index < headers.Length; index++)
            {
                string? name = headers[index].ToLowerInvariant() switch
                {
                    "host" or "hostname" or "接続先" or "pc名・ipアドレス" => "host",
                    "name" or "表示名" => "name",
                    "port" or "ポート" => "port",
                    "username" or "利用アカウント" => "username",
                    "group" or "グループ" => "group",
                    "tags" or "タグ" => "tags",
                    _ => null
                };
                if (name is not null && !columns.TryAdd(name, index))
                    throw new InvalidDataException($"CSVのヘッダーで {name} 列が重複しています。");
            }
            if (!columns.ContainsKey("host"))
                throw new InvalidDataException("CSVに host 列が必要です。");

            var profiles = new List<Profile>();
            var problems = new List<string>();
            while (!csv.EndOfData)
            {
                long line = csv.LineNumber;
                string[] fields = csv.ReadFields() ?? [];
                string Field(string key) => columns.TryGetValue(key, out int column) ? fields[column] : "";
                try
                {
                    if (fields.Length != headers.Length)
                        throw new InvalidDataException("ヘッダーと列数が異なります。");
                    string address = Field("host");
                    string portField = Field("port");
                    var (host, port) = RdpImport.ParseAddress(address, portField.Length == 0 ? null : portField);
                    string name = Field("name");
                    var profile = new Profile
                    {
                        Host = host, Port = port, Name = name.Length == 0 ? address : name,
                        UserName = Field("username"), Group = Field("group"), Tags = Field("tags")
                    };
                    profile.Validate();
                    profiles.Add(profile);
                }
                catch (InvalidDataException ex)
                {
                    problems.Add($"{line} 行目　{ex.Message}");
                }
            }
            return new CsvProfileImportResult(profiles, problems);
        }
        catch (MalformedLineException ex)
        {
            throw new InvalidDataException($"CSVの {ex.LineNumber} 行目を読み取れません。引用符や区切りを確認してください。", ex);
        }
        catch (DecoderFallbackException ex)
        {
            throw new InvalidDataException("CSVの文字コードをUTF-8にして保存してください。", ex);
        }
    }
}
