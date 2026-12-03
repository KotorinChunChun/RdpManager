using System.Reflection;
using RdpManager;
using RdpManager.Core;
using RdpManager.RemoteDesktop;

internal static partial class Program
{
    private static int VerifyLiveResolution(string host, string user)
    {
        var directory = Directory.CreateTempSubdirectory("rdp-display-qa-");
        var store = new ProfileStore(Path.Combine(directory.FullName, "profiles.json"));
        var profile = new Profile { Name = "無音の自動解像度試験", Host = host, UserName = user,
            Options = new SessionOptions(1024, 768, AudioChoice.Disabled, AudioChoice.Disabled) };
        store.Save([profile]);
        new GlobalPreferenceStore(Path.Combine(directory.FullName, "application-settings.json"))
            .Save(new GlobalPreferences(ClipboardMode.Off, FullScreenOnMaximize: false, AutoReconnect: false));
        using var manager = new MainForm(store, isTest: true) { ClientSize = new Size(1080, 675) };
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var active = (Dictionary<Guid, SessionWindow>)typeof(MainForm).GetField("_active", flags)!.GetValue(manager)!;
        Exception? failure = null;
        manager.Shown += async (_, _) =>
        {
            try
            {
                typeof(MainForm).GetMethod("ShowManaged", flags)!.Invoke(manager, [profile, profile.Options, false]);
                var window = active[profile.Id];
                await WaitUntil(() => window.HasConnection, $"Authentication did not complete. Current state: {window.Status}.");
                Console.WriteLine("PASS The test connection authenticated with audio and recording disabled.");
                var surface = window.DesktopDropArea;
                var view = ControlOf<RdpView>(surface);
                var picker = ControlOf<ComboBox>(window.DockArea, combo => combo.AccessibleName == "解像度");
                Size acknowledged = Size.Empty;
                view.RemoteDesktopSizeChanged += (width, height) => acknowledged = new Size(width, height);

                picker.SelectedItem = ResolutionComboBox.AutomaticChoice;
                typeof(ComboBox).GetMethod("OnSelectionChangeCommitted", flags)!.Invoke(picker, [EventArgs.Empty]);
                await ConfirmSize("auto selected");
                manager.ClientSize += new Size(112, 80);
                await ConfirmSize("larger window");
                manager.ClientSize -= new Size(176, 135);
                await ConfirmSize("smaller window");
                Require(store.Load().Single().Options == profile.Options, "Auto sizing changed the saved resolution.");

                async Task ConfirmSize(string step)
                {
                    Size target = new(surface.ClientSize.Width & ~1, surface.ClientSize.Height);
                    await WaitUntil(() => acknowledged == target && window.DesktopSize == target ||
                        !window.HasConnection || !Equals(picker.SelectedItem, ResolutionComboBox.AutomaticChoice),
                        $"No remote size acknowledgement was received for {step} ({target.Width}x{target.Height}).");
                    dynamic client = view.GetOcx()!;
                    Require(window.HasConnection && Equals(picker.SelectedItem, ResolutionComboBox.AutomaticChoice) &&
                            acknowledged == target && window.DesktopSize == target && !(bool)client.AdvancedSettings9.SmartSizing &&
                            view.ClientSize == surface.ClientSize && view.Width - target.Width is 0 or 1 &&
                            view.Height == target.Height && ReferenceEquals(view, ControlOf<RdpView>(surface)),
                        $"Automatic resizing did not finish at 1:1 for {step}; target {target}, actual {acknowledged}.");
                    Console.WriteLine($"PASS {step}: server {target.Width}x{target.Height}; viewport {view.Width}x{view.Height}; 1:1.");
                }
            }
            catch (Exception ex)
            {
                failure = ex;
                Console.Error.WriteLine(ex);
            }
            finally
            {
                foreach (var window in active.Values.ToArray())
                    window.DisconnectAndClose();
                manager.Close();
            }
        };
        try { Application.Run(manager); }
        finally { directory.Delete(recursive: true); }
        return failure is null ? 0 : 1;
    }

    private static void VerifyAutomaticSessionResolution()
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        const BindingFlags helpers = BindingFlags.Static | BindingFlags.NonPublic;
        var host = typeof(SessionWindow);
        var profile = new Profile { Name = "自動解像度の試験", Host = "fixture.invalid" };
        int saves = 0;
        using var window = new SessionWindow(profile, profile.Options, false, _ => { }, (_, _) => { saves++; return true; }, () => { });
        host.GetField("_initialStarted", flags)!.SetValue(window, true);
        window.ShowDetached();

        var surface = window.DesktopDropArea;
        using var view = new RdpView();
        surface.Controls.Add(view);
        dynamic client = view.Configure(profile, profile.Options);
        host.GetField("_view", flags)!.SetValue(window, view);
        host.GetField("_smartSizingApplied", flags)!.SetValue(window, true);
        host.GetMethod("LoginCompleted", flags)!.Invoke(window, null);
        var resolution = ControlOf<ComboBox>(window, input => input.AccessibleName == "解像度");
        var autoTimer = (System.Windows.Forms.Timer)host.GetField("_automaticResizeTimer", flags)!.GetValue(window)!;
        var status = host.GetMethod("SetStatus", flags)!;
        var targetFor = host.GetMethod("GetAutomaticResolution", helpers)!;
        var pending = host.GetField("_resizePending", flags)!;
        var displayChanged = host.GetMethod("DisplayChanged", flags)!;
        var requestType = host.GetNestedType("SettingsRequest", BindingFlags.NonPublic)!;
        var automatic = ResolutionComboBox.AutomaticChoice;

        Require((Size)targetFor.Invoke(null, [new Size(1367, 801)])! == new Size(1366, 801) &&
            (Size)targetFor.Invoke(null, [new Size(170, 9000)])! == new Size(200, 8192),
            "Automatic resolution did not respect RDP's legal dimensions.");
        Select(automatic);
        Require(autoTimer.Enabled && resolution.Text == automatic && !ButtonNamed(window, "原寸表示（1:1）").Enabled &&
            !ButtonNamed(window, "縮小表示").Enabled && !(bool)client.AdvancedSettings9.SmartSizing,
            "Automatic resolution did not keep 1:1 scaling and schedule the current viewport.");

        Size first = (Size)targetFor.Invoke(null, [surface.ClientSize])!;
        PendingResize(first);
        window.Width += 64;
        Require(!autoTimer.Enabled, "A viewport change scheduled another resize while a request was in flight.");
        displayChanged.Invoke(window, [first.Width, first.Height]);
        Require(window.DesktopSize == first && resolution.Text == automatic && autoTimer.Enabled && saves == 0,
            "The acknowledgement did not update the live size or schedule the newest viewport.");

        Size second = (Size)targetFor.Invoke(null, [surface.ClientSize])!;
        Require(second.Width > first.Width, "The window resize did not change the automatic target.");
        PendingResize(second);
        displayChanged.Invoke(window, [second.Width, second.Height]);
        Select(new ResolutionPreset(second.Width, second.Height));
        Require(!autoTimer.Enabled && resolution.Text != automatic && ButtonNamed(window, "縮小表示").Enabled,
            "Picking a fixed resolution did not stop automatic resizing.");

        Select(automatic);
        PendingResize(new Size(second.Width + 80, second.Height));
        host.GetMethod("ResizeTimedOut", flags)!.Invoke(window, null);
        Require(window.HasConnection && window.DesktopSize == second && !autoTimer.Enabled && resolution.Text != automatic &&
            Children(window).OfType<Label>().Any(label => label.Text.Contains("自動を解除しました", StringComparison.Ordinal)),
            "A resize without a reply should keep the established connection and explain why auto mode stopped.");
        window.Width += 64;
        Select(automatic);
        host.GetMethod("ApplyAutomaticResolution", flags)!.Invoke(window, null);
        Require(window.HasConnection && window.DesktopSize == second && resolution.Text != automatic && saves == 0,
            "A refusal of live resizing should keep the connection and the stored defaults.");
        window.DisconnectAndClose();

        void Select(object choice)
        {
            typeof(ComboBox).GetMethod("OnDropDown", flags)!.Invoke(resolution, [EventArgs.Empty]);
            resolution.SelectedItem = choice;
            typeof(ComboBox).GetMethod("OnSelectionChangeCommitted", flags)!.Invoke(resolution, [EventArgs.Empty]);
        }

        void PendingResize(Size size)
        {
            var request = Activator.CreateInstance(requestType,
                profile.Options with { Width = size.Width, Height = size.Height }, false, true, null, null);
            pending.SetValue(window, request);
            status.Invoke(window, ["解像度を変更中", null, false]);
        }
    }
}
