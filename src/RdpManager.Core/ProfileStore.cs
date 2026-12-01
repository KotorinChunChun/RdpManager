using System.Text.Json;

namespace RdpManager.Core;

public sealed class ProfileStore(string path)
{
    internal static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true
    };

    private readonly string _path = Path.GetFullPath(path);
    public string DataDirectory => Path.GetDirectoryName(_path)!;
    public string FilePath => _path;

    public IReadOnlyList<Profile> Load()
    {
        try
        {
            return ReadBackup(_path);
        }
        catch (FileNotFoundException)
        {
            return [];
        }
        catch (DirectoryNotFoundException)
        {
            return [];
        }
    }

    public static IReadOnlyList<Profile> ReadBackup(string path)
    {
        try
        {
            using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            var profiles = JsonSerializer.Deserialize<Profile?[]>(input, JsonOptions)
                ?? throw new InvalidDataException("接続先ファイルに一覧データがありません。");
            return Validate(profiles);
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException("接続先ファイルを読み込めませんでした。", exception);
        }
    }

    public void Save(IEnumerable<Profile> profiles) => WriteAtomically(_path, Validate(profiles));

    public static void SaveBackup(string path, IEnumerable<Profile> profiles) =>
        WriteAtomically(Path.GetFullPath(path), Validate(profiles), overwrite: false);

    public string? Restore(IEnumerable<Profile> profiles)
    {
        var entries = Validate(profiles);
        string? preserved = null;
        if (File.Exists(_path))
        {
            preserved = Path.Combine(DataDirectory, $"profiles-before-restore-{DateTime.Now:yyyyMMddHHmmss}-{Guid.NewGuid():N}.json");
            File.Copy(_path, preserved, overwrite: false);
        }
        WriteAtomically(_path, entries);
        return preserved;
    }

    internal static void WriteAtomically<T>(string path, T value, bool overwrite = true)
    {
        var directory = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(directory);
        var temporaryPath = Path.Combine(directory, $".{Path.GetFileName(path)}.{Guid.NewGuid():N}.tmp");
        try
        {
            using (var output = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(output, value, JsonOptions);
                output.Flush(flushToDisk: true);
            }

            File.Move(temporaryPath, path, overwrite);
        }
        finally
        {
            File.Delete(temporaryPath);
        }
    }

    internal static Profile[] Validate(IEnumerable<Profile?> profiles)
    {
        var entries = new List<Profile>();
        var usedIds = new HashSet<Guid>();
        foreach (var profile in profiles)
        {
            if (profile is null)
                throw new InvalidDataException("接続先一覧に空の項目があります。");

            profile.Validate();
            if (!usedIds.Add(profile.Id))
                throw new InvalidDataException("接続先の識別子が重複しています。");

            entries.Add(profile);
        }

        return entries.ToArray();
    }
}
