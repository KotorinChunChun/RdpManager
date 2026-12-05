namespace RdpManager.Core;

public enum RecordingFormat { Mp4, Gif, Apng }

public sealed record RecordingPreference(string Directory, RecordingFormat Format, int Fps, bool Pointer,
    string? Microphone = null, bool RemoteAudio = false)
{
    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(Directory) || !Path.IsPathFullyQualified(Directory))
            throw new InvalidDataException("録画の保存先を絶対パスで指定してください。");
        if (!Enum.IsDefined(Format) || (Format == RecordingFormat.Mp4 ? Fps != 30 : Fps is not (1 or 2 or 5 or 10)) ||
            Format != RecordingFormat.Mp4 && (Microphone is not null || RemoteAudio))
            throw new InvalidDataException("録画形式、フレームレート、音源の組み合わせを確認してください。");
    }
}
