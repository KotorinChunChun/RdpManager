using System.Diagnostics;
using System.Reflection;
using RdpManager;
using RdpManager.Core;
using RdpManager.RemoteDesktop;
using RdpManager.Windows;

internal static class LiveEmbedded015Test
{
    internal static int Run(string host)
    {
        string path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "RdpManager.Test", "profiles.json");
        Profile? entry = new ProfileStore(path).Load().SingleOrDefault(profile => profile.Host == host);
        var passwords = new RdpPasswordStore(isTest: true);
        if (entry is null || passwords.GetStatus(entry) != SavedRdpPassword.CurrentTarget)
        {
            Console.WriteLine("未実施。検証版に対象接続の資格情報がありません。");
            return 2;
        }

        _ = DualMonitorView.FindTrustedCertificate(entry);
        var profile = entry with
        {
            Monitors = new MonitorSelection(MonitorMode.EmbeddedDual),
            Options = entry.Options with { Width = 800, Height = 600, Microphone = AudioChoice.Disabled, Speaker = AudioChoice.Disabled }
        };
        int exit = 1;
        var events = new List<string>();
        using var form = new SessionWindow(profile, profile.Options, false, _ => { }, (_, _) => false, () => { },
            isTest: true, recordHistory: (name, _) => events.Add(name));
        form.Shown += async (_, _) =>
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(24));
            try
            {
                await WaitUntil(() => form.HasConnection, deadline.Token);
                const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
                var field = typeof(SessionWindow).GetField("_dualView", flags)!;
                var view = (DualMonitorView)field.GetValue(form)!;
                var processField = typeof(DualMonitorView).GetField("_process", flags)!;
                var original = (Process)processField.GetValue(view)!;
                int originalId = original.Id;
                if (view.MonitorLayout.Monitors.Length != 2)
                    throw new InvalidOperationException("The real endpoint did not open two screens.");
                original.Kill();
                await WaitUntil(() => form.IsAutomaticReconnectPending, deadline.Token);
                await WaitUntil(() => form.HasConnection && events.Count(name => name == "ログオン成功") == 2, deadline.Token);
                var replacement = (DualMonitorView)field.GetValue(form)!;
                if (events.Count(name => name == "自動再接続") != 1 ||
                    ((Process)processField.GetValue(replacement)!).Id == originalId ||
                    !view.MonitorLayout.Monitors.SequenceEqual(replacement.MonitorLayout.Monitors))
                    throw new InvalidOperationException("The test connection did not recover once into its original two-screen layout.");
                Console.WriteLine("PASS LAN real endpoint accepted two monitors and recovered in one retry after only the test client was stopped.");
                exit = 0;
            }
            catch (Exception ex) { Console.Error.WriteLine(ex.Message); }
            finally { form.DisconnectAndClose(); }
        };
        Application.Run(form);
        return exit;

        static async Task WaitUntil(Func<bool> condition, CancellationToken token)
        {
            while (!condition()) await Task.Delay(50, token);
        }
    }
}
