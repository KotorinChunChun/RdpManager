using System.Reflection;
using RdpManager;
using RdpManager.Core;
using RdpManager.RemoteDesktop;

internal static partial class Program
{
    private static void VerifyDisplayTogglesAndReconnect()
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var events = new List<string>();
        using var window = NewWindow();
        var shrink = ButtonNamed(window, "縮小表示");
        var enlarge = ButtonNamed(window, "拡大表示");
        Require(shrink.Visible && enlarge.Visible && enlarge.Left > shrink.Left &&
            enlarge.Left - shrink.Right < 20, "Display toggles are not adjacent.");
        Require(shrink.AccessibleDescription == "オン" && enlarge.AccessibleDescription == "オフ",
            "Display toggles do not read the profile options.");
        shrink.PerformClick();
        enlarge.PerformClick();
        Require(!window.OfficialProfile.Options.ShrinkToFit && window.OfficialProfile.Options.EnlargeToFit,
            "Toggling did not update the current display options.");

        var connected = typeof(SessionWindow).GetProperty(nameof(SessionWindow.HasConnection), flags)!;
        var disconnected = typeof(SessionWindow).GetMethod("Disconnected", flags)!;
        var timer = (System.Windows.Forms.Timer)typeof(SessionWindow).GetField("_networkRetryTimer", flags)!.GetValue(window)!;
        connected.SetValue(window, true);
        disconnected.Invoke(window, [new RdpDisconnectInfo(1028, 0, null)]);
        Require(timer.Enabled && window.Status == "自動再接続待ち" && !window.IsDisposed && events.Contains("切断"),
            "The established tab was not retained during network loss.");
        window.DisconnectAndClose();
        Require(!timer.Enabled && events.Contains("自動再接続を中止"), "Manual disconnect did not cancel retries.");

        using var failed = NewWindow();
        connected.SetValue(failed, true);
        disconnected.Invoke(failed, [new RdpDisconnectInfo(2055, 0, null)]);
        Require(failed.IsDisposed, "An authentication failure was treated as a transient network failure.");

        SessionWindow NewWindow()
        {
            var profile = new Profile { Name = "試験PC", Host = "fixture.invalid" };
            var window = new SessionWindow(profile, profile.Options, false, _ => { }, (_, _) => false, () => { },
                recordHistory: (action, _) => events.Add(action));
            typeof(SessionWindow).GetField("_initialStarted", flags)!.SetValue(window, true);
            window.Show();
            return window;
        }
    }
}
