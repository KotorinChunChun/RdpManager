using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using Microsoft.Win32;

if (args is not [var operation, var product, var directory, var resultPath, ..])
    return 1;

try
{
    string executable = RegisteredExecutable(product, directory);
    if (operation == "prepare" && args.Length == 4)
        Report(await Prepare(executable, product));
    else if (operation == "restart" && args is [_, _, _, _, var version, "hidden" or "visible"])
        Restart(executable, product, version, args[5] == "hidden");
    else
        throw new IOException("セットアップの操作指定が不正です。");
    return 0;
}
catch (OperationCanceledException)
{
    Report("制限時間内に正常終了を確認できなかったため、更新を中止しました。");
    return 1;
}
catch (Exception error) when (error is IOException or UnauthorizedAccessException or Win32Exception or ArgumentException or InvalidOperationException)
{
    Report(error.Message);
    return 1;
}

void Report(string text) => File.WriteAllText(resultPath, text, Encoding.UTF8);

static async Task<string> Prepare(string executable, string product)
{
    using var running = FindInstance(executable, product);
    string mode = running is null ? "stopped" : running.MainWindowHandle != IntPtr.Zero ? "visible" : "hidden";
    // 共通補助が製品定義、実行パス、セッション、IPCのPIDを照合し、対象の終了を待つ。
    var maintenance = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "KotorinToys.Maintenance.exe"))
    {
        WorkingDirectory = Path.GetDirectoryName(executable)!,
        UseShellExecute = false,
        CreateNoWindow = true,
        RedirectStandardOutput = true,
        RedirectStandardError = true
    };
    foreach (string argument in new[] { "--product", product, "--root", Path.GetDirectoryName(executable)!, "--operation", "update" })
        maintenance.ArgumentList.Add(argument);
    using var stopped = Process.Start(maintenance) ?? throw new IOException("共通メンテナンスを開始できません。");
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(35));
    var stdout = stopped.StandardOutput.ReadToEndAsync(timeout.Token);
    var stderr = stopped.StandardError.ReadToEndAsync(timeout.Token);
    await stopped.WaitForExitAsync(timeout.Token);
    await stdout;
    string reason = (await stderr).Trim();
    if (stopped.ExitCode != 0)
        throw new IOException(reason.Length == 0 ? "正常終了を確認できないため更新を中止しました。" : reason);
    if (running is not null && (!running.HasExited || running.ExitCode != 0))
        throw new IOException("更新前のプロセスが正常終了しなかったため、更新を中止しました。");
    using var remaining = FindInstance(executable, product);
    if (remaining is not null)
        throw new IOException("導入先の実行ファイルが使用中のため、更新を中止しました。");
    return mode;
}

static void Restart(string executable, string product, string version, bool hidden)
{
    var info = FileVersionInfo.GetVersionInfo(executable);
    if (!Version.TryParse(version, out var desired) || desired.Build < 0 ||
        new Version(info.FileMajorPart, info.FileMinorPart, info.FileBuildPart, info.FilePrivatePart) !=
            new Version(desired.Major, desired.Minor, desired.Build, Math.Max(0, desired.Revision)))
        throw new IOException("更新後の実行ファイルの版を確認できません。");

    using var running = FindInstance(executable, product);
    if (running is not null)
        return;
    var start = new ProcessStartInfo(executable)
    {
        UseShellExecute = false,
        WorkingDirectory = Path.GetDirectoryName(executable)!
    };
    if (hidden)
        start.ArgumentList.Add("--startup");
    using var launched = Process.Start(start) ?? throw new IOException("更新後の RdpManager を起動できません。");
    if (launched.WaitForExit(500))
        throw new IOException("更新後の RdpManager が起動直後に終了しました。");
}

static string RegisteredExecutable(string product, string directory)
{
    if (product.Length == 0 || !product.All(char.IsAsciiLetterOrDigit))
        throw new IOException("セットアップの製品名が不正です。");
    string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
    using var registry = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, RegistryView.Registry64);
    using var key = registry.OpenSubKey($@"Software\Microsoft\Windows\CurrentVersion\Uninstall\KotorinToys.{product}_is1");
    if (key?.GetValue("InstallLocation") is not string installed || string.IsNullOrWhiteSpace(installed) ||
        !string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(installed)), root, StringComparison.OrdinalIgnoreCase))
        throw new IOException("正式導入の登録先と更新先が一致しません。");
    string executable = Path.Combine(root, product + ".exe");
    if (!File.Exists(executable) || FileVersionInfo.GetVersionInfo(executable).ProductName != product)
        throw new IOException("導入先の実行ファイルの製品名が一致しません。");
    return executable;
}

static Process? FindInstance(string executable, string product)
{
    using var current = Process.GetCurrentProcess();
    var processes = Process.GetProcessesByName(product);
    Process? match = null;
    try
    {
        foreach (var process in processes)
        {
            if (process.HasExited || process.SessionId != current.SessionId)
                continue;
            string? path = process.MainModule?.FileName;
            if (!string.Equals(path, executable, StringComparison.OrdinalIgnoreCase))
                continue;
            if (match is not null)
                throw new IOException("正式導入の実行プロセスを一意に確認できません。");
            _ = process.SafeHandle;
            match = process;
        }
        return match;
    }
    catch
    {
        match = null;
        throw;
    }
    finally
    {
        foreach (var process in processes)
            if (process != match)
                process.Dispose();
    }
}
