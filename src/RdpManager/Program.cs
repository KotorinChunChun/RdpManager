using KotorinToys.Integration;
using RdpManager.Core;

namespace RdpManager;

internal static class Program
{
    internal const string ToolId = "rdp-manager";

    [STAThread]
    private static void Main(string[] args)
    {
        ApplicationConfiguration.Initialize();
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
            return;
        }

        string dataDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), dataName);
        ScreenshotDragFiles.CleanStale();
        AppUpdateService.CleanStale();
        var store = new ProfileStore(Path.Combine(dataDirectory, "profiles.json"));
        var resolutions = new ResolutionPresetStore(Path.Combine(dataDirectory, "resolution-presets.json"));
        using var window = new MainForm(store, resolutions, isTest);
        using var context = new ApplicationContext();
        window.FormClosed += (_, _) => context.ExitThread();
        using var endpoint = new ManagementEndpoint(toolId, window, window.ShowManager, window.RequestManagementStop,
            window.ManagementStopBlockReason);
        if (!silent)
            window.ShowManager();
        Application.Run(context);
    }
}
