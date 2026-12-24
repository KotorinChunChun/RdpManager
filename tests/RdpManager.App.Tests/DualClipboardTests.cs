using System.Collections.Specialized;
using System.Diagnostics;
using System.Drawing.Imaging;
using System.Security.Cryptography;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;
using System.Text.Json;
using RdpManager.Core;
using RdpManager.RemoteDesktop;

internal static class DualClipboardTests
{
    private sealed record Notice(string Kind, uint Id, uint Offer, string[] Paths);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    internal static int Run(string executable, bool large = false, bool boundary = false, long fileBytes = 820_000_000)
    {
        using var loop = new ApplicationContext();
        using var timer = new System.Windows.Forms.Timer { Interval = 1 };
        using var directory = new TemporaryDirectory();
        int result = 1;
        timer.Tick += async (_, _) =>
        {
            timer.Stop();
            try
            {
                if (!large)
                    await VerifyAsync(directory.Root, executable, dual: false);
                await VerifyAsync(directory.Root, executable, dual: true, large, boundary, fileBytes);
                result = 0;
            }
            catch (Exception ex) { Console.Error.WriteLine(ex); }
            finally { loop.ExitThread(); }
        };
        timer.Start();
        Application.Run(loop);
        return result;
    }

    internal static int VerifyTimeout()
    {
        using var loop = new ApplicationContext();
        using var timer = new System.Windows.Forms.Timer { Interval = 1 };
        using var root = new TemporaryDirectory();
        Exception? error = null;
        timer.Tick += async (_, _) =>
        {
            timer.Stop();
            try
            {
                using var local = new FixtureClipboard();
                var sent = new List<string>();
                using var clipboard = new DualMonitorClipboard(ClipboardMode.Manual, payload =>
                {
                    using var command = JsonDocument.Parse(payload);
                    sent.Add(command.RootElement.GetProperty("action").GetString()!);
                    return true;
                }, local, root.Root, noProgressLimit: TimeSpan.FromMilliseconds(650));
                Notice("ready", 0);
                Task<bool> active = clipboard.TransferAsync(false, () => true);
                for (ulong transferred = 1; transferred <= 4; transferred++)
                {
                    await Task.Delay(200);
                    Notice("progress", 1, transferred);
                }
                Notice("noOffer", 1);
                await ExpectUnavailable(active);
                Ensure(!sent.Contains("cancel"), "Fresh file progress did not extend the deadline.");
                Task<bool> stalled = clipboard.TransferAsync(false, () => true);
                for (int repeat = 0; repeat < 6 && !stalled.IsCompleted; repeat++)
                {
                    await Task.Delay(180);
                    Notice("progress", 2, 1);
                }
                try
                {
                    await stalled.WaitAsync(TimeSpan.FromSeconds(3));
                    throw new InvalidOperationException("A stalled transfer succeeded.");
                }
                catch (IOException)
                {
                    Ensure(sent.Contains("cancel"), "A timed-out transfer did not send cancellation.");
                }
                Console.WriteLine("PASS clipboard deadline renewed by fresh bytes and expired despite repeated progress notifications.");

                void Notice(string kind, uint id, ulong bytes = 0) => clipboard.Receive(JsonSerializer.SerializeToUtf8Bytes(new
                {
                    kind, id, offer = 1, paths = Array.Empty<string>(),
                    progress = new { bytes, total = 32, file = "fixture.bin", to_remote = false }
                }));
            }
            catch (Exception ex) { error = ex; }
            finally { loop.ExitThread(); }
        };
        timer.Start();
        Application.Run(loop);
        if (error is null) return 0;
        Console.Error.WriteLine(error);
        return 1;
    }

    internal static int VerifyOutgoing()
    {
        using var loop = new ApplicationContext();
        using var timer = new System.Windows.Forms.Timer { Interval = 1 };
        using var root = new TemporaryDirectory();
        Exception? error = null;
        timer.Tick += async (_, _) =>
        {
            timer.Stop();
            try
            {
                string file = Path.Combine(root.Root, "fixture.bin");
                File.WriteAllText(file, "fixture");
                using var local = new FixtureClipboard();
                var sent = new List<(string Action, uint Id)>();
                var errors = new List<string>();
                DualMonitorClipboard.TransferProgress? shown = null;
                bool allowed = true;
                DualMonitorClipboard clipboard = null!;
                clipboard = new DualMonitorClipboard(ClipboardMode.AutomaticAll, payload =>
                {
                    using var command = JsonDocument.Parse(payload);
                    var item = (command.RootElement.GetProperty("action").GetString()!, command.RootElement.GetProperty("id").GetUInt32());
                    sent.Add(item);
                    if (item.Item1 == "push") SynchronizationContext.Current!.Post(_ => Notice("sent", item.Item2), null);
                    return true;
                }, local, root.Root, noProgressLimit: TimeSpan.FromMilliseconds(400)) { AllowClipboard = () => allowed };
                using var owned = clipboard;
                clipboard.ProgressChanged += progress => shown = progress;
                clipboard.TransferFailed += errors.Add;
                Notice("ready", 0);

                async Task<uint> Copy(string kind)
                {
                    if (kind == "text") { var text = new DataObject(); text.SetText("next"); local.Write(text); }
                    else local.Set(kind, [file]);
                    await clipboard.TickAsync(() => true);
                    Ensure(sent[^1].Action == "push", "A new local copy was not offered.");
                    return sent[^1].Id;
                }

                // A new local copy, a hidden tab and a switch of connection keep a started paste alive.
                uint first = await Copy("files");
                uint firstCopy = local.Sequence;
                Notice("progress", first, 10);
                await Copy("text");
                Ensure(shown?.Copy == firstCopy, "The progress did not name the copy it belongs to.");
                Ensure(sent.Contains(("retire", first)) && !sent.Contains(("cancel", first)) && shown?.Bytes == 10,
                    "A new local copy interrupted the paste of the previous files.");
                clipboard.Deactivate();
                clipboard.Activate();
                Ensure(!sent.Contains(("cancel", first)) && clipboard.CanCancel, "Hiding the tab interrupted the paste.");
                Notice("progress", first, 20);
                Ensure(shown?.Bytes == 20 && shown.Copy == firstCopy, "Progress of the running paste disappeared.");
                Notice("provided", first);
                Ensure(shown is null && !clipboard.CanCancel && errors.Count == 0, "A completed paste was still tracked.");

                // The user's cancel ends replaced copies too.
                uint second = await Copy("files");
                Notice("progress", second, 10);
                uint third = await Copy("files");
                clipboard.CancelTransfer();
                Ensure(sent.Contains(("cancel", second)) && sent.Contains(("cancel", third)) && shown is null,
                    "The cancel button left a replaced copy readable.");

                // Pasting some of the files is not a stalled transfer.
                uint partial = await Copy("files");
                Notice("progress", partial, 10, pending: false);
                Ensure(shown is not null, "Progress was not shown.");
                await Task.Delay(700);
                Ensure(shown is null && errors.Count == 0 && !sent.Contains(("cancel", partial)),
                    "Pasting only some files was reported as an error.");
                Notice("progress", partial, 20);
                Ensure(shown?.Bytes == 20, "The remaining files could not be pasted later.");
                await Task.Delay(700);
                Ensure(shown is null && errors.Count == 1 && clipboard.FailedCopy == (true, local.Sequence) && sent.Contains(("cancel", partial)),
                    "A transfer stalled inside a file did not stop.");

                // Progress that arrived before the queued expiry keeps the transfer alive.
                uint late = await Copy("files");
                Notice("progress", late, 10);
                Thread.Sleep(600);
                Notice("progress", late, 20);
                await Task.Delay(100);
                Ensure(shown?.Bytes == 20 && errors.Count == 1, "An expired timer stopped a transfer that had progressed.");

                // Losing permission revokes everything.
                await Copy("text");
                allowed = false;
                Notice("progress", late, 30);
                Ensure(sent.Contains(("cancel", late)) && shown is null, "A forbidden clipboard kept sending a file.");
                Console.WriteLine("PASS outgoing files: replaced copy, hidden tab, cancel, partial paste, stall, late expiry and permission loss.");

                void Notice(string kind, uint id, ulong bytes = 0, bool pending = true) =>
                    clipboard.Receive(JsonSerializer.SerializeToUtf8Bytes(new
                    {
                        kind, id, offer = 1, paths = Array.Empty<string>(),
                        progress = kind == "progress" ? new { bytes, total = 32, file = "fixture.bin", to_remote = true, pending } : null
                    }));
            }
            catch (Exception ex) { error = ex; }
            finally { loop.ExitThread(); }
        };
        timer.Start();
        Application.Run(loop);
        if (error is null) return 0;
        Console.Error.WriteLine(error);
        return 1;
    }

    private static async Task VerifyAsync(string directory, string executable, bool dual, bool large = false, bool boundary = false, long fileBytes = 820_000_000)
    {
        string root = Path.Combine(directory, dual ? "remote-two" : "remote-one");
        Directory.CreateDirectory(root);
        var start = new ProcessStartInfo(Path.GetFullPath(executable))
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true,
            StandardOutputEncoding = Encoding.UTF8,
            RedirectStandardError = true, RedirectStandardInput = true
        };
        start.ArgumentList.Add(dual ? "--serve-clipboard-dual" : "--serve-clipboard-single");
        start.ArgumentList.Add(root);
        using var remote = Process.Start(start)!;
        using var deadline = new CancellationTokenSource(large ? TimeSpan.FromMinutes(12) : TimeSpan.FromSeconds(65));
        try
        {
            string[] ready = (await remote.StandardOutput.ReadLineAsync(deadline.Token))!.Split(' ');
            var notices = System.Threading.Channels.Channel.CreateUnbounded<Notice>();
            _ = Task.Run(async () =>
            {
                try
                {
                    while (await remote.StandardOutput.ReadLineAsync(deadline.Token) is { } line)
                    {
                        Notice? notice = JsonSerializer.Deserialize<Notice>(line, Json);
                        if (notice is not null && notice.Kind != "progress")
                            notices.Writer.TryWrite(notice);
                    }
                    notices.Writer.TryComplete();
                }
                catch (Exception ex) { notices.Writer.TryComplete(ex); }
            });
            var profile = new Profile { Host = "127.0.0.1", Port = int.Parse(ready[0]), UserName = "monitor-fixture",
                Options = new(800, 600, AudioChoice.Disabled, AudioChoice.Disabled) };
            var layout = dual ? EmbeddedMonitorLayout.Legacy(new(800, 600)) :
                EmbeddedMonitorLayout.FromGeometry([new Rectangle(0, 0, 800, 600)], [true]);
            using var local = new FixtureClipboard();
            using var view = new DualMonitorView(layout, ClipboardMode.Manual, local,
                clipboardDirectory: Path.Combine(directory, dual ? "local-two" : "local-one"));
            _ = view.Handle;
            var clipboard = view.NativeClipboard!;
            var connected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Task<RdpDisconnectInfo?> session = view.RunAsync(profile, Convert.FromHexString(ready[1]),
                Encoding.UTF8.GetBytes("fixture-test"), () => connected.TrySetResult());
            await connected.Task.WaitAsync(deadline.Token);
            await WaitUntil(() => clipboard.Ready, "client clipboard ready");
            await ReadUntil(notice => notice.Kind == "ready");
            bool current = true;
            uint request = 0;
            DateTime started = DateTime.UtcNow;
            if (large) clipboard.ProgressChanged += progress =>
            {
                if (progress is { } value && (value.Bytes % (256 * 1024 * 1024) == 0 || value.Bytes == value.Total))
                    Console.WriteLine($"{(DateTime.UtcNow - started).TotalSeconds:F1}s {(value.ToRemote ? "send" : "receive")} {value.Bytes:n0} / {value.Total:n0}");
            };
            if (!boundary)
                await CheckDirection(automatic: false);
            if (large)
            {
                if (fileBytes == 820_000_000) await CheckDelayedRanges();
                view.Dispose();
                await session.WaitAsync(deadline.Token);
                if (!boundary) Console.WriteLine($"PASS loopback 2 screens: {fileBytes:n0} bytes in each direction, SHA-256 matched.");
                return;
            }
            await CheckDirection(automatic: true);
            clipboard.SetMode(ClipboardMode.ManualText);
            uint textOnlyOffer = clipboard.RemoteOffer;
            string[] singleImage = MakeRemotePayload("image", ++request);
            await Command("push", request, "image", singleImage);
            await ReadUntil(notice => notice.Id == request && notice.Kind == "sent");
            await WaitUntil(() => clipboard.RemoteOffer != textOnlyOffer && clipboard.HasRemoteContent, "image-only offer");
            await ExpectUnavailable(clipboard.TransferAsync(false, () => current));
            clipboard.SetMode(ClipboardMode.Off);
            uint savedSequence = local.Sequence;
            await clipboard.TickAsync(() => current);
            await ExpectUnavailable(clipboard.TransferAsync(false, () => current));
            Ensure(local.Sequence == savedSequence, "Disabled sync modified the clipboard.");

            clipboard.SetMode(ClipboardMode.Manual);
            // A queued receive from a previous selection must never populate the next active clipboard.
            uint before = clipboard.RemoteOffer;
            string[] pending = MakeRemotePayload("text", ++request);
            await Command("push", request, "text", pending);
            await ReadUntil(notice => notice.Id == request && notice.Kind == "sent");
            await WaitUntil(() => clipboard.RemoteOffer != before && clipboard.HasRemoteContent, "new text offer");
            Task canceled = clipboard.TransferAsync(false, () => current);
            current = false;
            clipboard.Reset();
            await canceled;
            Ensure(local.Sequence == savedSequence, "A canceled transfer changed another tab's clipboard.");
            current = true;
            await Command("push", ++request, "text", MakeRemotePayload("text", request));
            await ReadUntil(notice => notice.Id == request && notice.Kind == "sent");
            Task<bool> interrupted = clipboard.TransferAsync(false, () => current);
            view.Dispose();
            Ensure(!await interrupted && local.Sequence == savedSequence, "A disconnected transfer overwrote the clipboard.");
            await session.WaitAsync(deadline.Token);
            Console.WriteLine($"PASS {(dual ? 2 : 1)} screens: CLIPRDR text, image pixels, file bytes in both directions, manual/automatic, text-only, disabled and tab cancellation.");

            async Task CheckDelayedRanges()
            {
                clipboard.SetMode(ClipboardMode.AutomaticAll);
                local.SupportsVirtualFiles = true;
                uint before = clipboard.RemoteOffer;
                long length = boundary ? (1L << 32) + 4096 : 820_000_000;
                long[] positions = boundary ? [0, (1L << 31) - 2048, (1L << 32) - 2048, 1L << 32] : [0, 300_000_000, 819_995_904];
                string[] incoming;
                if (boundary)
                {
                    request++;
                    string path = Path.Combine(root, "boundary.bin");
                    using (var sparse = File.Create(path))
                    {
                        Ensure(DeviceIoControl(sparse.SafeFileHandle, 0x900c4, 0, 0, 0, 0, out _, 0),
                            "The mock transfer directory does not support sparse files.");
                        sparse.SetLength(length);
                        var buffer = new byte[4096];
                        var random = new Random(155);
                        foreach (long position in positions)
                        {
                            sparse.Position = position;
                            random.NextBytes(buffer);
                            sparse.Write(buffer);
                        }
                    }
                    incoming = [path];
                }
                else
                    incoming = MakeRemotePayload("files", ++request);
                await Command("push", request, "files", incoming);
                await ReadUntil(notice => notice.Id == request && notice.Kind == "sent");
                await WaitUntil(() => clipboard.RemoteOffer != before && clipboard.HasRemoteContent, "remote virtual file offer");
                var completed = Directory.EnumerateDirectories(clipboard.DirectoryPath, "received-*")
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
                await clipboard.TickAsync(() => current);
                RemoteClipboardFiles data = local.Virtual ?? throw new IOException("No virtual file list was published.");
                Ensure(Directory.EnumerateDirectories(clipboard.DirectoryPath, "received-*").All(completed.Contains),
                    "A remote copy fetched the file before paste.");
                byte[] descriptors = data.CreateDescriptors();
                Ensure(BitConverter.ToInt32(descriptors) == incoming.Length &&
                    ((ulong)BitConverter.ToUInt32(descriptors, 4 + 64) << 32 |
                        BitConverter.ToUInt32(descriptors, 4 + 68)) == (ulong)length, "OLE descriptors lost the file length.");
                IEnumFORMATETC formats = data.EnumFormatEtc(DATADIR.DATADIR_GET);
                var entries = new FORMATETC[3];
                var count = new int[1];
                Ensure(formats.Next(3, entries, count) == 0 &&
                    entries.Count(entry => entry.tymed == TYMED.TYMED_ISTREAM) == 1,
                    "OLE did not enumerate the virtual file format.");
                var chosen = entries.Single(entry => entry.tymed == TYMED.TYMED_ISTREAM);
                chosen.lindex = 0;
                data.GetData(ref chosen, out STGMEDIUM medium);
                try
                {
                    var stream = (IStream)Marshal.GetObjectForIUnknown(medium.unionmember);
                    // A paste consumer reads from outside the owning UI thread.
                    await Task.Run(() =>
                    {
                        using var source = File.OpenRead(incoming[0]);
                        var wanted = new byte[4096];
                        var actual = new byte[wanted.Length];
                        foreach (long offset in positions)
                        {
                            source.Position = offset;
                            source.ReadExactly(wanted);
                            stream.Seek(offset, 0, 0);
                            stream.Read(actual, actual.Length, 0);
                            Ensure(actual.SequenceEqual(wanted), "Delayed OLE range did not match the source.");
                        }
                    }, deadline.Token);
                }
                finally { Marshal.Release(medium.unionmember); }
                Console.WriteLine($"PASS loopback delayed OLE: {length:n0}-byte descriptor and data at {string.Join(", ", positions)}.");
            }

            async Task CheckDirection(bool automatic)
            {
                clipboard.SetMode(automatic ? ClipboardMode.AutomaticAll : ClipboardMode.Manual);
                foreach (string kind in large ? new[] { "files" } : new[] { "text", "image", "files" })
                {
                    string[] original = MakeRemotePayload(kind, ++request);
                    local.Set(kind, original);
                    if (automatic) await clipboard.TickAsync(() => current);
                    else await clipboard.TransferAsync(true, () => current);
                    await ReadUntil(notice => notice.Kind == "offer");
                    await Command("pull", request);
                    Notice uploaded = await ReadUntil(notice => notice.Id == request && notice.Kind != "progress");
                    Ensure(uploaded.Kind == kind, $"client to fixture {kind} reported {uploaded.Kind}");
                    VerifyFiles(kind, original, uploaded.Paths);
                    if (large) Console.WriteLine("PASS loopback local → RDP SHA-256");

                    uint lastOffer = clipboard.RemoteOffer;
                    uint lastSequence = local.Sequence;
                    string[] incoming = MakeRemotePayload(kind, ++request);
                    await Command("push", request, kind, incoming);
                    await ReadUntil(notice => notice.Id == request && notice.Kind == "sent");
                    await WaitUntil(() => clipboard.RemoteOffer != lastOffer && clipboard.HasRemoteContent, "remote offer");
                    Ensure(local.Sequence == lastSequence, "An offer changed the clipboard before the selected action.");
                    if (automatic) await clipboard.TickAsync(() => current);
                    else
                    {
                        try { await clipboard.TransferAsync(false, () => current); }
                        catch (Exception ex) when (large)
                        {
                            throw new IOException($"接続先からの転送で失敗しました。試験開始から {(DateTime.UtcNow - started).TotalSeconds:F1} 秒。{ex.Message}", ex);
                        }
                    }
                    Ensure(local.Sequence == lastSequence + 1, $"Remote {kind} did not reach the clipboard.");
                    if (kind == "text")
                        Ensure(local.Content.GetText() == File.ReadAllText(incoming.Single()), "日本語テキストが変化しました。");
                    else if (kind == "image")
                    {
                        using var originalImage = new Bitmap(incoming.Single());
                        using var written = (Bitmap)local.Content.GetImage()!;
                        Ensure(originalImage.Size == written.Size && originalImage.GetPixel(4, 4) == written.GetPixel(4, 4),
                            "Clipboard image dimensions or pixels changed.");
                    }
                    else VerifyFiles(kind, incoming, local.Content.GetFileDropList().Cast<string>().ToArray());
                    if (large) Console.WriteLine("PASS loopback RDP → local SHA-256");
                    if (automatic)
                    {
                        await clipboard.TickAsync(() => current);
                        Ensure(local.Sequence == lastSequence + 1, "Imported content triggered another synchronization.");
                    }
                }
            }

            string[] MakeRemotePayload(string kind, uint id)
            {
                if (kind == "files")
                {
                    string files = Path.Combine(root, $"local-{id}");
                    Directory.CreateDirectory(files);
                    string[] paths = [Path.Combine(files, "日本語.bin"), Path.Combine(files, "空.txt")];
                    if (large)
                    {
                        using var payload = File.Create(paths[0]);
                        var buffer = new byte[1_000_000];
                        var random = new Random((int)id);
                        for (long offset = 0; offset < fileBytes; offset += buffer.Length)
                        {
                            random.NextBytes(buffer);
                            payload.Write(buffer, 0, (int)Math.Min(buffer.Length, fileBytes - offset));
                        }
                    }
                    else
                        File.WriteAllBytes(paths[0], Enumerable.Range(0, 280_000).Select(n => (byte)(n + id)).ToArray());
                    File.WriteAllBytes(paths[1], []);
                    return paths;
                }
                if (kind == "image")
                {
                    string path = Path.Combine(root, $"image-{id}.png");
                    using var image = new Bitmap(25, 19, PixelFormat.Format32bppArgb);
                    using (Graphics paint = Graphics.FromImage(image))
                        paint.Clear(Color.FromArgb(255, (int)id, 125, 220));
                    image.Save(path, ImageFormat.Png);
                    return [path];
                }
                string text = Path.Combine(root, $"text-{id}.txt");
                File.WriteAllText(text, $"試験用日本語 {id}\n改行と計測");
                return [text];
            }

            async Task Command(string action, uint id, string kind = "", string[]? paths = null)
            {
                await remote.StandardInput.WriteLineAsync(JsonSerializer.Serialize(new { action, id, kind, paths = paths ?? [] }));
                await remote.StandardInput.FlushAsync(deadline.Token);
            }

            async Task<Notice> ReadUntil(Func<Notice, bool> condition)
            {
                await foreach (Notice notice in notices.Reader.ReadAllAsync(deadline.Token))
                    if (condition(notice)) return notice;
                throw new IOException("The RDP clipboard fixture ended before replying.");
            }

            async Task WaitUntil(Func<bool> condition, string operation)
            {
                while (!condition())
                {
                    if (session.IsCompleted)
                        throw new InvalidOperationException($"{operation}: {(await session)?.Detail}");
                    await Task.Delay(20, deadline.Token);
                }
            }
        }
        finally
        {
            if (!remote.HasExited) remote.Kill(entireProcessTree: true);
            await remote.WaitForExitAsync();
        }
    }

    private static void VerifyFiles(string kind, string[] expected, string[] received)
    {
        Ensure(expected.Length == received.Length, "The clipboard sent an unexpected item count.");
        for (int index = 0; index < expected.Length; index++)
        {
            if (kind == "image")
            {
                using var a = new Bitmap(expected[index]);
                using var b = new Bitmap(received[index]);
                Ensure(a.Size == b.Size && a.GetPixel(4, 4) == b.GetPixel(4, 4), "The transmitted image changed.");
            }
            else
            {
                Ensure(kind != "files" || Path.GetFileName(expected[index]) == Path.GetFileName(received[index]),
                    "A transmitted filename changed.");
                Ensure(Hash(expected[index]).SequenceEqual(Hash(received[index])), $"The transmitted {kind} bytes changed.");
            }
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(Microsoft.Win32.SafeHandles.SafeFileHandle file, uint code,
        nint input, int inputSize, nint output, int outputSize, out int returned, nint overlapped);

    private static byte[] Hash(string path)
    {
        using var stream = File.OpenRead(path);
        return SHA256.HashData(stream);
    }

    private static async Task ExpectUnavailable(Task operation)
    {
        try { await operation; }
        catch (InvalidOperationException) { return; }
        throw new InvalidOperationException("A clipboard policy did not reject the operation.");
    }

    private static void Ensure(bool condition, string detail)
    {
        if (!condition) throw new InvalidOperationException(detail);
    }

    private sealed class FixtureClipboard : IClipboardDataSource, IDisposable
    {
        public uint Sequence { get; private set; }
        internal DataObject Content { get; private set; } = new();
        public bool SupportsVirtualFiles { get; set; }
        internal RemoteClipboardFiles? Virtual { get; private set; }
        public void WriteVirtual(RemoteClipboardFiles data)
        {
            Virtual = data;
            Sequence++;
        }
        public void ReleaseVirtual(RemoteClipboardFiles data)
        {
            if (Virtual != data) return;
            Virtual = null;
            Sequence++;
        }
        public System.Windows.Forms.IDataObject Read() => Content;

        public void Write(DataObject data)
        {
            Dispose();
            Content = new DataObject();
            if (data.ContainsImage()) Content.SetImage(new Bitmap(data.GetImage()!));
            else if (data.ContainsFileDropList()) Content.SetFileDropList(data.GetFileDropList());
            else Content.SetText(data.GetText());
            Sequence++;
        }

        internal void Set(string kind, string[] paths)
        {
            var value = new DataObject();
            switch (kind)
            {
                case "image":
                    using (var bitmap = new Bitmap(paths.Single()))
                    {
                        value.SetImage(bitmap);
                        Write(value);
                    }
                    return;
                case "files":
                    var list = new StringCollection();
                    list.AddRange(paths);
                    value.SetFileDropList(list);
                    break;
                default: value.SetText(File.ReadAllText(paths.Single())); break;
            }
            Write(value);
        }

        public void Dispose() => Content.GetImage()?.Dispose();
    }

    private sealed class TemporaryDirectory : IDisposable
    {
        internal string Root { get; } = Directory.CreateTempSubdirectory("RdpManager-clipboard-").FullName;
        public void Dispose() => Directory.Delete(Root, recursive: true);
    }
}
