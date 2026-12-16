namespace RdpManager.Core;

public static class CapturePathSafety
{
    private static readonly string[] RecordingExtensions = [".mp4", ".gif", ".apng"];
    private static readonly string[] ScreenshotExtensions = [".png"];
    private static readonly string[] AllCaptureExtensions = [".png", ".mp4", ".gif", ".apng"];

    // Folders and files chosen by the user (recordings, screenshots and their history) may be on a network share or in a
    // cloud-synced folder such as OneDrive. Only Win32 device paths and control characters are refused for them.
    public static bool IsSaveLocation(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Any(char.IsControl) || !Path.IsPathFullyQualified(path) ||
            path.Replace('/', '\\').StartsWith(@"\\?\", StringComparison.Ordinal) ||
            path.Replace('/', '\\').StartsWith(@"\\.\", StringComparison.Ordinal))
            return false;
        try
        {
            _ = Path.GetFullPath(path);
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    // Directories the app creates for itself must be on a local drive and must not be links (see EnsureNoReparsePoint).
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
        if (!IsSaveLocation(path))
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
