using System.Text.Json;
using System.Threading.Channels;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;
using RdpManager.Windows;

namespace RdpManager.Sharing;

// Only application-defined messages cross this boundary. Raw SDP never reaches the UI as an error.
internal sealed class LanRtcException(string message) : IOException(message);

// One WebRTC peer per connection, with a reliable ordered data channel. All WebView2 calls
// and protocol continuations run on the owner UI thread. The browser never sees the desktop.
internal sealed class LanRtcStream : Stream
{
    private const string Page = "https://rdp-lan.invalid/peer.html";
    private readonly WebView2 _web = new() { Size = new Size(1, 1), TabStop = false };
    private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource<string> _description = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _opened = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Channel<byte[]> _received = Channel.CreateBounded<byte[]>(768);
    private readonly CancellationTokenSource _ended = new();
    private TaskCompletionSource? _written;
    private ReadOnlyMemory<byte> _pending;
    private string? _reason;
    private bool _disposed;

    internal async Task<string> DescribeAsync(Control owner, string? offer, CancellationToken cancel)
    {
        owner.Controls.Add(_web);
        _web.SendToBack();
        string folder = LocalDirectorySecurity.EnsureUserDirectory(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            LanAdminHost.IsElevated ? "RdpManager.WebRtc.Admin" : "RdpManager.WebRtc"));
        try
        {
            var env = await CoreWebView2Environment.CreateAsync(userDataFolder: folder)
                .WaitAsync(TimeSpan.FromSeconds(15), cancel);
            cancel.ThrowIfCancellationRequested();
            var options = env.CreateCoreWebView2ControllerOptions();
            options.IsInPrivateModeEnabled = true;
            await _web.EnsureCoreWebView2Async(env, options).WaitAsync(TimeSpan.FromSeconds(15), cancel);
            cancel.ThrowIfCancellationRequested();
            var core = _web.CoreWebView2;
            core.Settings.AreHostObjectsAllowed = false;
            core.Settings.AreDefaultContextMenusEnabled = false;
            core.Settings.AreDevToolsEnabled = false;
            core.Settings.IsStatusBarEnabled = false;
            core.Settings.IsZoomControlEnabled = false;
            core.NavigationStarting += (_, e) => e.Cancel = e.Uri != Page;
            core.FrameNavigationStarting += (_, e) => e.Cancel = true;
            core.NewWindowRequested += (_, e) => e.Handled = true;
            core.PermissionRequested += (_, e) => e.State = CoreWebView2PermissionState.Deny;
            core.DownloadStarting += (_, e) => e.Cancel = true;
            core.ProcessFailed += (_, _) => End("WebRTC の処理が終了しました。");
            core.WebMessageReceived += OnMessage;
            core.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All,
                CoreWebView2WebResourceRequestSourceKinds.All);
            core.WebResourceRequested += (_, e) =>
            {
                var page = e.Request.Uri == Page ?
                    typeof(LanRtcStream).Assembly.GetManifestResourceStream("RdpManager.Sharing.LanPeer.html") : null;
                e.Response = env.CreateWebResourceResponse(page, page is null ? 404 : 200,
                    page is null ? "Not Found" : "OK", "Content-Type: text/html; charset=utf-8");
            };
            core.Navigate(Page);
            await WaitAsync(_ready.Task, cancel);
        }
        catch (Exception ex) when (!cancel.IsCancellationRequested && ex is not IOException)
        {
            throw new InvalidOperationException("WebRTC を起動できません。Microsoft Edge WebView2 ランタイムを確認してください。", ex);
        }
        Post(offer is null ? "offer" : "answer", offer);
        await WaitAsync(_description.Task, cancel);
        return await _description.Task;
    }

    internal async Task ConnectAsync(string? answer, CancellationToken cancel, DateTimeOffset expires)
    {
        var remaining = expires - DateTimeOffset.UtcNow;
        if (remaining <= TimeSpan.Zero) throw new TimeoutException("コードの期限が切れました。もう一度開始してください。");
        // The respondent cannot tell when the other user will paste the answer.
        // Only the initiator has both descriptions and can start a short network timeout.
        if (answer is not null) Post("reply", answer);
        int seconds = (int)Math.Ceiling(remaining.TotalSeconds);
        try { await WaitAsync(_opened.Task, cancel, answer is null ? seconds : Math.Min(seconds, 30)); }
        catch (TimeoutException) when (expires <= DateTimeOffset.UtcNow)
        {
            throw new TimeoutException("コードの期限が切れました。もう一度開始してください。");
        }
    }

    private async Task WaitAsync(Task task, CancellationToken cancel, int seconds = 12)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancel, _ended.Token);
        try { await task.WaitAsync(TimeSpan.FromSeconds(seconds), stop.Token); }
        catch (OperationCanceledException) when (!cancel.IsCancellationRequested && _reason is not null)
        {
            throw new LanRtcException(_reason);
        }
        catch (TimeoutException)
        {
            throw new TimeoutException("WebRTC の応答がありません。両方の PC が同じ LAN にあるか、最新のコードを交換したか確認してください。");
        }
    }

    private void OnMessage(object? sender, CoreWebView2WebMessageReceivedEventArgs args)
    {
        if (_disposed || _reason is not null || args.Source != Page) return;
        try
        {
            using var message = JsonDocument.Parse(args.WebMessageAsJson);
            var root = message.RootElement;
            var data = SharedInput.StringValue(root, "data");
            switch (SharedInput.StringValue(root, "type"))
            {
                case "ready": _ready.TrySetResult(); break;
                case "description" when data is { Length: > 0 and <= LanRtcCode.Limit }:
                    _description.TrySetResult(data);
                    break;
                case "open": _opened.TrySetResult(); break;
                case "packet" when data is { Length: > 0 and <= 21848 }:
                    var bytes = Convert.FromBase64String(data);
                    if (bytes.Length is < 1 or > 16384 || !_received.Writer.TryWrite(bytes))
                        End("WebRTC の受信量が上限を超えました。");
                    break;
                case "written": _written?.TrySetResult(); break;
                case "end": End(data == "description" ? "WebRTC の接続情報を確認できませんでした。" :
                    _opened.Task.IsCompletedSuccessfully ? "相手が画面共有を終了しました。" :
                    "WebRTC で接続できません。LAN 内の UDP 通信と両端の接続情報を確認してください。");
                    break;
                default: End("WebRTC の応答が無効です。"); break;
            }
        }
        catch (Exception e) when (e is JsonException or FormatException or InvalidOperationException)
        {
            End("WebRTC の通信データが無効です。");
        }
    }

    private void Post(string type, string? data = null)
    {
        if (_reason is not null || _disposed) throw new LanRtcException(_reason ?? "共有が終了しました。");
        _web.CoreWebView2.PostWebMessageAsJson(JsonSerializer.Serialize(new { type, data }));
    }

    private void End(string reason)
    {
        if (_reason is not null) return;
        _reason = reason;
        _received.Writer.TryComplete();
        _ended.Cancel();
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (buffer.Length == 0) return 0;
        cancellationToken.ThrowIfCancellationRequested();
        if (_reason is not null) return 0;
        if (_pending.IsEmpty)
        {
            try { _pending = await _received.Reader.ReadAsync(cancellationToken); }
            catch (ChannelClosedException) { return 0; }
        }
        if (_reason is not null) return 0;
        int count = Math.Min(buffer.Length, _pending.Length);
        _pending[..count].CopyTo(buffer);
        _pending = _pending[count..];
        return count;
    }

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (_written is not null) throw new InvalidOperationException("WebRTC の送信が重複しました。");
        while (!buffer.IsEmpty)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int n = Math.Min(buffer.Length, 96 * 1024);
            _written = new(TaskCreationOptions.RunContinuationsAsynchronously);
            try
            {
                Post("write", Convert.ToBase64String(buffer.Span[..n]));
                await WaitAsync(_written.Task, cancellationToken);
            }
            finally { _written = null; }
            buffer = buffer[n..];
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && !_disposed)
        {
            if (_ready.Task.IsCompletedSuccessfully && _reason is null && !_web.IsDisposed)
            {
                try { Post("close"); }
                catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException) { }
            }
            _disposed = true;
            End("共有を終了しました。");
            _ended.Dispose();
            _web.Dispose();
        }
        base.Dispose(disposing);
    }

    public override bool CanRead => !_disposed;
    public override bool CanWrite => !_disposed;
    public override bool CanSeek => false;
    public override void Flush() { }
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
}
