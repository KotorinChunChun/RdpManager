using System;
using System.Collections.Specialized;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

namespace RdpManager.FileTransfer
{
    // The sender only publishes an offer. Only a receiver that has actually saved
    // the data (or a drop with an acknowledgement) may trigger a deferred close.
    internal sealed class TransferActivity
    {
        internal string Detail { get; set; }
        internal readonly bool CanWait;
        internal bool Saved { get; private set; }

        internal TransferActivity(string detail, bool canWait)
        {
            Detail = detail;
            CanWait = canWait;
        }

        internal void ConfirmSaved() { if (CanWait) Saved = true; }
    }

    internal sealed class TransferWindow : Form
    {
        private readonly Func<bool, bool> permitted;
        private readonly string peer;
        private readonly ComboBox mode = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 220 };
        private readonly NumericUpDown limit = new NumericUpDown { Width = 70, Maximum = 1024 };
        private readonly Button send = new Button { Text = "送信を準備", AutoSize = true };
        private readonly Button receive = new Button { Text = "受信・再開", AutoSize = true };
        private readonly Button cancel = new Button { Text = "中止", AutoSize = true, Enabled = false };
        private readonly Label status = new Label { AutoSize = true, MaximumSize = new Size(490, 0) };
        private readonly System.Windows.Forms.Timer guard = new System.Windows.Forms.Timer { Interval = 200 };
#if NET
        internal TransferActivity? Activity { get; private set; }
#else
        internal TransferActivity Activity { get; private set; }
#endif
        private volatile bool stopped;
        private volatile bool closing;
        private long heartbeat;

        private void Post(Action action)
        {
            if (closing || !IsHandleCreated) return;
            try { BeginInvoke(action); }
            catch (InvalidOperationException) { if (!closing && IsHandleCreated) throw; }
        }
        private bool working, sending;
        private readonly Action<bool, bool> updateCapabilities = delegate { };
        private string temporary = "";
        private uint published;

        [StructLayout(LayoutKind.Sequential)]
        private struct Input { internal uint Size, Tick; }
        [DllImport("user32.dll")] private static extern bool GetLastInputInfo(ref Input input);
        private static bool Interacting()
        {
            var info = new Input { Size = 8 };
            return GetLastInputInfo(ref info) && unchecked((uint)Environment.TickCount - info.Tick) < 300;
        }

        internal TransferWindow(string title, string identity, bool zip, int cap, Func<bool, bool> allowed, bool helper = false)
        {
            Text = "ファイル転送  " + title;
            peer = identity;
            permitted = allowed;
            Font = SystemFonts.MessageBoxFont;
            StartPosition = FormStartPosition.CenterParent;
            ClientSize = new Size(530, 255);
            MinimumSize = Size;
            var panel = new FlowLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(12), AutoScroll = true };
            Controls.Add(panel);
            mode.Items.AddRange(new object[] { "ストリーミング（ファイル）", "ZIP 一括（フォルダー）" });
            mode.SelectedIndex = zip ? 1 : 0;
            limit.Value = cap;
            panel.Controls.Add(mode);
            panel.Controls.Add(limit);
            panel.Controls.Add(new Label { Text = "MiB/s まで（0 は自動）", AutoSize = true });
            panel.SetFlowBreak(panel.Controls[panel.Controls.Count - 1], true);
            panel.Controls.AddRange(new Control[] { send, receive, cancel });
            if (helper)
            {
                var show = new Button { Text = "終了して保存場所を開く", AutoSize = true };
                show.Click += delegate
                {
                    if (working || temporary.Length != 0)
                    {
                        status.Text = "先に転送を中止してください。";
                        return;
                    }
                    try
                    {
                        Process.Start("explorer.exe", "/select,\"" + Application.ExecutablePath + "\"");
                        Close();
                    }
                    catch (Exception ex) { status.Text = ex.Message; }
                };
                panel.Controls.Add(show);
                panel.SetFlowBreak(show, true);
                var capabilities = new Label { AutoSize = true };
                string version = FileVersionInfo.GetVersionInfo(Application.ExecutablePath).FileVersion ?? "";
                updateCapabilities = (canSend, canReceive) =>
                    capabilities.Text = String.Format("Helper {0}　送信 {1} ／ 受信 {2}",
                        version, canSend ? "可" : "不可", canReceive ? "可" : "不可");
                panel.Controls.Add(capabilities);
                panel.SetFlowBreak(capabilities, true);
            }
            else panel.SetFlowBreak(cancel, true);
            status.Text = "送信側で準備すると現在のコピー内容を置き換えます。\nこの画面を開いたまま受信側で同じ方式と保存先を選んでください。\n中断時は同じファイルと保存先で再開できます。上限は受信側で設定します。";
            panel.Controls.Add(status);
            send.Click += delegate { Begin(true); };
            receive.Click += delegate { Begin(false); };
            cancel.Click += delegate { StopTransfer(); };
            UpdatePermissions();
            guard.Tick += delegate {
                if (working && Stopwatch.GetTimestamp() - Interlocked.Read(ref heartbeat) > Stopwatch.Frequency * 90L)
                {
                    stopped = true;
                    status.Text = "90秒間データが進まないため中止します。";
                }
                UpdatePermissions();
                if (temporary.Length != 0 && published != TransferReader.GetClipboardSequenceNumber()) ReleaseOffer();
            };
            guard.Start();
            FormClosing += (sender, e) => {
                // The owner can still cancel exit or wait for this transfer.
                if (!closing && working && e.CloseReason == CloseReason.UserClosing)
                {
                    e.Cancel = true;
                    StopTransfer();
                }
            };
            FormClosed += delegate { closing = true; guard.Dispose(); StopTransfer(); };
        }

        private void UpdatePermissions()
        {
            bool canSend = permitted(true);
            bool canReceive = permitted(false);
            if ((working || temporary.Length != 0) && !(sending ? canSend : canReceive)) StopTransfer();
            send.Enabled = !working && canSend;
            receive.Enabled = !working && canReceive;
            updateCapabilities(canSend, canReceive);
        }

        internal void StopTransfer()
        {
            stopped = true;
            ReleaseOffer();
        }

        internal void EndSession()
        {
            if (IsDisposed) return;
            closing = true;
            StopTransfer();
            Close();
        }

        private void ReleaseOffer()
        {
            if (temporary.Length == 0) return;
            try
            {
                if (published == TransferReader.GetClipboardSequenceNumber()) Clipboard.Clear();
                TransferPackage.Regular(temporary);
                Directory.Delete(temporary, true);
                temporary = "";
                Activity = null;
                cancel.Enabled = working;
                status.Text = "送信の提供を終了しました。";
            }
            catch (Exception ex) { status.Text = ex.Message; }
        }

        private void Check()
        {
            if (stopped || closing) throw new OperationCanceledException();
            Interlocked.Exchange(ref heartbeat, Stopwatch.GetTimestamp());
        }

        private void Begin(bool toRemote)
        {
            if (working) return;
            if (!permitted(toRemote)) { status.Text = "接続状態、操作対象、ファイルの転送許可を確認してください。"; return; }
            bool zip = mode.SelectedIndex == 1;
            int cap = (int)limit.Value;
            string path;
            if (toRemote && !zip)
            {
                using (var dialog = new OpenFileDialog())
                {
                    if (dialog.ShowDialog(this) != DialogResult.OK) return;
                    path = dialog.FileName;
                }
            }
            else
            {
                using (var dialog = new FolderBrowserDialog { Description = toRemote ? "送信フォルダー" : "保存する場所" })
                {
                    if (dialog.ShowDialog(this) != DialogResult.OK) return;
                    path = dialog.SelectedPath;
                }
            }
            ReleaseOffer();
            if (temporary.Length != 0 || !permitted(toRemote)) return;
            uint original = TransferReader.GetClipboardSequenceNumber();
            Interlocked.Exchange(ref heartbeat, Stopwatch.GetTimestamp());
            working = true;
            sending = toRemote;
            stopped = false;
            cancel.Enabled = true;
            send.Enabled = receive.Enabled = mode.Enabled = limit.Enabled = false;
            status.Text = toRemote ? "準備中…" : "受信中…";
            var activity = Activity = new TransferActivity(toRemote ? "送信を準備中" : "受信中", !toRemote);
            bool savedSuccessfully = false;
            var thread = new Thread(delegate()
            {
                string scratch = "";
                try
                {
                    if (toRemote)
                    {
                        scratch = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(),"RdpOffer-" + Guid.NewGuid().ToString("N"))).FullName;
                        string data;
                        var package = TransferPackage.Prepare(path, zip, scratch, Check, out data);
                        string marker = Path.Combine(scratch, package.Marker);
                        using (File.Create(marker)) { }
                        Invoke(new Action(delegate {
                            Check();
                            if (!permitted(true) || original != TransferReader.GetClipboardSequenceNumber())
                                throw new IOException("接続先またはコピー内容が変わったため中止しました。");
                            Clipboard.SetFileDropList(new StringCollection { data, marker });
                            published = TransferReader.GetClipboardSequenceNumber();
                            temporary = scratch;
                            scratch = "";
                            activity.Detail = "送信元で提供中（受信側で完了を確認してください）";
                            status.Text = package.Name + "\n受信側で「受信・再開」を押してください。中止または閉じるまで提供します。";
                        }));
                    }
                    else
                    {
                        using (var reader = new TransferReader())
                        {
                            var package = reader.Package;
                            if (package.Zip != zip) throw new IOException("送信側と同じ方式を選んでください。");
                            var timer = Stopwatch.StartNew();
                            string saved = package.Receive(path, peer, reader.Read, Check, delegate(long bytes) {
                                if (timer.ElapsedMilliseconds < 200) return;
                                timer.Restart();
                                Report(package.Name + "\n" + bytes + " / " + package.Length + " B");
                            }, cap, Interacting);
                            savedSuccessfully = true;
                            Report("保存しました\n" + saved);
                        }
                    }
                }
                catch (Exception ex) { Report(stopped ? "中止しました。未完了のデータは .partial に残ります。" : ex.GetBaseException().Message); }
                finally
                {
                    if (scratch.Length != 0) try { Directory.Delete(scratch, true); } catch (Exception ex) { Report(ex.Message); }
                    Post(new Action(delegate {
                        mode.Enabled = limit.Enabled = true;
                        if (savedSuccessfully && !stopped && !closing) activity.ConfirmSaved();
                        if (temporary.Length == 0) Activity = null;
                        working = false;
                        UpdatePermissions();
                        cancel.Enabled = temporary.Length != 0;
                    }));
                }
            });
            thread.SetApartmentState(ApartmentState.STA);
            thread.IsBackground = true;
            thread.Start();
        }

        private void Report(string value)
        {
            Post(new Action(delegate {
                status.Text = value;
                if (Activity != null && working) Activity.Detail = value;
            }));
        }
    }
}
