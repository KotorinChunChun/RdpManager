using System.Reflection;
using System.Runtime.InteropServices;
using RdpManager;
using RdpManager.Core;

internal static partial class Program
{
    [DllImport("imm32.dll")]
    private static extern nint ImmGetContext(nint window);

    private static void VerifyTabMenu(MainForm manager)
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var arrange = typeof(MainForm).GetMethod("ArrangeTabMenu", BindingFlags.Static | BindingFlags.NonPublic)!;
        var groups = ((string Name, char Key)[][])typeof(MainForm).GetField("TabMenuGroups", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;

        string[] Arranged(params string[] captions)
        {
            using var menu = new ContextMenuStrip();
            foreach (string caption in captions)
                menu.Items.Add(caption == "|" ? new ToolStripSeparator() : new ToolStripMenuItem(caption));
            arrange.Invoke(null, [menu]);
            return menu.Items.Cast<ToolStripItem>().Select(item => item is ToolStripSeparator ? "|" : item.Text!).ToArray();
        }

        string[] connected = Arranged("分離", "結合先", "右側に表示", "|", "操作する", "設定", "再接続", SessionWindow.CredentialEntryCommand,
            "公式RDPで開く", "|", "WebRTC画面共有", "ファイル転送の設定", "ファイルのドロップコピー", "補助プログラムの状態", "RDP通信の圧縮",
            "クリップボード", "|", "接続情報", "接続履歴", "接続診断", "通信ログ", "|", "切断");
        Require(connected.SequenceEqual(["切断(&D)", "再接続(&R)", "資格情報を入力して接続(&U)", "WebRTC画面共有(&W)", "|",
            "結合先(&M)", "分離(&T)", "右側に表示(&V)", "|", "操作する(&A)", "設定(&S)", "公式RDPで開く(&O)", "|",
            "ファイル転送の設定(&F)", "ファイルのドロップコピー(&C)", "補助プログラムの状態(&P)", "RDP通信の圧縮(&Z)", "クリップボード(&B)", "|",
            "接続情報(&I)", "接続履歴(&H)", "接続診断(&N)", "通信ログ(&L)"]), "The tab menu order is wrong: " + string.Join(", ", connected));
        Require(Arranged("分離", "|", "操作する", SessionWindow.CredentialRetryCommand, "|", "接続情報", "|", "中止")
            .SequenceEqual(["中止(&D)", "資格情報を入力して再接続(&R)", "|", "分離(&T)", "|", "操作する(&A)", "|", "接続情報(&I)"]),
            "The tab menu order is wrong while waiting for credentials.");
        Require(Arranged("結合先", "|", "|", "未登録の項目", "|").SequenceEqual(["結合先(&M)", "|", "未登録の項目"]),
            "An unlisted command or a separator was handled wrongly.");

        // Commands that share a key replace each other and are never offered together.
        string[][] alternatives =
        [
            ["切断", "中止", SessionWindow.StopReconnectCommand], ["再接続", SessionWindow.CredentialRetryCommand],
            ["WebRTC画面共有", "WebRTC画面共有を管理"], ["右側に表示", "左側に表示"], ["設定", "設定を変えて開き直す"]
        ];
        foreach (var shared in groups.SelectMany(group => group).GroupBy(item => item.Key).Where(items => items.Count() > 1))
            Require(alternatives.Any(names => shared.All(item => names.Contains(item.Name))), $"The access key {shared.Key} is ambiguous.");

        using var first = NewWindow("メニューの試験A");
        using var second = NewWindow("メニューの試験B");
        var drop = typeof(MainForm).GetMethod("DropSessionTab", flags)!;
        var tabs = ControlOf<TabControl>(manager);
        try
        {
            drop.Invoke(manager, [first, Point.Empty]);
            drop.Invoke(manager, [second, Point.Empty]);
            Application.DoEvents();
            nint ime = ImmGetContext(tabs.Handle);

            var origin = (Control)typeof(SessionWindow).GetField("_surface", flags)!.GetValue(second)!;
            Require(origin.Focus() && origin.Focused, "The fixture desktop did not take the focus.");
            var menu = Open();
            Require(tabs.Focused && !origin.Focused, "Keys would still reach the desktop while the tab menu is open.");
            Require(ImmGetContext(tabs.Handle) == 0, "An IME can take the access keys of the tab menu.");
            foreach (ToolStripItem item in menu.Items)
                Require(item is ToolStripSeparator || item.Text!.EndsWith(')'), $"{item.Text} has no access key.");
            var keys = menu.Items.OfType<ToolStripMenuItem>().Select(item => item.Text![^2]).ToArray();
            Require(keys.Distinct().Count() == keys.Length, "Two visible commands share an access key.");
            Press(Keys.M);
            Require(menu.Visible && menu.Items.OfType<ToolStripMenuItem>().Single(item => item.Text == "結合先(&M)").DropDown.Visible,
                "The access key did not open the destinations.");
            menu.Close();
            Application.DoEvents();
            Require(origin.Focused && ImmGetContext(tabs.Handle) == ime, "Closing the tab menu did not return the focus and the IME.");

            menu = Open();
            int asked = 0;
            UseModal<NoticeDialog>(() => Press(Keys.D), dialog =>
            {
                asked++;
                Require(Children(dialog).OfType<Label>().Any(label => label.Text.Contains(second.ProfileName)), "The key chose another connection.");
                ButtonNamed(dialog, "キャンセル").PerformClick();
            });
            Require(asked == 1 && !menu.Visible && !second.IsDisposed, "The disconnect key skipped its confirmation.");
        }
        finally
        {
            CloseFixtureTab(manager, first);
            CloseFixtureTab(manager, second);
        }

        ContextMenuStrip Open()
        {
            var header = tabs.GetTabRect(tabs.SelectedIndex);
            SendMouse(tabs, 0x0205, new Point(header.Left + 4, header.Top + 4));
            var menu = (ContextMenuStrip)typeof(MainForm).GetField("_tileMenu", flags)!.GetValue(manager)!;
            Require(menu.Visible, "The tab menu did not open.");
            return menu;
        }

        // The posted key takes the same route as the keyboard: message filters, then the menu that is open.
        void Press(Keys key)
        {
            PostMessage(tabs.Handle, 0x0100, (nint)key, 0);
            Application.DoEvents();
        }

        SessionWindow NewWindow(string name)
        {
            var profile = new Profile { Name = name, Host = "fixture.invalid" };
            var window = new SessionWindow(profile, profile.Options, false, _ => { }, (_, _) => false, () => { });
            typeof(SessionWindow).GetField("_initialStarted", flags)!.SetValue(window, true);
            return window;
        }
    }
}
