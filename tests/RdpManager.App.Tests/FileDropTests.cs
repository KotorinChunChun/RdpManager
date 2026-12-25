using System.Reflection;
using RdpManager;
using RdpManager.Core;
using RdpManager.FileTransfer;
using RdpManager.RemoteDesktop;

internal static partial class Program
{
    private static void VerifyFileDropControls()
    {
        using var view = new RdpView();
        using var dialog = new FileDropWindow("試験機", view);
        dialog.Show();
        var dropArea = ControlOf<Label>(dialog, item => item.AllowDrop);
        Require(dropArea.Visible && dropArea.Width > 340 && dropArea.Height > 60 &&
            ButtonNamed(dialog, "接続先から受信").Visible, "The file transfer window does not have room for the drop area.");

        var profile = new Profile { Name = "試験機", Host = "test.invalid" };
        using var session = new SessionWindow(profile, profile.Options, false, _ => { }, (_, _) => false, () => { });
        const BindingFlags members = BindingFlags.Instance | BindingFlags.NonPublic;
        var enter = typeof(Control).GetMethod("OnDragEnter", members)!;
        var connection = typeof(SessionWindow).GetProperty(nameof(SessionWindow.HasConnection), members)!;
        var data = new DataObject(DataFormats.FileDrop, new[] { @"C:\fixture.txt" });
        var file = new DragEventArgs(data, 0, 0, 0, DragDropEffects.Copy, DragDropEffects.None);
        enter.Invoke(session.DesktopDropArea, [file]);
        Require(file.Effect == DragDropEffects.None, "An offline session accepted a drop.");
        connection.SetValue(session, true);
        enter.Invoke(session.DesktopDropArea, [file]);
        Require(file.Effect == DragDropEffects.Copy, "A connected session did not accept file copies.");
        var text = new DragEventArgs(new DataObject(DataFormats.Text, "fixture"), 0, 0, 0,
            DragDropEffects.Copy, DragDropEffects.None);
        enter.Invoke(session.DesktopDropArea, [text]);
        Require(text.Effect == DragDropEffects.None, "A text drag was treated as a file copy.");
        connection.SetValue(session, false);
    }

    private static int VerifyFileProtocol(string helper)
    {
        var directory = Directory.CreateTempSubdirectory("rdp-file-drop-qa-");
        try
        {
            string source = Path.Combine(directory.FullName, "試験.bin");
            string target = Path.Combine(directory.FullName, "host");
            string local = Path.Combine(directory.FullName, "client");
            byte[] fixture = new byte[FileDropStorage.ChunkSize * 2 + 123];
            new Random(7).NextBytes(fixture);
            File.WriteAllBytes(source, fixture);

            var helperAssembly = Assembly.LoadFile(Path.GetFullPath(helper));
            var hostType = helperAssembly.GetType("RdpManager.RemoteAudio.FileDropHost", throwOnError: true)!;
            const BindingFlags methods = BindingFlags.Instance | BindingFlags.NonPublic;
            bool allowed = true;
            var host = Activator.CreateInstance(hostType, methods, null,
                [(Action<string>)(_ => { }), (Func<string>)(() => target), (Func<bool, bool>)(_ => allowed)], null)!;
            void Host(string method, params object[] values) => hostType.GetMethod(method, methods)!.Invoke(host, values);
            Host("Connect", true);
            var protocol = helperAssembly.GetType("RdpManager.RemoteAudio.AudioProtocol", throwOnError: true)!;
            var dispatch = protocol.GetMethod("Handle", BindingFlags.Static | BindingFlags.NonPublic)!;
            RemoteAudioChannel channel = null!;
            string buffer = "";
            channel = new RemoteAudioChannel(frame =>
            {
                buffer += frame;
                if (!buffer.EndsWith('\n'))
                    return;
                string line = buffer.TrimEnd('\n');
                buffer = "";
                var reply = (IEnumerable<string>)dispatch.Invoke(null, [line, false, host, false])!;
                foreach (string response in reply)
                {
                    for (int start = 0; start < response.Length; start += 400)
                        channel.Receive(response.Substring(start, Math.Min(400, response.Length - start)));
                }
            });
            string state = System.Text.Encoding.UTF8.GetString(channel.FileAsync("HINFO").GetAwaiter().GetResult());
            Require(state.StartsWith("1,", StringComparison.Ordinal) && state.EndsWith(",off,off", StringComparison.Ordinal) &&
                RemoteHelperStatus.Parse(state).Summary.Contains("接続済み"), "The helper did not advertise its actual capabilities.");

            var transfer = new RdpFileTransfer(channel.FileAsync, local);
            var ticket = Guid.NewGuid();
            string first = transfer.SendAsync(source, default, ticket: ticket).GetAwaiter().GetResult();
            Require(transfer.SendAsync(source, default, ticket: ticket).GetAwaiter().GetResult() == first,
                "Retry of a saved upload changed its destination.");
            string second = transfer.SendAsync(source, default).GetAwaiter().GetResult();
            Require(first != second && File.ReadAllBytes(Path.Combine(target, first)).SequenceEqual(fixture) &&
                File.ReadAllBytes(Path.Combine(target, second)).SequenceEqual(fixture), "Upload bytes or collision handling failed.");
            Require(transfer.ReceiveAsync(default).GetAwaiter().GetResult() is null, "An undropped file could be downloaded.");
            Host("Offer", (object)new[] { source });
            void RequireReleased(string stage)
            {
                using (File.Open(source, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
                File.Move(source, source + ".move");
                File.Move(source + ".move", source);
                Console.WriteLine("PASS exclusive access and rename: " + stage);
            }
            RequireReleased("queued");
            using var stop = new CancellationTokenSource();
            try
            {
                transfer.ReceiveAsync(stop.Token, (_, current, _) =>
                {
                    if (current > 0) stop.Cancel();
                }).GetAwaiter().GetResult();
                throw new InvalidOperationException("Cancellation returned a completed file.");
            }
            catch (OperationCanceledException) { }
            Require(Directory.GetFiles(local).Length == 0, "A cancelled download left a file.");
            RequireReleased("retry");
            var progress = new List<long>();
            var received = transfer.ReceiveAsync(default, (_, written, _) => progress.Add(written)).GetAwaiter().GetResult()!;
            Require(File.ReadAllBytes(received).SequenceEqual(fixture), "Download did not preserve the bytes.");
            Require(progress.First() == 0 && progress.Last() == fixture.Length && progress.Count > 3,
                "Per-file progress was not reported on the retried transfer.");
            Require(transfer.ReceiveAsync(default).GetAwaiter().GetResult() is null, "A completed file stayed queued for retry.");

            Host("Offer", (object)Enumerable.Repeat(source, FileDropStorage.MaximumFiles).ToArray());
            channel.FileAsync("FTAKE2").GetAwaiter().GetResult();
            try
            {
                Host("Offer", (object)new[] { source });
                throw new InvalidOperationException("The active download was not counted in the queue limit.");
            }
            catch (TargetInvocationException ex) when (ex.InnerException is InvalidOperationException) { }
            Host("Connect", false);
            Host("Connect", true);

            var unfinished = FileDropStorage.EncodeHeader("未完了.bin", 50);
            channel.FileAsync("FBEGIN", unfinished).GetAwaiter().GetResult();
            channel.FileAsync("FWRITE", new byte[25]).GetAwaiter().GetResult();
            Host("Connect", false);
            Require(Directory.GetFiles(target).Length == 2, "Disconnect left a partial file.");
            Host("Connect", true);
            MustReject(() => channel.FileAsync("FBEGIN", System.Text.Encoding.UTF8.GetBytes("0\n..\\out.bin")).GetAwaiter().GetResult());
            allowed = false;
            MustReject(() => transfer.SendAsync(source, default).GetAwaiter().GetResult());
            Require(Directory.GetFiles(target).Length == 2, "An invalid or blocked request created a file.");
            Console.WriteLine("PASS Both file transfer directions, fragmentation, filename collisions, explicit offers, path validation, policy rejection and disconnect cleanup.");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex);
            return 1;
        }
        finally
        {
            foreach (string path in Directory.EnumerateFiles(directory.FullName, "*", SearchOption.AllDirectories))
                File.Delete(path);
            foreach (var child in directory.EnumerateDirectories())
                child.Delete();
            directory.Delete();
        }

        static void MustReject(Action perform)
        {
            try { perform(); }
            catch (InvalidOperationException) { return; }
            throw new InvalidOperationException("The request should have been rejected.");
        }
    }
}
