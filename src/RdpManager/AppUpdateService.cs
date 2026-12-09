using System.Diagnostics;
using System.Reflection;
using Microsoft.Win32;
using RdpManager.Core;

namespace RdpManager;

/// <summary>
/// Self-update from GitHub Releases. The release channel is fixed when the installer is built: a stable build follows
/// ordinary releases and a development build follows pre-releases. Local builds, ZIP copies and the test edition never
/// update themselves, because the setup replaces the registered installation, not the running copy.
/// </summary>
internal sealed class AppUpdateService : IDisposable
{
    private const string TempPrefix = "RdpManager-update-";
    private readonly ReleaseUpdateClient? _client;

    internal AppUpdateService(bool isTest)
        : this(BuildChannel(), isTest ? "検証版（--test）では更新を確認しません。通常の起動から更新してください。" : null, null)
    {
    }

    internal AppUpdateService(ReleaseChannel? channel, string? unavailable, ReleaseUpdateClient? client)
    {
        Channel = channel;
        Current = ReleaseUpdateClient.Normalize(typeof(AppUpdateService).Assembly.GetName().Version ?? new Version(0, 0));
        UnavailableReason = unavailable ?? (channel is null
            ? "開発中のビルドのため、自動更新はありません。"
            : client is null && !IsManagedInstall()
                ? "セットアップで導入した RdpManager ではないため、ここからは更新できません。"
                : null);
        if (UnavailableReason is null)
            _client = client ?? new ReleaseUpdateClient(Current);
    }

    internal ReleaseChannel? Channel { get; }
    internal Version Current { get; }
    internal string? UnavailableReason { get; }
    internal bool Available => _client is not null;

    internal string ChannelName => Channel switch
    {
        ReleaseChannel.Stable => "通常版",
        ReleaseChannel.Development => "開発版",
        _ => "ローカルビルド"
    };

    internal string Description => Channel switch
    {
        ReleaseChannel.Stable => $"{ChannelName} {Current}（GitHub の通常リリースで更新）",
        ReleaseChannel.Development => $"{ChannelName} {Current}（GitHub のプレリリースで更新）",
        _ => $"{ChannelName} {Current}"
    };

    internal Task<AvailableUpdate?> CheckAsync(CancellationToken cancel = default) =>
        _client?.CheckAsync(Current, Channel!.Value, cancel) ?? Task.FromResult<AvailableUpdate?>(null);

    /// <summary>Downloads and verifies the setup into a fresh temporary folder.</summary>
    internal async Task<string> DownloadAsync(AvailableUpdate update, IProgress<long>? progress, CancellationToken cancel = default)
    {
        if (_client is null)
            throw new InvalidOperationException(UnavailableReason);
        var directory = Directory.CreateTempSubdirectory(TempPrefix);
        try
        {
            string path = await _client.DownloadAsync(update, directory.FullName, progress, cancel);
            var info = FileVersionInfo.GetVersionInfo(path);
            var fileVersion = new Version(info.FileMajorPart, info.FileMinorPart, info.FileBuildPart, info.FilePrivatePart);
            if (fileVersion != update.Version)
                throw new InvalidDataException("セットアップのファイル版が更新先の版と一致しません。");
            return path;
        }
        catch
        {
            TryDeleteDirectory(directory.FullName);
            throw;
        }
    }

    /// <summary>
    /// Starts the verified setup. Its prepare step asks this instance to stop through the management endpoint and
    /// starts the updated version afterwards, restoring whether the window was shown.
    /// </summary>
    internal static Process Launch(string setup)
    {
        var start = new ProcessStartInfo(setup)
        {
            UseShellExecute = false,
            WorkingDirectory = Path.GetDirectoryName(setup)!
        };
        foreach (string argument in new[] { "/SILENT", "/SUPPRESSMSGBOXES", "/NORESTART", "/LOG=" + LogPath(setup) })
            start.ArgumentList.Add(argument);
        return Process.Start(start) ?? throw new IOException("セットアップを開始できません。");
    }

    internal static string LogPath(string setup) => Path.Combine(Path.GetDirectoryName(setup)!, "setup.log");

    /// <summary>Removes downloads left by earlier updates. A folder still in use is skipped.</summary>
    internal static void CleanStale()
    {
        try
        {
            foreach (var directory in new DirectoryInfo(Path.GetTempPath()).EnumerateDirectories(TempPrefix + "*"))
                if (directory.LastWriteTimeUtc < DateTime.UtcNow.AddDays(-1))
                    TryDeleteDirectory(directory.FullName);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
        }
    }

    public void Dispose() => _client?.Dispose();

    private static ReleaseChannel? BuildChannel()
    {
        string? value = typeof(AppUpdateService).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(attribute => attribute.Key == "ReleaseChannel")?.Value;
        return Enum.TryParse(value, ignoreCase: false, out ReleaseChannel channel) && Enum.IsDefined(channel) ? channel : null;
    }

    /// <summary>True when this executable is the one registered by the KotorinToys-compatible setup.</summary>
    private static bool IsManagedInstall()
    {
        try
        {
            string root = Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);
            using var registry = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, RegistryView.Registry64);
            using var key = registry.OpenSubKey($@"Software\Microsoft\Windows\CurrentVersion\Uninstall\{ReleaseUpdateClient.AppId}_is1");
            return key?.GetValue("InstallLocation") is string installed && !string.IsNullOrWhiteSpace(installed) &&
                string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(installed)), root, StringComparison.OrdinalIgnoreCase) &&
                File.Exists(Path.Combine(root, "tool.json"));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or System.Security.SecurityException)
        {
            return false;
        }
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            Directory.Delete(path, recursive: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
        }
    }
}
