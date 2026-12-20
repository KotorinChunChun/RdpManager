using System.Buffers.Binary;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32;
using RdpManager.Core;
using RdpManager.Windows;

namespace RdpManager.RemoteDesktop;

internal enum DualMonitorLayout { Both, Left, Right }
internal sealed record FullScreenOutput(Rectangle Bounds, int[] Sources);

internal sealed class DualMonitorView : Control
{
    private readonly CancellationTokenSource _stop = new();
    private readonly Bitmap _frame;
    private readonly EmbeddedMonitorLayout _monitors;
    private Process? _process;
    private bool _hasFrame;
    private RdpConnectionProgress? _connectionProgress;
    private bool _firstPaintReported;
    private bool _closing;
    private int[]? _selectedScreens;
    private FullScreenOutput[]? _outputs;
    private int[] _reservedHeights = [];
    private int _lastOutput;
    private bool _shrink = true;
    private bool _enlarge;
    private readonly List<Viewport> _viewports = [];

    internal DualMonitorView(Size monitorSize) : this(EmbeddedMonitorLayout.Legacy(monitorSize)) { }

    internal DualMonitorView(EmbeddedMonitorLayout monitors, ClipboardMode clipboardMode = ClipboardMode.Off,
        IClipboardDataSource? systemClipboard = null, string? clipboardDirectory = null)
    {
        _monitors = monitors;
        if (clipboardMode != ClipboardMode.Off)
        {
            try { NativeClipboard = new DualMonitorClipboard(clipboardMode, SendClipboardPacket, systemClipboard, clipboardDirectory); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            { ClipboardUnavailableReason = "クリップボード転送用のフォルダーを作成できません。"; }
        }
        _frame = new Bitmap(monitors.Frame.Width, monitors.Frame.Height, PixelFormat.Format32bppRgb);
        Dock = DockStyle.Fill;
        AccessibleName = "リモートの複数画面";
        TabStop = false;
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
            ControlStyles.OptimizedDoubleBuffer | ControlStyles.Selectable, true);
    }

    internal EmbeddedMonitorLayout MonitorLayout => _monitors;
    internal DualMonitorClipboard? NativeClipboard { get; }
    internal string? ClipboardUnavailableReason { get; }
    internal Size DisplayedSize => Source.Size;
    internal bool HasRecordingFrame => _hasFrame;
    internal bool? RecordingAudioAvailability { get; private set; }
    internal bool CanRecordRemoteAudio => RecordingAudioAvailability == true;
    internal event Action<byte[]>? RecordingAudio;
    internal void EnableRecordingAudio(bool enabled) => Send('A', 0, down: enabled);

    internal void SetLayout(DualMonitorLayout layout) => SelectMonitor((int)layout - 1);

    internal void SelectMonitor(int index) => SelectMonitors(index < 0 ? null : [index]);

    internal void SelectMonitors(int[]? indices)
    {
        if (indices is not null && (indices.Length == 0 || indices.Any(index => (uint)index >= _monitors.Monitors.Length)))
            throw new ArgumentOutOfRangeException(nameof(indices));
        _selectedScreens = indices;
        _lastOutput = 0;
        ArrangeViewports();
    }

    internal void SetOutputs(FullScreenOutput[]? outputs, int reservedHeight) =>
        SetOutputReservations(outputs, outputs?.Select((_, index) => index == 0 ? reservedHeight : 0).ToArray() ?? []);

    internal void SetOutputReservations(FullScreenOutput[]? outputs, int[] reservedHeights)
    {
        if (_outputs == outputs && _reservedHeights.SequenceEqual(reservedHeights))
            return;
        _outputs = outputs;
        _reservedHeights = reservedHeights;
        _lastOutput = 0;
        ArrangeViewports();
    }

    internal void SetScaling(bool shrink, bool enlarge)
    {
        if (_shrink == shrink && _enlarge == enlarge)
            return;
        _shrink = shrink;
        _enlarge = enlarge;
        ArrangeViewports();
    }

    internal string DisplayedScreenLabel => "画面 " +
        (_selectedScreens is null ? string.Join("・", Enumerable.Range(1, _monitors.Monitors.Length)) :
            string.Join("・", _selectedScreens.Select(index => index + 1)));

    internal Bitmap CopyDisplayedFrame() => CopyShareFrame(Source, SelectedSources);

    internal Bitmap CopyShareFrame(Rectangle source, IReadOnlyList<Rectangle> monitors)
    {
        if (monitors.Count == 1)
            return _frame.Clone(source, PixelFormat.Format32bppRgb);
        var bitmap = new Bitmap(source.Width, source.Height, PixelFormat.Format32bppRgb);
        using Graphics graphics = Graphics.FromImage(bitmap);
        graphics.Clear(Color.Black);
        foreach (Rectangle monitor in monitors)
        {
            Rectangle destination = monitor;
            destination.Offset(-source.X, -source.Y);
            graphics.DrawImage(_frame, destination, monitor, GraphicsUnit.Pixel);
        }
        return bitmap;
    }

    internal void SendSharedInput(char action, int x, int y, int button, bool down) => Send(action, x, y, button, down);

    internal void SendShortcut(RemoteShortcut shortcut) => SendShortcut(RdpView.ShortcutChord(shortcut));

    internal void SendShortcut(KeyboardScan[] chord)
    {
        foreach (var key in chord)
            Send('K', RdpScanCode(key.ScanCode), down: true);
        for (int index = chord.Length - 1; index >= 0; index--)
            Send('K', RdpScanCode(chord[index].ScanCode), down: false);
    }

    private static int RdpScanCode(int scan) => (scan & 0x100) == 0 ? scan : (scan & 0xff) | 0xe000;

    internal Bitmap CopyRecordingFrame(int screen, bool pointer) =>
        CopyRecordingFrame(screen, pointer && Focused ? RecordingPointer(PointToClient(Cursor.Position)) : null);

    internal Bitmap CopyRecordingFrame(int screen, Point? pointer)
    {
        Rectangle source = _monitors.Source(screen);
        Bitmap image = _frame.Clone(source, PixelFormat.Format32bppRgb);
        if (pointer is Point point && source.Contains(point))
        {
            using Graphics graphics = Graphics.FromImage(image);
            Cursors.Default.Draw(graphics, new Rectangle(point.X - source.X, point.Y - source.Y, 32, 32));
        }
        return image;
    }

    internal Point? RecordingPointer(Point local)
    {
        foreach (var (remote, target, clip) in Projections())
            if (target.Contains(local) && clip.Contains(local))
                return new Point(remote.X + (local.X - target.X) * remote.Width / target.Width,
                    remote.Y + (local.Y - target.Y) * remote.Height / target.Height);
        return null;
    }

    internal static string Executable => Path.Combine(AppContext.BaseDirectory, "RdpManager.DualMonitor.exe");

    internal static byte[] FindTrustedCertificate(Profile profile)
    {
        using var servers = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Terminal Server Client\Servers");
        // For the default port Windows may store the pin under the server name by itself.
        using var target = servers?.OpenSubKey(profile.Address) ??
            (profile.Port == 3389 ? servers?.OpenSubKey(profile.Host) : null);
        return target?.GetValue("CertHash") is byte[] { Length: 32 } pin ? pin :
            throw new InvalidOperationException("接続先の証明書を確認できません。「公式RDPで開く」で接続先の証明書を確認してください。");
    }

    internal async Task<RdpDisconnectInfo?> RunAsync(Profile profile, byte[] pin, byte[] password, Action connected,
        SessionOptions? options = null, Action<string>? connectionDiagnostic = null)
    {
        var progress = _connectionProgress = new(connectionDiagnostic);
        CancellationToken stopped = _stop.Token;
        try
        {
            var start = new ProcessStartInfo(Executable)
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true,
                RedirectStandardOutput = true, RedirectStandardError = true
            };
            if (NativeClipboard is { } clipboard)
                start.Environment["RDPMANAGER_CLIPBOARD_DIRECTORY"] = clipboard.DirectoryPath;
            start.Environment["RDPMANAGER_AUDIO_PLAYBACK"] = AudioDeviceArgument(options?.Speaker);
            start.Environment["RDPMANAGER_AUDIO_MICROPHONE"] = AudioDeviceArgument(options?.Microphone);
            start.Environment["RDPMANAGER_KEYBOARD"] = NativeInput.KeyboardDescription();
            start.Environment["RDPMANAGER_CONNECTION_DIAGNOSTICS"] = "1";
            foreach (string value in new[] { profile.Address, profile.UserName, Convert.ToHexString(pin) })
                start.ArgumentList.Add(value);
            if (_monitors.PrimaryIndex == 0 && _monitors.Displays is null && _monitors.Monitors is [var first, var second] && first.Size == second.Size &&
                second.Location == new Point(first.Width, 0))
            {
                start.ArgumentList.Add(FormattableString.Invariant($"{_monitors.Monitors[0].Width}"));
                start.ArgumentList.Add(FormattableString.Invariant($"{_monitors.Monitors[0].Height}"));
            }
            else
                foreach (Rectangle monitor in _monitors.TransportMonitors())
                    start.ArgumentList.Add(FormattableString.Invariant($"{monitor.X},{monitor.Y},{monitor.Width},{monitor.Height}"));
            _process = Process.Start(start) ?? throw new InvalidOperationException("複数画面の接続を起動できません。");
            _process.ErrorDataReceived += (_, args) => progress.Receive(args.Data);
            _process.BeginErrorReadLine();
            WritePassword(_process.StandardInput.BaseStream, password);
            return await ReadFramesAsync(_process.StandardOutput.BaseStream, connected, stopped);
        }
        catch (OperationCanceledException) when (stopped.IsCancellationRequested)
        {
            return null;
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or Win32Exception)
        {
            return stopped.IsCancellationRequested ? null : new(516, 0, ex.Message);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(password);
        }
    }

    internal static string AudioDeviceArgument(AudioChoice? choice) => choice?.Id switch
    {
        null or "none" => "none",
        "default" => "default",
        "remote" => "remote",
        _ => $"wasapi:{choice.Id}"
    };

    private static void WritePassword(Stream pipe, byte[] password)
    {
        Span<byte> size = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(size, password.Length);
        pipe.Write(size);
        pipe.Write(password);
        pipe.Flush();
        CryptographicOperations.ZeroMemory(password);
    }

    private async Task<RdpDisconnectInfo> ReadFramesAsync(Stream pipe, Action connected, CancellationToken stopped)
    {
        int stride = _frame.Width * 4;
        var image = new byte[stride * _frame.Height];
        var code = new byte[1];
        var audioHeader = new byte[4];
        using var firstFrameTimeout = CancellationTokenSource.CreateLinkedTokenSource(stopped);
        firstFrameTimeout.CancelAfter(TimeSpan.FromSeconds(40));
        try
        {
            while (!stopped.IsCancellationRequested)
            {
                CancellationToken read = _hasFrame ? stopped : firstFrameTimeout.Token;
                await pipe.ReadExactlyAsync(code, read);
                switch (code[0])
                {
                    case (byte)'I':
                        await pipe.ReadExactlyAsync(image, read);
                        stopped.ThrowIfCancellationRequested();
                        BitmapData pixels = _frame.LockBits(new Rectangle(Point.Empty, _frame.Size),
                            ImageLockMode.WriteOnly, PixelFormat.Format32bppRgb);
                        try { Marshal.Copy(image, 0, pixels.Scan0, image.Length); }
                        finally { _frame.UnlockBits(pixels); }
                        if (!_hasFrame)
                        {
                            _hasFrame = true;
                            _connectionProgress?.Observe("frame-buffered");
                            connected();
                            if (IsHandleCreated)
                                BeginInvoke(SynchronizeLockKeys);
                        }
                        Invalidate();
                        break;
                    case (byte)'C':
                        await pipe.ReadExactlyAsync(code, read);
                        RecordingAudioAvailability = code[0] == 1;
                        break;
                    case (byte)'A':
                        await pipe.ReadExactlyAsync(audioHeader, read);
                        int length = BinaryPrimitives.ReadInt32LittleEndian(audioHeader);
                        if (length is <= 0 or > 262144 || length % 4 != 0)
                            return new(2055, 0, "RDP再生音のパケット長が無効です。");
                        var audio = new byte[length];
                        await pipe.ReadExactlyAsync(audio, read);
                        RecordingAudio?.Invoke(audio);
                        break;
                    case (byte)'P':
                        await pipe.ReadExactlyAsync(audioHeader, read);
                        int clipboardSize = BinaryPrimitives.ReadInt32LittleEndian(audioHeader);
                        if (clipboardSize is <= 0 or > 384 * 1024)
                            return new(0, 0, "クリップボードの通知サイズが無効です。");
                        var clipboardPacket = new byte[clipboardSize];
                        await pipe.ReadExactlyAsync(clipboardPacket, read);
                        NativeClipboard?.Receive(clipboardPacket);
                        break;
                    case (byte)'D':
                        return new(2, 0, null);
                    case (byte)'T':
                        return new(1798, 0, "Windowsに保存された証明書と一致しません。");
                    case (byte)'N':
                        return new(516, 0, "接続先とのネットワーク接続を確立できません。");
                    case (byte)'L':
                        return new(0, 0, $"リモートのWindowsが指定した{MonitorLayout.Monitors.Length}画面の構成を受け付けませんでした。" +
                            "接続先のポリシー（最大モニター数・最大解像度）で制限されている可能性があります。" +
                            "「元の設定で再接続」で直前の画面構成に戻せます。");
                    case (byte)'R':
                        return new(3, 0x1a, null);
                    case (byte)'K':
                        return new(RdpDisconnectInfo.LockedNtStatus, 0, null);
                    case (byte)'Q':
                        return new(2055, 0, "資格情報が拒否されました。", LogonUnconfirmed: true);
                    case (byte)'E':
                        if (_hasFrame)
                            return new(772, 0, "複数画面の接続が中断されました。");
                        string interruptedAt = _connectionProgress?.DescribeWait(_monitors.Monitors.Length > 1) ?? "初回の画面表示";
                        return new(0, 0, $"{interruptedAt}を待っている間に接続が中断されました。");
                    default:
                        return new(0, 0, "複数画面の接続で未対応の応答を受信しました。");
                }
            }
        }
        catch (OperationCanceledException) when (!stopped.IsCancellationRequested)
        {
            string wait = _connectionProgress?.DescribeWait(MonitorLayout.Monitors.Length > 1) ?? "最初の画面表示";
            _connectionProgress?.Observe("first-frame-timeout");
            return new(264, 0, $"指定した{MonitorLayout.Monitors.Length}画面で{wait}を待っている間に時間切れになりました。別の画面数や解像度で接続するか、「元の設定で再接続」を選んでください。");
        }
        return new(1, 0, null);
    }

    private Rectangle[] SelectedSources => (_selectedScreens ?? Enumerable.Range(0, _monitors.Monitors.Length))
        .Select(_monitors.Source).ToArray();

    private Rectangle Source => _selectedScreens is null ? _monitors.Source(-1) : DesktopMonitorMap.BoundsOf(SelectedSources);

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        ArrangeViewports();
    }

    private void ArrangeViewports()
    {
        if (_monitors is null || IsDisposed || Disposing)
            return;
        int count = _outputs?.Length ?? 1;
        while (_viewports.Count < count)
            _viewports.Add(new Viewport(this));
        while (_viewports.Count > count)
        {
            _viewports[^1].Dispose();
            _viewports.RemoveAt(_viewports.Count - 1);
        }
        for (int index = 0; index < count; index++)
        {
            FullScreenOutput? output = _outputs?[index];
            Rectangle area = output is null ? ClientRectangle : RectangleToClient(output.Bounds);
            int reserve = output is null ? 0 : Math.Min(_reservedHeights[index], area.Height);
            area.Y += reserve;
            area.Height -= reserve;
            Rectangle[] sources = output is null ? SelectedSources : output.Sources.Select(_monitors.Source).ToArray();
            var combined = DesktopMonitorMap.BoundsOf(sources);
            double scale = Math.Min(area.Width / (double)combined.Width, area.Height / (double)combined.Height);
            bool fit = scale < 1 ? _shrink || reserve > 0 : _enlarge;
            var size = fit ? new Size((int)Math.Round(combined.Width * scale), (int)Math.Round(combined.Height * scale)) : combined.Size;
            _viewports[index].Arrange(area, sources, combined, size);
        }
        Invalidate();
    }

    internal IEnumerable<(Rectangle Source, Rectangle Destination, Rectangle Clip)> Projections()
    {
        foreach (Viewport viewport in _viewports)
        foreach (Rectangle source in viewport.Sources)
        {
            Rectangle target = viewport.Destination;
            Rectangle combined = viewport.Combined;
            int X(int x) => target.Left + (int)Math.Round((x - combined.Left) * (double)target.Width / combined.Width);
            int Y(int y) => target.Top + (int)Math.Round((y - combined.Top) * (double)target.Height / combined.Height);
            yield return (source, Rectangle.FromLTRB(X(source.Left), Y(source.Top), X(source.Right), Y(source.Bottom)), viewport.Clip);
        }
    }

    private sealed class Viewport : IDisposable
    {
        private readonly HScrollBar _horizontal = new() { Visible = false, TabStop = false };
        private readonly VScrollBar _vertical = new() { Visible = false, TabStop = false };
        private Size _size;

        internal Rectangle[] Sources { get; private set; } = [];
        internal Rectangle Combined { get; private set; }
        internal Rectangle Clip { get; private set; }
        internal Rectangle Destination => new(
            Clip.X + Math.Max(0, (Clip.Width - _size.Width) / 2) - _horizontal.Value,
            Clip.Y + Math.Max(0, (Clip.Height - _size.Height) / 2) - _vertical.Value, _size.Width, _size.Height);

        internal Viewport(Control host)
        {
            _horizontal.ValueChanged += (_, _) => host.Invalidate(Clip);
            _vertical.ValueChanged += (_, _) => host.Invalidate(Clip);
            host.Controls.AddRange([_horizontal, _vertical]);
        }

        internal void Arrange(Rectangle area, Rectangle[] sources, Rectangle combined, Size size)
        {
            if (!Sources.SequenceEqual(sources))
                _horizontal.Value = _vertical.Value = 0;
            Sources = sources;
            Combined = combined;
            _size = size;
            int barWidth = Math.Min(area.Width, SystemInformation.VerticalScrollBarWidth);
            int barHeight = Math.Min(area.Height, SystemInformation.HorizontalScrollBarHeight);
            bool horizontal = size.Width > area.Width;
            bool vertical = size.Height > area.Height;
            horizontal |= vertical && size.Width > area.Width - barWidth;
            vertical |= horizontal && size.Height > area.Height - barHeight;
            Clip = new Rectangle(area.X, area.Y, area.Width - (vertical ? barWidth : 0), area.Height - (horizontal ? barHeight : 0));
            ArrangeBar(_horizontal, horizontal && Clip.Width > 0, size.Width, Clip.Width,
                new Rectangle(Clip.X, Clip.Bottom, Clip.Width, barHeight));
            ArrangeBar(_vertical, vertical && Clip.Height > 0, size.Height, Clip.Height,
                new Rectangle(Clip.Right, Clip.Y, barWidth, Clip.Height));
        }

        private static void ArrangeBar(ScrollBar bar, bool visible, int content, int viewport, Rectangle bounds)
        {
            bar.Maximum = Math.Max(0, content - 1);
            bar.LargeChange = Math.Max(1, viewport);
            bar.Value = visible ? Math.Min(bar.Value, Math.Max(0, content - viewport)) : 0;
            bar.Bounds = bounds;
            bar.Visible = visible;
        }

        public void Dispose()
        {
            _horizontal.Dispose();
            _vertical.Dispose();
        }
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        if (!_hasFrame)
            return;
        e.Graphics.InterpolationMode = InterpolationMode.NearestNeighbor;
        e.Graphics.PixelOffsetMode = PixelOffsetMode.Half;
        foreach (var projection in Projections())
        {
            if (!projection.Destination.IntersectsWith(projection.Clip))
                continue;
            GraphicsState state = e.Graphics.Save();
            e.Graphics.SetClip(projection.Clip, CombineMode.Intersect);
            e.Graphics.DrawImage(_frame, projection.Destination, projection.Source, GraphicsUnit.Pixel);
            e.Graphics.Restore(state);
            if (!_firstPaintReported)
            {
                _firstPaintReported = true;
                _connectionProgress?.Observe("first-view-paint");
            }
        }
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        if (!_hasFrame || !Projections().Any(item => item.Clip.Contains(e.Location) && item.Destination.Contains(e.Location)) ||
            !Focused && e.Button != MouseButtons.Left)
            return;
        Focus();
        Pointer(e, 'B', down: true);
    }

    protected override void OnMouseUp(MouseEventArgs e) => Pointer(e, 'B', down: false, clamp: Focused);

    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (Focused)
            Pointer(e, 'M', clamp: Capture);
    }

    protected override void OnMouseWheel(MouseEventArgs e)
    {
        if (Focused)
            Pointer(e, 'W', down: e.Delta > 0);
    }

    private void Pointer(MouseEventArgs e, char kind, bool down = false, bool clamp = false)
    {
        var projections = Projections().ToArray();
        int index = Array.FindIndex(projections, item => item.Clip.Contains(e.Location) && item.Destination.Contains(e.Location));
        if (index < 0 && !clamp || projections.Length == 0)
            return;
        if (index >= 0) _lastOutput = index;
        var (source, target, _) = projections[Math.Min(_lastOutput, projections.Length - 1)];
        if (target.Width == 0 || target.Height == 0)
            return;
        int x = source.Left + Math.Clamp((e.X - target.X) * source.Width / target.Width, 0, source.Width - 1);
        int y = source.Top + Math.Clamp((e.Y - target.Y) * source.Height / target.Height, 0, source.Height - 1);
        int button = e.Button switch
        {
            MouseButtons.Middle => 1, MouseButtons.Right => 2,
            MouseButtons.XButton1 => 3, MouseButtons.XButton2 => 4, _ => 0
        };
        Send(kind, x, y, button, down);
    }

    private readonly Queue<(int Scan, bool Released)> _keyboardInput = new();
    private bool _keyboardDispatchPending;

    internal bool QueueKeyboardInput(int scan, bool released)
    {
        if (!_hasFrame || _closing || _process is null || !IsHandleCreated || !Focused)
            return false;
        _keyboardInput.Enqueue((scan, released));
        if (!_keyboardDispatchPending)
        {
            _keyboardDispatchPending = true;
            BeginInvoke(SendQueuedKeyboardInput);
        }
        return true;
    }

    private void SendQueuedKeyboardInput()
    {
        _keyboardDispatchPending = false;
        while (_keyboardInput.TryDequeue(out var key))
            Send('K', key.Scan, down: !key.Released);
    }

    protected override bool IsInputKey(Keys keyData) => true;

    protected override void WndProc(ref Message message)
    {
        if (Focused && message.Msg is 0x100 or 0x101 or 0x104 or 0x105)
        {
            int scan = NativeInput.KeyMessageScan((Keys)(int)message.WParam, unchecked((int)message.LParam.ToInt64()));
            if (scan != 0)
                Send('K', scan, down: message.Msg is 0x100 or 0x104);
            return;
        }
        base.WndProc(ref message);
    }

    protected override void OnGotFocus(EventArgs e)
    {
        base.OnGotFocus(e);
        SynchronizeLockKeys();
    }

    // Align NumLock, CapsLock, ScrollLock and Kana lock with the local PC, as the Windows RDP client does.
    private void SynchronizeLockKeys() => Send('S', button: NativeInput.LockKeyFlags());

    protected override void OnLostFocus(EventArgs e)
    {
        _keyboardInput.Clear();
        Send('R');
        base.OnLostFocus(e);
    }

    private void Send(char action, int x = 0, int y = 0, int button = 0, bool down = false)
    {
        if (!_hasFrame || _closing || _process is null)
            return;
        Span<byte> message = [(byte)action, (byte)x, (byte)(x >> 8), (byte)y, (byte)(y >> 8), (byte)button, down ? (byte)1 : (byte)0];
        try
        {
            Stream pipe = _process.StandardInput.BaseStream;
            pipe.Write(message);
            pipe.Flush();
        }
        catch (IOException) { }
        catch (InvalidOperationException) { }
    }

    private bool SendClipboardPacket(byte[] payload)
    {
        if (_closing || _process is null || payload.Length > 2 * 1024 * 1024)
            return false;
        var frame = new byte[7 + payload.Length];
        frame[0] = (byte)'P';
        BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(1), payload.Length);
        payload.CopyTo(frame, 7);
        try
        {
            Stream pipe = _process.StandardInput.BaseStream;
            pipe.Write(frame);
            pipe.Flush();
            return true;
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException) { return false; }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && !_closing)
        {
            NativeClipboard?.Dispose();
            _closing = true;
            _stop.Cancel();
            if (_process is not null)
            {
                try
                {
                    _process.StandardInput.Close();
                    if (!_process.WaitForExit(250))
                        _process.Kill();
                }
                catch (IOException) { }
                catch (InvalidOperationException) { }
                catch (Win32Exception) { }
                finally { _process.Dispose(); }
            }
            _stop.Dispose();
            _frame.Dispose();
        }
        base.Dispose(disposing);
    }
}

internal sealed class DualMonitorPasswordDialog : EditorForm
{
    private readonly TextBox _password = new() { UseSystemPasswordChar = true, MaxLength = 512, ShortcutsEnabled = false };
    private readonly CheckBox _savePassword = new() { Text = "この接続先のパスワードを保存する", AutoSize = true };
    internal byte[] PasswordBytes { get; private set; } = [];
    internal bool SavePassword => _savePassword.Checked;

    private readonly TextBox? _account;
    internal string Account { get; private set; }

    internal DualMonitorPasswordDialog(Profile profile, string? notice = null, bool allowSaving = true, bool editAccount = false)
        : base(editAccount ? "接続先の資格情報" : allowSaving ? "複数画面接続の資格情報" : "再接続の資格情報", "接続")
    {
        Account = profile.UserName;
        AddField("接続先", Ui.Label(editAccount ? $"{profile.Name}\n{profile.Address}" : profile.Name));
        if (editAccount)
            _account = new TextBox { Text = profile.UserName, AccessibleName = "ユーザー名" };
        AddField("ユーザー名", (Control?)_account ?? Ui.Label(profile.UserName));
        AddField("パスワード", _password);
        if (allowSaving)
            AddField("", _savePassword);
        else
            Disposed += (_, _) => _savePassword.Dispose();
        if (notice is not null)
            ShowError(notice);
        Shown += (_, _) => (string.IsNullOrWhiteSpace(Account) ? _account ?? _password : _password).Focus();
    }

    protected override void ReadValues()
    {
        string account = _account?.Text.Trim() ?? Account;
        if (string.IsNullOrWhiteSpace(account) || account.Any(char.IsControl) ||
            account.StartsWith('\\') || account.EndsWith('\\'))
            throw new InvalidDataException("有効なユーザー名を入力してください。");
        if (_password.TextLength == 0)
            throw new InvalidDataException("パスワードを入力してください。");
        Account = account;
        PasswordBytes = Encoding.UTF8.GetBytes(_password.Text);
        _password.Clear();
    }
}
