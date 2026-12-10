using System.Net;
using System.Text;
using RdpManager;
using RdpManager.Core;

internal static partial class Program
{
    private static void VerifySelfUpdate(string directory)
    {
        using (var local = new AppUpdateService(isTest: false))
            Require(!local.Available && local.Channel is null && local.UnavailableReason!.Contains("開発中のビルド"),
                "A build without a release channel must not look for updates.");
        using (var edition = new AppUpdateService(isTest: true))
            Require(!edition.Available && edition.UnavailableReason!.Contains("検証版"),
                "The test edition must not update the shared installation.");

        var current = ReleaseUpdateClient.Normalize(typeof(AppUpdateService).Assembly.GetName().Version!);
        string next = $"{current.Major}.{current.Minor}.{current.Build + 1}";
        var releases = new FixedReleaseList(next);
        var store = new ProfileStore(Path.Combine(directory, "self-update", "profiles.json"));
        using (var stable = new AppUpdateService(ReleaseChannel.Stable, null, new ReleaseUpdateClient(current, releases)))
            Require(Pump(stable.CheckAsync()) is null, "A stable build must ignore pre-releases.");

        var updates = new AppUpdateService(ReleaseChannel.Development, null, new ReleaseUpdateClient(current, releases));
        using var manager = new MainForm(store, updates: updates) { Size = new Size(1180, 700) };
        manager.Show();
        Application.DoEvents();
        var notice = ControlOf<Panel>(manager, panel => panel.AccessibleName == "更新の通知");
        Require(!notice.Visible && manager.AvailableUpdate is null, "The update notice appeared before any check.");

        string result = Pump(manager.CheckForUpdatesAsync(manual: true));
        Require(result.Contains(next) && notice.Visible && manager.AvailableUpdate?.VersionText == next &&
            Children(notice).OfType<Label>().Any(label => label.Text.Contains($"開発版の新しい版 RdpManager {next}")) &&
            Children(notice).OfType<Button>().Any(button => button.Text == "更新する" && button.Enabled),
            "A newer development release did not show the update notice.");
        Require(releases.Requested.All(url => url == ReleaseUpdateClient.ReleasesApi),
            "Checking for updates must not download anything.");
        ButtonNamed(notice, "閉じる").PerformClick();
        Require(!notice.Visible, "The update notice could not be dismissed.");

        UseModal<GlobalSettingsEditor>(() => ButtonNamed(manager, "アプリ共通設定").PerformClick(), editor =>
        {
            var check = ButtonNamed(editor, "更新を今すぐ確認");
            var automatic = ControlOf<CheckBox>(editor, box => box.Text == "起動後に新しい版を確認する");
            RequireInsideEditor(editor, check);
            Require(check.Enabled && automatic.Enabled && automatic.Checked && automatic.AccessibleName == "起動後の更新確認" &&
                Children(editor).OfType<Label>().Any(label => label.Text == updates.Description) &&
                updates.Description.StartsWith($"開発版 {current}", StringComparison.Ordinal),
                "Settings did not show the update channel, version and startup check.");
            check.PerformClick();
            var status = ControlOf<Label>(editor, label => label.AccessibleName == "更新の確認結果");
            long deadline = Environment.TickCount64 + 3000;
            while (!status.Text.Contains(next) && Environment.TickCount64 < deadline)
                Application.DoEvents();
            Require(status.Text.Contains(next) && notice.Visible, "The manual check in settings did not report the new version.");
            automatic.Checked = false;
            ButtonNamed(editor, "保存").PerformClick();
        });
        Require(!new GlobalPreferenceStore(Path.Combine(store.DataDirectory, "application-settings.json")).Load().CheckUpdatesAtStartup,
            "Turning off the startup update check was not saved.");
        Require(new GlobalPreferences().CheckUpdatesAtStartup, "The startup update check must default to on.");

        string setup = Path.Combine(directory, "self-update", "verified-setup.exe");
        FormClosingEventHandler cancel = (_, args) => args.Cancel = true;
        manager.FormClosing += cancel;
        Require(manager.RequestUpdateInstallation(setup) is not null && manager.PendingUpdateSetup is null && !manager.IsDisposed,
            "Canceling app closure must leave no pending installer.");
        manager.FormClosing -= cancel;
        Require(manager.RequestUpdateInstallation(setup) is null && manager.IsDisposed && manager.PendingUpdateSetup == setup,
            "A verified setup must be handed off only after the app closes.");
    }

    private static T Pump<T>(Task<T> task)
    {
        long deadline = Environment.TickCount64 + 5000;
        while (!task.IsCompleted && Environment.TickCount64 < deadline)
            Application.DoEvents();
        Require(task.IsCompleted, "The update check did not finish.");
        return task.GetAwaiter().GetResult();
    }

    /// <summary>Serves a fictional pre-release list instead of GitHub so the check never leaves this computer.</summary>
    private sealed class FixedReleaseList(string version) : HttpMessageHandler
    {
        internal List<Uri> Requested { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requested.Add(request.RequestUri!);
            if (request.RequestUri != ReleaseUpdateClient.ReleasesApi)
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            string tag = "v" + version;
            string download = $"https://github.com/{ReleaseUpdateClient.Repository}/releases/download/{tag}/";
            string Asset(string name, int size) =>
                $$"""{"name":"{{name}}","state":"uploaded","size":{{size}},"browser_download_url":"{{download}}{{name}}"}""";
            string json = $$"""
                [{"tag_name":"{{tag}}","name":"RdpManager {{tag}} (beta)","draft":false,"prerelease":true,
                  "html_url":"https://github.com/{{ReleaseUpdateClient.Repository}}/releases/tag/{{tag}}","published_at":"2026-12-01T00:00:00Z",
                  "assets":[{{Asset($"RdpManager-{version}-setup.exe", 4096)}},{{Asset("RdpManager-packages.json", 300)}},{{Asset("SHA256SUMS", 96)}}]}]
                """;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            });
        }
    }
}
