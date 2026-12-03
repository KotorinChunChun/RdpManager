using System.Runtime.InteropServices;
using Microsoft.CSharp.RuntimeBinder;
using RdpManager.RemoteDesktop;

namespace RdpManager;

internal sealed class CompressionSettingsWindow : Form
{
    private readonly Func<CompressionAction, Task<string>> _execute;
    private readonly TextBox _report = new()
    {
        Dock = DockStyle.Fill, Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical,
        AccessibleName = "RDP圧縮設定の結果"
    };
    private readonly Button _refresh;
    private readonly Button _apply;
    private readonly Button _restore;

    internal CompressionSettingsWindow(string profileName, Func<CompressionAction, Task<string>> execute)
    {
        _execute = execute;
        Text = WindowTitle.Create("RDP通信の圧縮 " + profileName);
        Icon = Ui.AppIcon;
        Font = Ui.Body;
        BackColor = Ui.Canvas;
        ClientSize = new Size(630, 390);
        MinimumSize = new Size(560, 280);
        StartPosition = FormStartPosition.CenterParent;
        AutoScaleMode = AutoScaleMode.Dpi;
        ShowInTaskbar = false;

        _refresh = Ui.Button("現在値を確認", async (_, _) => await RunAsync(CompressionAction.Status));
        _apply = Ui.Button("帯域節約を適用", async (_, _) => await RunAsync(CompressionAction.Apply), primary: true);
        _restore = Ui.Button("変更前に戻す", async (_, _) => await RunAsync(CompressionAction.Restore));
        _apply.Enabled = _restore.Enabled = false;
        var layout = Ui.Vertical(SizeType.Percent, SizeType.AutoSize);
        layout.Padding = new Padding(10);
        layout.Controls.Add(_report, 0, 0);
        layout.Controls.Add(Ui.Row(_refresh, _apply, _restore, Ui.Button("閉じる", (_, _) => Close())), 0, 1);
        Controls.Add(layout);
        Shown += async (_, _) => await RunAsync(CompressionAction.Status);
    }

    private async Task RunAsync(CompressionAction action)
    {
        bool readOnly = action == CompressionAction.Status;
        if (!readOnly)
        {
            string text = action == CompressionAction.Apply ? "帯域幅節約に変更" : "変更前に復元";
            using var confirmation = new NoticeDialog($"接続先の Windows の RDP 圧縮設定を{text}します。続けますか？",
                confirm: true, confirmText: action == CompressionAction.Apply ? "適用" : "復元", defaultToCancel: true);
            if (confirmation.ShowDialog(this) != DialogResult.OK)
                return;
        }

        bool canChange = false;
        _refresh.Enabled = _apply.Enabled = _restore.Enabled = false;
        _report.Text = readOnly ? "接続先の現在値を確認しています。" :
            "処理中です。Windowsの管理者権限の確認が表示された場合は接続先画面で承認してください。";
        try
        {
            string report = await _execute(action);
            if (!IsDisposed)
            {
                _report.Text = report.ReplaceLineEndings(Environment.NewLine);
                canChange = true;
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or COMException or RuntimeBinderException or ArgumentException)
        {
            if (!IsDisposed)
                _report.Text = "操作を完了できませんでした。\r\n" + ex.Message;
        }
        finally
        {
            if (!IsDisposed)
            {
                _refresh.Enabled = true;
                _apply.Enabled = _restore.Enabled = canChange;
            }
        }
    }
}
