using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using RdpManager.Core;
using RdpManager.RemoteDesktop;

internal static class ClipboardHandoffTests
{
    internal static int Run(string? fixture = null)
    {
        using var loop = new ApplicationContext();
        using var timer = new System.Windows.Forms.Timer { Interval = 1 };
        int result = 1;
        timer.Tick += async (_, _) =>
        {
            timer.Stop();
            try
            {
                var directory = Directory.CreateTempSubdirectory("RdpManager-handoff-");
                try
                {
                    await Verify(directory.FullName);
                    if (fixture is not null) await VerifyTransport(directory.FullName, fixture);
                }
                finally { directory.Delete(recursive: true); }
                result = 0;
            }
            catch (Exception error) { Console.Error.WriteLine(error); }
            finally { loop.ExitThread(); }
        };
        timer.Start();
        Application.Run(loop);
        return result;
    }

    private static async Task Verify(string root)
    {
        var local = new MemoryClipboard();
        using var a = new Endpoint(root, "a", local, ClipboardMode.AutomaticAll);
        using var b = new Endpoint(root, "b", local, ClipboardMode.AutomaticAll);
        using var c = new Endpoint(root, "c", local, ClipboardMode.AutomaticAll);
        using var text = new Endpoint(root, "text", local, ClipboardMode.AutomaticText);
        using var manual = new Endpoint(root, "manual", local, ClipboardMode.Manual);
        using var disabled = new Endpoint(root, "off", local, ClipboardMode.Off);
        var active = a;
        bool B() => active == b;

        async Task SwitchTo(Endpoint next)
        {
            var old = active;
            active = next;
            await old.Bridge.DeactivateForHandoffAsync(() => active == next);
            next.Bridge.Activate();
            await next.Bridge.TickAsync(() => active == next);
        }

        a.Copy("latest remote text");
        await SwitchTo(b);
        Check(b.Sent is [("text", "latest remote text")] && c.Sent.Count == 0,
            "An unread copy on A was lost, or was sent to an inactive B/C.");
        await b.Bridge.TickAsync(B);
        Check(b.Sent.Count == 1, "The target sent the same foreground copy again.");

        b.Copy("remote value from B");
        local.CopyText("newer local copy");
        await SwitchTo(a);
        Check(a.Sent is [("text", "newer local copy")], "An old B offer overwrote the latest copy, or B→A failed.");

        a.Copy("late old A response");
        a.DelayCopy = true;
        var handoff = SwitchTo(b);
        local.CopyText("local copy during switch");
        a.CompleteDelayed();
        await handoff;
        Check(b.Sent[^1] == ("text", "local copy during switch"), "A delayed reply overrode a new local copy.");
        a.DelayCopy = false;

        using var image = new Bitmap(3, 2);
        image.SetPixel(1, 1, Color.Orange);
        var imageData = new DataObject();
        imageData.SetImage(image);
        local.Write(imageData);
        await SwitchTo(text);
        Check(text.Sent.Count == 0, "The text-only destination received an image.");
        await SwitchTo(a);
        Check(a.Sent[^1] == ("image", Color.Orange.ToArgb().ToString()), "Image did not survive the handoff.");

        var dibData = new DataObject();
        dibData.SetData(DataFormats.Dib, false, new MemoryStream());
        local.Dib = image;
        local.Write(dibData);
        await SwitchTo(text);
        Check(local.DibReads == 0, "A text-only target read a DIB.");
        await SwitchTo(b);
        Check(local.DibReads == 1 && b.Sent[^1] == ("image", Color.Orange.ToArgb().ToString()),
            "A DIB without a Bitmap representation was not forwarded.");
        local.Dib = null;
        await SwitchTo(a);
        await SwitchTo(manual);
        await SwitchTo(disabled);
        Check(manual.Sent.Count == 0 && disabled.Sent.Count == 0, "A manual/off connection got an automatic offer.");
        await SwitchTo(a);

        byte[] expected = Enumerable.Range(0, 650_123).Select(i => (byte)(i % 251)).ToArray();
        a.CopyFile(expected);
        await SwitchTo(b);
        Check(a.Reads == 0 && b.Sent[^1] == ("virtual", "fixture.bin"), "The file was fetched before a paste.");
        var received = await b.ReadRelayed(0, expected.Length);
        Check(a.Reads >= 3 && SHA256.HashData(expected).SequenceEqual(SHA256.HashData(received)),
            "The relayed file differs or was not transferred in bounded chunks.");
        local.CopyText("replace file offer");
        Check((await b.ReadRelayed(0, 10)).Length == 0, "Superseded file content remained accessible.");
        Check(c.Sent.Count == 0, "A non-selected connection received clipboard data.");
        Console.WriteLine("PASS clipboard handoff: unread copy, A/B selection, newer local value, late reply, text-only/off/manual, image, on-demand file ranges, invalidation and no foreground window.");
    }

    private static async Task VerifyTransport(string root, string executable)
    {
        var local = new MemoryClipboard();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(65));
        using var a = new FixtureSession(root, "transport-a", executable, local, deadline.Token);
        using var b = new FixtureSession(root, "transport-b", executable, local, deadline.Token);
        await a.ConnectAsync();
        await b.ConnectAsync();
        a.Bridge.Activate();

        foreach (var (source, destination, name) in new[] { (a, b, "a-to-b"), (b, a, "b-to-a") })
        {
            uint previousOffer = source.Bridge.RemoteOffer;
            string input = Path.Combine(source.Root, name + ".bin");
            var bytes = new byte[650_123];
            new Random(source.Root.Length + name[0]).NextBytes(bytes);
            await File.WriteAllBytesAsync(input, bytes, deadline.Token);
            await source.Send("push", "files", [input]);
            await source.Read("sent");
            while (source.Bridge.RemoteOffer == previousOffer || !source.Bridge.HasRemoteContent)
                await Task.Delay(20, deadline.Token);

            await source.Bridge.DeactivateForHandoffAsync(() => true);
            destination.Bridge.Activate();
            await destination.Bridge.TickAsync(() => true);
            Check(!Directory.EnumerateDirectories(source.Bridge.DirectoryPath, "received-*").Any(),
                "A clipboard offer fetched the source file before paste.");
            await destination.Read("offer");
            await destination.Send("pull");
            var received = await destination.Read("files");
            string path = received.Paths.Single();
            byte[] actual = await File.ReadAllBytesAsync(path, deadline.Token);
            Check(actual.Length == bytes.Length && SHA256.HashData(actual).SequenceEqual(SHA256.HashData(bytes)),
                $"{name}: the transferred length or SHA-256 differs.");
            Console.WriteLine($"PASS {name}, two RDP sessions, {bytes.Length} bytes, SHA-256 {Convert.ToHexString(SHA256.HashData(actual))}");
        }
    }

    private sealed class FixtureSession : IDisposable
    {
        private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
        private readonly Process _server;
        private readonly DualMonitorView _view;
        private readonly CancellationToken _deadline;
        internal string Root { get; }
        internal DualMonitorClipboard Bridge => _view.NativeClipboard!;

        internal FixtureSession(string root, string name, string executable, MemoryClipboard clipboard, CancellationToken deadline)
        {
            _deadline = deadline;
            Root = Directory.CreateDirectory(Path.Combine(root, name)).FullName;
            var start = new ProcessStartInfo(Path.GetFullPath(executable))
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true,
                RedirectStandardOutput = true
            };
            start.ArgumentList.Add("--serve-clipboard-dual");
            start.ArgumentList.Add(Root);
            _server = Process.Start(start) ?? throw new IOException("Could not start the test server.");
            _view = new DualMonitorView(EmbeddedMonitorLayout.Legacy(new Size(800, 600)),
                ClipboardMode.AutomaticAll, clipboard, Path.Combine(Root, "local"));
            _ = _view.Handle;
        }

        internal async Task ConnectAsync()
        {
            string greeting = await _server.StandardOutput.ReadLineAsync(_deadline) ??
                throw new IOException("The test server closed before listening.");
            string[] fields = greeting.Split(' ');
            var profile = new Profile
            {
                Host = "127.0.0.1", Port = int.Parse(fields[0]), UserName = "monitor-fixture",
                Options = new(800, 600, AudioChoice.Disabled, AudioChoice.Disabled)
            };
            var connected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Task<RdpDisconnectInfo?> client = _view.RunAsync(profile, Convert.FromHexString(fields[1]),
                Encoding.UTF8.GetBytes("fixture-test"), () => connected.TrySetResult());
            var finished = await Task.WhenAny(connected.Task, client).WaitAsync(_deadline);
            if (finished == client) throw new IOException($"RDP test connection ended: {(await client)?.Detail}");
            await Read("ready");
            while (!Bridge.Ready) await Task.Delay(20, _deadline);
        }

        internal async Task Send(string action, string kind = "", string[]? paths = null)
        {
            string command = JsonSerializer.Serialize(new { action, id = 1, kind, paths = paths ?? [] });
            await _server.StandardInput.WriteLineAsync(command.AsMemory(), _deadline);
            await _server.StandardInput.FlushAsync(_deadline);
        }

        internal async Task<TransportNotice> Read(string kind)
        {
            while (await _server.StandardOutput.ReadLineAsync(_deadline) is { } line)
            {
                TransportNotice? notice = JsonSerializer.Deserialize<TransportNotice>(line, Json);
                if (notice?.Kind == kind) return notice;
                if (notice?.Kind is "failed" or "sendFailed")
                    throw new IOException(notice.Detail ?? $"Test server failed while waiting for {kind}.");
            }

            throw new IOException($"Test server closed while waiting for {kind}.");
        }

        public void Dispose()
        {
            _view.Dispose();
            if (!_server.HasExited) _server.Kill(entireProcessTree: true);
            _server.WaitForExit(2000);
            _server.Dispose();
        }
    }

    private sealed record TransportNotice(string Kind, string[] Paths, string? Detail);

    private static void Check(bool result, string message)
    {
        if (!result) throw new InvalidOperationException(message);
    }

    private sealed class MemoryClipboard : IClipboardDataSource
    {
        private IDataObject? _data;
        public uint Sequence { get; private set; }
        private RemoteClipboardFiles? _virtual;
        public bool SupportsVirtualFiles => true;
        public IDataObject? Read() => _data;
        internal Bitmap? Dib { get; set; }
        internal int DibReads { get; private set; }
        public Image? ReadDibImage() { DibReads++; return Dib?.Clone() as Bitmap; }
        public void Write(DataObject data) { _data = data; _virtual = null; Sequence++; }
        public RemoteClipboardFiles.Source? ReadVirtualFiles() => _virtual?.AsSource();
        public void WriteVirtual(RemoteClipboardFiles data) { _data = null; _virtual = data; Sequence++; }
        public void ReleaseVirtual(RemoteClipboardFiles data)
        {
            if (ReferenceEquals(_virtual, data)) { _virtual = null; Sequence++; }
        }
        internal void CopyText(string value)
        {
            var data = new DataObject();
            data.SetText(value);
            Write(data);
        }
    }

    private sealed class Endpoint : IDisposable
    {
        private readonly string _root;
        private uint _offer;
        private string? _text;
        private byte[]? _file;
        private uint _advertised;
        private uint _range;
        private Action? _delayed;
        private TaskCompletionSource<byte[]>? _readReply;
        internal int Reads { get; private set; }
        internal bool DelayCopy { get; set; }
        internal List<(string Kind, string Data)> Sent { get; } = [];
        internal DualMonitorClipboard Bridge { get; }

        internal Endpoint(string root, string name, MemoryClipboard local, ClipboardMode mode)
        {
            _root = Path.Combine(root, name);
            Bridge = new(mode, Send, local, _root, TimeSpan.FromSeconds(2));
            Receive(new { kind = "ready", id = 0, offer = 0, paths = Array.Empty<string>() });
        }

        internal void Copy(string value)
        {
            _text = value;
            _file = null;
            NewOffer();
        }

        internal void CopyFile(byte[] file)
        {
            _text = null;
            _file = file;
            NewOffer();
        }

        private void NewOffer()
        {
            _offer++;
            Receive(new { kind = "offer", id = 0, offer = _offer, paths = Array.Empty<string>() });
        }

        internal void CompleteDelayed() { _delayed?.Invoke(); _delayed = null; }

        internal async Task<byte[]> ReadRelayed(int offset, int count)
        {
            var reply = _readReply = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Receive(new { kind = "relay", id = ++_range, offer = _offer, paths = Array.Empty<string>(),
                relay = new { source = _advertised, index = 0, offset, count } });
            return await reply.Task.WaitAsync(TimeSpan.FromSeconds(3));
        }

        private bool Send(byte[] payload)
        {
            using var parsed = JsonDocument.Parse(payload);
            var json = parsed.RootElement;
            uint id = json.GetProperty("id").GetUInt32();
            switch (json.GetProperty("action").GetString())
            {
                case "push":
                    _advertised = id;
                    string type = json.GetProperty("kind").GetString()!;
                    if (type == "virtual")
                        Sent.Add((type, json.GetProperty("files")[0].GetProperty("name").GetString()!));
                    else
                    {
                        string path = json.GetProperty("paths")[0].GetString()!;
                        if (type == "text") Sent.Add((type, File.ReadAllText(path)));
                        else if (type == "image")
                        {
                            using var bitmap = new Bitmap(path);
                            Sent.Add((type, bitmap.GetPixel(1, 1).ToArgb().ToString()));
                        }
                    }
                    Receive(new { kind = "sent", id, offer = _offer, paths = Array.Empty<string>() });
                    break;
                case "pull":
                    if (DelayCopy) _delayed = () => ReplyWithOffer(id);
                    else ReplyWithOffer(id);
                    break;
                case "range":
                    Reads++;
                    int offset = json.GetProperty("offset").GetInt32();
                    int count = json.GetProperty("count").GetInt32();
                    Receive(new { kind = "range", id, offer = _offer, paths = Array.Empty<string>(),
                        data = _file!.Skip(offset).Take(count).ToArray() });
                    break;
                case "relay-range":
                    var data = json.GetProperty("data");
                    _readReply!.TrySetResult(data.ValueKind == JsonValueKind.String ? data.GetBytesFromBase64() : []);
                    break;
            }
            return true;
        }

        private void ReplyWithOffer(uint id)
        {
            if (_file is { } file)
            {
                Receive(new { kind = "virtual", id, offer = _offer, paths = Array.Empty<string>(),
                    files = new[] { new { name = "fixture.bin", size = file.Length } } });
                return;
            }
            if (_text is { } text)
            {
                string folder = Path.Combine(_root, $"received-{id}");
                string path = Path.Combine(Directory.CreateDirectory(folder).FullName, "content.txt");
                File.WriteAllText(path, text);
                Receive(new { kind = "text", id, offer = _offer, paths = new[] { path } });
                return;
            }
            Receive(new { kind = "noOffer", id, offer = _offer, paths = Array.Empty<string>() });
        }

        private void Receive<T>(T message) => Bridge.Receive(JsonSerializer.SerializeToUtf8Bytes(message));

        public void Dispose() => Bridge.Dispose();
    }
}
