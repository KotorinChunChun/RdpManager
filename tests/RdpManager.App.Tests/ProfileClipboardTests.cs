using System.Reflection;
using RdpManager;
using RdpManager.Core;

internal static partial class Program
{
    private static void VerifyGatewayDiagnosis()
    {
        var profile = new Profile { Name = "試験端末", Host = "remote.example", GatewayHost = "gateway.example" };
        using var dialog = new ConnectionDiagnosticsDialog(profile, latestFailure: "接続先の証明書を確認できません");
        Require(ControlOf<Label>(dialog, label => label.Text.Contains("remote.example:3389")) is not null &&
                ControlOf<Label>(dialog, label => label.Text.Contains("gateway.example")) is not null &&
                ControlOf<Label>(dialog, label => label.Text == "未確認（Gateway 経由）") is not null &&
                ControlOf<TextBox>(dialog).Text.Contains("証明書"), "Gateway probe or latest failure was not correctly identified.");
    }

    private static void VerifyProfileClipboard(string directory)
    {
        var store = new ProfileStore(Path.Combine(directory, "clipboard", "profiles.json"));
        var old = new Profile { Name = "試験端末", Host = "127.0.0.1", LastConnectedAt = DateTimeOffset.UtcNow };
        var incoming = old with { Host = "::1", Id = Guid.NewGuid(), Clipboard = ClipboardMode.ManualText };
        store.Save([old]);
        string text = "";
        using var manager = new MainForm(store, profileClipboard: (() => text, value => text = value));
        manager.Show();
        Application.DoEvents();
        SelectView(manager, "リスト");
        var grid = ControlOf<DataGridView>(manager, control => control.AccessibleName == "接続先一覧");
        grid.CurrentCell = grid.Rows[0].Cells[0];
        grid.Focus();
        var command = typeof(MainForm).GetMethod("ProcessCmdKey", BindingFlags.Instance | BindingFlags.NonPublic)!;
        void Shortcut(Keys keys) => Require(command.Invoke(manager, [new Message(), keys]) is true, "Catalog shortcut was not handled.");

        Shortcut(Keys.Control | Keys.C);
        Require(ProfileClipboard.Parse(text).Single() == old with { LastConnectedAt = null }, "Copy leaked the connection date or lost settings.");
        text = ProfileClipboard.Format([incoming]);
        UseModal<NoticeDialog>(() => Shortcut(Keys.Control | Keys.V), dialog => ButtonNamed(dialog, "別名で追加").PerformClick());
        var duplicate = store.Load().Single(item => item.Name == "試験端末_2");
        Require(duplicate.Id != old.Id && duplicate.Id != incoming.Id && duplicate.LastConnectedAt is null && duplicate.Clipboard == incoming.Clipboard,
            "Paste did not create an independent profile with the selected name.");

        UseModal<NoticeDialog>(() => UseToolbarMenu(manager, "追加", "接続先を貼り付け"), dialog => ButtonNamed(dialog, "上書き").PerformClick());
        var replaced = store.Load().Single(item => item.Id == old.Id);
        Require(replaced.Host == incoming.Host && replaced.Clipboard == incoming.Clipboard && replaced.LastConnectedAt == old.LastConnectedAt,
            "Overwrite changed the original identity or lost local history.");
        text = ProfileClipboard.Format([incoming with { Host = "127.0.0.1" }]);
        UseModal<NoticeDialog>(() => UseToolbarMenu(manager, "追加", "接続先を貼り付け"), dialog => ButtonNamed(dialog, "キャンセル").PerformClick());
        Require(store.Load().Single(item => item.Id == old.Id) == replaced, "Cancelling changed the profile.");

        using var editor = new ProfileEditor(replaced);
        Require(ControlOf<ComboBox>(editor, control => control.AccessibleName == "クリップボード").SelectedItem
            as string == "ボタンで同期（テキストのみ）", "The profile default was not selected in its editor.");
    }
}
