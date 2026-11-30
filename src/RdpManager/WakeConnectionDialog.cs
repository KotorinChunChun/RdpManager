using System.Net.Sockets;
using RdpManager.Core;

namespace RdpManager;

internal sealed class WakeConnectionDialog : Form
{
    private readonly CancellationTokenSource _cancel = new();
    private readonly Label _state = new() { Dock = DockStyle.Fill, Text = "RDPポートを確認しています。" };

    internal WakeConnectionDialog(Profile profile, Action<string, string> log)
    {
        Text = WindowTitle.Create("起動して接続");
        Font = Ui.Body;
        BackColor = Ui.Canvas;
        ClientSize = new Size(530, 185);
        StartPosition = FormStartPosition.CenterParent;
        AutoScaleMode = AutoScaleMode.Dpi;
        ShowInTaskbar = false;
        var root = Ui.Vertical(SizeType.AutoSize, SizeType.Percent, SizeType.AutoSize);
        root.Padding = new Padding(15);
        root.Controls.Add(Ui.Label($"{profile.Name}　{profile.Address}"), 0, 0);
        root.Controls.Add(_state, 0, 1);
        var cancel = Ui.Button("閉じる", (_, _) => Close());
        cancel.DialogResult = DialogResult.Cancel;
        root.Controls.Add(Ui.Row(cancel), 0, 2);
        Controls.Add(root);
        CancelButton = cancel;
        Shown += async (_, _) => await WaitForWakeAsync(profile, log, _cancel.Token);
    }

    private async Task WaitForWakeAsync(Profile profile, Action<string, string> log, CancellationToken cancellation)
    {
        var endpoint = (profile.Host, profile.Port);
        try
        {
            if (await ReachabilityMonitor.ProbeAsync(endpoint, cancellation) != Reachability.Reachable)
            {
                await WakeOnLan.SendAsync(profile.WakeMac, profile.WakeBroadcast, cancellation);
                log("起動要求", $"送信先　{WakeOnLan.GetDestination(profile.WakeBroadcast)}");
                long deadline = Environment.TickCount64 + 45_000;
                while (await ReachabilityMonitor.ProbeAsync(endpoint, cancellation) != Reachability.Reachable)
                {
                    int left = (int)Math.Max(0, (deadline - Environment.TickCount64 + 999) / 1000);
                    if (left == 0)
                    {
                        _state.Text = "45秒以内にRDPポートが応答しませんでした。";
                        log("起動確認に失敗", "RDPポートの応答待ちがタイムアウト");
                        return;
                    }
                    _state.Text = $"起動を待っています。残り {left} 秒";
                    await Task.Delay(1000, cancellation);
                }
            }
            cancellation.ThrowIfCancellationRequested();
            DialogResult = DialogResult.OK;
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (Exception ex) when (ex is SocketException or InvalidDataException or InvalidOperationException or IOException)
        {
            if (!IsDisposed && !cancellation.IsCancellationRequested)
            {
                _state.Text = $"起動を確認できません。{ex.Message}";
                log("起動確認に失敗", $"起動処理エラー（0x{ex.HResult:X8}）");
            }
        }
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        _cancel.Cancel();
        base.OnFormClosing(e);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && !IsDisposed)
        {
            _cancel.Cancel();
            _cancel.Dispose();
        }
        base.Dispose(disposing);
    }
}
