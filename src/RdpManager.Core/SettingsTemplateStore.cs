using System.Text.Json;

namespace RdpManager.Core;

public sealed record SettingsTemplate(string Name, SessionOptions Options);

public sealed class SettingsTemplateStore(string file)
{
    private readonly string _path = Path.GetFullPath(file);

    public IReadOnlyList<SettingsTemplate> Load()
    {
        try
        {
            using var input = File.OpenRead(_path);
            var items = JsonSerializer.Deserialize<SettingsTemplate?[]>(input, ProfileStore.JsonOptions)
                ?? throw new InvalidDataException("設定テンプレートの一覧がありません。");
            return Validate(items);
        }
        catch (FileNotFoundException)
        {
            return [];
        }
        catch (DirectoryNotFoundException)
        {
            return [];
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException("設定テンプレートを読み込めません。", ex);
        }
    }

    public void Save(IEnumerable<SettingsTemplate> items) => ProfileStore.WriteAtomically(_path, Validate(items));

    private static SettingsTemplate[] Validate(IEnumerable<SettingsTemplate?> items)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var checkedItems = new List<SettingsTemplate>();
        foreach (var item in items)
        {
            if (item is null || string.IsNullOrWhiteSpace(item.Name) || item.Options?.IsValid != true)
                throw new InvalidDataException("設定テンプレートに無効な項目があります。");
            if (!names.Add(item.Name))
                throw new InvalidDataException($"「{item.Name}」の設定テンプレートはすでにあります。");
            checkedItems.Add(item);
        }
        return checkedItems.ToArray();
    }
}
