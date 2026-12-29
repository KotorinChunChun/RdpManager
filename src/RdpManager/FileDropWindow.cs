using System.Diagnostics;
using RdpManager.FileTransfer;
using RdpManager.RemoteDesktop;

namespace RdpManager;

internal sealed class FileDropWindow : Form
{
    private readonly RdpFileTransfer _transfer;
    private readonly RdpView _view;
    private readonly Label _dropArea = new()
    {
        Dock = DockStyle.Fill, BackColor = Color.White, TextAlign = ContentAlignment.MiddleCenter,
        Text = "接続先へ送るファイルをここにドロップ", AllowDrop = true
    };
    private readonly Label _status = new() { Dock = DockStyle.Fill, Height = 48, AutoEllipsis = true };
    private readonly Button _receive;
    private readonly Button _cancel;
    private readonly Button _retry;
    private readonly ProgressBar _progress = new() { Dock = DockStyle.Fill, Height = 14, Maximum = 1000 };
    private readonly Queue<(string Path, Guid Ticket)> _pendingFiles = new();
    private bool _retryReceive;
    private long _progressAt;
    private CancellationTokenSource? _transferCancellation;
    private bool _closeAfterTransfer;
    internal TransferActivity? Activity { get; private set; }

    internal FileDropWindow(string connectionName, RdpView view)
    {
        string folder = FileDropStorage.DownloadFolder();
        _view = view;
        _transfer = new RdpFileTransfer(view.TransferFileAsync, folder);
        Text = WindowTitle.Create($"ファイルのドロップコピー（{connectionName}）");
        Font = Ui.Body;
        ForeColor = Ui.Ink;
        BackColor = Ui.Canvas;
        AutoScaleMode = AutoScaleMode.Dpi;
        ClientSize = new Size(710, 267);
        MinimumSize = new Size(650, 285);
        StartPosition = FormStartPosition.CenterParent;
        ShowInTaskbar = false;
        var content = Ui.Vertical(SizeType.Percent, SizeType.AutoSize, SizeType.AutoSize, SizeType.AutoSize);
        content.Padding = new Padding(12);
        _receive = Ui.Button("接続先から受信", async (_, _) => await TransferAsync(ReceiveAsync));
        _cancel = Ui.Button("中止", (sender, _) =>
        {
            _transferCancellation?.Cancel();
            ((Button)sender!).Enabled = false;
        });
        _cancel.Enabled = false;
        _retry = Ui.Button("再試行", async (_, _) => await TransferAsync(_retryReceive ? ReceiveAsync : SendAsync));
        _retry.Enabled = false;
        var destination = Ui.Button("保存先を開く", (_, _) =>
        {
            try
            {
                Directory.CreateDirectory(folder);
                Process.Start(new ProcessStartInfo(folder) { UseShellExecute = true });
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
            {
                _status.Text = $"保存先を開けません。{ex.Message}";
            }
        });
        content.Controls.Add(_dropArea, 0, 0);
        content.Controls.Add(_progress, 0, 1);
        content.Controls.Add(_status, 0, 2);
        content.Controls.Add(Ui.Row(_receive, _cancel, _retry, destination, Ui.Button("閉じる", (_, _) => Close())), 0, 3);
        Controls.Add(content);
        _status.Text = "受信先　ダウンロード → RdpManager\n接続先の補助プログラムは --file-drop 付きで起動してください。";
        _dropArea.DragEnter += (_, e) =>
            e.Effect = _transferCancellation is null && (e.AllowedEffect & DragDropEffects.Copy) != 0 &&
                e.Data?.GetDataPresent(DataFormats.FileDrop) == true
                ? DragDropEffects.Copy : DragDropEffects.None;
        _dropArea.DragDrop += async (_, e) =>
        {
            if (e.Data?.GetData(DataFormats.FileDrop) is string[] files)
                await SendDroppedAsync(files);
        };
    }

    internal Task SendDroppedAsync(string[] files)
    {
        if (_transferCancellation is not null)
        {
            _status.Text = "ファイルを転送中です。";
            return Task.CompletedTask;
        }
        if (files.Length is 0 or > FileDropStorage.MaximumFiles)
        {
            _status.Text = "一度に送るファイルは32件までです。";
            return Task.CompletedTask;
        }
        _pendingFiles.Clear();
        foreach (string file in files)
            _pendingFiles.Enqueue((file, Guid.NewGuid()));
        return TransferAsync(SendAsync);
    }

    private async Task SendAsync(CancellationToken cancellation)
    {
        _retryReceive = false;
        await RequireHelperAsync(sending: true, cancellation);
        int count = 0;
        while (_pendingFiles.TryPeek(out var file))
        {
            cancellation.ThrowIfCancellationRequested();
            await _transfer.SendAsync(file.Path, cancellation, (name, done, total) =>
                ReportProgress("送信", name, done, total, $"　残り {_pendingFiles.Count} 件"), file.Ticket);
            _pendingFiles.Dequeue();
            count++;
        }
        if (!cancellation.IsCancellationRequested && count > 0) Activity?.ConfirmSaved();
        if (!IsDisposed)
            _status.Text = $"接続先のダウンロード → RdpManager に {count} 件コピーしました。";
    }

    private async Task ReceiveAsync(CancellationToken cancellation)
    {
        _retryReceive = true;
        await RequireHelperAsync(sending: false, cancellation);
        _status.Text = "接続先にドロップしたファイルを確認しています。";
        int count = 0;
        while (count < FileDropStorage.MaximumFiles && await _transfer.ReceiveAsync(cancellation, (name, done, total) =>
                   ReportProgress("受信", name, done, total, $"　受信済み {count} 件")) is not null)
            count++;
        _retryReceive = false;
        if (!cancellation.IsCancellationRequested && count > 0) Activity?.ConfirmSaved();
        if (!IsDisposed)
            _status.Text = count == 0 ? "接続先のファイル受け渡し画面にファイルをドロップしてください。"
                : $"ダウンロード → RdpManager に {count} 件コピーしました。";
    }

    private async Task RequireHelperAsync(bool sending, CancellationToken cancellation)
    {
        _status.Text = "接続先の補助プログラムを確認中";
        var helper = await _view.CheckRemoteHelperAsync();
        cancellation.ThrowIfCancellationRequested();
        if (sending ? !helper.Send : !helper.Receive)
        {
            string direction = helper.Details.Split('\n').FirstOrDefault(line =>
                line.StartsWith(sending ? "ファイル　手元" : "ファイル　接続先", StringComparison.Ordinal)) ?? helper.Details;
            throw new InvalidOperationException($"{helper.Summary}。{direction}");
        }
    }

    private void ReportProgress(string action, string name, long done, long total, string suffix)
    {
        long now = Environment.TickCount64;
        if (IsDisposed || (done != 0 && done != total && now - _progressAt < 120))
            return;
        _progressAt = now;
        if (Activity is { } activity) activity.Detail = $"{action}中　{name}　{done:N0} / {total:N0} バイト{suffix}";
        _progress.Value = total == 0 ? _progress.Maximum : (int)(done * _progress.Maximum / total);
        _status.Text = $"{action}中　{name}\n{done:N0} / {total:N0} バイト{suffix}";
    }

    private async Task TransferAsync(Func<CancellationToken, Task> transfer)
    {
        if (_transferCancellation is not null)
            return;
        using var cancellation = new CancellationTokenSource();
        Activity = new TransferActivity("ドロップコピーを準備中", true);
        _transferCancellation = cancellation;
        _progress.Value = 0;
        _receive.Enabled = false;
        _cancel.Enabled = true;
        _retry.Enabled = false;
        try { await transfer(cancellation.Token); }
        catch (Exception ex) when (ex is IOException or InvalidDataException or InvalidOperationException or
                                   ArgumentException or UnauthorizedAccessException or OperationCanceledException)
        {
            if (!IsDisposed) _status.Text = cancellation.IsCancellationRequested ? "ファイル転送を中止しました。" : ex.Message;
        }
        finally
        {
            Activity = null;
            _transferCancellation = null;
            if (!IsDisposed)
            {
                _receive.Enabled = true;
                _cancel.Enabled = false;
                _retry.Enabled = _retryReceive || _pendingFiles.Count != 0;
                if (_closeAfterTransfer) Close();
            }
        }
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        // An owner close is proposed before the owner asks whether to exit.
        if (e.CloseReason == CloseReason.UserClosing && _transferCancellation is { } cancellation)
        {
            _closeAfterTransfer = true;
            _status.Text = "ファイル転送を中断しています。";
            e.Cancel = true;
            cancellation.Cancel();
        }
        base.OnFormClosing(e);
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        _transferCancellation?.Cancel();
        base.OnFormClosed(e);
    }
}
