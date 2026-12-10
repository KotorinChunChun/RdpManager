using System.Diagnostics;
using RdpManager.Core;

namespace RdpManager;

internal sealed partial class MainForm
{
    private readonly Panel _updateNotice = new() { Dock = DockStyle.Fill, AutoSize = true, Visible = false, AccessibleName = "更新の通知" };
    private readonly Label _updateLabel = Ui.Label("");
    private readonly Button _updateButton = Ui.Button("更新する");
    private readonly System.Windows.Forms.Timer _updateCheckDelay = new() { Interval = 20000 };
    private AppUpdateService _updates = null!;
    private AvailableUpdate? _availableUpdate;
    private bool _updateRunning;

    internal AppUpdateService Updates => _updates;
    internal AvailableUpdate? AvailableUpdate => _availableUpdate;
    internal string? PendingUpdateSetup { get; private set; }

    private void InitializeUpdates(AppUpdateService? updates)
    {
        _updates = updates ?? new AppUpdateService(_isTest);
        _updateButton.Click += async (_, _) => await StartUpdateAsync();
        _updateCheckDelay.Tick += async (_, _) =>
        {
            _updateCheckDelay.Stop();
            if (_global.CheckUpdatesAtStartup)
                await CheckForUpdatesAsync(manual: false);
        };
        if (_updates.Available)
            _updateCheckDelay.Start();
    }

    private Control CreateUpdateNotice()
    {
        var notes = Ui.Button("リリース内容", (_, _) => OpenReleasePage());
        var row = Ui.Row(_updateLabel, _updateButton, notes, Ui.Button("閉じる", (_, _) => _updateNotice.Hide()));
        row.Dock = DockStyle.Top;
        _updateNotice.Controls.Add(row);
        return _updateNotice;
    }

    /// <summary>Looks for a newer release. Automatic checks stay silent on failure; manual checks report the result.</summary>
    internal async Task<string> CheckForUpdatesAsync(bool manual)
    {
        if (!_updates.Available)
            return _updates.UnavailableReason ?? "";
        try
        {
            var update = await _updates.CheckAsync();
            if (IsDisposed)
                return "";
            if (update is null)
                return $"{_updates.ChannelName}の新しい版はありません（現在 {_updates.Current}）。";
            ShowUpdateNotice(update);
            return $"RdpManager {update.VersionText} を利用できます。メイン画面の通知から更新できます。";
        }
        catch (Exception error) when (error is HttpRequestException or InvalidDataException or TaskCanceledException or IOException or
            ObjectDisposedException)
        {
            return manual ? "更新を確認できませんでした。" + Environment.NewLine + error.Message : "";
        }
    }

    private void ShowUpdateNotice(AvailableUpdate update)
    {
        _availableUpdate = update;
        string date = update.Published is { } published ? $"（{published.ToLocalTime():yyyy/MM/dd} 公開）" : "";
        _updateLabel.Text = $"{_updates.ChannelName}の新しい版 RdpManager {update.VersionText} を利用できます{date}。";
        _updateButton.Enabled = !_updateRunning;
        _updateNotice.Visible = true;
    }

    private void OpenReleasePage()
    {
        // The page URL was validated to be this repository's release page when the release list was read.
        if (_availableUpdate?.Page is { } page)
            Process.Start(new ProcessStartInfo(page.AbsoluteUri) { UseShellExecute = true })?.Dispose();
    }

    internal string? RequestUpdateInstallation(string setup)
    {
        if (ManagementStopBlockReason() is { } reason)
            return reason;

        PendingUpdateSetup = setup;
        Close();
        if (IsDisposed)
            return null;

        PendingUpdateSetup = null;
        return "RdpManager の終了が取り消されました。";
    }

    private async Task StartUpdateAsync()
    {
        if (_availableUpdate is not { } update || _updateRunning)
            return;
        if (ManagementStopBlockReason() is string blocked)
        {
            ShowFailure("更新できません。" + blocked);
            return;
        }
        using (var confirm = new NoticeDialog(
            $"RdpManager {_updates.Current} を {update.VersionText} に更新しますか？\n\n" +
            "GitHub からセットアップをダウンロードし、公開されたチェックサムで確認してから実行します。" +
            "確認後に RdpManager を終了し、インストーラーを開きます。接続先の一覧と設定は引き継がれます。",
            confirm: true, confirmText: "更新する", workingArea: Screen.FromControl(this).WorkingArea))
        {
            if (confirm.ShowDialog(this) != DialogResult.OK)
                return;
        }

        _updateRunning = true;
        _updateButton.Enabled = false;
        try
        {
            var progress = new Progress<long>(received =>
                _status.Text = $"更新をダウンロードしています（{received * 100 / Math.Max(1, update.Setup.Size)}%）。");
            string setup = await _updates.DownloadAsync(update, progress);
            if (!IsDisposed && RequestUpdateInstallation(setup) is string reason)
                ShowFailure("更新を中止しました。" + reason);
        }
        catch (Exception error) when (error is HttpRequestException or InvalidDataException or TaskCanceledException or
            IOException or UnauthorizedAccessException or ObjectDisposedException)
        {
            if (!IsDisposed)
                ShowFailure("更新をダウンロードできませんでした。\n" + error.Message);
        }
        finally
        {
            _updateRunning = false;
            if (!IsDisposed)
            {
                _updateButton.Enabled = true;
                _status.Text = "";
            }
        }
    }
}
