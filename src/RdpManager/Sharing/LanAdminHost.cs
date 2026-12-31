using System.ComponentModel;
using System.Diagnostics;
using System.Security.Principal;
using Microsoft.Win32;

namespace RdpManager.Sharing;

// Separate, attended sharing process. Never raise the catalog, RDP clients or the updater.
// No credentials or connection codes are passed to this entry point.
internal static class LanAdminHost
{
    private const string Start = "--lan-admin-startup";
    private const string Open = "--lan-admin-open";
    private const string Tray = "--lan-admin-tray";
    private const string StartupKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string StartupName = "RdpManager.LanAdmin";
    private const string HostMutex = @"Local\RdpManager.LanAdmin";
    internal static bool IsElevated { get; } = Elevated();

    private static bool Elevated()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
    }

    internal static string PrivilegeText(bool elevated) =>
        (elevated ? "管理者アプリも操作可" : "通常アプリのみ操作可") + "　UAC は共有元で確認（共有は一時停止）";

    private static string Executable => Environment.ProcessPath ?? throw new InvalidOperationException("実行ファイルを確認できません。");

    internal static string StartupCommand(string path)
    {
        if (!Path.IsPathFullyQualified(path) || path.Contains('"') ||
            !string.Equals(Path.GetFileName(path), "RdpManager.exe", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("通常版の RdpManager.exe から設定してください。");
        string command = $"\"{path}\" {Start}";
        if (command.Length > 260) throw new InvalidOperationException("自動起動のパスが長すぎます。");
        return command;
    }

    internal static bool IsRegistered()
    {
        using var run = Registry.CurrentUser.OpenSubKey(StartupKey);
        return run?.GetValue(StartupName) is string command && IsOurCommand(command, Executable);
    }

    internal static bool IsOurCommand(string? command, string path) =>
        string.Equals(command, StartupCommand(path), StringComparison.OrdinalIgnoreCase);

    internal static void Register(bool enable)
    {
        var command = StartupCommand(Executable);
        using var run = Registry.CurrentUser.CreateSubKey(StartupKey, writable: true);
        if (run.GetValue(StartupName) is { } previous && !IsOurCommand(previous as string, Executable))
            throw new InvalidOperationException("別の場所の RdpManager で登録済みです。登録したアプリから解除してください。");
        if (enable) run.SetValue(StartupName, command, RegistryValueKind.String);
        else run.DeleteValue(StartupName, throwOnMissingValue: false);
    }

    internal static ProcessStartInfo LaunchOptions(string app, bool show, bool test) => new(app)
    {
        Verb = "runas",
        UseShellExecute = true,
        WorkingDirectory = Path.GetDirectoryName(app)!,
        Arguments = (show ? Open : Tray) + (test ? " --test" : "")
    };

    internal static bool Launch(bool show, bool test)
    {
        if (!string.Equals(Path.GetFileName(Executable), "RdpManager.exe", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("RdpManager.exe から起動してください。");
        try
        {
            using var process = Process.Start(LaunchOptions(Executable, show, test));
            return process != null;
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223) { return false; }
    }

    internal static bool IsStartupError(Exception ex) =>
        ex is UnauthorizedAccessException or IOException or Win32Exception or InvalidOperationException or System.Security.SecurityException;

    internal static bool TryRun(string[] args)
    {
        if (args.Length == 0 || args[0] is not (Start or Open or Tray)) return false;
        try
        {
            bool test = args is [_, "--test"];
            if (args.Length != 1 && !test) return true;
            if (args[0] == Start)
            {
                // The normal user starts first. Windows asks for approval each sign-in;
                // decline leaves the host stopped and never triggers a retry.
                if (test || !IsRegistered()) return true;
                if (!IsElevated) { Launch(show: false, test: false); return true; }
            }
            if (!IsElevated) return true;
            using var mutex = new Mutex(false, HostMutex + (test ? ".Test" : ""), out bool first);
            if (!first)
            {
                if (args[0] == Open)
                    Notice("管理者用の共有は常駐中です。通知領域の「RdpManager 管理者共有」から開いてください。");
                return true;
            }
            using var context = new Resident(test);
            if (args[0] == Open) context.ShowHost();
            Application.Run(context);
        }
        catch (Exception ex) when (IsStartupError(ex))
        {
            Notice("管理者用の共有を開始できませんでした。\n" + ex.Message);
        }
        return true;
    }

    private static void Notice(string message)
    {
        using var notice = new NoticeDialog(message);
        notice.ShowDialog();
    }

    private sealed class Resident : ApplicationContext
    {
        private readonly bool _test;
        private readonly NotifyIcon _icon;
        private readonly ContextMenuStrip _menu = new();
        private LanHostWindow? _host;

        internal Resident(bool test)
        {
            _test = test;
            _menu.Items.Add("このPCを共有…", null, (_, _) => ShowHost());
            _menu.Items.Add("管理者共有を終了", null, (_, _) =>
            {
                if (_host?.Listening == true)
                {
                    ShowHost();
                    using var confirm = new NoticeDialog("共有と受付を停止し、管理者用の常駐を終了しますか？",
                        true, "停止して終了", defaultToCancel: true);
                    if (confirm.ShowDialog(_host) != DialogResult.OK) return;
                }
                _host?.Close();
                ExitThread();
            });
            _icon = new NotifyIcon
            {
                Icon = Ui.AppIcon, ContextMenuStrip = _menu, Text = "RdpManager 管理者共有（待機）", Visible = true
            };
            _icon.DoubleClick += (_, _) => ShowHost();
        }

        internal void ShowHost()
        {
            if (_host is { IsDisposed: false }) { _host.Activate(); return; }
            var window = _host = new LanHostWindow(adminHost: true, isTest: _test);
            window.Changed += () => _icon.Text = "RdpManager 管理者共有" +
                (window.Sharing ? "（共有中）" : window.Listening ? "（受付中）" : "（待機）");
            window.FormClosed += (_, _) =>
            {
                _host = null;
                _icon.Text = "RdpManager 管理者共有（待機）";
            };
            window.Show();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _host?.Dispose();
                _icon.Visible = false;
                _icon.Dispose();
                _menu.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
