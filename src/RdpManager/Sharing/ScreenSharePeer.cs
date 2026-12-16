using System.Drawing.Imaging;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;
using RdpManager.Windows;

namespace RdpManager.Sharing;

internal sealed class ScreenSharePeer : IDisposable
{
    private const string PublisherUri = "https://rdp-publisher.invalid/index.html";
    private readonly WebView2 _browser = new() { Width = 1, Height = 1, TabStop = false };
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 125 };
    private readonly Func<Bitmap> _capture;
    private readonly Action<SharedInput> _input;
    private readonly bool _nativeResolution;
    private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool _connected, _allowed, _paused = true, _disposed;
    private long _frameSentAt;
    private long _pairDeadline;
    private int _sourceRevision;

    internal event Action<string>? Answer;
    internal event Action<string>? State;
    internal event Action<string>? Failed;
    internal event Action<bool>? PausedChanged;

    internal bool Connected => _connected;

    internal ScreenSharePeer(Control host, Func<Bitmap> capture, Action<SharedInput> input, bool nativeResolution = false)
    {
        _capture = capture;
        _input = input;
        _nativeResolution = nativeResolution;
        host.Controls.Add(_browser);
        _browser.SendToBack();
        _timer.Tick += (_, _) => Tick();
    }

    internal async Task PairAsync(string sdp)
    {
        string browserData = LocalDirectorySecurity.EnsureUserDirectory(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RdpManager.WebRtc"));
        var environment = await CoreWebView2Environment.CreateAsync(userDataFolder: browserData);
        if (_disposed)
            return;
        var options = environment.CreateCoreWebView2ControllerOptions();
        options.IsInPrivateModeEnabled = true;
        await _browser.EnsureCoreWebView2Async(environment, options);
        if (_disposed)
            return;
        CoreWebView2 core = _browser.CoreWebView2;
        core.Settings.AreHostObjectsAllowed = false;
        core.Settings.AreDefaultContextMenusEnabled = false;
        core.Settings.AreDevToolsEnabled = false;
        core.Settings.IsStatusBarEnabled = false;
        core.Settings.IsZoomControlEnabled = false;
        core.NavigationStarting += (_, e) => e.Cancel = e.Uri != PublisherUri;
        core.FrameNavigationStarting += (_, e) => e.Cancel = true;
        core.NewWindowRequested += (_, e) => e.Handled = true;
        core.PermissionRequested += (_, e) => e.State = CoreWebView2PermissionState.Deny;
        core.DownloadStarting += (_, e) => e.Cancel = true;
        core.ProcessFailed += (_, _) => StopWithError("共有用ブラウザーが終了しました。");
        core.WebMessageReceived += MessageReceived;
        core.AddWebResourceRequestedFilter("https://rdp-publisher.invalid/*", CoreWebView2WebResourceContext.All,
            CoreWebView2WebResourceRequestSourceKinds.All);
        core.WebResourceRequested += (_, e) =>
        {
            Stream? document = e.Request.Uri == PublisherUri ?
                typeof(ScreenSharePeer).Assembly.GetManifestResourceStream("RdpManager.Sharing.Publisher.html") : null;
            e.Response = environment.CreateWebResourceResponse(document, document is null ? 404 : 200,
                document is null ? "Not Found" : "OK", "Content-Type: text/html; charset=utf-8");
        };
        core.Navigate(PublisherUri);
        await _ready.Task.WaitAsync(TimeSpan.FromSeconds(12));
        if (_disposed)
            return;
        Post(new { type = "pair", sdp, nativeResolution = _nativeResolution });
        _pairDeadline = Environment.TickCount64 + 5 * 60 * 1000;
        _timer.Start();
    }

    internal void AllowControl(bool allow)
    {
        _allowed = allow && _connected;
        if (!_allowed)
            _input(new SharedInput("release"));
        SendPermissions();
    }

    internal void RefreshSource()
    {
        _sourceRevision++;
        SetPaused(true);
        _input(new SharedInput("release"));
        SendPermissions();
    }

    private bool IsCurrentSource(JsonElement input) =>
        input.TryGetProperty("sourceRevision", out JsonElement revision)
            ? revision.TryGetInt32(out int value) && value == _sourceRevision
            : _sourceRevision == 0;

    private void MessageReceived(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        if (_disposed || !string.Equals(e.Source, PublisherUri, StringComparison.Ordinal))
            return;
        using JsonDocument document = JsonDocument.Parse(e.WebMessageAsJson);
        JsonElement message = document.RootElement;
        if (message.ValueKind != JsonValueKind.Object)
            return;
        try
        {
            switch (SharedInput.StringValue(message, "type"))
            {
                case "ready":
                    _ready.TrySetResult();
                    break;
                case "answer" when SharedInput.StringValue(message, "sdp") is string sdp:
                    Answer?.Invoke(ShareProtocol.EncodeAnswer(sdp));
                    break;
                case "state" when SharedInput.StringValue(message, "state") is string state:
                    ChangeConnectionState(state);
                    break;
                case "frame-done":
                    _frameSentAt = 0;
                    break;
                case "error":
                    StopWithError(SharedInput.StringValue(message, "message") ?? "WebRTCを開始できません。");
                    break;
                case "release":
                    _input(new SharedInput("release"));
                    break;
                case "input" when _connected && _allowed && !_paused &&
                    message.TryGetProperty("input", out JsonElement element) && element.ValueKind == JsonValueKind.Object &&
                    IsCurrentSource(element) && SharedInput.Parse(element) is SharedInput input:
                    _input(input);
                    break;
            }
        }
        catch (InvalidOperationException) when (_connected)
        {
            SetPaused(true);
        }
        catch (Exception ex) when (ex is FormatException or InvalidOperationException or System.Runtime.InteropServices.COMException)
        {
            StopWithError(ex.Message);
        }
    }

    private void ChangeConnectionState(string state)
    {
        if (state == "connected")
        {
            _connected = true;
            _pairDeadline = 0;
            SendPermissions();
        }
        else if (state is "failed" or "disconnected" or "closed")
        {
            StopWithError(state == "failed" ? "共有先に接続できません。同じLAN内か確認してください。" : "共有先との接続が終了しました。");
            return;
        }
        State?.Invoke(state);
    }

    private void Tick()
    {
        long now = Environment.TickCount64;
        if (!_connected)
        {
            if (_pairDeadline != 0 && now >= _pairDeadline)
                StopWithError("接続申請の有効期限が切れました。");
            return;
        }
        if (_frameSentAt != 0)
        {
            if (now - _frameSentAt > 4000)
                StopWithError("共有映像を送信できませんでした。");
            return;
        }
        try
        {
            using Bitmap original = _capture();
            Size size = PublicationSize(original.Size, _nativeResolution);
            using var resized = size == original.Size ? null : new Bitmap(original, size);
            using var encoded = new MemoryStream();
            (resized ?? original).Save(encoded, ImageFormat.Jpeg);
            SetPaused(false);
            _frameSentAt = now;
            Post(new
            {
                type = "frame", jpeg = Convert.ToBase64String(encoded.GetBuffer(), 0, (int)encoded.Length),
                width = size.Width, height = size.Height, sourceRevision = _sourceRevision
            });
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException)
        {
            SetPaused(true);
        }
    }

    internal static Size PublicationSize(Size source, bool nativeResolution)
    {
        if (nativeResolution)
            return source;
        double scale = Math.Min(1, Math.Min(1280d / source.Width, 720d / source.Height));
        return new Size(Math.Max(2, (int)(source.Width * scale)), Math.Max(2, (int)(source.Height * scale)));
    }

    private void SetPaused(bool paused)
    {
        if (_paused == paused)
            return;
        _paused = paused;
        if (paused)
            _input(new SharedInput("release"));
        SendPermissions();
        PausedChanged?.Invoke(paused);
    }

    private void SendPermissions() => Post(new { type = "permissions", allowed = _allowed, paused = _paused, sourceRevision = _sourceRevision });

    private void Post<T>(T message)
    {
        if (!_disposed && _ready.Task.IsCompletedSuccessfully)
            _browser.CoreWebView2.PostWebMessageAsJson(JsonSerializer.Serialize(message));
    }

    private void StopWithError(string message)
    {
        if (_disposed)
            return;
        var notify = Failed;
        Dispose();
        notify?.Invoke(message);
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        bool notifyPeer = _connected && _ready.Task.IsCompletedSuccessfully && !_browser.IsDisposed;
        if (notifyPeer)
        {
            try { Post(new { type = "stop" }); }
            catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException)
            {
                notifyPeer = false;
            }
        }
        _disposed = true;
        _connected = _allowed = false;
        _timer.Dispose();
        _ready.TrySetCanceled();
        _input(new SharedInput("release"));
        if (!notifyPeer)
        {
            _browser.Dispose();
            return;
        }
        var cleanup = new System.Windows.Forms.Timer { Interval = 350 };
        cleanup.Tick += (_, _) =>
        {
            cleanup.Dispose();
            _browser.Dispose();
        };
        cleanup.Start();
    }
}
