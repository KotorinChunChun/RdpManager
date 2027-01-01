using System.Globalization;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using RdpManager.Core;

namespace RdpManager.Windows;

internal sealed record RunningRdpSettings(Profile Profile, string Source)
{
    internal static RunningRdpSettings Read(ExternalWindow window)
    {
        string? command = null;
        if (DesktopWindows.IsRdpWindow(window.Handle, window.ProcessId) && DesktopWindows.IsRemoteDesktopProcess(window.ProcessId))
        {
            // Query only the selected local client. Its command line is never logged or stored.
            object? process = null;
            try
            {
                process = Marshal.BindToMoniker($@"winmgmts:\\.\root\cimv2:Win32_Process.Handle='{window.ProcessId}'");
                command = (string?)((dynamic)process).CommandLine;
            }
            catch (Exception ex) when (ex is COMException or UnauthorizedAccessException or
                InvalidCastException or Microsoft.CSharp.RuntimeBinder.RuntimeBinderException) { }
            finally
            {
                if (process is not null && Marshal.IsComObject(process))
                    Marshal.ReleaseComObject(process);
            }
        }
        var result = Resolve(window.Title, Arguments(command), Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "Default.rdp"));
        var profile = result.Profile;
        if (profile.Host.Length == 0 || profile.UserName.Length != 0) return result;
        try
        {
            string server = profile.Port == 3389 ? profile.Host : profile.Address;
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Terminal Server Client\Servers\" + server);
            if (key?.GetValue("UsernameHint") is string hint && !string.IsNullOrWhiteSpace(hint))
                return new(profile with { UserName = hint }, result.Source + " アカウント名は Windows の保存候補です。");
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or System.Security.SecurityException) { }
        return result;
    }

    internal static RunningRdpSettings Resolve(string title, IReadOnlyList<string> args, string defaultFile)
    {
        string? Argument(string prefix) => args.LastOrDefault(s => s.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))?[prefix.Length..];
        string? file = args.FirstOrDefault(s => !s.StartsWith('/') && s.EndsWith(".rdp", StringComparison.OrdinalIgnoreCase));
        var fileProfile = ReadLocalFile(file);
        var fromCommand = Address(Argument("/v:"));
        var fromTitle = TitleAddress(title);
        var target = fromCommand ?? (fileProfile is null ? fromTitle : (fileProfile.Host, fileProfile.Port));

        // Default.rdp belongs to the user, not to a specific window. Only use it for a matching endpoint.
        string? settingsFile = file;
        if (file is null && target is not null)
        {
            fileProfile = ReadLocalFile(defaultFile);
            settingsFile = defaultFile;
        }
        if (fileProfile is not null && target is { } endpoint &&
            (!fileProfile.Host.Equals(endpoint.Host, StringComparison.OrdinalIgnoreCase) || fileProfile.Port != endpoint.Port))
            fileProfile = null;

        var profile = fileProfile ?? new Profile();
        var options = profile.Options with
        {
            Width = Dimension(Argument("/w:"), profile.Options.Width),
            Height = Dimension(Argument("/h:"), profile.Options.Height)
        };
        string source = fromCommand is not null ? "接続先は起動引数 /v の値です。" :
            file is not null && fileProfile is not null ? "接続先は起動時の RDP ファイルの値です。" :
            fromTitle is not null ? "接続先はウィンドウ名からの候補です。" : "接続先を読み取れませんでした。PC名またはIPアドレスを入力してください。";
        if (fileProfile is not null)
            source += $" 設定元は {Path.GetFileName(settingsFile)} です。";
        source += " 指定のない解像度・音声にはアプリの既定値を表示しています。";
        if (fromTitle is { } caption && target is { } destination && !caption.Host.Equals(destination.Host, StringComparison.OrdinalIgnoreCase))
            source += $" ウィンドウ名の候補（{caption.Host}）と異なるため、接続先を確認してください。";
        return new(profile with
        {
            Name = fileProfile is not null && file is not null && !Guid.TryParseExact(fileProfile.Name, "N", out _)
                ? fileProfile.Name : target?.Host ?? "",
            Host = target?.Host ?? "", Port = target?.Port ?? 3389, Options = options,
            Monitors = !profile.Monitors.UsesStandardFullScreen && args.Contains("/multimon", StringComparer.OrdinalIgnoreCase)
                ? new MonitorSelection(MonitorMode.All) : profile.Monitors
        }, source);
    }

    private static Profile? ReadLocalFile(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path) || path.StartsWith(@"\\") ||
            !path.EndsWith(".rdp", StringComparison.OrdinalIgnoreCase)) return null;
        try
        {
            if (new DriveInfo(Path.GetPathRoot(path)!).DriveType is not (DriveType.Fixed or DriveType.Removable or DriveType.Ram) ||
                new FileInfo(path).Length > 1024 * 1024) return null;
            return RdpImport.Read(path);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    internal static (string Host, int Port)? TitleAddress(string title)
    {
        foreach (string suffix in new[] { " - リモート デスクトップ接続", " - Remote Desktop Connection" })
        {
            if (!title.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)) continue;
            var fields = title[..^suffix.Length].Split(" - ", StringSplitOptions.TrimEntries);
            return Address(fields[^1]);
        }
        return null;
    }

    private static (string Host, int Port)? Address(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        try
        {
            var endpoint = RdpImport.ParseAddress(value.Trim());
            new Profile { Name = endpoint.Host, Host = endpoint.Host, Port = endpoint.Port }.Validate();
            return endpoint;
        }
        catch (InvalidDataException) { return null; }
    }

    private static int Dimension(string? text, int fallback) =>
        int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out int n) &&
        n is >= SessionOptions.MinDimension and <= SessionOptions.MaxDimension ? n : fallback;

    private static string[] Arguments(string? command)
    {
        if (string.IsNullOrWhiteSpace(command)) return [];
        nint argv = CommandLineToArgvW(command, out int count);
        if (argv == 0) return [];
        try
        {
            return Enumerable.Range(1, Math.Max(0, count - 1)).Select(i =>
                Marshal.PtrToStringUni(Marshal.ReadIntPtr(argv, i * IntPtr.Size)) ?? "").ToArray();
        }
        finally { LocalFree(argv); }
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern nint CommandLineToArgvW(string command, out int count);
    [DllImport("kernel32.dll")]
    private static extern nint LocalFree(nint memory);
}
