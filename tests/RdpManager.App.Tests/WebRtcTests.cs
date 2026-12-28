using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;
using RdpManager;
using RdpManager.Core;
using RdpManager.RemoteDesktop;
using RdpManager.Sharing;

internal static class WebRtcTests
{
    internal static int RunCatalogPreview()
    {
        string folder = Path.Combine(Path.GetTempPath(), $"RdpManager.WebRtc.Preview.{Guid.NewGuid():N}");
        Directory.CreateDirectory(folder);
        try
        {
            var store = new ProfileStore(Path.Combine(folder, "profiles.json"));
            var resolutions = new ResolutionPresetStore(Path.Combine(folder, "resolution-presets.json"));
            using var catalog = new MainForm(store, resolutions, isTest: true);
            catalog.Text = WindowTitle.Create("［WebRTC検証用］リモートデスクトップ接続管理");
            Application.Run(catalog);
            return 0;
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    internal static int Run()
    {
        using var window = new Form
        {
            Text = WindowTitle.Create("WebRTC自動検証"),
            ClientSize = new Size(920, 610), StartPosition = FormStartPosition.CenterScreen
        };
        var receiver = new WebView2 { Dock = DockStyle.Fill };
        window.Controls.Add(receiver);
        int result = 1;
        window.Shown += async (_, _) =>
        {
            try
            {
                VerifyShareWindowLayout(window);
                VerifyNativeInput(window);
                VerifyRdpFrameInput();
                await VerifyBrowserAsync(window, receiver, new Uri(ViewerPath).AbsoluteUri, nativeResolution: false);
                using var server = new TcpListener(IPAddress.Loopback, 0);
                server.Start();
                Task page = ServeViewerOnce(server);
                await VerifyBrowserAsync(window, receiver, $"http://127.0.0.1:{((IPEndPoint)server.LocalEndpoint).Port}/rdp-viewer.html",
                    nativeResolution: true);
                await page;
                result = 0;
            }
            catch (Exception ex) { Console.Error.WriteLine(ex); }
            finally { window.Close(); }
        };
        Application.Run(window);
        return result;
    }

    private static void VerifyShareWindowLayout(Form root)
    {
        using var dialog = new ScreenShareWindow("試験", root, () => new Bitmap(100, 100), _ => { }, _ => { });
        dialog.CreateControl();
        dialog.PerformLayout();
        var grid = (TableLayoutPanel)dialog.Controls[0];
        var fields = grid.Controls.OfType<TextBox>().ToArray();
        if (fields.Length != 2 || fields.Any(field => field.Width < 350 || field.Height < 38))
            throw new InvalidOperationException("Sharing window is not laid out");
        Console.WriteLine("PASS sharing dialog provides visible offer and answer fields");
    }

    private static string ViewerPath => Path.Combine(AppContext.BaseDirectory, "rdp-viewer.html");

    private static async Task ServeViewerOnce(TcpListener server)
    {
        using TcpClient client = await server.AcceptTcpClientAsync().WaitAsync(TimeSpan.FromSeconds(12));
        using NetworkStream stream = client.GetStream();
        using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
        while (await reader.ReadLineAsync() is { Length: > 0 }) { }
        byte[] contents = await File.ReadAllBytesAsync(ViewerPath);
        await stream.WriteAsync(Encoding.ASCII.GetBytes(
            $"HTTP/1.1 200 OK\r\nContent-Type: text/html; charset=utf-8\r\nContent-Length: {contents.Length}\r\nConnection: close\r\n\r\n"));
        await stream.WriteAsync(contents);
    }

    private static void VerifyNativeInput(Form window)
    {
        using var target = new Panel { Location = new Point(12, 12), Size = new Size(160, 120) };
        using var child = new InputProbe { Dock = DockStyle.Fill };
        window.Controls.Add(target);
        target.Controls.Add(child);
        try
        {
            Rectangle area = target.RectangleToScreen(target.ClientRectangle);
            nint hit = window.Handle;
            var focused = new List<nint>();
            var input = new RdpSharedInput(target, () => true, _ => hit, focused.Add);
            input.Apply(new SharedInput("button", .25, .75, Pressed: true), area);
            Application.DoEvents();
            if (child.Received.Count != 0 || focused.Count != 0)
                throw new InvalidOperationException("An unrelated window was accepted as the target");
            hit = child.Handle;
            input.Apply(new SharedInput("button", .25, .75, Pressed: true), area);
            input.Apply(new SharedInput("key", Code: "KeyA", Pressed: true), area);
            input.Release();
            Application.DoEvents();
            if (focused.Count == 0 || focused.Any(handle => handle != child.Handle) ||
                !child.Down.Contains(new Point(area.Width / 4, 3 * area.Height / 4)) ||
                !child.Received.SequenceEqual(new[] { 0x0201, 0x0100, 0x0202, 0x0101 }))
                throw new InvalidOperationException("Expected native input and release on the target child window: " +
                    $"messages [{string.Join(", ", child.Received.Select(value => value.ToString("X4")))}], " +
                    $"points [{string.Join(", ", child.Down)}]");
        }
        finally
        {
            window.Controls.Remove(target);
        }
        Console.WriteLine("PASS mouse coordinates and keyboard events posted only to the target child, with release on stop");
    }

    private sealed class InputProbe : Control
    {
        internal List<int> Received { get; } = [];
        internal List<Point> Down { get; } = [];

        protected override void WndProc(ref Message message)
        {
            if (message.Msg is 0x0100 or 0x0101 or 0x0201 or 0x0202)
                Received.Add(message.Msg);
            if (message.Msg == 0x0201)
                Down.Add(new Point((short)(message.LParam & 0xffff), (short)(message.LParam >> 16)));
            base.WndProc(ref message);
        }
    }

    private static void VerifyRdpFrameInput()
    {
        Rectangle upper = new(0, 0, 2560, 1440);
        Rectangle lower = new(0, 1440, 1280, 720);
        Rectangle canvas = Rectangle.Union(upper, lower);
        var operations = new List<(char Code, int X, int Y, bool Down)>();
        var input = new NativeSharedInput(canvas, [upper, lower], (code, x, y, _, down) => operations.Add((code, x, y, down)));
        input.Apply(new SharedInput("button", .75, .875, Pressed: true));
        input.Apply(new SharedInput("button", .25, .875, Pressed: true));
        input.Apply(new SharedInput("key", Pressed: true, Code: "ArrowLeft"));
        input.Release();
        if (!operations.SequenceEqual(new[] { ('B', 640, 1890, true), ('K', 0xe04b, 0, true),
                ('B', 640, 1890, false), ('K', 0xe04b, 0, false) }) ||
            NativeSharedInput.MapPoint(lower, [lower], .25, .75) != new Point(320, 1980))
            throw new InvalidOperationException($"Native frame input mismatch: {string.Join(", ", operations)}.");
        var layout = EmbeddedMonitorLayout.FromGeometry([upper, lower], [true, true]);
        using var view = new DualMonitorView(layout);
        var desktop = (Bitmap)typeof(DualMonitorView).GetField("_frame", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(view)!;
        using (Graphics graphics = Graphics.FromImage(desktop))
        {
            graphics.Clear(Color.Magenta);
            graphics.FillRectangle(Brushes.Red, upper);
            graphics.FillRectangle(Brushes.Blue, lower);
        }
        using var published = view.CopyShareFrame(canvas, [upper, lower]);
        if (published.Size != canvas.Size || published.GetPixel(100, 100).ToArgb() != Color.Red.ToArgb() ||
            published.GetPixel(100, 1500).ToArgb() != Color.Blue.ToArgb() || published.GetPixel(2000, 1500).ToArgb() != Color.Black.ToArgb())
            throw new InvalidOperationException("Sharing a multiple-screen source did not isolate the selected pixels.");
        Console.WriteLine("PASS Native coordinates and pixels preserve per-screen offsets, mask gaps, and release browser keys.");
    }

    private static async Task VerifyBrowserAsync(Form window, WebView2 receiver, string uri, bool nativeResolution)
    {
        var commands = new List<SharedInput>();
        var sourceArea = new Rectangle(0, 0, 2560, 1440);
        var alternateArea = new Rectangle(2560, 0, 1280, 1024);
        Rectangle captureArea = sourceArea;
        using var desktopBuffer = new DualMonitorView(EmbeddedMonitorLayout.FromGeometry([sourceArea, alternateArea], [true, true]))
            { Size = new Size(1280, 720) };
        var sourceFrame = (Bitmap)typeof(DualMonitorView).GetField("_frame", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(desktopBuffer)!;
        using (Graphics graphics = Graphics.FromImage(sourceFrame))
        {
            graphics.FillRectangle(Brushes.CornflowerBlue, sourceArea);
            graphics.FillRectangle(Brushes.Orange, alternateArea);
        }
        bool capture = true;
        using var publisher = new ScreenSharePeer(window, () =>
        {
            if (!capture)
                throw new InvalidOperationException("Test viewport is covered");
            return desktopBuffer.CopyShareFrame(captureArea, [captureArea]);
        }, commands.Add, nativeResolution);
        var failed = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        publisher.Failed += message => failed.TrySetResult(message);
        if (receiver.CoreWebView2 is null)
        {
            var receiverEnvironment = await CoreWebView2Environment.CreateAsync(userDataFolder:
                Path.Combine(Path.GetTempPath(), "RdpManager.WebRtc.Tests"));
            var receiverOptions = receiverEnvironment.CreateCoreWebView2ControllerOptions();
            receiverOptions.IsInPrivateModeEnabled = true;
            await receiver.EnsureCoreWebView2Async(receiverEnvironment, receiverOptions);
        }
        var core = receiver.CoreWebView2 ?? throw new InvalidOperationException("WebView2 did not initialize");
        var loaded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        core.NavigationCompleted += (_, e) =>
        {
            if (e.IsSuccess) loaded.TrySetResult();
            else loaded.TrySetException(new InvalidOperationException(e.WebErrorStatus.ToString()));
        };
        core.Navigate(uri);
        await loaded.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await core.ExecuteScriptAsync("""
            const originalCreateOffer = RTCPeerConnection.prototype.createOffer;
            let rejectOldOffer;
            RTCPeerConnection.prototype.createOffer = () => new Promise((_, reject) => { rejectOldOffer = reject; });
            try { create.click(); } finally { RTCPeerConnection.prototype.createOffer = originalCreateOffer; }
            disconnect.click();
            create.click();
            rejectOldOffer(new Error('Cancelled previous offer'));
            """);
        string offer = await WaitForValue(core, "document.querySelector('#offer').value");
        var response = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        publisher.Answer += code => response.TrySetResult(code);
        await publisher.PairAsync(ShareProtocol.DecodeOffer(offer));
        Task winner = await Task.WhenAny(response.Task, failed.Task, Task.Delay(12000));
        if (winner != response.Task)
            throw new InvalidOperationException(failed.Task.IsCompleted ? await failed.Task : "Missing WebRTC answer");
        string answer = await response.Task;
        await core.ExecuteScriptAsync(
            "document.querySelector('#answer').value = " + JsonSerializer.Serialize(answer) + ";document.querySelector('#join').click()");
        string dimensions = nativeResolution ? "desktop.videoWidth === 2560 && desktop.videoHeight === 1440" :
            "desktop.videoWidth > 0 && desktop.videoWidth <= 1280 && desktop.videoHeight <= 720 && " +
            "Math.abs(desktop.videoWidth / desktop.videoHeight - 16 / 9) < .03";
        await Expect(core, "peer?.connectionState === 'connected' && " + dimensions);
        string frameSize = await core.ExecuteScriptAsync("desktop.videoWidth + 'x' + desktop.videoHeight");
        await Expect(core, """
            (() => {
              const canvas = document.createElement('canvas');
              canvas.width = canvas.height = 1;
              const ctx = canvas.getContext('2d');
              ctx.drawImage(desktop, 0, 0, 1, 1);
              const [r,g,b] = ctx.getImageData(0,0,1,1).data;
              return Math.abs(r-100)<12 && Math.abs(g-149)<12 && Math.abs(b-237)<12;
            })()
            """);
        await Expect(core, "status.textContent === '閲覧のみ'");
        const string requestInput = """
            channel.send(JSON.stringify({ kind: 'key', code: 'KeyA', pressed: true }));
            channel.send(JSON.stringify({ kind: 'button', x: .25, y: .75, pressed: true, button: 0 }));
            """;
        await core.ExecuteScriptAsync(requestInput);
        await Task.Delay(250);
        if (commands.Any(input => input.Kind is "key" or "button"))
            throw new InvalidOperationException("View-only mode accepted input");

        publisher.AllowControl(true);
        await Expect(core, "status.textContent === '操作許可済み'");
        await core.ExecuteScriptAsync("""
            desktop.dispatchEvent(new KeyboardEvent('keydown', { code: 'KeyA' }));
            const bounds = desktop.getBoundingClientRect();
            const scale = Math.min(bounds.width / desktop.videoWidth, bounds.height / desktop.videoHeight);
            const point = position({ clientX: bounds.left + bounds.width / 2 - desktop.videoWidth * scale / 4,
              clientY: bounds.top + bounds.height / 2 + desktop.videoHeight * scale / 4 });
            channel.send(JSON.stringify({ kind: 'button', ...point, pressed: true, button: 0 }));
            """);
        await WaitUntil(() => commands.Any(input => input is { Kind: "key", Code: "KeyA", Pressed: true }) &&
            commands.Any(input => input is { Kind: "button", Pressed: true } &&
                Math.Abs(input.X - .25) < .001 && Math.Abs(input.Y - .75) < .001));
        var click = commands.First(input => input.Kind == "button");
        var source = new Rectangle(0, 0, 2560, 1440);
        var pixel = NativeSharedInput.MapPoint(source, [source], click.X, click.Y);
        if (pixel is null || Math.Abs(pixel.Value.X - 640) > 1 || Math.Abs(pixel.Value.Y - 1080) > 1)
            throw new InvalidOperationException($"Browser input selected the wrong pixel: {pixel}.");
        Console.WriteLine($"PASS Chromium ({new Uri(uri).Scheme}) received {frameSize}; approved input mapped to {pixel} in the 2560x1440 source.");

        capture = false;
        await Expect(core, "status.textContent === '共有画面が非表示'");
        commands.Clear();
        await core.ExecuteScriptAsync(requestInput);
        await Task.Delay(250);
        if (commands.Any(input => input.Kind is "key" or "button"))
            throw new InvalidOperationException("Paused sharing accepted input");
        capture = true;
        await Expect(core, "status.textContent === '操作許可済み'");
        if (nativeResolution)
        {
            using (var picker = new MonitorTargetEditor("共有対象", [sourceArea, alternateArea], [0]))
            {
                Program.UseModal<MonitorTargetEditor>(() => picker.ShowDialog(window), dialog =>
                    ((Button)dialog.CancelButton!).PerformClick());
                if (picker.DialogResult != DialogResult.Cancel || picker.Result.Length != 0)
                    throw new InvalidOperationException("Cancelling the selection changed the shared monitor.");
            }
            await Expect(core, "desktop.videoWidth === 2560 && desktop.videoHeight === 1440");
            captureArea = alternateArea;
            publisher.RefreshSource();
            await Expect(core, "sourceRevision === 1 && status.textContent === '操作許可済み' && " +
                "desktop.videoWidth === 1280 && desktop.videoHeight === 1024");
            commands.Clear();
            await core.ExecuteScriptAsync(requestInput);
            await Task.Delay(250);
            if (commands.Any(input => input.Kind is "key" or "button"))
                throw new InvalidOperationException("An input queued for the previous monitor was applied.");
            await core.ExecuteScriptAsync("send({ kind: 'button', x: .25, y: .75, button: 0, pressed: true });");
            await WaitUntil(() => commands.Any(command => command.Kind == "button"));
            SharedInput switched = commands.First(command => command.Kind == "button");
            if (NativeSharedInput.MapPoint(captureArea, [alternateArea], switched.X, switched.Y) != new Point(2880, 768))
                throw new InvalidOperationException("The switched monitor got the wrong remote coordinates.");
            Console.WriteLine("PASS Changed source to 1280x1024, rejected stale input and retained the new monitor's origin.");
        }
        publisher.AllowControl(false);
        await Expect(core, "status.textContent === '閲覧のみ'");
        commands.Clear();
        await core.ExecuteScriptAsync(requestInput);
        await Task.Delay(250);
        if (commands.Any(input => input.Kind is "key" or "button"))
            throw new InvalidOperationException("Revoked control accepted input");
        publisher.Dispose();
        const string cleared = "desktop.srcObject === null && desktop.hidden && !canControl && !pressedKeys.size && " +
            "!offer.value && !answer.value && !create.disabled && create.textContent === '再申請' && join.disabled";
        await Expect(core, "['共有元が共有を停止しました','共有との通信が終了しました（理由不明）','共有との通信が切れました'].includes(status.textContent) && " + cleared);
        Console.WriteLine("Publisher closed: " + await core.ExecuteScriptAsync("status.textContent"));
        var originalSize = window.ClientSize;
        window.ClientSize = new Size(nativeResolution ? 360 : 920, 590);
        await Expect(core, "document.documentElement.scrollWidth <= innerWidth && " +
            (nativeResolution ? "innerWidth <= 600 && create.offsetHeight >= 44" : "innerWidth > 600"));
        await core.ExecuteScriptAsync("create.click()");
        await Expect(core, "offer.value.length > 0 && !join.disabled");
        await core.ExecuteScriptAsync("window.oldChannel = channel; pressedKeys.add('ShiftLeft'); " +
            "Object.defineProperty(peer, 'connectionState', {value: 'failed'}); peer.onconnectionstatechange()");
        await Expect(core, "status.textContent === '共有との通信が切れました' && " + cleared);
        await core.ExecuteScriptAsync("create.click(); window.oldChannel.onclose()");
        await Expect(core, "offer.value.length > 0 && !join.disabled");
        await core.ExecuteScriptAsync("channel.onmessage({data: JSON.stringify({type:'stopped'})})");
        await Expect(core, "status.textContent === '共有元が共有を停止しました' && " + cleared);
        await core.ExecuteScriptAsync("create.click(); disconnect.click()");
        await Expect(core, "status.textContent === '共有から退出しました' && " + cleared);
        window.ClientSize = originalSize;
        Console.WriteLine("PASS request again, simulated interruption/stop, stale close and viewer exit");
        Console.WriteLine("PASS pause, permission revocation and stop disabled further viewing or remote input");
    }

    private static async Task Expect(CoreWebView2 core, string expression)
    {
        var until = Stopwatch.StartNew();
        while (until.Elapsed < TimeSpan.FromSeconds(12))
        {
            if (await core.ExecuteScriptAsync(expression) == "true")
                return;
            await Task.Delay(100);
        }
        string state = await core.ExecuteScriptAsync(
            "({state: peer?.connectionState, ice: peer?.iceConnectionState, width: desktop.videoWidth, message: status.textContent})");
        throw new InvalidOperationException($"Browser condition not satisfied: {expression}; {state}");
    }

    private static async Task<string> WaitForValue(CoreWebView2 core, string expression)
    {
        var until = Stopwatch.StartNew();
        while (until.Elapsed < TimeSpan.FromSeconds(12))
        {
            string? value = JsonSerializer.Deserialize<string>(await core.ExecuteScriptAsync(expression));
            if (!string.IsNullOrWhiteSpace(value))
                return value;
            await Task.Delay(100);
        }
        throw new InvalidOperationException("Missing browser offer");
    }

    private static async Task WaitUntil(Func<bool> condition)
    {
        var until = Stopwatch.StartNew();
        while (!condition())
        {
            if (until.Elapsed > TimeSpan.FromSeconds(6))
                throw new InvalidOperationException("Expected WebRTC input was not received");
            await Task.Delay(30);
        }
    }
}
