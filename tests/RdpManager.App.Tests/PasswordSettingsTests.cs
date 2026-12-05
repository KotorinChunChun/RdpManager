using System.Security.Cryptography;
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
        }
        finally
        {
            CryptographicOperations.ZeroMemory(dummy);
            vault.Delete(profile.Id);
        }
        Console.WriteLine("PASS Credential Manager dummy round trip, isolation, delete cancellation and settings UI");
    }
}
