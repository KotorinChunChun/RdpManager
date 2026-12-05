using System.Diagnostics;
using Microsoft.Web.WebView2.Core;

namespace RdpManager.Sharing;

internal sealed class ScreenShareWindow : Form
{
    private readonly Control _host;
    private readonly Func<Bitmap> _capture;
    private readonly Action<SharedInput> _input;
    private readonly bool _nativeResolution;
    private readonly Action<bool> _sharingChanged;
    private readonly Label _state = Ui.Label("申請コード待ち");
    private readonly Label _source = Ui.Label("");
    private readonly TextBox _offer = CodeField();
    private readonly TextBox _answer = CodeField(readOnly: true);
    private readonly CheckBox _allow = new() { Text = "相手の操作を許可", AutoSize = true, Enabled = false, Anchor = AnchorStyles.Left };
    private readonly Button _pair;
    private readonly Button _copy;
    private readonly Button _stop;
    private ScreenSharePeer? _peer;

    internal ScreenShareWindow(string name, Control host, Func<Bitmap> capture,
        Action<SharedInput> input, Action<bool> sharingChanged, bool nativeResolution = false,
        string? source = null, Func<Form, string?>? changeSource = null)
    {
        _host = host;
        _capture = capture;
        _input = input;
        _nativeResolution = nativeResolution;
        _sharingChanged = sharingChanged;
        Text = WindowTitle.Create("WebRTC画面共有 " + name);
        Icon = Ui.AppIcon;
        Font = Ui.Body;
        BackColor = Ui.Canvas;
        ForeColor = Ui.Ink;
        AutoScaleMode = AutoScaleMode.Dpi;
        StartPosition = FormStartPosition.CenterScreen;
        ClientSize = new Size(670, 340);
        MinimumSize = new Size(570, 370);

        _pair = Ui.Button("申請を受け付ける", async (_, _) => await PairAsync());
        _copy = Ui.Button("応答コードをコピー", (_, _) =>
        {
            try { Clipboard.SetText(_answer.Text); }
            catch (System.Runtime.InteropServices.ExternalException)
            {
                _state.Text = "コピーできません。応答コード欄から選択してコピーしてください。";
            }
        });
        _stop = Ui.Button("共有を停止", (_, _) => Stop("共有を停止しました。"));
        _copy.Enabled = _stop.Enabled = false;
        _allow.CheckedChanged += (_, _) => _peer?.AllowControl(_allow.Checked);
        _offer.TextChanged += (_, _) => _pair.Enabled = _peer is null && !string.IsNullOrWhiteSpace(_offer.Text);
        _pair.Enabled = false;
        var viewerFile = Ui.Button("受信ページの場所を開く", (_, _) =>
        {
            string file = Path.Combine(AppContext.BaseDirectory, "rdp-viewer.html");
            try { Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{file}\"") { UseShellExecute = true }); }
            catch (System.ComponentModel.Win32Exception) { _state.Text = file; }
        });
        var back = Ui.Button("接続画面に戻る", (_, _) =>
        {
            Hide();
            _host.FindForm()?.Activate();
        });

        _source.Text = source ?? "";
        var change = Ui.Button("共有対象を変更", (_, _) =>
        {
            if (changeSource?.Invoke(this) is string selected)
            {
                _source.Text = selected;
                _peer?.RefreshSource();
            }
        });
        change.Visible = changeSource is not null;
        var layout = Ui.Vertical(SizeType.AutoSize, SizeType.AutoSize, SizeType.Percent, SizeType.AutoSize,
            SizeType.Percent, SizeType.AutoSize, SizeType.AutoSize, SizeType.AutoSize, SizeType.AutoSize);
        layout.Padding = new Padding(12);
        layout.RowStyles[2].Height = layout.RowStyles[4].Height = 50;
        layout.Controls.Add(viewerFile, 0, 0);
        layout.Controls.Add(Ui.Label("相手の申請コード"), 0, 1);
        layout.Controls.Add(_offer, 0, 2);
        layout.Controls.Add(Ui.Row(_pair, Ui.Label("応答コード")), 0, 3);
        layout.Controls.Add(_answer, 0, 4);
        layout.Controls.Add(Ui.Row(_copy, _allow), 0, 5);
        layout.Controls.Add(_state, 0, 6);
        layout.Controls.Add(Ui.Row(back, _stop), 0, 7);
        if (source is not null)
            layout.Controls.Add(Ui.Row(change, _source), 0, 8);
        Controls.Add(layout);
        var hints = new ToolTip();
        hints.SetToolTip(viewerFile, "rdp-viewer.html を相手のPCで開くか、LAN内のWebサーバーに置きます。");
        hints.SetToolTip(back, "共有を続けてこの画面を閉じます。接続画面が前面にある間だけ共有します。");
        Disposed += (_, _) => { Stop(); hints.Dispose(); };
    }

    internal void PauseSource() => _peer?.RefreshSource();

    private static TextBox CodeField(bool readOnly = false) => new()
    {
        Dock = DockStyle.Fill, MaxLength = ShareProtocol.CodeLimit, Multiline = true,
        ReadOnly = readOnly, ScrollBars = ScrollBars.Vertical, WordWrap = true,
        AccessibleName = readOnly ? "応答コード" : "相手の申請コード"
    };

    private async Task PairAsync()
    {
        if (_peer is not null)
            return;
        ScreenSharePeer? peer = null;
        try
        {
            string offer = ShareProtocol.DecodeOffer(_offer.Text.Trim());
            peer = _peer = new ScreenSharePeer(_host, _capture, _input, _nativeResolution);
            peer.Answer += code =>
            {
                _answer.Text = code;
                _copy.Enabled = true;
                _state.Text = "相手の接続を待っています";
            };
            peer.State += state =>
            {
                if (state == "connected")
                {
                    _allow.Enabled = true;
                    _state.Text = "接続済み・接続画面に戻ると表示を開始します";
                }
            };
            peer.PausedChanged += paused => _state.Text = paused
                ? "一時停止・接続画面を前面に表示してください"
                : "共有中";
            peer.Failed += message => Stop(message);
            _pair.Enabled = false;
            _stop.Enabled = true;
            _offer.ReadOnly = true;
            _state.Text = "応答コードを作成中";
            _sharingChanged(true);
            await peer.PairAsync(offer);
        }
        catch (Exception ex) when (ex is FormatException or TimeoutException or InvalidOperationException or
            WebView2RuntimeNotFoundException or System.Runtime.InteropServices.COMException or OperationCanceledException or
            UnauthorizedAccessException)
        {
            if (!IsDisposed && _peer == peer)
                Stop(ex is WebView2RuntimeNotFoundException ? "WebView2ランタイムが必要です。" : ex.Message);
        }
    }

    private void Stop(string status = "申請コード待ち")
    {
        var peer = _peer;
        _peer = null;
        peer?.Dispose();
        _sharingChanged(false);
        if (Disposing || IsDisposed)
            return;
        _answer.Clear();
        _offer.ReadOnly = false;
        _allow.Checked = _allow.Enabled = false;
        _stop.Enabled = _copy.Enabled = false;
        _pair.Enabled = !string.IsNullOrWhiteSpace(_offer.Text);
        _state.Text = status;
    }
}
