using System.Diagnostics;
using System.Text;
using RdpManager.Core;

namespace RdpManager.Windows;

internal sealed class OfficialRdpLaunch : IDisposable
{
    private readonly string _file;
    private readonly string _executable = Path.Combine(Environment.SystemDirectory, "mstsc.exe");
    private bool _started;
    private readonly bool _prompt;

    internal OfficialRdpLaunch(string dataDirectory, Profile target, bool prompt = false)
    {
        _prompt = prompt;
        var current = target.Monitors.Mode == MonitorMode.Selected ? DesktopMonitorMap.Read() : null;
        string configuration = MakeConfiguration(target, current);
        if (!File.Exists(_executable))
            throw new FileNotFoundException("Windows標準のリモートデスクトップ接続が見つかりません。");
        string directory = Path.Combine(dataDirectory, "official-rdp");
        Directory.CreateDirectory(directory);
        _file = Path.Combine(directory, $"{Guid.NewGuid():N}.rdp");
        try
        {
            using var output = new StreamWriter(new FileStream(_file, FileMode.CreateNew), Encoding.Unicode);
            output.Write(configuration);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            TryDelete(_file);
            throw;
        }
    }

    internal uint Start()
    {
        var info = new ProcessStartInfo(_executable) { UseShellExecute = false };
        info.ArgumentList.Add(_file);
        if (_prompt)
            info.ArgumentList.Add("/prompt");
        var process = Process.Start(info) ?? throw new InvalidOperationException("Windows標準のリモートデスクトップ接続を起動できません。");
        uint id = (uint)process.Id;
        _started = true;
        process.Exited += (_, _) =>
        {
            TryDelete(_file);
            process.Dispose();
        };
        process.EnableRaisingEvents = true;
        return id;
    }

    internal static string MakeConfiguration(Profile target, DesktopMonitor[]? current = null)
    {
        target.Validate();
        if (target.UserName.Any(char.IsControl))
            throw new InvalidDataException("利用アカウントに改行などの制御文字が含まれています。");

        var options = target.Options;
        bool fullScreen = target.Monitors.UsesStandardFullScreen;
        int audioMode = options.Speaker.Id switch { "remote" => 1, "none" => 2, _ => 0 };
        var lines = new List<string>
        {
            $"full address:s:{target.Address}",
            $"screen mode id:i:{(fullScreen ? 2 : 1)}",
            $"use multimon:i:{(fullScreen ? 1 : 0)}",
            $"desktopwidth:i:{options.Width}",
            $"desktopheight:i:{options.Height}",
            $"audiomode:i:{audioMode}",
            $"audiocapturemode:i:{(options.Microphone.Id == AudioChoice.Disabled.Id ? 0 : 1)}",
            $"keyboardhook:i:{(options.ShortcutsToRemote ? 1 : 0)}",
            $"smart sizing:i:{(options.ShrinkToFit ? 1 : 0)}",
            "redirectclipboard:i:0",
            "drivestoredirect:s:",
            "redirectprinters:i:0",
            "redirectcomports:i:0",
            "redirectsmartcards:i:0",
            "redirectwebauthn:i:0",
            "devicestoredirect:s:"
        };
        if (target.Monitors.Mode == MonitorMode.Selected)
            lines.Add($"selectedmonitors:s:{SelectedIds(target.Monitors, current)}");
        if (target.UserName.Length != 0)
            lines.Add($"username:s:{target.UserName}");
        if (target.GatewayHost.Length != 0)
        {
            lines.Add($"gatewayhostname:s:{target.GatewayHost}");
            lines.Add("gatewayusagemethod:i:1");
            lines.Add("gatewayprofileusagemethod:i:1");
            lines.Add("gatewaycredentialssource:i:4");
        }
        return string.Join("\r\n", lines) + "\r\n";
    }

    private static string SelectedIds(MonitorSelection selection, DesktopMonitor[]? current)
    {
        if (current is null && selection.Displays is null)
            return MonitorSelection.FromSelectedIds(selection.Ids).Ids!;
        current ??= DesktopMonitorMap.Read();
        var ids = selection.Displays is null ? DesktopMonitorMap.StandardIds(current) : null;
        var selected = DesktopMonitorMap.ResolveStandard(selection, current, ids);
        if (!DesktopMonitorMap.IsContiguous(selected))
            throw new InvalidDataException("標準RDPの全画面で使うモニターは、辺が接する画面を選んでください。");
        ids ??= DesktopMonitorMap.StandardIds(current);
        return string.Join(',', selected.Select(monitor => ids[monitor.DeviceName].ToString(System.Globalization.CultureInfo.InvariantCulture)));
    }

    private static void TryDelete(string file)
    {
        try { File.Delete(file); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    public void Dispose()
    {
        if (!_started)
            TryDelete(_file);
    }
}
