namespace RdpManager.Sharing;

internal sealed partial class LanHostWindow
{
    private Control AdminActions(bool adminHost, bool isTest)
    {
        if (adminHost)
            return Ui.Label("管理者共有は通知領域に常駐しています。閉じると共有と受付を停止します。");
        var open = Ui.Button("管理者で共有を開く…", (_, _) =>
        {
            if (Listening) return;
            try
            {
                if (LanAdminHost.Launch(show: true, test: isTest)) Close();
                else _status.Text = "管理者での起動をキャンセルしました。";
            }
            catch (Exception ex) when (LanAdminHost.IsStartupError(ex))
            {
                _status.Text = "管理者で起動できませんでした。" + ex.Message;
            }
        });
        open.Visible = !LanAdminHost.IsElevated;
        _help.SetToolTip(open, "共有用の画面だけを管理者として開きます。現在の RDP 接続はそのままです。");
        var startup = Ui.Button("管理者で自動起動…");
        _help.SetToolTip(startup, "サインイン時に Windows の確認後、共有専用のアプリを通知領域に常駐します。");
        startup.Enabled = !isTest;
        if (isTest) _help.SetToolTip(startup, "自動起動の設定は通常版で利用できます。");
        else
        {
            void RefreshStartup()
            {
                try { startup.Text = LanAdminHost.IsRegistered() ? "管理者の自動起動を解除…" : "管理者で自動起動…"; }
                catch (Exception ex) when (LanAdminHost.IsStartupError(ex))
                {
                    startup.Enabled = false;
                    _help.SetToolTip(startup, ex.Message);
                }
            }
            RefreshStartup();
            startup.Click += (_, _) =>
            {
                if (Listening) return;
                try
                {
                    bool enable = !LanAdminHost.IsRegistered();
                    using var ask = new NoticeDialog(enable
                        ? "サインインのたびに管理者共有を起動しますか？\nWindows の確認後、通知領域に常駐します。\n受付や画面の送信は始まりません。初回の接続は必ずこの PC で許可します。"
                        : "次のサインインから管理者共有の自動起動をやめますか？\n現在の常駐は通知領域から終了できます。",
                        true, enable ? "登録する" : "解除する", defaultToCancel: true);
                    if (ask.ShowDialog(this) != DialogResult.OK) return;
                    LanAdminHost.Register(enable);
                    RefreshStartup();
                    _status.Text = enable ? "次のサインインから管理者共有を起動します。" : "管理者共有の自動起動を解除しました。";
                }
                catch (Exception ex) when (LanAdminHost.IsStartupError(ex))
                {
                    _status.Text = "自動起動を変更できませんでした。" + ex.Message;
                }
            };
        }
        return Ui.Row(open, startup);
    }
}
