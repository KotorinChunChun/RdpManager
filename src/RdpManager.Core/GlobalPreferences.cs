using System.Text.Json;
using System.Text.Json.Serialization;

namespace RdpManager.Core;

public enum FileTransferMode { Standard, Auto, Stream, Zip }

public enum ClipboardMode { Manual, AutomaticText, AutomaticAll, Off, ManualText }

[Flags]
public enum RemoteKeyModifiers { None = 0, Ctrl = 1, Alt = 2, Shift = 4, Win = 8 }

public sealed record RemoteKeyFavorite(string Name, int Key, RemoteKeyModifiers Modifiers)
{
    internal bool IsValid => !string.IsNullOrWhiteSpace(Name) && Name.Length <= 60 && Key is >= 1 and <= 254 &&
        (Modifiers & ~(RemoteKeyModifiers.Ctrl | RemoteKeyModifiers.Alt | RemoteKeyModifiers.Shift | RemoteKeyModifiers.Win)) == 0;
}

public sealed record GlobalPreferences(ClipboardMode Clipboard = ClipboardMode.AutomaticAll, bool FullScreenOnMaximize = false,
    bool AutoReconnect = true, bool ConfirmReconnect = true, SessionOptions? NewConnectionOptions = null,
    int? DesktopBackgroundRgb = null)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? NewConnectionEngine { get; init; }
    public FileTransferMode TransferMode { get; init; }
    public int TransferLimitMiB { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, GroupConnectionDefaults>? GroupDefaults { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string[]? LegacyNestedGroups { get; init; }

    public GlobalPreferences CaptureLegacyGroups(IEnumerable<string> existingGroups) =>
        LegacyNestedGroups is not null ? this : this with
        {
            LegacyNestedGroups = existingGroups.Concat(GroupDefaults?.Keys.AsEnumerable() ?? [])
                .Where(group => group.Contains('/')).Distinct(StringComparer.OrdinalIgnoreCase).ToArray()
        };

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? FullScreenSourceName { get; init; }

    public bool ShowCatalogAccounts { get; init; }
    public bool ConfirmResolutionReconnect { get; init; }

    /// <summary>Looks for a newer release of the same channel once after start-up. Older settings files default to on.</summary>
    public bool CheckUpdatesAtStartup { get; init; } = true;

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public RemoteKeyFavorite[]? RemoteKeyFavorites { get; init; }

    public GroupConnectionDefaults? DefaultsFor(string group)
    {
        if (GroupDefaults is null)
            return null;
        bool legacy = LegacyNestedGroups?.Contains(group, StringComparer.OrdinalIgnoreCase) == true;
        while (group.Length > 0)
        {
            var match = GroupDefaults.FirstOrDefault(pair => pair.Key.Equals(group, StringComparison.OrdinalIgnoreCase)).Value;
            if (match is not null)
                return match;
            int parent = legacy ? group.LastIndexOf('/') : -1;
            if (parent < 0)
                break;
            group = group[..parent];
        }
        return null;
    }
}

[Flags]
public enum InheritedSettings { None = 0, Resolution = 1, Microphone = 2, Speaker = 4, Scaling = 8, Clipboard = 16, All = 31 }

public sealed record GroupConnectionDefaults(SessionOptions Options, bool AutomaticResolution, ClipboardMode Clipboard)
{
    internal bool IsValid => Options?.IsValid == true && Enum.IsDefined(Clipboard);

    public (Profile Profile, bool AutomaticResolution) Apply(Profile profile)
    {
        var selected = profile.InheritFromGroup;
        var saved = profile.Options;
        bool size = selected.HasFlag(InheritedSettings.Resolution);
        bool speaker = selected.HasFlag(InheritedSettings.Speaker);
        bool scaling = selected.HasFlag(InheritedSettings.Scaling);
        var effective = saved with
        {
            Width = size ? Options.Width : saved.Width,
            Height = size ? Options.Height : saved.Height,
            LockAspectRatio = size ? Options.LockAspectRatio : saved.LockAspectRatio,
            Microphone = selected.HasFlag(InheritedSettings.Microphone) ? Options.Microphone : saved.Microphone,
            Speaker = speaker ? Options.Speaker : saved.Speaker,
            RemoteSpeaker = speaker ? null : saved.RemoteSpeaker,
            ShrinkToFit = scaling ? Options.ShrinkToFit : saved.ShrinkToFit,
            EnlargeToFit = scaling ? Options.EnlargeToFit : saved.EnlargeToFit
        };
        bool clipboard = selected.HasFlag(InheritedSettings.Clipboard);
        return (profile with { Options = effective, Clipboard = clipboard ? Clipboard : profile.Clipboard,
            AutomaticClipboard = clipboard ? null : profile.AutomaticClipboard }, size ? AutomaticResolution : profile.AutomaticResolution);
    }
}

public sealed class GlobalPreferenceStore(string path)
{
    public string FilePath { get; } = Path.GetFullPath(path);

    public GlobalPreferences Load()
    {
        try
        {
            using var input = File.OpenRead(FilePath);
            var settings = JsonSerializer.Deserialize<GlobalPreferences>(input, ProfileStore.JsonOptions);
            return Validate(settings);
        }
        catch (FileNotFoundException) { return new(); }
        catch (DirectoryNotFoundException) { return new(); }
        catch (JsonException ex) { throw new InvalidDataException("設定ファイルの JSON 形式が正しくありません。", ex); }
    }

    public void Save(GlobalPreferences settings) => ProfileStore.WriteAtomically(FilePath, Validate(settings));

    private static GlobalPreferences Validate(GlobalPreferences? settings) =>
        settings is not null && Enum.IsDefined(settings.TransferMode) && settings.TransferLimitMiB is >= 0 and <= 1024 &&
        settings.Clipboard is >= ClipboardMode.Manual and <= ClipboardMode.Off &&
        settings.NewConnectionOptions is not { IsValid: false } &&
        settings.DesktopBackgroundRgb is null or (>= 0 and <= 0xFFFFFF) &&
        (settings.RemoteKeyFavorites is not { } favorites ||
            favorites.All(favorite => favorite?.IsValid == true) &&
            favorites.Select(favorite => favorite.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() == favorites.Length) &&
        (settings.GroupDefaults is not { } groups ||
            groups.Keys.Distinct(StringComparer.OrdinalIgnoreCase).Count() == groups.Count &&
            groups.All(pair => pair.Key.Length > 0 && pair.Value?.IsValid == true))
            ? settings
            : throw new InvalidDataException("アプリ共通設定に無効な値があります。");
}
