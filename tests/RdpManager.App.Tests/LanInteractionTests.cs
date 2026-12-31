using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using RdpManager;
using RdpManager.Core;
using RdpManager.Sharing;

internal static partial class Program
{
    internal static void SelectRdp(Action connect) => UseModal<LanConnectionDialog>(connect, choose =>
    {
        Require(choose.Method == ConnectionMethod.Rdp, "Fresh profile did not default to RDP.");
        ((Button)choose.AcceptButton!).PerformClick();
    });

    private static void SelectDirectLan(Form form)
    {
        var transport = ControlOf<ComboBox>(form, c => c.AccessibleName == "画面共有の通信方式");
        Require(transport.Text.StartsWith("WebRTC"), "WebRTC was not preselected.");
        transport.SelectedIndex = 1;
        Require(transport.Text.StartsWith("TCP"), "Expected explicit legacy TCP.");
    }

    private static void CheckLanModes(string directory)
    {
        var path = Path.Combine(directory, "lan-qa", "profiles.json");
        var store = new ProfileStore(path);
        var a = new Profile { Name = "A", Host = "192.0.2.6", LastMethod = ConnectionMethod.LanRequest };
        var b = new Profile { Name = "B", Host = "192.0.2.7", LastMethod = ConnectionMethod.LanInvite };
        var c = new Profile { Name = "C", Host = "192.0.2.8" };
        var d = a with { Id = Guid.NewGuid(), Name = "D", Host = "192.0.2.9", RememberLastConnection = false };
        store.Save([a, b, c, d]);
        static void Check(Profile profile, ConnectionMethod expected)
        {
            using var dialog = new LanConnectionDialog(profile);
            dialog.CreateControl();
            dialog.PerformLayout();
            Require(dialog.Method == expected, "Per-profile choice did not reopen.");
            Require(ControlOf<TextBox>(dialog).Text == "" && dialog.Invitation is null, "Invitation persisted.");
        }
        var profiles = store.Load();
        Check(profiles[0], ConnectionMethod.LanRequest);
        Check(profiles[1], ConnectionMethod.LanInvite);
        Check(profiles[2], ConnectionMethod.Rdp);
        Check(profiles[3], ConnectionMethod.Rdp);
        Require(ProfileClipboard.Parse(ProfileClipboard.Format([a])).Single().LastMethod == ConnectionMethod.Rdp,
            "Copied a previous session selection into another profile.");
        bool invalid = false;
        try { (a with { LastMethod = (ConnectionMethod)255 }).Validate(); }
        catch (InvalidDataException) { invalid = true; }
        Require(invalid, "Invalid method was not rejected.");

        using var manager = new MainForm(store, isTest: true) { ClientSize = new Size(920, 510) };
        manager.Show();
        Application.DoEvents();
        var share = ButtonNamed(manager, "このPCを共有");
        var query = ControlOf<TextBox>(manager, c => c.AccessibleName == "接続先を検索");
        Require(share.Visible && query.Visible && !query.Bounds.IntersectsWith(share.Bounds) &&
            query.Width > 260 && share.Width >= 85 && share.Parent!.ClientRectangle.Contains(share.Bounds),
            $"Search and share overlap or clip: {query.Bounds}, {share.Bounds}");
        share.PerformClick();
        var host = Application.OpenForms.OfType<LanHostWindow>().Single();
        Require(!host.Listening && !host.Sharing && host.Visible && manager.ManagementStopBlockReason() is null,
            "Opening the host UI exposed a listener.");
        if (!LanDesktop.IsInteractiveDesktop())
        {
            ButtonNamed(host, "接続申請を受け付ける").PerformClick();
            Require(!host.Listening && !host.Sharing, "Non-interactive desktop started sharing.");
            Console.WriteLine("PASS host rejects inactive desktop");
        }
        var hostIp = ControlOf<ComboBox>(host, combo => combo.AccessibleName == "共有元の LAN アドレス");
        hostIp.Items.Clear();
        hostIp.Items.Add(IPAddress.Parse("192.0.2.5"));
        hostIp.SelectedIndex = 0;
        CheckControls(host, 2);
        share.PerformClick();
        Require(Application.OpenForms.OfType<LanHostWindow>().Count() == 1, "Duplicate host.");
        host.Close();

        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=test", key, HashAlgorithmName.SHA256);
        using var cert = request.CreateSelfSigned(DateTimeOffset.Now.AddMinutes(-1), DateTimeOffset.Now.AddMinutes(1));
        var fake = new LanInvitation(new IPEndPoint(IPAddress.Parse("10.1.2.3"), 47511), cert);
        using (var dialog = new LanConnectionDialog(b))
        {
            UseModal<LanConnectionDialog>(() => dialog.ShowDialog(manager), form =>
            {
                CheckControls(form, 2);
                var input = ControlOf<TextBox>(form);
                var ok = (Button)form.AcceptButton!;
                Require(!ok.Enabled && input.Enabled && input.Width > 300, "Missing code field.");
                input.Text = "invalid";
                ok.PerformClick();
                Require(form.Visible && form.Invitation is null, "Invalid code accepted.");
                input.Text = fake.Code;
                ok.PerformClick();
                Require(form.Visible && form.WebRtc && form.RtcInvitation is null, "Silently fell back to TCP.");
                SelectDirectLan(form);
                input.Text = fake.Code;
                ok.PerformClick();
            });
            Require(dialog.DialogResult == DialogResult.OK && dialog.Invitation?.Code == fake.Code, "Valid code rejected.");
        }

        var table = ControlOf<DataGridView>(manager);
        table.CurrentCell = table[0, 0];
        UseModal<LanConnectionDialog>(() => ButtonNamed(manager, "接続").PerformClick(), dialog =>
        {
            Require(dialog.Method == ConnectionMethod.LanRequest, "Catalog ignored previous selection.");
            ControlOf<RadioButton>(dialog, option => option.Text.Contains("招待コード")).Checked = true;
            ((Button)dialog.CancelButton!).PerformClick();
        });
        Require(!Application.OpenForms.OfType<LanViewerWindow>().Any(), "Cancelled dialog started a connection.");
        UseModal<LanConnectionDialog>(() => ButtonNamed(manager, "接続").PerformClick(), dialog =>
        {
            ControlOf<RadioButton>(dialog, option => option.Text.Contains("招待コード")).Checked = true;
            SelectDirectLan(dialog);
            ControlOf<TextBox>(dialog).Text = fake.Code;
            ((Button)dialog.AcceptButton!).PerformClick();
        });
        While(() => !Application.OpenForms.OfType<LanViewerWindow>().Any(x => x.Finished), 3500);
        var failed = Application.OpenForms.OfType<LanViewerWindow>().Single();
        Require(failed.Finished && !failed.Sharing && !Application.OpenForms.OfType<SessionWindow>().Any() &&
            ControlOf<Label>(failed, x => x.Text.Contains("一致しません")).Visible, "Host mismatch silently fell back to RDP.");
        failed.Close();
        Require(store.Load().SequenceEqual(profiles) && !File.ReadAllText(path).Contains(fake.Code), "Failed attempt changed profile.");
        Console.WriteLine("PASS defaults, opt-out, profile isolation, compact toolbar, invitation validation, cancel, wrong target, no fallback");
        manager.Close();

        static void CheckControls(Form form, int buttons)
        {
            form.PerformLayout();
            var items = Children(form).Where(c => c.Visible && c is Button or RadioButton or TextBox or ComboBox or Label).ToList();
            Require(items.OfType<Button>().Count() >= buttons, "Missing controls.");
            foreach (var item in items)
            {
                var bounds = form.RectangleToClient(item.RectangleToScreen(item.ClientRectangle));
                Require(bounds.Width > 0 && bounds.Height > 0 && form.ClientRectangle.Contains(bounds),
                    $"{form.GetType().Name} {item.GetType().Name} bounds {bounds}, container {form.ClientRectangle}");
                if (item is Button or RadioButton or ComboBox or TextBox)
                    Require(bounds.Height >= 17, $"Input too short: {bounds}.");
            }
            if (Environment.GetEnvironmentVariable("RDP_LAN_LAYOUT") is { Length: > 0 } output)
            {
                using var image = new Bitmap(form.Width, form.Height);
                form.DrawToBitmap(image, new Rectangle(Point.Empty, form.Size));
                image.Save(Path.Combine(output, form.GetType().Name + ".png"));
            }
            Console.WriteLine($"PASS {form.GetType().Name} dpi={form.DeviceDpi} size={form.ClientSize} controls={items.Count}");
        }
    }

    private static void CheckLanGeometry()
    {
        var frame = new Size(1920, 1080);
        Require(LanScreenView.PictureBounds(frame, new Size(800, 600)) == new Rectangle(0, 75, 800, 450),
            "Wrong letterbox.");
        Require(LanScreenView.PictureBounds(new Size(600, 800), new Size(800, 600)) == new Rectangle(175, 0, 450, 600),
            "Wrong pillarbox.");
        var monitor = new Rectangle(-1600, -800, 1600, 900);
        Require(LanDesktop.ScreenPoint(monitor, 0, 0) == monitor.Location &&
            LanDesktop.ScreenPoint(monitor, 65535, 65535) == new Point(-1, 99), "Negative monitor mismatch.");
        for (int i = 0; i < monitor.Width; i++)
            Require(LanDesktop.ScreenPoint(monitor, (ushort)LanDesktop.Normalize(i, monitor.Width), 0).X == i + monitor.Left,
                "Lost mouse position.");
        using var surface = new Bitmap(2560, 1440);
        using (var g = Graphics.FromImage(surface))
        {
            g.Clear(Color.Orange);
            g.FillRectangle(Brushes.Navy, 1280, 0, 1280, 1440);
        }
        var image = LanDesktop.Encode(surface);
        using var result = LanDesktop.Decode(image);
        Require(result.Size == frame && result.GetPixel(100, 500).R > 220 && result.GetPixel(1100, 500).B > 100,
            "Unexpected capture scale or colors.");
        using var container = new Panel { Size = new Size(900, 540) };
        using var view = new LanScreenView { Size = new Size(30, 20) };
        container.Controls.Add(view);
        container.CreateControl();
        view.CreateControl();
        container.PerformLayout();
        bool Fits() => view.Width >= 800 && view.Bounds == container.ClientRectangle;
        Require(Fits(), "LAN viewer did not fill its surface.");
        view.Dock = DockStyle.None;
        view.Size = new Size(30, 20);
        container.PerformLayout();
        Require(!Fits(), "Layout test missed an undocked viewer.");
        view.Dock = DockStyle.Fill;
        container.PerformLayout();
        Require(Fits(), "LAN viewer did not recover after resize.");
        view.Display(image, false);
        bool rejected = false;
        try { view.Display([1, 2, 3], false); }
        catch (InvalidDataException) { rejected = true; }
        Require(rejected, "Invalid image accepted.");
        Console.WriteLine("PASS 2560x1440 to 1920x1080, letterboxing, 1600 negative-origin coordinates, malformed image, docking guard");
    }
}
