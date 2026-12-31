using System.Buffers.Binary;
using System.Net;
using System.Numerics;
using System.Runtime.InteropServices;

namespace RdpManager.Sharing;

// The initiating user sends one code and receives one reply. The sharing computer
// must still grant access, regardless of which side started the exchange.
internal sealed class LanRtcExchange : TableLayoutPanel
{
    internal static ComboBox ProtocolPicker()
    {
        var picker = new ComboBox
        {
            AccessibleName = "画面共有の通信方式", DropDownStyle = ComboBoxStyle.DropDownList,
            Dock = DockStyle.Fill, Margin = new Padding(24, 5, 0, 0)
        };
        picker.Items.AddRange(["WebRTC（コードを交換）", "TCP 直接接続（受信を許可済みの場合のみ）"]);
        picker.SelectedIndex = 0;
        return picker;
    }

    private readonly Label _step = Ui.Label("");
    private readonly TextBox _outgoing = new() { ReadOnly = true, Dock = DockStyle.Fill, TabStop = true };
    private readonly TextBox _incoming = new() { MaxLength = LanRtcCode.Limit, Dock = DockStyle.Fill };
    private readonly Button _copy = Ui.Button("コピー");
    private readonly Button _apply = Ui.Button("確認", primary: true);
    private readonly Label _feedback = Ui.Label("");
    private TaskCompletionSource<LanRtcCode>? _response;
    private LanSignal _expected;
    private LanRtcCode? _offer;
    private IPAddress? _target;

    internal IPAddress? Peer { get; private set; }
    internal string Comparison { get; private set; } = "";

    internal LanRtcExchange()
    {
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        Dock = DockStyle.Top;
        ColumnCount = 2;
        ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        RowCount = 4;
        for (int i = 0; i < 4; ++i) RowStyles.Add(new RowStyle(SizeType.AutoSize));
        MinimumSize = new Size(422, 0);
        Visible = false;
        _step.MaximumSize = _feedback.MaximumSize = new Size(440, 0);
        _step.UseMnemonic = _feedback.UseMnemonic = false;
        _feedback.ForeColor = Ui.Muted;
        _feedback.AccessibleName = "コード交換の状態";
        _copy.Click += (_, _) => CopyCode();
        _apply.Click += (_, _) => AcceptCode();
        _incoming.TextChanged += (_, _) => _apply.Enabled = !string.IsNullOrWhiteSpace(_incoming.Text);
        _incoming.KeyDown += (_, e) =>
        {
            if (e.KeyCode != Keys.Enter) return;
            e.SuppressKeyPress = true;
            if (_apply.Enabled) AcceptCode();
        };
        Controls.Add(_step, 0, 0);
        SetColumnSpan(_step, 2);
        Controls.Add(_outgoing, 0, 1);
        Controls.Add(_copy, 1, 1);
        Controls.Add(_incoming, 0, 2);
        Controls.Add(_apply, 1, 2);
        Controls.Add(_feedback, 0, 3);
        SetColumnSpan(_feedback, 2);
        _incoming.Margin = _outgoing.Margin = new Padding(0, 6, 6, 0);
    }

    private void CopyCode()
    {
        if (_outgoing.TextLength == 0) return;
        _outgoing.SelectAll();
        try
        {
            var data = new DataObject();
            data.SetText(_outgoing.Text, TextDataFormat.UnicodeText);
            data.SetData("CanIncludeInClipboardHistory", false, new MemoryStream(new byte[4]));
            data.SetData("CanUploadToCloudClipboard", false, new MemoryStream(new byte[4]));
            Clipboard.SetDataObject(data, true);
            _feedback.ForeColor = Ui.Muted;
            _feedback.Text = "コピーしました。信頼する相手だけに渡してください。";
        }
        catch (ExternalException)
        {
            _feedback.ForeColor = Color.Firebrick;
            _feedback.Text = "コピーできません。コードを選択してコピーしてください。";
            _outgoing.Focus();
        }
    }

    private void AcceptCode()
    {
        if (_response is not { } response || response.Task.IsCompleted) return;
        try
        {
            var incoming = LanRtcCode.Read(_incoming.Text, _expected);
            if (!incoming.Host.Equals(_target))
                throw new FormatException("相手が指定した共有元と LAN アドレスが一致しません。");
            _offer?.Match(incoming);
            LanInvitation.RequireOtherComputer(incoming.Source);
            _apply.Enabled = false;
            _incoming.Clear();
            response.TrySetResult(incoming);
        }
        catch (Exception ex) when (ex is FormatException or InvalidOperationException)
        {
            _feedback.ForeColor = Color.Firebrick;
            _feedback.Text = ex.Message;
            _incoming.SelectAll();
            _incoming.Focus();
        }
    }

    private void ShowCode(LanRtcCode code)
    {
        string kind = code.Kind switch
        {
            LanSignal.Invite => "招待", LanSignal.Request => "申請", _ => "応答"
        };
        _copy.Text = _copy.AccessibleName = kind + "コードをコピー";
        _outgoing.AccessibleName = kind + "コード";
        _outgoing.Text = code.Value;
        _outgoing.Select(0, 0);
        _step.Text = code.Kind == LanSignal.Reply
            ? "この応答コードを相手に返してください。接続後に確認番号を照合します。"
            : $"① {kind}コードを相手に渡します。\n② 相手から届いた応答コードを下の欄に貼り付けます。";
        _feedback.ForeColor = Ui.Muted;
        _feedback.Text = $"有効期限 {code.Expires.LocalDateTime:HH:mm:ss}　信頼する相手だけに渡してください。";
        _incoming.Visible = _apply.Visible = false;
        _outgoing.Visible = _copy.Visible = Visible = true;
    }

    private async Task<LanRtcCode> ReadCodeAsync(IPAddress host, LanRtcCode? offer, CancellationToken cancel)
    {
        _target = host;
        _offer = offer;
        bool request = offer is null;
        _expected = request ? LanSignal.Request : LanSignal.Reply;
        if (request)
        {
            _step.Text = "相手の「接続を申請」に表示された申請コードを貼り付けてください。";
            _outgoing.Visible = _copy.Visible = false;
            _feedback.Text = "画面や操作を許可する前に、双方で確認番号を照合します。";
            _feedback.ForeColor = Ui.Muted;
        }
        _incoming.PlaceholderText = _incoming.AccessibleName = request ? "申請コード" : "応答コード";
        _apply.Text = _apply.AccessibleName = request ? "応答を作成" : "応答を適用";
        _apply.Enabled = false;
        _incoming.Clear();
        _response = new(TaskCreationOptions.RunContinuationsAsynchronously);
        _incoming.Visible = _apply.Visible = Visible = true;
        try
        {
            if (request) return await _response.Task.WaitAsync(cancel);
            var remaining = offer!.Expires - DateTimeOffset.UtcNow;
            if (remaining <= TimeSpan.Zero) throw new TimeoutException();
            return await _response.Task.WaitAsync(remaining, cancel);
        }
        catch (TimeoutException) { throw new TimeoutException("コードが期限切れです。もう一度開始してください。"); }
        finally { ResetFields(); }
    }

    private void ResetFields()
    {
        _response = null;
        _offer = null;
        _target = null;
        if (IsDisposed) return;
        _outgoing.Clear();
        _incoming.Clear();
        Visible = false;
    }

    internal static async Task<IPAddress> ResolveTargetAsync(string host, LanRtcCode? invite, CancellationToken cancel)
    {
        var candidates = await LanInvitation.ResolveAsync(host, cancel);
        var target = invite?.Host ?? candidates.FirstOrDefault(LanInvitation.IsLan) ??
            throw new InvalidOperationException("接続先に LAN 内の IPv4 アドレスがありません。");
        if (!candidates.Contains(target))
            throw new InvalidOperationException("招待されたPCと登録した接続先が一致しません。共有元の LAN アドレスを確認してください。");
        LanInvitation.RequireOtherComputer(target);
        return target;
    }

    private static IPAddress LocalAddress(IPAddress remote)
    {
        uint peer = BinaryPrimitives.ReadUInt32BigEndian(remote.GetAddressBytes());
        return LanInvitation.Addresses().MaxBy(ip =>
            BitOperations.LeadingZeroCount(BinaryPrimitives.ReadUInt32BigEndian(ip.GetAddressBytes()) ^ peer))
            ?? throw new InvalidOperationException("利用できる LAN アドレスがありません。");
    }

    internal async Task<LanRtcStream> ConnectAsync(Form owner, IPAddress host, bool share, bool invite,
        LanRtcCode? incoming, Action<string> status, CancellationToken cancel)
    {
        Comparison = "";
        Peer = null;
        var stream = new LanRtcStream();
        try
        {
            var local = share ? host : LocalAddress(host);
            if (share && !invite)
            {
                status("WebRTC　接続申請の受付中");
                incoming = await ReadCodeAsync(host, null, cancel);
            }
            status("WebRTC　接続情報を準備しています…");
            var description = await stream.DescribeAsync(owner, incoming?.Description, cancel);
            cancel.ThrowIfCancellationRequested();
            LanRtcCode first, reply;
            if (incoming is null)
            {
                first = LanRtcCode.Offer(invite, local, host, description);
                ShowCode(first);
                status("WebRTC　応答コードの入力待ち");
                reply = await ReadCodeAsync(host, first, cancel);
                Peer = reply.Source;
            }
            else
            {
                first = incoming;
                reply = first.Reply(local, description);
                ShowCode(reply);
                Peer = incoming.Source;
            }
            status(incoming is null ? "WebRTC　接続しています…" : "WebRTC　応答コードを相手に返してください");
            Comparison = first.Verification(reply);
            await stream.ConnectAsync(incoming is null ? reply.Description : null, cancel, first.Expires);
            cancel.ThrowIfCancellationRequested();
            first.Match(reply);
            return stream;
        }
        catch
        {
            stream.Dispose();
            throw;
        }
        finally { ResetFields(); }
    }
}
