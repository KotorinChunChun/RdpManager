namespace RdpManager.Core;

public static class CapturePathSafety
{
    private static readonly string[] RecordingExtensions = [".mp4", ".gif", ".apng"];
    private static readonly string[] ScreenshotExtensions = [".png"];
    private static readonly string[] AllCaptureExtensions = [".png", ".mp4", ".gif", ".apng"];

    public static bool IsLocalDrivePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Any(char.IsControl) || !Path.IsPathFullyQualified(path))
            return false;
        if (path.StartsWith(@"\\", StringComparison.Ordinal) || path.StartsWith("//", StringComparison.Ordinal))
            return false;
        try
        {
            string full = Path.GetFullPath(path);
            return full.Length >= 3 &&
                char.IsAsciiLetter(full[0]) &&
                full[1] == ':' &&
                full[2] == Path.DirectorySeparatorChar &&
                !full.StartsWith(@"\\", StringComparison.Ordinal);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    public static bool IsAllowedCaptureFile(string? path, bool? isRecording = null)
    {
        if (!IsLocalDrivePath(path))
            return false;
        string extension = Path.GetExtension(path!);
        string[] allowed = isRecording switch
        {
            true => RecordingExtensions,
            false => ScreenshotExtensions,
            null => AllCaptureExtensions
        };
        return allowed.Contains(extension, StringComparer.OrdinalIgnoreCase);
    }

    public static void EnsureNoReparsePoint(string path)
    {
        if (!IsLocalDrivePath(path))
            throw new IOException("ローカルドライブ上のパスを指定してください。");
        string full = Path.GetFullPath(path);
        if (HasReparseAttribute(full))
            throw new IOException("リンクやジャンクションを含むパスは使用できません。");
        string? parent = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(full));
        if (!string.IsNullOrEmpty(parent) && HasReparseAttribute(parent))
            throw new IOException("リンクやジャンクションを含むフォルダーは使用できません。");
    }

    private static bool HasReparseAttribute(string path)
    {
        if (!File.Exists(path) && !Directory.Exists(path))
            return false;
        return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
    }
}
