using RdpManager.Core;

namespace RdpManager;

internal sealed partial class MainForm
{
    private void SaveSettingsBackup()
    {
        string[] available = SettingsBackup.Items.Keys.Where(name => File.Exists(Path.Combine(_store.DataDirectory, name))).ToArray();
        if (available.Length == 0)
        {
            ShowFailure("バックアップする保存データがありません。");
            return;
        }
        using var selection = new BackupSelectionDialog(available, restoring: false);
        if (selection.ShowDialog(this) != DialogResult.OK)
            return;
        using var file = new SaveFileDialog
        {
            Filter = "RdpManager バックアップ (*.json)|*.json", DefaultExt = "json",
            FileName = $"RdpManager-バックアップ-{DateTime.Now:yyyyMMdd-HHmmss}.json", OverwritePrompt = false
        };
        if (file.ShowDialog(this) != DialogResult.OK)
            return;
        try
        {
            SettingsBackup.Save(file.FileName, _store.DataDirectory, selection.SelectedItems);
            _status.Text = "バックアップを保存しました。";
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException or ArgumentException)
        {
            ShowFailure($"バックアップを保存できません。{ex.Message}");
        }
    }

    private void RestoreSettingsBackup(SettingsBackup backup)
    {
        using var selection = new BackupSelectionDialog(backup.Included, restoring: true);
        if (selection.ShowDialog(this) != DialogResult.OK)
            return;
        if (!CanRestoreCatalog())
        {
            ShowFailure("接続を切断し、関連付けた公式RDPを分離してから復元してください。");
            return;
        }
        string[] selected = selection.SelectedItems;
        string preserved = backup.Restore(_store.DataDirectory, selected);
        if (selected.Contains("profiles.json"))
            ApplyRestoredCatalog(_store.Load());
        if (selected.Contains("application-settings.json"))
            ApplyGlobalSettings(_globalStore.Load());
        _status.Text = $"復元しました。退避フォルダー　{Path.GetFileName(preserved)}";
    }
}
