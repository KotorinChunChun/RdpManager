using System.Text.Json;

namespace RdpManager.Core;

public enum ClipboardMode { Manual, AutomaticText, AutomaticAll, Off, ManualText }

public sealed record GlobalPreferences(ClipboardMode Clipboard = ClipboardMode.AutomaticAll, bool FullScreenOnMaximize = true,
    bool AutoReconnect = true, bool ConfirmReconnect = true, SessionOptions? NewConnectionOptions = null);

public sealed class GlobalPreferenceStore(string path)
{
    public GlobalPreferences Load()
    {
        try
        {
            using var input = File.OpenRead(path);
            var settings = JsonSerializer.Deserialize<GlobalPreferences>(input, ProfileStore.JsonOptions);
            return Validate(settings);
        }
        catch (FileNotFoundException) { return new(); }
        catch (DirectoryNotFoundException) { return new(); }
        catch (JsonException ex) { throw new InvalidDataException("アプリ共通設定を読み込めません。", ex); }
    }

    public void Save(GlobalPreferences settings) => ProfileStore.WriteAtomically(path, Validate(settings));

    private static GlobalPreferences Validate(GlobalPreferences? settings) =>
        settings is not null && settings.Clipboard is >= ClipboardMode.Manual and <= ClipboardMode.Off &&
        settings.NewConnectionOptions is not { IsValid: false }
            ? settings
            : throw new InvalidDataException("アプリ共通設定に無効な値があります。");
}
