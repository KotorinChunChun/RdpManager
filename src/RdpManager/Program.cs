using KotorinToys.Integration;
using RdpManager.Core;
using RdpManager.RemoteDesktop;
using RdpManager.Windows;

namespace RdpManager;

internal static class Program
{
    internal const string ToolId = "rdp-manager";

    [STAThread]
    private static void Main(string[] args)
    {
        ApplicationConfiguration.Initialize();
        if (Sharing.LanAdminHost.TryRun(args)) return;
        if (RunManager(args) is not { } setup)
            return;

        try
        {
            using var process = AppUpdateService.Launch(setup);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            using var notice = new NoticeDialog("更新用のセットアップを開けませんでした。\n" + error.Message)
            {
                StartPosition = FormStartPosition.CenterScreen
            };
            notice.ShowDialog();
        }
    }

    private static string? RunManager(string[] args)
    {
        bool isTest = args.Contains("--test", StringComparer.OrdinalIgnoreCase);
        bool silent = args.Contains("--startup", StringComparer.OrdinalIgnoreCase);
        string dataName = isTest ? "RdpManager.Test" : "RdpManager";
        string toolId = isTest ? ToolId + "-test" : ToolId;
        using var instance = new Mutex(true, @"Local\RdpManager.Catalog" + (isTest ? ".Test" : ""), out bool ownsMutex);
        if (!ownsMutex)
        {
            if (!silent && ManagementEndpoint.ShowExisting(toolId) is { } reason)
            {
                using var notice = new NoticeDialog(reason) { StartPosition = FormStartPosition.CenterScreen };
                notice.ShowDialog();
            }
            return null;
        }

        try
        {
            string dataDirectory = LocalDirectorySecurity.EnsureUserDirectory(
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), dataName));
            ScreenshotDragFiles.CleanStale();
            DualMonitorClipboard.CleanStale();
            AppUpdateService.CleanStale();
            var store = new ProfileStore(Path.Combine(dataDirectory, "profiles.json"));
            var resolutions = new ResolutionPresetStore(Path.Combine(dataDirectory, "resolution-presets.json"));
            using var window = new MainForm(store, resolutions, isTest);
            using var context = new ApplicationContext();
            window.FormClosed += (_, _) => ActiveXShutdown.ExitWhenReady(context.ExitThread);
            using var endpoint = new ManagementEndpoint(toolId, window, window.ShowManager, window.RequestManagementStop,
                window.ManagementStopBlockReason, disconnectBlock: window.DisconnectExitBlockReason,
                disconnect: window.RequestDisconnectExit);
            if (!silent)
                window.ShowManager();
            Application.Run(context);
            return window.PendingUpdateSetup;
        }
        finally
        {
            instance.ReleaseMutex();
        }
    }
}
