using System.ComponentModel;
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
            });
        }
        finally
        {
            foreach (var entry in written)
                RdpPasswordStore.CredDelete(entry.Target, entry.Type, 0);
        }

        void Stage(string key, uint type)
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
                written.Add((key, type));
            }
            finally { Marshal.ZeroFreeCoTaskMemUnicode(blob); }
        }
    }

    private static void VerifyManualCredentials(string directory)
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var store = new ProfileStore(Path.Combine(directory, "manual-credential-qa", "profiles.json"));
        var current = new Profile { Name = "登録A", Host = "127.0.0.1", Port = 1, UserName = @"fixture\current" };
        var other = current with { Id = Guid.NewGuid(), Name = "登録B", UserName = @"fixture\other" };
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
        UseModal<NoticeDialog>(() => Activate(other), dialog => ((Button)dialog.CancelButton!).PerformClick());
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
