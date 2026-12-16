namespace RdpManager.Core;

public enum RecordingFormat { Mp4, Gif, Apng }

public sealed record RecordingPreference(string Directory, RecordingFormat Format, int Fps, bool Pointer,
    string? Microphone = null, bool RemoteAudio = false, int ScreenMask = 0,
    bool CombineScreens = false, string? Title = null, Guid[]? ScreenIds = null)
{
    public const int TitleMaxLength = 60;

    public static int[] SelectedScreens(int screenMask, int count) => Enumerable.Range(0, count)
        .Where(index => screenMask == 0 || (screenMask & (1 << index)) != 0).ToArray();
    public void Validate()
    {
        if (!CapturePathSafety.IsLocalDrivePath(Directory))
            throw new InvalidDataException("録画の保存先にはローカルドライブ上の絶対パスを指定してください。");
        if (Title is not null && (Title.Length > TitleMaxLength || Title.Any(char.IsControl)))
            throw new InvalidDataException($"録画タイトルは制御文字を含まない{TitleMaxLength}文字以内で入力してください。");
        if (Microphone is not null && (string.IsNullOrWhiteSpace(Microphone) || Microphone.Length > 512 || Microphone.Any(char.IsControl)))
            throw new InvalidDataException("録画する録音機器の指定を確認してください。");
        if (ScreenIds is { } ids && (ids.Length == 0 || ids.Length > VirtualMonitorLimits.MaximumCount ||
            ids.Any(id => id == Guid.Empty) || ids.Distinct().Count() != ids.Length))
            throw new InvalidDataException("録画する画面の指定が正しくありません。");
        if (ScreenMask < 0 || ScreenMask >= 1 << VirtualMonitorLimits.MaximumCount)
            throw new InvalidDataException("録画する画面を確認してください。");
        if (!Enum.IsDefined(Format) || (Format == RecordingFormat.Mp4 ? Fps != 30 : Fps is not (1 or 2 or 5 or 10)) ||
            Format != RecordingFormat.Mp4 && (Microphone is not null || RemoteAudio))
            throw new InvalidDataException("録画形式、フレームレート、音源の組み合わせを確認してください。");
    }
}
