using System.Text.Json;

namespace RdpManager.Core;

public sealed class SettingsBackup
{
    private const int MaximumBytes = 32 * 1024 * 1024;
    private readonly Dictionary<string, JsonElement> _files;

    private sealed record Document(int Version, Dictionary<string, JsonElement> Files);

    public static IReadOnlyDictionary<string, string> Items { get; } =
        new System.Collections.ObjectModel.ReadOnlyDictionary<string, string>(new Dictionary<string, string>
        {
            ["profiles.json"] = "接続先一覧",
            ["application-settings.json"] = "アプリ共通設定",
            ["resolution-presets.json"] = "解像度の候補",
            ["templates.json"] = "接続設定テンプレート",
            ["screenshots.json"] = "スクリーンショットの保存先",
            ["connection-history.json"] = "接続履歴"
        });

    private SettingsBackup(Dictionary<string, JsonElement> files) => _files = files;

    public IReadOnlyList<string> Included => Items.Keys.Where(_files.ContainsKey).ToArray();

    public static void Save(string path, string dataDirectory, IEnumerable<string> selected)
    {
        var files = new Dictionary<string, JsonElement>();
        foreach (string name in selected.Distinct())
        {
            if (!Items.ContainsKey(name))
                throw new InvalidDataException("バックアップ対象を確認してください。");
            string source = Path.Combine(dataDirectory, name);
            if (!File.Exists(source))
                continue;
            using var document = ReadDocument(source);
            files.Add(name, document.RootElement.Clone());
        }
        if (files.Count == 0)
            throw new InvalidDataException("選択した項目の保存データがありません。");
        var backup = new SettingsBackup(files);
        backup.Validate(dataDirectory);
        var output = new Document(1, files);
        if (JsonSerializer.SerializeToUtf8Bytes(output, ProfileStore.JsonOptions).Length > MaximumBytes)
            throw new InvalidDataException("バックアップできる容量を超えています。");
        ProfileStore.WriteAtomically(Path.GetFullPath(path), output, overwrite: false);
    }

    public static SettingsBackup? Read(string path, string dataDirectory)
    {
        using var json = ReadDocument(path);
        if (json.RootElement.ValueKind == JsonValueKind.Array)
            return null;
        Document? document;
        try { document = json.RootElement.Deserialize<Document>(ProfileStore.JsonOptions); }
        catch (JsonException ex) { throw new InvalidDataException("バックアップの形式を確認してください。", ex); }
        if (document is not { Version: 1, Files.Count: > 0 } || document.Files.Keys.Any(name => !Items.ContainsKey(name)))
            throw new InvalidDataException("対応していないバックアップ形式です。");
        var backup = new SettingsBackup(document.Files);
        backup.Validate(dataDirectory);
        return backup;
    }

    private static JsonDocument ReadDocument(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (stream.Length > MaximumBytes)
                throw new InvalidDataException("バックアップできる容量を超えています。");
            return JsonDocument.Parse(stream);
        }
        catch (JsonException ex) { throw new InvalidDataException("バックアップの形式を確認してください。", ex); }
    }

    public string Restore(string dataDirectory, IEnumerable<string> selected)
    {
        dataDirectory = Path.GetFullPath(dataDirectory);
        string[] names = selected.Distinct().ToArray();
        if (names.Length == 0 || names.Any(name => !_files.ContainsKey(name)))
            throw new InvalidDataException("復元する項目を確認してください。");

        string preserved = Path.Combine(dataDirectory, $"before-restore-{DateTime.Now:yyyyMMddHHmmss}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(preserved);
        var existed = new HashSet<string>();
        foreach (string name in names)
        {
            string original = Path.Combine(dataDirectory, name);
            if (File.Exists(original))
            {
                File.Copy(original, Path.Combine(preserved, name));
                existed.Add(name);
            }
        }

        var applied = new Stack<string>();
        try
        {
            foreach (string name in names)
            {
                ProfileStore.WriteAtomically(Path.Combine(dataDirectory, name), _files[name]);
                applied.Push(name);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            try
            {
                foreach (string name in applied)
                {
                    string target = Path.Combine(dataDirectory, name);
                    if (!existed.Contains(name))
                        File.Delete(target);
                    else
                    {
                        string temporary = Path.Combine(dataDirectory, $".restore-{Guid.NewGuid():N}.tmp");
                        try
                        {
                            File.Copy(Path.Combine(preserved, name), temporary);
                            File.Move(temporary, target, overwrite: true);
                        }
                        finally { File.Delete(temporary); }
                    }
                }
            }
            catch (Exception recovery) when (recovery is IOException or UnauthorizedAccessException)
            {
                throw new IOException($"復元前の状態へ戻せませんでした。退避先を確認してください。{preserved}",
                    new AggregateException(ex, recovery));
            }
            throw;
        }
        return preserved;
    }

    private void Validate(string dataDirectory)
    {
        string directory = Path.Combine(Path.GetFullPath(dataDirectory), $".backup-validation-{Guid.NewGuid():N}");
        try
        {
            foreach (var (name, data) in _files)
            {
                string path = Path.Combine(directory, name);
                ProfileStore.WriteAtomically(path, data, overwrite: false);
                _ = name switch
                {
                    "profiles.json" => (object)ProfileStore.ReadBackup(path),
                    "application-settings.json" => new GlobalPreferenceStore(path).Load(),
                    "resolution-presets.json" => new ResolutionPresetStore(path).List(),
                    "templates.json" => new SettingsTemplateStore(path).Load(),
                    "screenshots.json" => new ScreenshotPreferences(path).Folder(),
                    "connection-history.json" => new ConnectionHistoryStore(path).ForProfile(Guid.Empty),
                    _ => throw new InvalidDataException("バックアップ対象を確認してください。")
                };
            }
        }
        finally
        {
            if (Directory.Exists(directory))
            {
                foreach (string name in _files.Keys)
                    File.Delete(Path.Combine(directory, name));
                Directory.Delete(directory);
            }
        }
    }
}
