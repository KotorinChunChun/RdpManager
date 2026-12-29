using RdpManager;
using RdpManager.FileTransfer;
using RdpManager.RemoteDesktop;

internal static partial class Program
{
    private static void VerifyTransferOwnerClose()
    {
        using var owner = new Form();
        using var view = new RdpView();
        using var drop = new FileDropWindow("fixture", view);
        using var dedicated = new TransferWindow("fixture", "test", false, 1, _ => true);
        using var pending = new CancellationTokenSource();
        typeof(FileDropWindow).GetField("_transferCancellation", Hidden)!.SetValue(drop, pending);
        bool Stopped() => (bool)typeof(TransferWindow).GetField("stopped", Hidden)!.GetValue(dedicated)!;

        bool cancelExit = true;
        owner.FormClosing += (_, e) => e.Cancel = cancelExit;
        owner.Show();
        drop.Show(owner);
        dedicated.Show(owner);
        owner.Close();
        Require(owner.Visible && drop.Visible && dedicated.Visible &&
            !pending.IsCancellationRequested && !Stopped(), "Cancelled owner exit interrupted a transfer");

        cancelExit = false;
        owner.Close();
        Require(owner.IsDisposed && drop.IsDisposed && dedicated.IsDisposed &&
            pending.IsCancellationRequested && Stopped(), "Confirmed owner exit left a transfer running");
    }

    private static void VerifyTransferGuard()
    {
        VerifyTransferOwnerClose();
        using var s = NoticeWindow();
        s.Show();
        typeof(SessionWindow).GetProperty("HasConnection", Hidden)!.SetValue(s, true);
        Require(TransferGuard.Ask(s, [s], "切断") == null, "Unexpected idle prompt");
        Call(s, "ShowClipboardProgress", new DualMonitorClipboard.TransferProgress(20, 100, "test.bin", true, Copy: 11));
        UseModal<TransferGuard>(() => s.RequestDisconnect(), d =>
        {
            Require(d.ActiveControl == d.CancelButton && !ButtonNamed(d, "転送完了後に切断").Visible &&
                ControlOf<TextBox>(d, _ => true).Text.Contains("20%"), "Unconfirmed paste enabled deferred close");
            ((Button)d.CancelButton!).PerformClick();
        });
        Require(!s.IsDisposed && s.IsTransferringClipboardFile, "Cancel interrupted a paste");
        s.CancelClipboardTransfer();

        using var window = new TransferWindow("fixture", "test", false, 1, _ => true);
        Poke(s, "_transferWindow", window);
        void Set(TransferActivity? t) => typeof(TransferWindow).GetProperty("Activity", Hidden)!.SetValue(window, t);
        bool? result = null;
        foreach (string outcome in new[] { "success", "failed", "replaced", "cancel", "immediate" })
        {
            var receive = new TransferActivity("受信中", true);
            Set(receive);
            UseModal<TransferGuard>(() => result = TransferGuard.Ask(s, [s], "再接続"), dialog =>
            {
                if (outcome == "immediate") { ButtonNamed(dialog, "今すぐ再接続").PerformClick(); return; }
                ButtonNamed(dialog, "転送完了後に再接続").PerformClick();
                Require(dialog.Visible && !s.IsDisposed, "Waiting closed the session");
                if (outcome == "cancel") { ((Button)dialog.CancelButton!).PerformClick(); return; }
                if (outcome != "failed") receive.ConfirmSaved();
                Set(outcome == "replaced" ? new TransferActivity("new", true) : null);
                if (outcome == "success") return;
                While(() => dialog.Visible && ((Button)dialog.CancelButton!).Text != "閉じる", 700);
                Require(dialog.Visible && ((Button)dialog.CancelButton!).Text == "閉じる", "Unsafe deferred close");
                ((Button)dialog.CancelButton!).PerformClick();
            });
            Require(result == (outcome is "success" or "immediate"), "Incorrect transfer decision: " + outcome);
        }
        Set(null);
        Poke(s, "_transferWindow", null);
        s.DisconnectAndClose();
    }
}
