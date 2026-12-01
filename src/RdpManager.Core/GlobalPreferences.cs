using System.Text.Json;

namespace RdpManager.Core;

public enum ClipboardMode { Manual, AutomaticText, AutomaticAll, Off, ManualText }

public sealed record GlobalPreferences(ClipboardMode Clipboard = ClipboardMode.AutomaticAll, bool FullScreenOnMaximize = true,
    bool AutoReconnect = true, bool ConfirmReconnect = true, SessionOptions? NewConnectionOptions = null,
    int? DesktopBackgroundRgb = null);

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
        settings is not null && settings.Clipboard is >= ClipboardMode.Manual and <= ClipboardMode.Off &&
        settings.NewConnectionOptions is not { IsValid: false } &&
        settings.DesktopBackgroundRgb is null or (>= 0 and <= 0xFFFFFF)
            ? settings
            : throw new InvalidDataException("アプリ共通設定に無効な値があります。");
}
