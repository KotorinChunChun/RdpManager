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
    private static readonly ResolutionPreset[] Defaults =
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
        new(2560, 1440),
        new(2532, 1170),
        new(2560, 1080),
        new(2622, 1206),
        new(2880, 1800),
        new(3440, 1440),
        new(3840, 2160),
        new(5120, 2160)
    ];

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    private readonly string? _path = path is null ? null : Path.GetFullPath(path);
    private readonly List<ResolutionPreset> _memory = [];

    public IReadOnlyList<ResolutionPreset> List() =>
        Defaults.Concat(LoadCustom()).Distinct().OrderBy(item => item.Width).ThenBy(item => item.Height).ToArray();

    public void Add(ResolutionPreset preset)
    {
        if (!preset.IsValid)
            throw new InvalidDataException($"解像度は縦横ともに {SessionOptions.MinDimension}～{SessionOptions.MaxDimension} ピクセルで入力してください。");

        if (Defaults.Contains(preset))
            return;

        if (_path is null)
        {
            if (!_memory.Contains(preset))
                _memory.Add(preset);
            return;
        }

        var entries = LoadCustom();
        if (!entries.Contains(preset))
            WriteCustom(_path, [.. entries, preset]);
    }

    private IReadOnlyList<ResolutionPreset> LoadCustom()
    {
        if (_path is null)
            return _memory;

        try
        {
            using var input = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            var entries = JsonSerializer.Deserialize<ResolutionPreset[]>(input, JsonOptions);
            if (entries is null || entries.Any(item => !item.IsValid))
                throw new InvalidDataException("よく使う解像度の設定ファイルに無効な解像度があります。");
            return entries;
        }
        catch (FileNotFoundException)
        {
            return [];
        }
        catch (DirectoryNotFoundException)
        {
            return [];
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException("よく使う解像度の設定ファイルを読み込めませんでした。", exception);
        }
    }

    private static void WriteCustom(string path, ResolutionPreset[] entries)
    {
        var directory = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(directory);
        var temporaryPath = Path.Combine(directory, $".{Path.GetFileName(path)}.{Guid.NewGuid():N}.tmp");
        try
        {
            using (var output = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(output, entries, JsonOptions);
                output.Flush(flushToDisk: true);
            }

            File.Move(temporaryPath, path, overwrite: true);
        }
        finally
        {
            File.Delete(temporaryPath);
        }
    }
}
