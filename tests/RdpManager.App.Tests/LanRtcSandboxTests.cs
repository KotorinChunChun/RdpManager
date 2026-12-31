using System.Net;
using System.Security.Cryptography;
using System.Text;
using RdpManager;
using RdpManager.Core;
using RdpManager.Sharing;

internal static partial class Program
{
    // The isolated test PCs exchange one-use codes without touching the user's
    // clipboard. Only the temporary public keys and encrypted packets leave memory.
    private sealed class SandboxCodes : IDisposable
    {
        private readonly string _folder;
        private readonly AesGcm _box;

        internal SandboxCodes(string folder, bool host)
        {
            _folder = folder;
            using var local = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
            WriteFixture(Path.Combine(folder, host ? "host.pub" : "operator.pub"), local.ExportSubjectPublicKeyInfo());
            string source = Path.Combine(folder, host ? "operator.pub" : "host.pub");
            LanWait("peer key", () => File.Exists(source), 16000);
            using var peer = ECDiffieHellman.Create();
            peer.ImportSubjectPublicKeyInfo(File.ReadAllBytes(source), out _);
            byte[] key = local.DeriveKeyFromHash(peer.PublicKey, HashAlgorithmName.SHA256);
            _box = new AesGcm(key, 16);
            CryptographicOperations.ZeroMemory(key);
        }

        internal void Send(LanRtcExchange panel, string label)
        {
            var output = ControlOf<TextBox>(panel, x => x.ReadOnly);
            try { LanWait("outgoing " + label, () => output.Visible && output.TextLength != 0, 36000); }
            catch (InvalidOperationException)
            {
                if (panel.FindForm() is { } owner)
                    foreach (var status in Children(owner).OfType<Label>()
                        .Where(x => x.AccessibleName is "共有の状態" or "コード交換の状態"))
                        Console.WriteLine($"{status.AccessibleName}: {status.Text}");
                throw;
            }
            byte[] bytes = Encoding.ASCII.GetBytes(output.Text);
            byte[] packet = new byte[28 + bytes.Length];
            RandomNumberGenerator.Fill(packet.AsSpan(0, 12));
            _box.Encrypt(packet.AsSpan(0, 12), bytes, packet.AsSpan(28), packet.AsSpan(12, 16));
            WriteFixture(Path.Combine(_folder, label), packet);
        }

        internal string Receive(string label)
        {
            string path = Path.Combine(_folder, label);
            LanWait("incoming " + label, () => File.Exists(path), 42000);
            byte[] packet = File.ReadAllBytes(path);
            var plain = new byte[packet.Length - 28];
            _box.Decrypt(packet.AsSpan(0, 12), packet.AsSpan(28), packet.AsSpan(12, 16), plain);
            return Encoding.ASCII.GetString(plain);
        }

        internal void Apply(LanRtcExchange panel, string label)
        {
            var input = ControlOf<TextBox>(panel, x => !x.ReadOnly);
            var text = Receive(label);
            LanWait("code entry", () => input.Visible);
            input.Text = text;
            var action = ButtonNamed(panel, label == "offer" ? "応答を作成" : "応答を適用");
            Require(action.Enabled && action.Visible, "Code could not be submitted.");
            action.PerformClick();
            var feedback = ControlOf<Label>(panel, x => x.AccessibleName == "コード交換の状態");
            Require(feedback.ForeColor != Color.Firebrick, "Rejected code: " + feedback.Text);
        }

        public void Dispose() => _box.Dispose();
    }

    private static void LanRtcHostTrial(string folder, bool invite)
    {
        string F(string name) => Path.Combine(folder, name);
        using var main = new MainForm(new ProfileStore(F("owner/profiles.json")), isTest: true);
        main.Show();
        ButtonNamed(main, "このPCを共有").PerformClick();
        using var host = Application.OpenForms.OfType<LanHostWindow>().Single();
        using var surface = StartLanSurface(folder);
        try
        {
            LanWait("synthetic app started", () => File.Exists(F("surface")), 12000);
            var list = ControlOf<ComboBox>(host, c => c.AccessibleName == "共有元の LAN アドレス");
            Require(list.SelectedItem is IPAddress, "Guest LAN address unavailable.");
            WriteFixture(F("private.address"), Encoding.ASCII.GetBytes(list.SelectedItem!.ToString()!));
            using var codes = new SandboxCodes(folder, true);
            ButtonNamed(host, invite ? "招待コードを発行" : "接続申請を受け付ける").PerformClick();
            var panel = ControlOf<LanRtcExchange>(host);
            if (invite)
            {
                codes.Send(panel, "offer");
                codes.Apply(panel, "answer");
            }
            else
            {
                codes.Apply(panel, "offer");
                codes.Send(panel, "answer");
            }
            var read = ButtonNamed(host, "閲覧のみ許可");
            try { LanWait("verified WebRTC requester", () => read.Visible && File.Exists(F("verify")), 33000); }
            catch (InvalidOperationException)
            {
                if (!host.Sharing && !read.Visible)
                    Console.WriteLine("WebRTC host: " + ControlOf<Label>(host, x => x.AccessibleName == "共有の状態").Text);
                throw;
            }
            var prompt = ControlOf<Label>(host, c => c.AccessibleName == "申請元と確認番号");
            Require(!read.Enabled && !host.Sharing && LanCodeHash(prompt.Text) == File.ReadAllText(F("verify")),
                "WebRTC consent skipped or identity mismatch.");
            ControlOf<CheckBox>(host).Checked = true;
            read.PerformClick();
            CheckHostControl(main, host, folder, surface);
            LanWait("viewer left", () => !host.Sharing, 20000);
            if (host.Listening)
            {
                ButtonNamed(host, "受付を停止").PerformClick();
                LanWait("listener stopped", () => !host.Listening);
            }
            Console.WriteLine($"PASS actual Sandbox WebRTC {(invite ? "invitation" : "request")}, verification, permission and disconnect");
        }
        finally
        {
            File.WriteAllText(F("done"), "ok");
            surface.WaitForExit(2500);
            host.Close();
        }
    }

    private static void LanRtcViewerTrial(string folder, bool invite)
    {
        string F(string name) => Path.Combine(folder, name);
        using var main = new MainForm(LanStore(folder, File.ReadAllText(F("private.address"))), isTest: true);
        main.Show();
        Application.DoEvents();
        using var codes = new SandboxCodes(folder, false);
        var invitation = invite ? codes.Receive("offer") : "";
        UseModal<LanConnectionDialog>(() => ButtonNamed(main, "接続").PerformClick(), dialog =>
        {
            ControlOf<RadioButton>(dialog, c => c.Text.Contains(invite ? "招待コード" : "接続を申請")).Checked = true;
            if (invite) ControlOf<TextBox>(dialog).Text = invitation;
            Require(dialog.WebRtc, "WebRTC not selected.");
            ((Button)dialog.AcceptButton!).PerformClick();
        });
        using var viewer = Application.OpenForms.OfType<LanViewerWindow>().Single();
        var panel = ControlOf<LanRtcExchange>(viewer);
        if (invite) codes.Send(panel, "answer");
        else
        {
            codes.Send(panel, "offer");
            codes.Apply(panel, "answer");
        }
        Label? Comparison() => Children(viewer).OfType<Label>().FirstOrDefault(c => c.Visible && c.Text.StartsWith("確認番号"));
        LanWait("WebRTC verification", () => Comparison() != null || viewer.Finished, 32000);
        if (viewer.Finished)
        {
            foreach (var message in Children(viewer).OfType<Label>().Where(c => c.Visible &&
                (c.Text.Contains("WebRTC") || c.Text.Contains("LAN")) && !c.Text.Any(char.IsDigit)))
                Console.WriteLine("WebRTC viewer: " + message.Text);
        }
        Require(!viewer.Finished && !viewer.Sharing, "Failed connection or access before consent.");
        WriteFixture(F("verify"), Encoding.ASCII.GetBytes(LanCodeHash(Comparison()!.Text)));
        LanWait("live image", () => viewer.Sharing && !viewer.Finished, 12000);
        CheckViewerControl(viewer, folder);
        viewer.Close();
        main.Close();
        Console.WriteLine("PASS WebRTC viewer clicked guest app, sent key and observed revocation");
    }
}
