using System.Globalization;
using System.Text.Json.Serialization;

namespace RdpManager.Core;

public enum MonitorMode { Single, All, Selected, EmbeddedDual }

[method: JsonConstructor]
public readonly record struct MonitorDisplay(string DeviceName, ResolutionPreset? Resolution = null, bool LockAspectRatio = true);

public readonly record struct MonitorSelection(MonitorMode Mode, string? Ids = null, MonitorDisplay[]? Displays = null)
{
    [JsonIgnore]
    public bool UsesStandardFullScreen => Mode is MonitorMode.All or MonitorMode.Selected;

    public bool Matches(MonitorSelection other) => Mode == other.Mode && Ids == other.Ids &&
        (Displays is null ? other.Displays is null : other.Displays is not null && Displays.SequenceEqual(other.Displays));

    public static MonitorSelection FromSelectedIds(string? value)
    {
        string[] fields = (value ?? "").Split(',', StringSplitOptions.TrimEntries);
        var ids = new List<int>(fields.Length);
        var seen = new HashSet<int>();
        if (fields.Length > 16)
            throw new InvalidDataException("モニターは16枚まで指定できます。");
        foreach (string field in fields)
        {
            if (!int.TryParse(field, NumberStyles.None, CultureInfo.InvariantCulture, out int id) || !seen.Add(id))
                throw new InvalidDataException("モニターIDを重複なく、カンマ区切りで入力してください。");
            ids.Add(id);
        }
        return new(MonitorMode.Selected, string.Join(',', ids.Select(id => id.ToString(CultureInfo.InvariantCulture))));
    }

    internal void Validate()
    {
        bool standard = Mode == MonitorMode.Selected;
        if (Displays is { } displays &&
            (Mode is not (MonitorMode.Selected or MonitorMode.EmbeddedDual) ||
             displays.Length is < 1 or > 16 ||
             displays.Select(item => item.DeviceName).Distinct(StringComparer.OrdinalIgnoreCase).Count() != displays.Length ||
             displays.Any(item => string.IsNullOrWhiteSpace(item.DeviceName) || item.DeviceName.Any(char.IsControl) ||
                 item.Resolution is { IsValid: false } || standard && item.Resolution is not null)))
            throw new InvalidDataException("使用するモニターと解像度を確認してください。");
        if (Mode == MonitorMode.Selected && (Displays is null || Ids is not null))
            _ = FromSelectedIds(Ids);
        else if (!Enum.IsDefined(Mode) || Mode != MonitorMode.Selected && !string.IsNullOrEmpty(Ids))
            throw new InvalidDataException("使用するモニターの設定を確認してください。");
    }
}
