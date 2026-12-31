using System.Reflection;
using RdpManager;
using RdpManager.Core;
using RdpManager.Sharing;

internal static partial class Program
{
    private static void VerifyTray(string directory)
    {
        using var main = new MainForm(new ProfileStore(Path.Combine(directory, "tray-test", "profiles.json")), isTest: true);
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        NotifyIcon? Icon() => (NotifyIcon?)typeof(MainForm).GetField("_trayIcon", flags)!.GetValue(main);
        main.CreateControl();
        main.PerformLayout();
        Require(!main.Visible && Icon() is null, "Silent startup created a tray icon.");
        main.Show();
        Application.DoEvents();
        var hide = ButtonNamed(main, "タスクトレイに格納");
        var settings = ButtonNamed(main, "アプリ共通設定");
        var split = ControlOf<SplitContainer>(main);
        split.SplitterDistance = split.Panel1MinSize;
        main.PerformLayout();
        var handle = main.Handle;
        var available = split.Panel1.ClientRectangle;
        Rectangle BoundsOf(Control item) => split.Panel1.RectangleToClient(item.RectangleToScreen(item.ClientRectangle));
        var a = BoundsOf(settings);
        var b = BoundsOf(hide);
        Console.WriteLine($"tray layout dpi={main.DeviceDpi} sidebar={available.Width} settings={a} button={b}");
        Require(settings.Visible && hide.Visible && available.Contains(a) && available.Contains(b) && a.Right <= b.Left &&
            a.Width >= TextRenderer.MeasureText(settings.Text, settings.Font).Width && b.Width >= 28 && a.Height >= 30 && b.Height >= 30,
            "Tray action overlaps/clips settings at minimum panel width.");
        var state = main.WindowState;
        hide.PerformClick();
        var icon = Icon()!;
        Require(!main.Visible && icon.Visible && icon.Text.Contains("検証用") && main.Handle == handle, "Hide failed.");
        var menu = icon.ContextMenuStrip!;
        void Click(MouseButtons button) => typeof(NotifyIcon).GetMethod("OnMouseClick", flags)!.Invoke(icon,
            [new MouseEventArgs(button, 1, 0, 0, 0)]);
        Click(MouseButtons.Right);
        Require(!main.Visible && icon.Visible, "Right click restored the main window.");
        Click(MouseButtons.Left);
        Require(main.Visible && !icon.Visible && main.Handle == handle && main.WindowState == state, "Icon restore failed.");
        main.WindowState = FormWindowState.Maximized;
        Application.DoEvents();
        hide.PerformClick();
        menu.Items[0].PerformClick();
        Require(main.Visible && !icon.Visible && main.WindowState == FormWindowState.Maximized, "Restore lost maximized placement.");
        main.WindowState = FormWindowState.Normal;
        ButtonNamed(main, "このPCを共有").PerformClick();
        var share = Application.OpenForms.OfType<LanHostWindow>().Single();
        hide.PerformClick();
        Require(!main.Visible && share.Visible && !share.IsDisposed && icon.Visible, "Hid the sharing controls.");
        share.Close();
        main.ShowManager();
        Require(main.Visible && !icon.Visible && Icon() == icon, "Reactivation created a second icon.");
        main.WindowState = FormWindowState.Minimized;
        Require(!icon.Visible && main.Visible, "Ordinary minimize should not send to tray.");
        main.ShowManager();
        hide.PerformClick();
        menu.Items[^1].PerformClick();
        While(() => !main.IsDisposed, 3000);
        Require(main.IsDisposed && Icon() is null && menu.IsDisposed && !icon.Visible, "Tray exit left a menu or icon.");
    }
}
