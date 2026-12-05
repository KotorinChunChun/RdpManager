using RdpManager.Core;

namespace RdpManager;

internal sealed partial class MainForm
{
    private void ShowBackupSettings(GlobalSettingsEditor editor)
    {
        var page = new StorageInfoDialog(_isTest, _store.FilePath, _profiles.Count, _storageStatus,
            SaveSettingsBackup, dialog => RestoreCatalog(dialog, editor));
        SettingsWindow.Show(editor, page, _ => { });
    }

    private void SaveSettingsBackup(StorageInfoDialog page)
    {
        string[] available = SettingsBackup.Items.Keys.Where(name => File.Exists(Path.Combine(_store.DataDirectory, name))).ToArray();
        if (available.Length == 0)
        {
            page.ReportOperation("バックアップする保存データがありません。", error: true);
            return;
        }
        using var selection = new BackupSelectionDialog(available, restoring: false);
        if (selection.ShowDialog(page) != DialogResult.OK)
            return;
        string suggestedPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            $"RdpManager-バックアップ-{DateTime.Now:yyyyMMdd-HHmmss}.json");
        using var file = new DataPathEditor("バックアップを作成", "保存", suggestedPath);
        if (file.ShowDialog(page) != DialogResult.OK)
            return;
        try
        {
            SettingsBackup.Save(file.SelectedPath, _store.DataDirectory, selection.SelectedItems);
            page.ReportOperation("バックアップを保存しました。");
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException or ArgumentException)
        {
            page.ReportOperation($"バックアップを保存できません。{ex.Message}", error: true);
        }
    }

    private void RestoreCatalog(StorageInfoDialog page, GlobalSettingsEditor root)
    {
        if (!EnsureCatalogCanBeRestored(page))
            return;
        using var editor = new DataPathEditor("バックアップから復元", "読み込む", "");
        if (editor.ShowDialog(page) != DialogResult.OK)
            return;
        try
        {
            if (SettingsBackup.Read(editor.SelectedPath, _store.DataDirectory) is { } backup)
            {
                RestoreSettingsBackup(backup, page, root);
                return;
            }

            var profiles = ProfileStore.ReadBackup(editor.SelectedPath);
            if (!NoticeDialog.Confirm(page, $"登録一覧を {profiles.Count:N0} 件のバックアップに置き換えますか？\n現在の一覧は自動で退避します。") ||
                !EnsureCatalogCanBeRestored(page))
                return;
            string? preserved = _store.Restore(profiles);
            ApplyRestoredCatalog(profiles);
            page.UpdateStorage(_profiles.Count, _storageStatus);
            page.ReportOperation(preserved is null ? $"{profiles.Count:N0} 件を復元しました。" :
                $"{profiles.Count:N0} 件を復元しました。退避ファイル　{Path.GetFileName(preserved)}");
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException or ArgumentException)
        {
            page.ReportOperation($"復元できません。{ex.Message}", error: true);
        }
    }

    private void RestoreSettingsBackup(SettingsBackup backup, StorageInfoDialog page, GlobalSettingsEditor root)
    {
        using var selection = new BackupSelectionDialog(backup.Included, restoring: true);
        if (selection.ShowDialog(page) != DialogResult.OK || !EnsureCatalogCanBeRestored(page))
            return;
        string[] selected = selection.SelectedItems;
        string preserved = backup.Restore(_store.DataDirectory, selected);
        if (selected.Contains("profiles.json"))
            ApplyRestoredCatalog(_store.Load());
        if (selected.Contains("application-settings.json"))
        {
            var loaded = _globalStore.Load();
            var restored = loaded.CaptureLegacyGroups(_profiles.Select(profile => profile.Group));
            if (restored != loaded)
                _globalStore.Save(restored);
            ApplyGlobalSettings(restored);
            root.ReloadRestoredSettings(restored);
        }
        page.UpdateStorage(_profiles.Count, _storageStatus);
        page.ReportOperation($"復元しました。退避フォルダー　{Path.GetFileName(preserved)}");
    }

    private bool EnsureCatalogCanBeRestored(StorageInfoDialog page)
    {
        if (CanRestoreCatalog())
            return true;
        page.ReportOperation("接続を切断し、関連付けた公式RDPを分離してから復元してください。", error: true);
        return false;
    }
}
