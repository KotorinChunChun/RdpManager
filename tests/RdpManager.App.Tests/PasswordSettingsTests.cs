using System.ComponentModel;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using RdpManager.RemoteDesktop;
using RdpManager;
using RdpManager.Core;
using RdpManager.Windows;

internal static partial class Program
{
    private static void VerifyPasswordSettings(MainForm manager)
    {
        var profile = new Profile { Id = Guid.NewGuid(), Name = "資格情報検証", Host = "127.0.0.1", UserName = "test-account",
            Monitors = new(MonitorMode.EmbeddedDual) };
        var vault = new RdpPasswordStore(isTest: true);
        var normal = new RdpPasswordStore(isTest: false);
        byte[] dummy = RandomNumberGenerator.GetBytes(24);
        try
        {
            vault.Save(profile, dummy);
            Require(vault.GetStatus(profile) == SavedRdpPassword.CurrentTarget && normal.GetStatus(profile) == SavedRdpPassword.None &&
                vault.GetStatus(profile with { Port = 3390 }) == SavedRdpPassword.OtherTarget &&
                vault.Read(profile with { UserName = "different-account" }) is null &&
                vault.Read(profile with { Id = Guid.NewGuid() }) is null, "The test credential was shared across profiles, identities or editions.");
            byte[] saved = vault.Read(profile) ?? throw new InvalidOperationException("The test password could not be read back.");
            try { Require(saved.AsSpan().SequenceEqual(dummy), "The dummy password did not round-trip."); }
            finally { CryptographicOperations.ZeroMemory(saved); }

            using var editor = new ProfileEditor(profile, passwords: vault);
            UseModal<ProfileEditor>(() => editor.ShowDialog(manager), form =>
            {
                var status = ControlOf<Label>(form, label => label.AccessibleName == "保存したパスワードの状態");
                var delete = ButtonNamed(form, "保存を削除");
                Require(status.Text == "保存済み" && delete.Enabled, "The editor did not show or expose the saved password action.");
                RequireInsideEditor(form, delete);
                UseModal<NoticeDialog>(delete.PerformClick, dialog => ((Button)dialog.CancelButton!).PerformClick());
                Require(vault.GetStatus(profile) == SavedRdpPassword.CurrentTarget, "Cancelling removed the dummy credential.");
                UseModal<NoticeDialog>(delete.PerformClick, dialog => ButtonNamed(dialog, "削除").PerformClick());
                Application.DoEvents();
                Require(status.Text == "保存なし" && !delete.Enabled && vault.Read(profile) is null,
                    "Deleting the dummy credential did not immediately refresh the editor.");
                ((Button)form.CancelButton!).PerformClick();
            });
            vault.Save(profile, dummy);
            using var changedEditor = new ProfileEditor(profile with { UserName = "new-account" }, passwords: vault);
            UseModal<ProfileEditor>(() => changedEditor.ShowDialog(manager), form =>
            {
                var status = ControlOf<Label>(form, label => label.AccessibleName == "保存したパスワードの状態");
                var delete = ButtonNamed(form, "保存を削除");
                Require(status.Text == "以前の接続情報で保存済み" && delete.Enabled, "A prior application credential cannot be removed.");
                UseModal<NoticeDialog>(delete.PerformClick, dialog =>
                {
                    Require(Children(dialog).OfType<Label>().Any(label => label.Text.Contains(profile.UserName, StringComparison.Ordinal)),
                        "The confirmation did not identify the previously stored account.");
                    ButtonNamed(dialog, "削除").PerformClick();
                });
                Application.DoEvents();
                Require(vault.GetStatus(profile) == SavedRdpPassword.None, "The prior application credential was not removed.");
                ((Button)form.CancelButton!).PerformClick();
            });
        }
        finally
        {
            CryptographicOperations.ZeroMemory(dummy);
            vault.Delete(profile.Id);
        }
        VerifyWindowsCredentialSettings(manager, vault);
        Console.WriteLine("PASS Credential Manager dummy round trip, exact scoped deletion, isolation and settings UI");
    }

    private static void VerifyWindowsCredentialSettings(MainForm manager, RdpPasswordStore store)
    {
        var profile = new Profile { Name = "資格情報検証", Host = $"rdpmanager-qa-{Guid.NewGuid():N}.invalid",
            UserName = @"fixture\configured" };
        string target = WindowsRdpCredential.TargetFor(profile);
        var alternate = profile with { Port = 3390 };
        string otherTarget = WindowsRdpCredential.TargetFor(alternate);
        var written = new List<(string Target, uint Type)>();
        try
        {
            Stage(target, 1);
            Stage(target, 2);
            Stage(otherTarget, 1);
            int prompts = 0;
            using var editor = new ProfileEditor(profile, passwords: store, enterCredentials: _ =>
            {
                prompts++;
                return Task.CompletedTask;
            });
            UseModal<ProfileEditor>(() => editor.ShowDialog(manager), form =>
            {
                var state = ControlOf<Label>(form, label => label.AccessibleName == "Windowsに保存した資格情報の状態");
                var erase = ButtonNamed(form, "Windowsの保存を削除");
                var manual = ButtonNamed(form, SessionWindow.CredentialEntryCommand);
                RequireInsideEditor(form, manual);
                RequireInsideEditor(form, erase);
                Require(!ButtonNamed(form, "保存を削除").Enabled && erase.Enabled &&
                    state.Text == "保存済み（Windows資格情報）", "The two credential stores were not distinguished.");
                manual.PerformClick();
                Require(prompts == 1, "The manual entry command was not available with a saved Windows credential.");
                var account = ControlOf<TextBox>(form, input => input.Text == profile.UserName);
                account.Text = "unsaved-edit";
                Require(!erase.Enabled && !manual.Enabled, "Unsaved edits exposed actions on a different saved identity.");
                account.Text = profile.UserName;
                UseModal<NoticeDialog>(erase.PerformClick, dialog =>
                {
                    Require(Children(dialog).OfType<Label>().Any(label => label.Text.Contains(target, StringComparison.Ordinal) &&
                        label.Text.Contains("Windows資格情報", StringComparison.Ordinal)),
                        "The confirmation did not identify the Windows target and credential type.");
                    ((Button)dialog.CancelButton!).PerformClick();
                });
                Require(WindowsRdpCredential.Find(profile)?.Type == 2, "Cancel removed the Windows credential.");
                UseModal<NoticeDialog>(erase.PerformClick, dialog => ButtonNamed(dialog, "削除").PerformClick());
                Application.DoEvents();
                Require(erase.Enabled && state.Text == "保存済み（汎用資格情報）" &&
                    WindowsRdpCredential.Find(alternate)?.Type == 1,
                    "Deleting one kind removed or hid another kind or port.");
                UseModal<NoticeDialog>(erase.PerformClick, dialog => ButtonNamed(dialog, "削除").PerformClick());
                Application.DoEvents();
                Require(!erase.Enabled && state.Text == "保存なし" && WindowsRdpCredential.Find(profile) is null &&
                    WindowsRdpCredential.Find(alternate)?.Type == 1,
                    "Deleting the exact target affected another target or left an incorrect status.");
                manual.PerformClick();
                Require(prompts == 2, "The manual entry command was disabled when nothing was stored.");
                ((Button)form.CancelButton!).PerformClick();
            }, timeoutMs: 15000); // Includes three nested confirmation dialogs and Windows credential lookups.
        }
        finally
        {
            foreach (var entry in written)
                RdpPasswordStore.CredDelete(entry.Target, entry.Type, 0);
        }

        void Stage(string key, uint type)
        {
            StageWindowsCredential(key, type);
            written.Add((key, type));
        }
    }

    private static void StageWindowsCredential(string key, uint type)
    {
        const string dummy = "qa-dummy";
        nint blob = Marshal.StringToCoTaskMemUni(dummy);
        try
        {
            var entry = new RdpPasswordStore.Credential
            {
                Target = key, Type = type, Persist = 2, UserName = @"fixture\windows", Blob = blob,
                BlobSize = (uint)(dummy.Length * sizeof(char))
            };
            if (!RdpPasswordStore.CredWrite(ref entry, 0))
                throw new Win32Exception(Marshal.GetLastWin32Error());
        }
        finally { Marshal.ZeroFreeCoTaskMemUnicode(blob); }
    }

    private static void VerifyManualRdpAccount(string directory)
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var profile = new Profile { Name = "ActiveXの資格情報", Host = "127.0.0.1",
            Port = ((IPEndPoint)listener.LocalEndpoint).Port, UserName = @"fixture\configured" };
        var store = new ProfileStore(Path.Combine(directory, "manual-account-info", "profiles.json"));
        store.Save([profile]);
        string copied = "";
        using var manager = new MainForm(store, isTest: true, profileClipboard: (() => "", text => copied = text));
        var history = new ConnectionHistoryStore(Path.Combine(store.DataDirectory, "connection-history.json"));
        const string historicalDetail = @"認証の失敗または追加確認が必要（RDP 2055/0）　previous-host.invalid previous-gateway.invalid entered\user";
        manager.Show();
        var open = typeof(MainForm).GetMethod("OpenWithNewCredentialsAsync", flags)!;
        UseModal<DualMonitorPasswordDialog>(() => ((Task)open.Invoke(manager, [profile, manager])!).GetAwaiter().GetResult(), dialog =>
        {
            ControlOf<TextBox>(dialog, box => !box.UseSystemPasswordChar).Text = @"entered\user";
            ControlOf<TextBox>(dialog, box => box.UseSystemPasswordChar).Text = "dummy-password";
            ((Button)dialog.AcceptButton!).PerformClick();
        });
        var active = (Dictionary<Guid, SessionWindow>)typeof(MainForm).GetField("_active", flags)!.GetValue(manager)!;
        SessionWindow window = active[profile.Id];
        try
        {
            var view = (RdpView)typeof(SessionWindow).GetField("_view", flags)!.GetValue(window)!;
            dynamic client = view.GetOcx()!;
            Require((string)client.Domain == "entered" && (string)client.UserName == "user" &&
                window.RequestedRdpAccount == @"entered\user" && !window.HasConnection &&
                store.Load().Single().UserName == profile.UserName, "The ActiveX request did not use a temporary account.");
            bool observed = false;
            While(() => !(observed = TakeHandshake(listener, [3, 0])), 4_000);
            Require(observed, "The native RDP handshake did not reach the fixture listener.");
            UseModal<NoticeDialog>(() => typeof(MainForm).GetMethod("ShowConnectionInfo", flags)!.Invoke(manager, [window.OfficialProfile, window, null]),
                dialog =>
                {
                    var details = ControlOf<Label>(dialog);
                    Require(details.Visible && details.Text.Contains($@"登録アカウント　{profile.UserName}", StringComparison.Ordinal) &&
                        details.Text.Contains(@"今回RDPに指定したアカウント　entered\user", StringComparison.Ordinal) &&
                        !details.Text.Contains("dummy-password", StringComparison.Ordinal), "The connection info mixed identities or exposed the password.");
                    history.Add(new(profile.Id, DateTimeOffset.UtcNow, "接続失敗", historicalDetail));
                    ButtonNamed(dialog, "AI用にコピー").PerformClick();
                    Require(copied.Contains("接続失敗　認証の失敗または追加確認が必要（RDP 2055/0）"),
                        "The connection-info copy lost the stored RDP code.");
                    Require(!copied.Contains("previous-host.invalid") && !copied.Contains("previous-gateway.invalid") &&
                        !copied.Contains("entered") && !copied.Contains("configured") && !copied.Contains("127.0.0.1"),
                        "The connection-info copy exposed an old target or temporary account.");
                    Require(history.LatestFailure(profile.Id)?.Detail == historicalDetail,
                        "Copying the safe report changed the detail available in local history.");
                    ButtonNamed(dialog, "閉じる").PerformClick();
                });
        }
        finally { window.DisconnectAndClose(); }
        Console.WriteLine("PASS ActiveX TCP request used the temporary domain and account, matched connection info and left the registered account intact.");
    }

    private static void VerifyGatewayCredentialActions(string directory, bool observeTransport)
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        using var directListener = observeTransport ? new TcpListener(IPAddress.Loopback, 0) : null;
        using var gatewayListener = observeTransport ? new TcpListener(IPAddress.Parse("127.0.0.2"), 443) : null;
        if (gatewayListener is not null)
        {
            gatewayListener.ExclusiveAddressUse = true;
            gatewayListener.Start();
            directListener!.Start();
        }
        string gateway = observeTransport ? "127.0.0.2" : "gateway-next.test.invalid";
        var profile = new Profile
        {
            Name = "Gateway切替",
            Host = observeTransport ? "127.0.0.1" : $"gateway-profile-{Guid.NewGuid():N}.invalid",
            Port = directListener?.LocalEndpoint is IPEndPoint direct ? direct.Port : 3389,
            UserName = @"fixture\user"
        };
        var store = new ProfileStore(Path.Combine(directory, "gateway-credential-qa", "profiles.json"));
        store.Save([profile]);
        using var manager = new MainForm(store, isTest: true);
        manager.Show();
        var vault = new RdpPasswordStore(isTest: true);
        vault.Save(profile, "fixture"u8.ToArray());
        string windowsTarget = WindowsRdpCredential.TargetFor(profile);
        bool windowsStaged = false;
        bool gatewayObserved = false;
        try
        {
            StageWindowsCredential(windowsTarget, 1);
            windowsStaged = true;
            Edit(editor =>
            {
                var manual = ButtonNamed(editor, SessionWindow.CredentialEntryCommand);
                var delete = ButtonNamed(editor, "保存を削除");
                var deleteWindows = ButtonNamed(editor, "Windowsの保存を削除");
                Require(manual.Enabled && delete.Enabled && deleteWindows.Enabled, "Credential commands were unavailable for the saved route.");
                ChangeRoute(editor, gateway, accept: false);
                Require(manual.Enabled && delete.Enabled, "Cancelling the gateway dialog disabled credential commands.");
                ChangeRoute(editor, gateway, accept: true);
                Require(!manual.Enabled && !delete.Enabled && !deleteWindows.Enabled,
                    "Changing the gateway left credential commands active for the previously stored route.");
                ChangeRoute(editor, "", accept: true);
                Require(manual.Enabled && delete.Enabled, "Restoring the saved direct route did not restore credential commands.");
                ChangeRoute(editor, gateway, accept: true);
                ((Button)editor.AcceptButton!).PerformClick();
            });
            Require(store.Load().Single().GatewayHost == gateway, "The replacement gateway was not saved.");
            if (observeTransport)
                Console.WriteLine("Saved the gateway; starting the ActiveX connection.");
            CheckTransport(gateway);
            Edit(editor =>
            {
                var manual = ButtonNamed(editor, SessionWindow.CredentialEntryCommand);
                Require(manual.Enabled && ButtonNamed(editor, "保存を削除").Enabled, "A saved gateway left the credential actions disabled.");
                ChangeRoute(editor, "", accept: true);
                Require(!manual.Enabled, "An unsaved change to direct transport still allowed the old gateway to be used.");
                ((Button)editor.AcceptButton!).PerformClick();
            });
            Require(store.Load().Single().GatewayHost == "", "Restoring the direct route did not persist.");
            CheckTransport("");
        }
        finally
        {
            vault.Delete(profile.Id);
            if (windowsStaged) RdpPasswordStore.CredDelete(windowsTarget, 1, 0);
        }
        Console.WriteLine("PASS Gateway child cancellation, save guards, and ActiveX configuration from the saved gateway and direct routes.");
        Require(!observeTransport || gatewayObserved, "The fixture did not observe a Gateway TLS ClientHello.");

        void Edit(Action<ProfileEditor> inspect) =>
            UseModal<ProfileEditor>(() => typeof(MainForm).GetMethod("EditProfile", flags)!.Invoke(manager, [store.Load().Single()]), inspect, timeoutMs: 15000);

        static void ChangeRoute(ProfileEditor editor, string host, bool accept)
        {
            UseModal<ConnectionRouteEditor>(ButtonNamed(editor, "RD Gateway・Wake-on-LAN").PerformClick, route =>
            {
                Children(route).OfType<TextBox>().First().Text = host;
                ((Button)(accept ? route.AcceptButton : route.CancelButton)!).PerformClick();
            });
            Application.DoEvents();
        }

        void CheckTransport(string expected)
        {
            if (observeTransport)
            {
                var manual = typeof(MainForm).GetMethod("OpenWithNewCredentialsAsync", flags)!;
                UseModal<DualMonitorPasswordDialog>(() => ((Task)manual.Invoke(manager, [profile, manager])!).GetAwaiter().GetResult(), dialog =>
                {
                    ControlOf<TextBox>(dialog, box => box.UseSystemPasswordChar).Text = "dummy-password";
                    ((Button)dialog.AcceptButton!).PerformClick();
                });
            }
            else
            {
                var open = typeof(MainForm).GetMethod("OpenManagedAsync", flags)!;
                ((Task)open.Invoke(manager, [profile, null, false, null, false, false, null])!).GetAwaiter().GetResult();
            }
            var active = (Dictionary<Guid, SessionWindow>)typeof(MainForm).GetField("_active", flags)!.GetValue(manager)!;
            SessionWindow window = active[profile.Id];
            try
            {
                window.StartInitialConnection();
                var view = (RdpView)typeof(SessionWindow).GetField("_view", flags)!.GetValue(window)!;
                dynamic settings = ((dynamic)view.GetOcx()!).TransportSettings;
                Require(window.Target.GatewayHost == expected && (string)settings.GatewayHostname == expected &&
                    ((uint)settings.GatewayUsageMethod == 1) == (expected.Length != 0),
                    "The regular ActiveX connection reused an outdated gateway or selected an unintended transport.");
                if (gatewayListener is not null && directListener is not null)
                {
                    bool viaGateway = expected.Length != 0;
                    int? disconnect = null;
                    bool directRdp = false;
                    bool gatewayTls = false;
                    view.Disconnected += reason => disconnect = reason;
                    Console.WriteLine($"ActiveX connection submitted (Gateway={viaGateway}); checking loopback handshakes.");
                    var timeout = System.Diagnostics.Stopwatch.StartNew();
                    while (!directRdp && !gatewayTls && disconnect is null && timeout.Elapsed < TimeSpan.FromSeconds(8))
                    {
                        directRdp = TakeHandshake(directListener, [3, 0]);
                        gatewayTls = TakeHandshake(gatewayListener, [0x16, 3]);
                        if (!viaGateway)
                            Application.DoEvents();
                        Thread.Sleep(10);
                    }
                    Console.WriteLine($"Handshake results: Gateway TLS={gatewayTls}, direct RDP={directRdp}.");
                    if (viaGateway && !gatewayTls && !directRdp)
                        return; // Run the direct control case even when gateway traffic was not observed.
                    gatewayObserved |= viaGateway && gatewayTls;
                    Require(directRdp == !viaGateway && gatewayTls == viaGateway,
                        $"ActiveX route differs (Gateway={viaGateway}, TLS={gatewayTls}, direct RDP={directRdp}, " +
                        $"RDP={disconnect}, status={window.Status}).");
                    Console.WriteLine(viaGateway ? "PASS TLS ClientHello reached the loopback gateway." :
                        "PASS RDP negotiation reached the direct loopback endpoint.");
                }
            }
            finally { window.DisconnectAndClose(); }
        }
    }

    private static bool TakeHandshake(TcpListener listener, ReadOnlySpan<byte> expected)
    {
        if (!listener.Pending())
            return false;
        using var accepted = listener.AcceptTcpClient();
        accepted.ReceiveTimeout = 250;
        Span<byte> bytes = stackalloc byte[expected.Length];
        try { accepted.GetStream().ReadExactly(bytes); }
        catch (IOException) { return false; } // Reachability checks open TCP without a handshake.
        return bytes.SequenceEqual(expected);
    }

    private static void VerifyManualCredentials(string directory)
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var store = new ProfileStore(Path.Combine(directory, "manual-credential-qa", "profiles.json"));
        var current = new Profile { Name = "登録A", Host = "127.0.0.1", Port = 1,
            UserName = @"fixture\current", LastMethod = ConnectionMethod.LanInvite };
        var other = current with { Id = Guid.NewGuid(), Name = "登録B",
            UserName = @"fixture\other", LastMethod = ConnectionMethod.Rdp };
        store.Save([current, other]);
        using var manager = new MainForm(store, isTest: true);
        manager.Show();
        var active = (Dictionary<Guid, SessionWindow>)typeof(MainForm).GetField("_active", flags)!.GetValue(manager)!;
        var activate = typeof(MainForm).GetMethod("ActivateEntryAsync", flags)!;
        var show = typeof(MainForm).GetMethod("ShowManaged", flags)!;
        var disconnect = typeof(SessionWindow).GetMethod("Disconnected", flags)!;
        var initialized = typeof(SessionWindow).GetField("_initialStarted", flags)!;
        var connected = typeof(SessionWindow).GetProperty(nameof(SessionWindow.HasConnection), flags)!;
        var manual = typeof(MainForm).GetMethod("OpenWithNewCredentialsAsync", flags)!;
        show.Invoke(manager, [current, current.Options, false]);
        SessionWindow first = active[current.Id];
        initialized.SetValue(first, true);
        connected.SetValue(first, true);
        Activate(current);
        Require(active[current.Id] == first && first.HasConnection, "Activating a connected profile replaced its session.");
        Require(store.Load().First(x => x.Id == current.Id).LastMethod == ConnectionMethod.LanInvite,
            "Showing a session changed the remembered mode before login.");
        typeof(MainForm).GetMethod("MarkConnected", flags)!.Invoke(manager, [current.Id]);
        var savedProfile = store.Load().First(x => x.Id == current.Id);
        using (var choice = new RdpManager.Sharing.LanConnectionDialog(savedProfile))
            Require(choice.Method == ConnectionMethod.Rdp && savedProfile.LastConnectedAt.HasValue,
                "An RDP login notification failed to restore the RDP default.");
        Console.WriteLine("PASS simulated RDP logon resets prior LAN preference only after login, reopening RDP does not replace session");
        UseModal<NoticeDialog>(() => SelectRdp(() => Activate(other)), dialog => ((Button)dialog.CancelButton!).PerformClick());
        Require(active.Count == 1 && active[current.Id] == first && first.HasConnection,
            "A second profile silently reused or replaced the first connection.");

        disconnect.Invoke(first, [new RdpDisconnectInfo(2055, 0, "initial refusal")]);
        Require(first.IsAwaitingCredentials && active[current.Id] == first, "Initial authentication refusal lost the original tab.");
        UseModal<DualMonitorPasswordDialog>(() => ((Task)manual.Invoke(manager, [current with { UserName = "stale" }, manager])!).GetAwaiter().GetResult(),
            dialog =>
            {
                var account = ControlOf<TextBox>(dialog, box => !box.UseSystemPasswordChar);
                var password = ControlOf<TextBox>(dialog, box => box.UseSystemPasswordChar);
                Require(account.Text == current.UserName && !account.ReadOnly && password.TextLength == 0,
                    "The current registered account was not offered for fresh entry.");
                ((Button)dialog.CancelButton!).PerformClick();
            });
        Require(first.IsAwaitingCredentials && active[current.Id] == first, "Cancelling manual entry lost the original tab.");
        first.DisconnectAndClose();

        (string Account, byte[] Password)? entered = null;
        UseModal<DualMonitorPasswordDialog>(() => entered = SessionWindow.PromptForConnectionCredentials(manager, current), dialog =>
        {
            ControlOf<TextBox>(dialog, box => !box.UseSystemPasswordChar).Text = @"fixture\replacement";
            ControlOf<TextBox>(dialog, box => box.UseSystemPasswordChar).Text = "test-only";
            ((Button)dialog.AcceptButton!).PerformClick();
        });
        Require(entered is { Account: @"fixture\replacement" } && store.Load().Single(item => item.Id == current.Id).UserName == current.UserName,
            "One-time entry did not preserve the registered account.");
        if (entered is { } credentials)
            CryptographicOperations.ZeroMemory(credentials.Password);

        void Activate(Profile profile) =>
            ((Task)activate.Invoke(manager, [new ConnectionEntry(profile, null)])!).GetAwaiter().GetResult();
    }
}
