using RdpManager.Core;
using RdpManager.FileTransfer;
using RdpManager.RemoteDesktop;

internal static partial class Program
{
    private static void VerifyTransferPackages()
    {
        string root = Directory.CreateTempSubdirectory("RdpManager-Transfer-").FullName;
        string Folder(string name) => Directory.CreateDirectory(Path.Combine(root, name)).FullName;
        static void Fail(Action action)
        {
            try { action(); }
            catch (Exception ex) when (ex is IOException or InvalidDataException or OperationCanceledException) { return; }
            throw new InvalidOperationException("Expected a transfer failure");
        }
        static void Check() { }
        static void Progress(long value) { }
        try
        {
            var settings = new GlobalPreferenceStore(Path.Combine(root, "common.json"));
            Require(settings.Load().TransferMode == FileTransferMode.Standard, "Default changed");
            settings.Save(new GlobalPreferences { TransferMode = FileTransferMode.Stream, TransferLimitMiB = 4 });
            Require(settings.Load() is { TransferMode: FileTransferMode.Stream, TransferLimitMiB: 4 }, "Mode not restored");
            bool sending = true;
            using (var helper = new TransferWindow("test", "peer", false, 0, direction => direction == sending, helper: true))
            using (var session = NoticeWindow())
            {
                helper.Show();
                var send = ButtonNamed(helper, "送信を準備");
                var receive = ButtonNamed(helper, "受信・再開");
                Require(send.Enabled && !receive.Enabled, "Send-only permission not reflected.");
                sending = false;
                typeof(TransferWindow).GetMethod("UpdatePermissions", Hidden)!.Invoke(helper, null);
                Require(!send.Enabled && receive.Enabled, "Permission changes not reflected.");
                Poke(session, "_transferWindow", helper);
                session.DeactivateClipboardSyncAsync(null).GetAwaiter().GetResult();
                Require((bool)typeof(TransferWindow).GetField("stopped", Hidden)!.GetValue(helper)!,
                    "Changing targets left the dedicated transfer running.");
                session.Dispose();
                Require(helper.IsDisposed, "Session ended with the dedicated transfer UI still open.");
            }
            string tree = Folder("組");
            Folder(@"組\空");
            Folder(@"組\別");
            byte[] data = new byte[1500007];
            new Random(17).NextBytes(data);
            string source = Path.Combine(tree, "data.bin");
            File.WriteAllBytes(source, data);
            File.WriteAllText(Path.Combine(tree, @"別\data.bin"), "");
            foreach (bool zip in new[] { false, true })
            {
                var package = TransferPackage.Prepare(zip ? tree : source, zip, root, Check, out string payload);
                string target = Folder(zip ? "extract" : "stream");
                byte[] Read(long offset, int count)
                {
                    var bytes = new byte[count];
                    using var stream = File.OpenRead(payload);
                    stream.Position = offset;
                    stream.ReadExactly(bytes);
                    return bytes;
                }
                long start = -1;
                Fail(() => package.Receive(target, "test", Read, Check, n =>
                {
                    if (n > 0) throw new OperationCanceledException();
                }, 0, () => false));
                using (File.Open(payload, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
                Require(Directory.GetFileSystemEntries(target).Single().EndsWith(".partial"), "Not partial");
                if (zip)
                {
                    // Prepare a fresh offer across a DOS timestamp boundary as after a reconnect.
                    Thread.Sleep(2100);
                    var repeated = TransferPackage.Prepare(tree, true, Folder("new-offer"), Check, out payload);
                    Require(repeated.Marker == package.Marker, "Preparing the same tree again lost the ZIP resume key.");
                    package = repeated;
                }
                var output = package.Receive(target, "test", Read, Check, n => { if (start < 0) start = n; }, 0, () => false);
                Require(start == 524288, "Did not resume from verified selection");
                Require(File.ReadAllBytes(zip ? Path.Combine(output, "data.bin") : output).SequenceEqual(data), "Body mismatch");
                if (zip) Require(Directory.Exists(Path.Combine(output, "空")) &&
                    new FileInfo(Path.Combine(output, @"別\data.bin")).Length == 0, "Empty entry lost");
                Fail(() => package.Receive(target, "test", Read, Check, Progress, 0, () => false));
                var bad = Folder("bad" + zip);
                Fail(() => package.Receive(bad, "test", (offset, count) =>
                {
                    var bytes = Read(offset, count);
                    bytes[0] ^= 0x55;
                    return bytes;
                }, Check, Progress, 0, () => false));
                Require(Directory.GetFileSystemEntries(bad).Single().EndsWith(".invalid"), "Corrupt result committed");
            }

            RemoteClipboardFiles Virtual(params RemoteClipboardFiles.FileEntry[] entries) =>
                new(entries, (_, _, _) => throw new IOException(), Check, (_, _, _) => throw new IOException());
            var fileList = Virtual(new("組", 0, true), new(@"組\空", 0, true), new(@"組\empty.txt", 0));
            var descriptors = fileList.CreateDescriptors();
            Require(BitConverter.ToUInt32(descriptors, 40) == 16 && BitConverter.ToUInt32(descriptors, 632) == 16 &&
                BitConverter.ToUInt32(descriptors, 1224) == 128, "Directory attributes lost");
            foreach (string name in new[] { "..", "CON", @"..\x", "A:alt", @"A\B", "root." })
            {
                Fail(() => Virtual(new RemoteClipboardFiles.FileEntry(name, 0)));
                Fail(() => TransferPackage.CheckName(name));
            }
            Fail(() => Virtual(new("File", 0), new("fiLE", 0)));
            Fail(() => Virtual(new("file", 1), new(@"file\child", 1)));
        }
        finally { Directory.Delete(root, true); }
    }
}
