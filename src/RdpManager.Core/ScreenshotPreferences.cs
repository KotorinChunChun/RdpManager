using System.Text.Json;

namespace RdpManager.Core;

public sealed class ScreenshotPreferences(string path)
{
    private readonly string _path = Path.GetFullPath(path);

    public string Folder()
    {
        try
        {
            using var input = File.OpenRead(_path);
            return Normalize(JsonSerializer.Deserialize<string>(input, ProfileStore.JsonOptions) ?? "");
        }
        catch (FileNotFoundException)
        {
            return "";
        }
        catch (DirectoryNotFoundException)
        {
            return "";
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException("スクリーンショットの保存先設定を読み込めません。", ex);
        }
    }

    public void Save(string folder) => ProfileStore.WriteAtomically(_path, Normalize(folder));

    private static string Normalize(string folder)
    {
        string value = folder.Trim();
        if (value.Length == 0)
            return "";
        if (!CapturePathSafety.IsLocalDrivePath(value))
            throw new InvalidDataException("スクリーンショットの保存先にはローカルフォルダーのフルパスを入力してください。");
        string fullPath = Path.GetFullPath(value);
        if (File.Exists(fullPath))
            throw new InvalidDataException("スクリーンショットの保存先にはフォルダーを指定してください。");
        CapturePathSafety.EnsureNoReparsePoint(fullPath);
        return fullPath;
    }
}
