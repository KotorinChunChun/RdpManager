using System.Collections.Specialized;
using System.Diagnostics;
using System.Drawing.Imaging;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using RdpManager.Core;
using RdpManager.RemoteDesktop;

internal static class DualClipboardTests
{
    private sealed record Notice(string Kind, uint Id, uint Offer, string[] Paths);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    internal static int Run(string executable)
    {
        using var form = new Form { Text = "クリップボードのRDP回帰試験" };
        using var directory = new TemporaryDirectory();
        int result = 1;
        form.Shown += async (_, _) =>
        {
            try
            {
                await VerifyAsync(form, directory.Root, executable, dual: false);
                await VerifyAsync(form, directory.Root, executable, dual: true);
                result = 0;
            }
            catch (Exception ex) { Console.Error.WriteLine(ex); }
            finally { form.Close(); }
        };
        Application.Run(form);
        return result;
    }

    private static async Task VerifyAsync(Form form, string directory, string executable, bool dual)
    {
        string root = Path.Combine(directory, dual ? "remote-two" : "remote-one");
        Directory.CreateDirectory(root);
        var start = new ProcessStartInfo(Path.GetFullPath(executable))
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true,
            RedirectStandardError = true, RedirectStandardInput = true
        };
        start.ArgumentList.Add(dual ? "--serve-clipboard-dual" : "--serve-clipboard-single");
        start.ArgumentList.Add(root);
        using var remote = Process.Start(start)!;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(65));
        try
        {
            string[] ready = (await remote.StandardOutput.ReadLineAsync(deadline.Token))!.Split(' ');
            var profile = new Profile { Host = "127.0.0.1", Port = int.Parse(ready[0]), UserName = "monitor-fixture",
                Options = new(800, 600, AudioChoice.Disabled, AudioChoice.Disabled) };
            var layout = dual ? EmbeddedMonitorLayout.Legacy(new(800, 600)) :
                EmbeddedMonitorLayout.FromGeometry([new Rectangle(0, 0, 800, 600)], [true]);
            using var local = new FixtureClipboard();
            using var view = new DualMonitorView(layout, ClipboardMode.Manual, local,
                clipboardDirectory: Path.Combine(directory, dual ? "local-two" : "local-one"));
            form.Controls.Add(view);
            var clipboard = view.NativeClipboard!;
            var connected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Task<RdpDisconnectInfo?> session = view.RunAsync(profile, Convert.FromHexString(ready[1]),
                Encoding.UTF8.GetBytes("fixture-test"), () => connected.TrySetResult());
            await connected.Task.WaitAsync(deadline.Token);
            await WaitUntil(() => clipboard.Ready, "client clipboard ready");
            await ReadUntil(notice => notice.Kind == "ready");
            bool current = true;
            uint request = 0;
            await CheckDirection(automatic: false);
            await CheckDirection(automatic: true);
            clipboard.SetMode(ClipboardMode.ManualText);
            uint textOnlyOffer = clipboard.RemoteOffer;
            string[] singleImage = MakeRemotePayload("image", ++request);
            await Command("push", request, "image", singleImage);
            await ReadUntil(notice => notice.Id == request && notice.Kind == "sent");
            await WaitUntil(() => clipboard.RemoteOffer != textOnlyOffer, "image-only offer");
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
            await WaitUntil(() => clipboard.RemoteOffer != before, "new text offer");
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

            async Task CheckDirection(bool automatic)
            {
                clipboard.SetMode(automatic ? ClipboardMode.AutomaticAll : ClipboardMode.Manual);
                foreach (string kind in new[] { "text", "image", "files" })
                {
                    string[] original = MakeRemotePayload(kind, ++request);
                    local.Set(kind, original);
                    if (automatic) await clipboard.TickAsync(() => current);
                    else await clipboard.TransferAsync(true, () => current);
                    await ReadUntil(notice => notice.Kind == "offer");
                    await Command("pull", request);
                    Notice uploaded = await ReadUntil(notice => notice.Id == request);
                    Ensure(uploaded.Kind == kind, $"client to fixture {kind} reported {uploaded.Kind}");
                    VerifyFiles(kind, original, uploaded.Paths);

                    uint lastOffer = clipboard.RemoteOffer;
                    uint lastSequence = local.Sequence;
                    string[] incoming = MakeRemotePayload(kind, ++request);
                    await Command("push", request, kind, incoming);
                    await ReadUntil(notice => notice.Id == request && notice.Kind == "sent");
                    await WaitUntil(() => clipboard.RemoteOffer != lastOffer, "remote offer");
                    Ensure(local.Sequence == lastSequence, "An offer changed the clipboard before the selected action.");
                    if (automatic) await clipboard.TickAsync(() => current);
                    else await clipboard.TransferAsync(false, () => current);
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
                while (await remote.StandardOutput.ReadLineAsync(deadline.Token) is { } line)
                {
                    Notice? notice = JsonSerializer.Deserialize<Notice>(line, Json);
                    if (notice is not null && condition(notice)) return notice;
                }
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
                Ensure(SHA256.HashData(File.ReadAllBytes(expected[index])).SequenceEqual(
                    SHA256.HashData(File.ReadAllBytes(received[index]))), $"The transmitted {kind} bytes changed.");
            }
        }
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
        public IDataObject Read() => Content;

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
