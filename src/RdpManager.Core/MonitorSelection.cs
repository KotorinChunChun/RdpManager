using System.Globalization;
using System.Text.Json.Serialization;

namespace RdpManager.Core;

public enum MonitorMode { Single, All, Selected, EmbeddedDual }

public static class VirtualMonitorLimits
{
    public const int MaximumCount = 15;
    // Preserve settings created by the 16-screen development builds.
    internal const int StoredMaximumCount = 16;
    // Recording starts one encoder per screen; layouts with more screens cannot be recorded.
    public const int MaximumRecordingCount = 4;
    public const int MaximumSide = 8192;
    public const int MaximumFrameSide = 32766;
    public const long MaximumFramePixels = 32L * 1024 * 1024;
}

[method: JsonConstructor]
public readonly record struct MonitorDisplay(string DeviceName, ResolutionPreset? Resolution = null, bool LockAspectRatio = true);

public readonly record struct RemoteMonitor(int X, int Y, ResolutionPreset Resolution, bool LockAspectRatio = true,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] Guid Id = default);

public readonly record struct MonitorPosition(int X, int Y);

public sealed record MonitorLayoutPreference(RemoteMonitor[] Screens, string[] Destinations,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] int PrimaryIndex = 0)
{
    public bool Matches(MonitorLayoutPreference? other) => other is not null &&
        PrimaryIndex == other.PrimaryIndex && Screens.SequenceEqual(other.Screens) &&
        Destinations.SequenceEqual(other.Destinations, StringComparer.OrdinalIgnoreCase);

    internal void Validate(MonitorMode mode)
    {
        if (Screens is not { Length: >= 1 and <= VirtualMonitorLimits.StoredMaximumCount } ||
            (uint)PrimaryIndex >= Screens.Length || Destinations is null || Destinations.Length != Screens.Length ||
            Screens.Where(screen => screen.Id != Guid.Empty).Select(screen => screen.Id).Distinct().Count() !=
                Screens.Count(screen => screen.Id != Guid.Empty) ||
            (mode is not (MonitorMode.Single or MonitorMode.EmbeddedDual) || mode == MonitorMode.Single && Screens.Length != 1) ||
            Screens[0].X != 0 || Screens[0].Y != 0 ||
            Screens.Any(screen => !screen.Resolution.IsValid || screen.X is < -32766 or > 32766 || screen.Y is < -32766 or > 32766) ||
            Destinations.Any(name => string.IsNullOrWhiteSpace(name) || name.Any(char.IsControl)))
            throw new InvalidDataException("リモート画面の構成と全画面の表示先を確認してください。");
    }
}

public readonly record struct MonitorSelection(MonitorMode Mode, string? Ids = null, MonitorDisplay[]? Displays = null,
    MonitorLayoutPreference? Layout = null, MonitorPosition[]? Positions = null)
{
    public const int MaximumStandardCount = 16;

    [JsonIgnore]
    public bool UsesStandardFullScreen => Mode is MonitorMode.All or MonitorMode.Selected;

    public bool Matches(MonitorSelection other) => Mode == other.Mode && Ids == other.Ids &&
        (Displays is null ? other.Displays is null : other.Displays is not null && Displays.SequenceEqual(other.Displays)) &&
        (Layout is null ? other.Layout is null : Layout.Matches(other.Layout)) &&
        (Positions is null ? other.Positions is null : other.Positions is not null && Positions.SequenceEqual(other.Positions));

    public static MonitorSelection FromSelectedIds(string? value)
    {
        string[] fields = (value ?? "").Split(',', StringSplitOptions.TrimEntries);
        var ids = new List<int>(fields.Length);
        var seen = new HashSet<int>();
        if (fields.Length > MaximumStandardCount)
            throw new InvalidDataException($"モニターは{MaximumStandardCount}枚まで指定できます。");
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
        if (Layout is not null)
        {
            if (Displays is not null || Ids is not null)
                throw new InvalidDataException("使用するモニターの設定を確認してください。");
            Layout.Validate(Mode);
        }
        if (Positions is not null && Positions.Length != (Layout?.Destinations.Length ?? Displays?.Length))
            throw new InvalidDataException("手元のモニターの配置を確認してください。");
        bool standard = Mode == MonitorMode.Selected;
        if (Displays is { } displays &&
            (Mode is not (MonitorMode.Selected or MonitorMode.EmbeddedDual) ||
             displays.Length < 1 || displays.Length > (standard ? MaximumStandardCount : VirtualMonitorLimits.StoredMaximumCount) ||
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
