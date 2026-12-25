using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using System.Windows.Forms;

[assembly: System.Reflection.AssemblyFileVersion("0.1.5.7")]

namespace RdpManager.RemoteAudio
{
    internal static class Program
    {
        // WTSConnectState changes even when a disconnected Windows session is kept alive.
        [System.Runtime.InteropServices.DllImport("wtsapi32.dll", EntryPoint = "WTSQuerySessionInformationW")]
        private static extern bool SessionInfo(IntPtr server, int session, int kind, out IntPtr value, out int size);
        [System.Runtime.InteropServices.DllImport("wtsapi32.dll", EntryPoint = "WTSFreeMemory")]
        private static extern void FreeInfo(IntPtr value);

        private static bool SessionActive()
        {
            IntPtr value;
            int size;
            if (!SessionInfo(IntPtr.Zero, -1, 8, out value, out size)) return false;
            try { return size >= 4 && System.Runtime.InteropServices.Marshal.ReadInt32(value) == 0; }
            finally { FreeInfo(value); }
        }

        private const string ChannelName = "rdpaud";
        private static volatile bool running = true;

        [STAThread]
        private static int Main(string[] args)
        {
            Console.OutputEncoding = new UTF8Encoding(false);
            if (args.Length == 1 && args[0] == "--list")
                return ListLocally();
            if (args.Length > 0 && args[0].StartsWith("--compression-", StringComparison.Ordinal))
                return RunCompression(args);

            if ((args.Length == 1 && args[0] == "--transfer") ||
                (args.Length == 0 && String.Equals(System.IO.Path.GetFileName(Application.ExecutablePath),
                    "RdpManager.Helper.exe", StringComparison.OrdinalIgnoreCase)))
            {
                if (!SystemInformation.TerminalServerSession)
                {
                    Console.Error.WriteLine("RDP の接続先で実行してください。");
                    return 2;
                }
                Application.EnableVisualStyles();
                Application.Run(new FileTransfer.TransferWindow("接続先",
                    Environment.UserName + "/" + Environment.GetEnvironmentVariable("CLIENTNAME") + "/" +
                    System.Diagnostics.Process.GetCurrentProcess().SessionId, false, 0,
                    send => SessionActive() && TextClipboardPolicy.Allows(!send, true), helper: true));
                return 0;
            }
            bool clipboard = Array.IndexOf(args, "--clipboard-text") >= 0;
            bool fileDrop = Array.IndexOf(args, "--file-drop") >= 0;
            bool compression = Array.IndexOf(args, "--rdp-compression") >= 0;
            if (Array.Exists(args, arg => arg != "--clipboard-text" && arg != "--file-drop" && arg != "--rdp-compression"))
            {
                Console.Error.WriteLine("使用方法: RdpManager.RemoteAudio.exe [--list | --clipboard-text] [--file-drop] [--rdp-compression]");
                return 2;
            }

            bool created;
            using (var mutex = new Mutex(true, @"Local\RdpManager.RemoteAudio", out created))
            {
                if (!created)
                {
                    Console.WriteLine("このWindowsセッションで既に起動しています。");
                    return 0;
                }

                try
                {
                    Console.CancelKeyPress += delegate(object sender, ConsoleCancelEventArgs e)
                    {
                        e.Cancel = true;
                        running = false;
                    };
                    Console.WriteLine("RDPの再生デバイス操作を待機しています。終了するには Ctrl+C を押してください。");
                    if (clipboard)
                        Console.WriteLine("テキストのクリップボード同期を許可しました。");
                    if (!fileDrop)
                        RunChannel(clipboard, null, compression);
                    else
                    {
                        Application.EnableVisualStyles();
                        using (var window = new FileDropHostWindow())
                        {
                            var worker = new Thread(() => RunChannel(clipboard, window.Transfer, compression)) { IsBackground = true };
                            worker.SetApartmentState(ApartmentState.STA);
                            window.Shown += delegate { worker.Start(); };
                            using (var timer = new System.Windows.Forms.Timer { Interval = 400 })
                            {
                                timer.Tick += delegate { if (!running) window.Close(); };
                                timer.Start();
                                Application.Run(window);
                            }
                            running = false;
                            if (worker.IsAlive)
                                worker.Join(2500);
                        }
                    }
                }
                finally
                {
                    mutex.ReleaseMutex();
                }
            }

            return 0;
        }

        private static int RunCompression(string[] args)
        {
            try
            {
                if (args.Length == 1 && args[0] == "--compression-status")
                {
                    Console.WriteLine(CompressionPolicy.Status());
                    return 0;
                }
                string report;
                Guid operation;
                if (args.Length == 1 && (args[0] == "--compression-apply" || args[0] == "--compression-restore"))
                    report = CompressionPolicy.Change(args[0] == "--compression-restore");
                else if (args.Length == 2 && (args[0] == "--compression-worker-apply" || args[0] == "--compression-worker-restore") &&
                    Guid.TryParseExact(args[1], "N", out operation))
                    report = CompressionPolicy.Execute(args[0] == "--compression-worker-restore", operation);
                else
                    return 2;
                Console.WriteLine(report);
                return report.Contains("\n結果　成功") ? 0 : 1;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine(ex.Message);
                return 1;
            }
        }

        private static void RunChannel(bool clipboard, FileDropHost files, bool compression)
        {
            while (running)
            {
                using (var channel = VirtualChannel.TryOpen(ChannelName))
                {
                    if (channel != null)
                    {
                        if (files != null) files.Connect(true);
                        try { Receive(channel, clipboard, files, compression); }
                        finally { if (files != null) files.Connect(false); }
                    }
                }
                if (running)
                    Thread.Sleep(750);
            }
        }

        private static int ListLocally()
        {
            try
            {
                using (var audio = new RenderDevices())
                {
                    var devices = audio.List();
                    foreach (var device in devices)
                        Console.WriteLine("{0} {1}\t{2}", device.IsDefault ? "*" : " ", device.Name, device.Id);
                    Console.WriteLine("有効な再生デバイス: {0} 台", devices.Count);
                    return 0;
                }
            }
            catch (Exception exception)
            {
                Console.Error.WriteLine("再生デバイスの一覧を取得できません (0x{0:X8})。", exception.HResult);
                return 1;
            }
        }

        private static void Receive(VirtualChannel channel, bool clipboard, FileDropHost files, bool compression)
        {
            var parser = new LineParser();
            var buffer = new byte[1608];
            while (running)
            {
                int count = channel.Read(buffer, () => running);
                if (count <= 0)
                    return;

                foreach (string line in parser.Push(buffer, count))
                {
                    foreach (string reply in AudioProtocol.Handle(line, clipboard, files, compression))
                    {
                        if (!channel.Write(reply, () => running))
                            return;
                    }
                }
            }
        }
    }

    internal sealed class LineParser
    {
        internal const int MaximumLine = 24000;
        private readonly StringBuilder line = new StringBuilder();
        private bool invalid;

        internal IEnumerable<string> Push(byte[] bytes, int length)
        {
            for (int position = 0; position < length; position++)
            {
                byte value = bytes[position];
                if (value == 0 || value == '\r')
                    continue;
                if (value == '\n')
                {
                    string complete = invalid || line.Length == 0 ? null : line.ToString();
                    line.Clear();
                    invalid = false;
                    if (complete != null)
                        yield return complete;
                }
                else if (line.Length >= MaximumLine || value < 0x20 || value > 0x7E)
                {
                    invalid = true;
                }
                else if (!invalid)
                {
                    line.Append((char)value);
                }
            }
        }
    }

    internal static class AudioProtocol
    {
        private static readonly Encoding Utf8 = new UTF8Encoding(false, true);

        internal static IEnumerable<string> Handle(string line, bool clipboard, FileDropHost files, bool compression = false)
        {
            var parts = line.Split('|');
            if (parts.Length < 2 || !IsRequestId(parts[1]))
                return new string[0];

            string request = parts[1];
            if (parts.Length == 2 && (parts[0] == "PSTATUS" || parts[0] == "PAPPLY" || parts[0] == "PRESTORE"))
            {
                if (!compression)
                    return Error(request, "接続先で最新版の補助プログラムを --rdp-compression 付きで起動してください。");
                try
                {
                    string report = parts[0] == "PSTATUS" ? CompressionPolicy.Status() : CompressionPolicy.Change(parts[0] == "PRESTORE");
                    return new[] { "POLICY|" + request + "|" + Encode(report) + "\n" };
                }
                catch (Exception ex) { return Error(request, ex.Message); }
            }
            if (parts[0] == "HINFO" && parts.Length == 2)
            {
                string status = string.Join(",", new[] { "1",
                    Capability(files != null, true, true), Capability(files != null, false, true),
                    Capability(clipboard, true, false), Capability(clipboard, false, false) });
                return new[] { "FILE|" + request + "|" + Encode(status) + "\n" };
            }
            if (parts[0].StartsWith("F", StringComparison.Ordinal))
                return files != null ? files.Handle(parts) : Error(request, "接続先で補助プログラムを --file-drop 付きで起動してください。");
            if (parts[0] == "TGET" || parts[0] == "TSET" || parts[0] == "TSEQ")
                return HandleClipboard(parts, request, clipboard);
            bool list = parts[0] == "LIST" && parts.Length == 2;
            bool set = parts[0] == "SET" && parts.Length == 3;
            if (!list && !set)
                return Error(request, "未対応の再生デバイス要求です。");

            try
            {
                string id = set ? DecodeId(parts[2]) : null;
                using (var audio = new RenderDevices())
                {
                    if (set)
                        audio.Set(id);

                    var responses = new List<string>();
                    foreach (var device in audio.List())
                    {
                        string response = string.Format(
                            "DEV|{0}|{1}|{2}|{3}\n", request, Encode(device.Id), Encode(device.Name), device.IsDefault ? "1" : "0");
                        if (response.Length > LineParser.MaximumLine)
                            return Error(request, "デバイス情報が長すぎます。");
                        responses.Add(response);
                    }
                    responses.Add("DONE|" + request + "\n");
                    return responses;
                }
            }
            catch (AudioDeviceException exception)
            {
                return Error(request, exception.Message);
            }
            catch (Exception)
            {
                return Error(request, set ? "既定の再生デバイスを変更できません。" : "再生デバイスの一覧を取得できません。");
            }
        }

        private static string Capability(bool enabled, bool toRemote, bool files)
        {
            if (!enabled) return "off";
            try { return TextClipboardPolicy.Allows(toRemote, files) ? "ok" : "blocked"; }
            catch (Exception) { return "blocked"; }
        }

        private static IEnumerable<string> HandleClipboard(string[] parts, string request, bool enabled)
        {
            bool write = parts[0] == "TSET";
            if (!enabled)
                return Error(request, "接続先で音声補助プログラムを --clipboard-text 付きで起動してください。");
            try
            {
                if (parts[0] != "TSEQ" && !TextClipboardPolicy.Allows(write))
                    return Error(request, "接続先のWindowsポリシーで、この方向の転送は禁止されています。");
                if (parts.Length > 3 || (write && parts.Length != 3))
                    return Error(request, "テキスト同期の要求が無効です。");
                string text, sequence;
                if (write)
                {
                    byte[] bytes = Convert.FromBase64String(parts[2]);
                    if (bytes.Length > 16384)
                        return Error(request, "同期するテキストは UTF-8 で16 KBまでです。");
                    text = Utf8.GetString(bytes);
                    if (text.Length > 0 && text.IndexOf('\0') < 0)
                        System.Windows.Forms.Clipboard.SetText(text, System.Windows.Forms.TextDataFormat.UnicodeText);
                    else
                        return Error(request, "同期できるテキストがありません。");
                }
                else if (parts[0] == "TGET")
                {
                    sequence = TextClipboardPolicy.Sequence();
                    if (parts.Length == 3 && Utf8.GetString(Convert.FromBase64String(parts[2])) == sequence)
                        return ClipboardReply(request, sequence, "");
                    text = System.Windows.Forms.Clipboard.GetText(System.Windows.Forms.TextDataFormat.UnicodeText);
                    if (Utf8.GetByteCount(text) > 16384)
                        return Error(request, "同期するテキストは UTF-8 で16 KBまでです。");
                    if (sequence != TextClipboardPolicy.Sequence())
                        return Error(request, "接続先のクリップボードが更新されました。");
                    return ClipboardReply(request, sequence, text);
                }
                return ClipboardReply(request, TextClipboardPolicy.Sequence(), "");
            }
            catch (Exception)
            {
                return Error(request, "接続先のクリップボードを操作できません。");
            }
        }

        private static IEnumerable<string> ClipboardReply(string request, string sequence, string text)
        {
            return new[] { "TEXT|" + request + "|" + Encode(sequence + "\n" + text) + "\n" };
        }

        private static bool IsRequestId(string value)
        {
            if (value.Length != 32)
                return false;
            foreach (char character in value)
                if (!(character >= '0' && character <= '9') && !(character >= 'a' && character <= 'f')
                    && !(character >= 'A' && character <= 'F'))
                    return false;
            return true;
        }

        private static string DecodeId(string value)
        {
            try
            {
                string id = Utf8.GetString(Convert.FromBase64String(value));
                if (!string.IsNullOrWhiteSpace(id) && id.Length <= 512 && id.IndexOf('\0') < 0)
                    return id;
            }
            catch (FormatException)
            {
                // Report the same protocol error as an invalid decoded value.
            }
            catch (DecoderFallbackException)
            {
            }

            throw new AudioDeviceException("再生デバイスの識別子が無効です。");
        }

        private static string Encode(string value)
        {
            return Convert.ToBase64String(Utf8.GetBytes(value));
        }

        private static IEnumerable<string> Error(string request, string message)
        {
            return new[] { "ERR|" + request + "|" + Encode(message) + "\n" };
        }
    }
}
