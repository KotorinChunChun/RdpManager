using System.Diagnostics;
using System.Reflection;
using RdpManager;
using RdpManager.Core;

internal static partial class Program
{
    private static void VerifyFailureNoticeTimeout(string directory)
    {
        using var manager = new MainForm(new ProfileStore(Path.Combine(directory, "notification", "profiles.json")), isTest: true);
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var show = typeof(MainForm).GetMethod("ShowFailure", flags)!;
        var timer = (System.Windows.Forms.Timer)typeof(MainForm).GetField("_failureDismissTimer", flags)!.GetValue(manager)!;
        var notice = ControlOf<Label>(manager, label => label.AccessibleName == "失敗通知");
        Require(timer.Interval == 10_000, "The failure notice does not use the 10-second display interval.");
        timer.Interval = 600;

        show.Invoke(manager, ["最初のエラー"]);
        Require(!timer.Enabled, "A startup notice consumed its display time while the application was hidden.");
        manager.Show();
        var elapsed = Stopwatch.StartNew();
        Require(notice.Visible && timer.Enabled, "Showing the application did not start the notice timer.");
        While(() => elapsed.ElapsedMilliseconds < 300, 800);
        show.Invoke(manager, ["新しいエラー"]);
        While(() => elapsed.ElapsedMilliseconds < 680, 800);
        Require(notice.Visible && notice.Text == "新しいエラー", "The original timeout also dismissed the newer notice.");

        While(() => notice.Visible, 1_500);
        Require(!notice.Visible && !timer.Enabled && notice.Text.Length == 0, "The failure notice did not dismiss itself and stop its timer.");
        show.Invoke(manager, ["手動で閉じるエラー"]);
        ButtonNamed(manager, "通知を閉じる").PerformClick();
        Require(!notice.Visible && !timer.Enabled, "Manually closing the notice left its timer active.");
    }
}
