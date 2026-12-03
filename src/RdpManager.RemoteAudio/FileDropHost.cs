using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Text;
using System.Windows.Forms;
using RdpManager.FileTransfer;

namespace RdpManager.RemoteAudio
{
    internal sealed class FileDropHost
    {
        private readonly object gate = new object();
        private readonly LinkedList<FileOffer> offered = new LinkedList<FileOffer>();
        private readonly Action<string> showStatus;
        private readonly Func<string> downloadFolder;
        private readonly Func<bool, bool> allows;
        private IncomingFile incoming;
        private FileOffer outgoing;
        private bool outgoingNeedsAck;
        private bool connected;
        private Guid incomingTicket;
        private readonly Dictionary<Guid, string> copied = new Dictionary<Guid, string>();
        private readonly Queue<Guid> copiedOrder = new Queue<Guid>();

        internal FileDropHost(Action<string> showStatus, Func<string> downloadFolder = null, Func<bool, bool> allows = null)
        {
            this.showStatus = showStatus;
            this.downloadFolder = downloadFolder ?? FileDropStorage.DownloadFolder;
            this.allows = allows ?? (toRemote => TextClipboardPolicy.Allows(toRemote, files: true));
        }

        internal void Connect(bool value)
        {
            lock (gate)
            {
                connected = value;
                Abort(false);
                foreach (FileOffer file in offered)
                    file.Stream.Dispose();
                offered.Clear();
                copied.Clear();
                copiedOrder.Clear();
                showStatus(value ? "このPCのファイルをここにドロップ" : "RdpManager の接続を待っています。");
            }
        }

        internal void Offer(string[] files)
        {
            lock (gate)
            {
                if (!connected)
                    throw new InvalidOperationException("先に RdpManager から接続してください。");
                VerifyPolicy(false);
                int pending = offered.Count + (outgoing == null ? 0 : 1);
                if (files.Length == 0 || files.Length > FileDropStorage.MaximumFiles - pending)
                    throw new InvalidOperationException("一度に受け付けるファイルは32件までです。");
                var batch = new List<FileOffer>(files.Length);
                try
                {
                    foreach (string path in files)
                        batch.Add(new FileOffer(Path.GetFileName(path), FileDropStorage.OpenSource(path)));
                }
                catch
                {
                    foreach (FileOffer file in batch)
                        file.Stream.Dispose();
                    throw;
                }
                foreach (FileOffer file in batch)
                    offered.AddLast(file);
                showStatus("手元の「ファイルのドロップコピー」画面で「受信」を押してください。");
            }
        }

        internal string[] Handle(string[] parts)
        {
            lock (gate)
            {
                try
                {
                    string command = parts[0];
                    bool hasData = command == "FBEGIN" || command == "FWRITE";
                    if (parts.Length != (hasData ? 3 : 2))
                        throw new InvalidDataException("ファイル転送の要求が無効です。");
                    byte[] data = hasData ? Convert.FromBase64String(parts[2]) : new byte[0];
                    return Reply("FILE", parts[1], Execute(command, data));
                }
                catch (Exception)
                {
                    Abort(true);
                    const string message = "接続先でファイルを転送できません。Windowsのポリシー、ファイルへのアクセス、転送サイズを確認してください。";
                    showStatus(message);
                    return Reply("ERR", parts[1], Encoding.UTF8.GetBytes(message));
                }
            }
        }

        private byte[] Execute(string command, byte[] data)
        {
            switch (command)
            {
                case "FCANCEL":
                    Abort(true);
                    showStatus("ファイル転送を中断しました。");
                    break;
                case "FBEGIN":
                    VerifyPolicy(true);
                    if (incoming != null || outgoing != null)
                        throw new InvalidOperationException("ファイルを転送中です。");
                    Guid ticket;
                    if (data.Length > 33 && data[32] == '\n' &&
                        Guid.TryParseExact(Encoding.ASCII.GetString(data, 0, 32), "N", out ticket))
                    {
                        string previous;
                        if (copied.TryGetValue(ticket, out previous))
                            return Encoding.UTF8.GetBytes(previous);
                        incomingTicket = ticket;
                        var header = new byte[data.Length - 33];
                        Buffer.BlockCopy(data, 33, header, 0, header.Length);
                        data = header;
                    }
                    incoming = FileDropStorage.BeginReceive(data, downloadFolder());
                    showStatus("手元から受信中");
                    break;
                case "FWRITE":
                    VerifyPolicy(true);
                    if (incoming == null) throw new InvalidOperationException();
                    incoming.Write(data);
                    break;
                case "FFINISH":
                    VerifyPolicy(true);
                    if (incoming == null) throw new InvalidOperationException();
                    string filename = Path.GetFileName(incoming.Complete());
                    incoming.Dispose();
                    incoming = null;
                    if (incomingTicket != Guid.Empty)
                    {
                        copied.Add(incomingTicket, filename);
                        copiedOrder.Enqueue(incomingTicket);
                        incomingTicket = Guid.Empty;
                        if (copiedOrder.Count > 64)
                            copied.Remove(copiedOrder.Dequeue());
                    }
                    showStatus("受信しました　" + filename);
                    return Encoding.UTF8.GetBytes(filename);
                case "FTAKE":
                case "FTAKE2":
                    VerifyPolicy(false);
                    if (incoming != null || outgoing != null) throw new InvalidOperationException();
                    if (offered.Count == 0) break;
                    outgoing = offered.First.Value;
                    outgoingNeedsAck = command == "FTAKE2";
                    offered.RemoveFirst();
                    showStatus("手元へ送信中　" + outgoing.Name);
                    return FileDropStorage.EncodeHeader(outgoing.Name, outgoing.Stream.Length);
                case "FREAD":
                    VerifyPolicy(false);
                    if (outgoing == null) throw new InvalidOperationException();
                    var chunk = new byte[FileDropStorage.ChunkSize];
                    int count = outgoing.Stream.Read(chunk, 0, chunk.Length);
                    if (count == 0 && !outgoingNeedsAck)
                    {
                        outgoing.Stream.Dispose();
                        outgoing = null;
                        showStatus("手元へ送信しました。");
                    }
                    Array.Resize(ref chunk, count);
                    return chunk;
                case "FACK":
                    if (outgoing == null) break;
                    if (outgoing.Stream.Position != outgoing.Stream.Length)
                        throw new InvalidOperationException();
                    outgoing.Stream.Dispose();
                    outgoing = null;
                    showStatus("手元へのコピーが完了しました。");
                    break;
                default:
                    throw new InvalidDataException("不明なファイル転送操作です。");
            }
            return new byte[0];
        }

        private void VerifyPolicy(bool toRemote)
        {
            if (!allows(toRemote))
                throw new InvalidOperationException("Windowsのポリシーでファイル転送が禁止されています。");
        }

        private void Abort(bool retry)
        {
            if (incoming != null) incoming.Dispose();
            if (outgoing != null)
            {
                if (retry)
                {
                    outgoing.Stream.Position = 0;
                    offered.AddFirst(outgoing);
                }
                else
                    outgoing.Stream.Dispose();
            }
            incoming = null;
            incomingTicket = Guid.Empty;
            outgoing = null;
            outgoingNeedsAck = false;
        }

        private static string[] Reply(string kind, string id, byte[] data)
        {
            return new[] { kind + "|" + id + "|" + Convert.ToBase64String(data) + "\n" };
        }

        private sealed class FileOffer
        {
            internal readonly string Name;
            internal readonly FileStream Stream;

            internal FileOffer(string name, FileStream stream)
            {
                Name = name;
                Stream = stream;
            }
        }
    }

    internal sealed class FileDropHostWindow : Form
    {
        private readonly Label status = new Label { Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleCenter };
        internal readonly FileDropHost Transfer;

        internal FileDropHostWindow()
        {
            Text = "ファイルのドロップコピー - RdpManager";
            Font = SystemFonts.MessageBoxFont;
            AutoScaleMode = AutoScaleMode.Dpi;
            ClientSize = new Size(450, 150);
            StartPosition = FormStartPosition.CenterScreen;
            Transfer = new FileDropHost(UpdateStatus);
            status.AllowDrop = true;
            status.Text = "RdpManager の接続を待っています。";
            status.DragEnter += delegate(object sender, DragEventArgs e)
            {
                e.Effect = (e.AllowedEffect & DragDropEffects.Copy) != 0 && e.Data.GetDataPresent(DataFormats.FileDrop)
                    ? DragDropEffects.Copy : DragDropEffects.None;
            };
            status.DragDrop += delegate(object sender, DragEventArgs e)
            {
                try
                {
                    var files = e.Data.GetData(DataFormats.FileDrop) as string[];
                    if (files != null) Transfer.Offer(files);
                }
                catch (Exception ex) { UpdateStatus(ex.Message); }
            };
            var destination = new Label { Dock = DockStyle.Bottom, Height = 34, TextAlign = ContentAlignment.MiddleCenter,
                Text = "受信先　ダウンロード → RdpManager" };
            Controls.Add(status);
            Controls.Add(destination);
        }

        private void UpdateStatus(string value)
        {
            if (!IsHandleCreated || IsDisposed)
                return;
            if (InvokeRequired)
            {
                try { BeginInvoke(new Action<string>(UpdateStatus), value); }
                catch (InvalidOperationException) { }
            }
            else
                status.Text = value;
        }
    }
}
