using System.Text.Json;
using System.Text.Json.Serialization;

namespace RdpManager.Core;

public readonly record struct ResolutionPreset(int Width, int Height)
{
    [JsonIgnore]
    public bool IsValid =>
        Width is >= SessionOptions.MinDimension and <= SessionOptions.MaxDimension &&
        Height is >= SessionOptions.MinDimension and <= SessionOptions.MaxDimension;

    [JsonIgnore]
    public string RatioGroup => this switch
    {
        (750, 1334) or (1080, 1920) or (2532, 1170) or (2622, 1206) => "9:16",
        _ when Width * 16 == Height * 9 => "9:16",
        _ when Width * 3 == Height * 4 => "4:3",
        _ when Width * 9 == Height * 16 || this is (1366, 768) => "16:9",
        _ when Width * 10 == Height * 16 => "16:10",
        _ when Width * 9 == Height * 21 || this is (2560, 1080) or (3440, 1440) or (5120, 2160) => "21:9",
        _ => "その他"
    };

    public override string ToString() => $"{Width} × {Height}";

    public string WithLabel(string? label) => string.IsNullOrEmpty(label) ? ToString() : $"{this}　{label}";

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
        new(5120, 2160),
        new(7680, 4320),
        new(8192, 4096),
        new(8192, 8192)
    ]);

    private static readonly ResolutionPreset[] DefaultFavorites =
        [new(800, 600), new(1280, 960), new(1366, 768), new(1920, 1080), new(2560, 1440)];

    public static IReadOnlyList<string> DefaultGroupOrder { get; } = Array.AsReadOnly(["4:3", "16:9", "16:10", "21:9", "9:16", "その他"]);

    public const int LabelMaxLength = 60;

    public static IReadOnlyDictionary<ResolutionPreset, string> DefaultLabels { get; } =
        new System.Collections.ObjectModel.ReadOnlyDictionary<ResolutionPreset, string>(new Dictionary<ResolutionPreset, string>
        {
            [new(800, 600)] = "SVGA",
            [new(1024, 768)] = "XGA",
            [new(1280, 960)] = "Quad-VGA",
            [new(1400, 1050)] = "SXGA+",
            [new(1600, 1200)] = "UXGA",
            [new(1280, 720)] = "HD",
            [new(1366, 768)] = "FWXGA",
            [new(1600, 900)] = "HD+",
            [new(1920, 1080)] = "FHD",
            [new(2048, 1152)] = "QWXGA",
            [new(2560, 1440)] = "WQHD",
            [new(3456, 1944)] = "UHD縮小",
            [new(3840, 2160)] = "4K UHD",
            [new(1440, 900)] = "WXGA+",
            [new(1920, 1200)] = "WUXGA",
            [new(2880, 1800)] = "16:10 高解像度",
            [new(2560, 1080)] = "WFHD",
            [new(3440, 1440)] = "UWQHD",
            [new(5120, 2160)] = "5K2K",
            [new(7680, 4320)] = "8K UHD",
            [new(8192, 4096)] = "アプリ内接続の上限候補",
            [new(8192, 8192)] = "RDP規格上限",
            [new(750, 1334)] = "iPhone SE3",
            [new(1080, 1920)] = "FHD",
            [new(2532, 1170)] = "iPhone 16e",
            [new(2622, 1206)] = "iPhone Pro"
        });

    private readonly string? _path = path is null ? null : Path.GetFullPath(path);
    private PresetSettings _memory = new([], []);
    public string? FilePath => _path;

    private readonly record struct PresetLabel(ResolutionPreset Size, string Name);

    private sealed record PresetSettings(ResolutionPreset[] Custom, ResolutionPreset[] RemovedDefaults,
        ResolutionPreset[]? Favorites = null, bool FavoritesOnly = false,
        string[]? GroupOrder = null, ResolutionPreset[]? ChoiceOrder = null, PresetLabel[]? Labels = null)
    {
        internal ResolutionPreset[] Choices()
        {
            var available = Sort(DefaultSizes.Except(RemovedDefaults).Concat(Custom));
            var requested = (ChoiceOrder ?? []).Intersect(available).Concat(available).Distinct();
            return Groups().SelectMany(group => requested.Where(item => item.RatioGroup == group)).ToArray();
        }

        internal ResolutionPreset[] MarkedChoices(IEnumerable<ResolutionPreset> choices) =>
            choices.Intersect(Favorites ?? DefaultFavorites).ToArray();

        internal string[] Groups() => (GroupOrder ?? []).Intersect(DefaultGroupOrder).Concat(DefaultGroupOrder).Distinct().ToArray();
    }

    public IReadOnlyList<string> ListGroups() => Load().Groups();

    public IReadOnlyList<ResolutionPreset> List() => Load().Choices();

    public IReadOnlyDictionary<ResolutionPreset, string> GetLabels() => ReadLabels(Load());

    public (IReadOnlyList<ResolutionPreset> Choices, IReadOnlyList<string> Groups, IReadOnlyDictionary<ResolutionPreset, string> Labels)
        GetSelection() => GetSelection(out _);

    public (IReadOnlyList<ResolutionPreset> Choices, IReadOnlyList<string> Groups, IReadOnlyDictionary<ResolutionPreset, string> Labels)
        GetSelection(out IReadOnlyList<ResolutionPreset>? allChoices)
    {
        var settings = Load();
        var choices = settings.Choices();
        allChoices = settings.FavoritesOnly ? choices : null;
        return (settings.FavoritesOnly ? settings.MarkedChoices(choices) : choices, settings.Groups(), ReadLabels(settings));
    }

    private static IReadOnlyDictionary<ResolutionPreset, string> ReadLabels(PresetSettings settings)
    {
        var labels = new Dictionary<ResolutionPreset, string>(DefaultLabels);
        foreach (var label in settings.Labels ?? [])
            labels[label.Size] = label.Name;
        return labels;
    }

    public IReadOnlyList<ResolutionPreset> ListForSelection() => SelectionChoices(Load());

    private static IReadOnlyList<ResolutionPreset> SelectionChoices(PresetSettings settings)
    {
        var choices = settings.Choices();
        return settings.FavoritesOnly ? settings.MarkedChoices(choices) : choices;
    }

    public (IReadOnlyList<ResolutionPreset> Favorites, bool FavoritesOnly) GetFavorites()
    {
        var settings = Load();
        return (settings.MarkedChoices(settings.Choices()), settings.FavoritesOnly);
    }

    public void Add(ResolutionPreset preset)
    {
        var current = Load();
        Save([.. current.Choices(), preset], current.Favorites, current.FavoritesOnly, current);
    }

    public void SaveChoices(IEnumerable<ResolutionPreset> choices)
    {
        var current = Load();
        Save(choices, current.Favorites, current.FavoritesOnly, current);
    }

    public void SaveChoices(IEnumerable<ResolutionPreset> choices, IEnumerable<ResolutionPreset> favorites,
        bool favoritesOnly) => Save(choices, favorites, favoritesOnly, Load());

    public void SaveOrderedChoices(IEnumerable<ResolutionPreset> choices, IEnumerable<ResolutionPreset> favorites,
        bool favoritesOnly, IEnumerable<string> groups, IReadOnlyDictionary<ResolutionPreset, string>? labels = null) =>
        Save(choices, favorites, favoritesOnly, Load(), groups, labels);

    private void Save(IEnumerable<ResolutionPreset> choices, IEnumerable<ResolutionPreset>? favorites, bool favoritesOnly,
        PresetSettings current, IEnumerable<string>? groupOrder = null, IReadOnlyDictionary<ResolutionPreset, string>? labels = null)
    {
        ResolutionPreset[] sizes = choices.Distinct().ToArray();
        if (sizes.Any(item => !item.IsValid))
            throw new InvalidDataException($"解像度は縦横ともに {SessionOptions.MinDimension}～{SessionOptions.MaxDimension} ピクセルで入力してください。");
        ResolutionPreset[] marked = sizes.Intersect(favorites ?? DefaultFavorites).ToArray();
        // Null follows the built-in favorites. A saved empty array means the user cleared them.
        ResolutionPreset[]? savedFavorites = current.Favorites is null && marked.SequenceEqual(sizes.Intersect(DefaultFavorites))
            ? null : marked;
        string[] groups = (groupOrder ?? current.Groups()).Intersect(DefaultGroupOrder).Concat(DefaultGroupOrder).Distinct().ToArray();
        PresetLabel[] overrides = labels is null
            ? (current.Labels ?? []).Where(label => sizes.Contains(label.Size)).ToArray()
            : Sort(sizes).Where(labels.ContainsKey).Select(size => new PresetLabel(size, labels[size].Trim()))
                .Where(label => label.Name != (DefaultLabels.GetValueOrDefault(label.Size) ?? "")).ToArray();
        if (overrides.Any(label => !ValidLabel(label)))
            throw new InvalidDataException($"補足名は改行を含めず{LabelMaxLength}文字以内で入力してください。");
        var settings = new PresetSettings(sizes.Except(DefaultSizes).ToArray(), DefaultSizes.Except(sizes).ToArray(),
            savedFavorites, favoritesOnly, groups, sizes, overrides.Length > 0 ? overrides : null);
        if (settings.Choices().SequenceEqual(current.Choices()) && groups.SequenceEqual(current.Groups()) &&
            marked.SequenceEqual(current.MarkedChoices(settings.Choices())) && current.FavoritesOnly == favoritesOnly &&
            (savedFavorites is null) == (current.Favorites is null) &&
            overrides.SequenceEqual(current.Labels ?? []))
            return;
        if (_path is null)
            _memory = settings;
        else
            ProfileStore.WriteAtomically(_path, settings);
    }

    private static ResolutionPreset[] Sort(IEnumerable<ResolutionPreset> choices) =>
        choices.Distinct().OrderBy(item => item.Width).ThenBy(item => item.Height).ToArray();

    private static bool ValidLabel(PresetLabel label) =>
        label.Size.IsValid && label.Name is { Length: <= LabelMaxLength } && !label.Name.Any(char.IsControl);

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
            if ((settings.Labels ?? []).Any(label => !ValidLabel(label)))
                throw new InvalidDataException("よく使う解像度の補足名に無効な値があります。");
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
