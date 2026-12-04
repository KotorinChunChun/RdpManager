using System.Text.Json;
using System.Text.Json.Serialization;

namespace RdpManager.Core;

public readonly record struct ResolutionPreset(int Width, int Height)
{
    [JsonIgnore]
    public bool IsValid =>
        Width is >= SessionOptions.MinDimension and <= SessionOptions.MaxDimension &&
        Height is >= SessionOptions.MinDimension and <= SessionOptions.MaxDimension;

    public override string ToString() => $"{Width} × {Height}";

    public static bool TryParse(string? text, out ResolutionPreset preset)
    {
        preset = default;
        ReadOnlySpan<char> value = text.AsSpan();
        int separator = value.IndexOfAny("×xXｘＸ");
        if (separator < 0 ||
            !TryReadPixels(value[..separator], out int width) ||
            !TryReadPixels(value[(separator + 1)..], out int height))
        {
            return false;
        }

        preset = new ResolutionPreset(width, height);
        return true;
    }

    private static bool TryReadPixels(ReadOnlySpan<char> value, out int pixels)
    {
        pixels = 0;
        foreach (char character in value.Trim())
        {
            int digit = character is >= '０' and <= '９' ? character - '０' : character - '0';
            if ((uint)digit > 9)
                return false;

            pixels = pixels * 10 + digit;
            if (pixels > SessionOptions.MaxDimension)
                return false;
        }

        return pixels >= SessionOptions.MinDimension;
    }
}

public sealed class ResolutionPresetStore(string? path = null)
{
    public static IReadOnlyList<ResolutionPreset> DefaultSizes { get; } = Array.AsReadOnly<ResolutionPreset>(
    [
        new(800, 600),
        new(750, 1334),
        new(1024, 768),
        new(1080, 1920),
        new(1280, 720),
        new(1280, 960),
        new(1366, 768),
        new(1400, 1050),
        new(1440, 900),
        new(1600, 900),
        new(1600, 1200),
        new(1920, 1080),
        new(1920, 1200),
        new(2048, 1152),
        new(2560, 1440),
        new(2532, 1170),
        new(2560, 1080),
        new(2622, 1206),
        new(2880, 1800),
        new(3440, 1440),
        new(3456, 1944),
        new(3840, 2160),
        new(5120, 2160)
    ]);

    private readonly string? _path = path is null ? null : Path.GetFullPath(path);
    private PresetSettings _memory = new([], []);
    public string? FilePath => _path;

    private sealed record PresetSettings(ResolutionPreset[] Custom, ResolutionPreset[] RemovedDefaults,
        ResolutionPreset[]? Favorites = null, bool FavoritesOnly = false)
    {
        internal ResolutionPreset[] Choices() => Sort(DefaultSizes.Except(RemovedDefaults).Concat(Custom));
    }

    public IReadOnlyList<ResolutionPreset> List() => Load().Choices();

    public IReadOnlyList<ResolutionPreset> ListForSelection()
    {
        var settings = Load();
        var choices = settings.Choices();
        return settings.FavoritesOnly ? choices.Intersect(settings.Favorites ?? []).ToArray() : choices;
    }

    public (IReadOnlyList<ResolutionPreset> Favorites, bool FavoritesOnly) GetFavorites()
    {
        var settings = Load();
        return (settings.Favorites ?? [], settings.FavoritesOnly);
    }

    public void Add(ResolutionPreset preset)
    {
        var current = Load();
        Save([.. current.Choices(), preset], current.Favorites ?? [], current.FavoritesOnly, current);
    }

    public void SaveChoices(IEnumerable<ResolutionPreset> choices)
    {
        var current = Load();
        Save(choices, current.Favorites ?? [], current.FavoritesOnly, current);
    }

    public void SaveChoices(IEnumerable<ResolutionPreset> choices, IEnumerable<ResolutionPreset> favorites,
        bool favoritesOnly) => Save(choices, favorites, favoritesOnly, Load());

    private void Save(IEnumerable<ResolutionPreset> choices, IEnumerable<ResolutionPreset> favorites, bool favoritesOnly,
        PresetSettings current)
    {
        ResolutionPreset[] sizes = Sort(choices);
        if (sizes.Any(item => !item.IsValid))
            throw new InvalidDataException($"解像度は縦横ともに {SessionOptions.MinDimension}～{SessionOptions.MaxDimension} ピクセルで入力してください。");
        ResolutionPreset[] marked = sizes.Intersect(favorites).ToArray();
        if (sizes.SequenceEqual(current.Choices()) && marked.SequenceEqual(current.Favorites ?? []) &&
            current.FavoritesOnly == favoritesOnly)
            return;
        var settings = new PresetSettings(sizes.Except(DefaultSizes).ToArray(), DefaultSizes.Except(sizes).ToArray(),
            marked, favoritesOnly);
        if (_path is null)
            _memory = settings;
        else
            ProfileStore.WriteAtomically(_path, settings);
    }

    private static ResolutionPreset[] Sort(IEnumerable<ResolutionPreset> choices) =>
        choices.Distinct().OrderBy(item => item.Width).ThenBy(item => item.Height).ToArray();

    private PresetSettings Load()
    {
        if (_path is null)
            return _memory;

        try
        {
            using var input = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            using var document = JsonDocument.Parse(input);
            var data = document.RootElement;
            PresetSettings? settings = data.ValueKind == JsonValueKind.Array
                ? new(data.Deserialize<ResolutionPreset[]>(ProfileStore.JsonOptions)!, [])
                : data.Deserialize<PresetSettings>(ProfileStore.JsonOptions);
            if (settings is not { Custom: not null, RemovedDefaults: not null } ||
                settings.Custom.Concat(settings.RemovedDefaults).Concat(settings.Favorites ?? []).Any(item => !item.IsValid))
                throw new InvalidDataException("よく使う解像度の設定ファイルに無効な解像度があります。");
            return settings;
        }
        catch (FileNotFoundException)
        {
            return new([], []);
        }
        catch (DirectoryNotFoundException)
        {
            return new([], []);
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException("よく使う解像度の設定ファイルを読み込めませんでした。", exception);
        }
    }
}
