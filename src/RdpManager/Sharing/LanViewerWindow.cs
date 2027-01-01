using System.Net.Security;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Authentication;
using System.Security.Cryptography;
using RdpManager.Core;
using RdpManager.Windows;

namespace RdpManager.Sharing;

internal static class LanMessages
{
    internal static string Explain(Exception error) => error switch
    {
        SocketException { SocketErrorCode: SocketError.AddressAlreadyInUse } => "受付用のポートが使用中です。別の共有が開いていないか確認してください。",
        SocketException { SocketErrorCode: SocketError.HostNotFound } => "接続先の PC 名を確認してください。",
        SocketException => "接続できません。共有元の受付状態、LAN アドレスとファイアウォールの設定を確認してください。",
        FormatException => error.Message,
        AuthenticationException or CryptographicException => "暗号化通信を確認できません。共有元で新しく受付を開始してください。",
        EndOfStreamException => "相手が接続を終了しました。",
        LanRtcException => error.Message,
        IOException => "相手との通信が途切れました。",
        OperationCanceledException => "相手から応答がないため接続を終了しました。",
        TimeoutException or InvalidOperationException or InvalidDataException => error.Message,
        ExternalException or ArgumentException or OutOfMemoryException => "画面を取得または表示できません。対象のモニターを確認してください。",
        _ => "共有を継続できません。接続元と共有元の状態を確認してください。"
    };
}

// Reconnection starts only on a new user request over the confirmed link.
internal sealed partial class LanViewerWindow : Form
{
    private readonly Profile _profile;
    private LanInvitation? _ticket;
    private LanRtcCode? _invite;
    private readonly LanRtcExchange? _exchange;
    private readonly CancellationTokenSource _end = new();
    private readonly Label _state = Ui.Label("接続しています…");
    private readonly Label _prompt = Ui.Label("");
    private readonly Button _endButton;
    private readonly Button _zoom = Ui.Button("1:1");
    private readonly Button _moveBar = Ui.Button("共有バーを移動");
    private readonly Label _pixels = Ui.Label("");
    private bool _sized, _displayControl;
    private readonly LanScreenView _view = new();
    internal event Action? PictureEngaged;
    internal bool RouteWindowsKey(Keys key, bool up) =>
        Sharing && !Finished && !IsDisposed && IsHandleCreated && NativeInput.GetForegroundWindow() == Handle &&
        _view.Focused && _view.RouteWindowsKey(key, up);
    private LanSession? _session;
    internal Profile Target => _profile;
    internal bool Sharing { get; private set; }
    internal bool Finished { get; private set; }
    internal event Action? Changed;

    internal LanViewerWindow(Profile profile, LanInvitation? ticket, bool webRtc = false, LanRtcCode? invite = null,
        Func<bool>? matchesTarget = null)
    {
        _matchesTarget = matchesTarget;
        _profile = profile;
        _ticket = ticket;
        _invite = invite;
        Text = WindowTitle.Create("LAN 画面共有　" + profile.Name);
        Icon = Ui.AppIcon;
        Font = Ui.Body;
        AutoScaleMode = AutoScaleMode.Dpi;
        ForeColor = Ui.Ink;
        BackColor = Ui.Canvas;
        ClientSize = new Size(980, 644);
        MinimumSize = new Size(480, 300);
        StartPosition = FormStartPosition.CenterScreen;
        _state.Font = Ui.Bold;
        _state.ForeColor = Ui.Accent;
        _state.AutoSize = false;
        _state.AutoEllipsis = true;
        _state.Dock = DockStyle.Fill;
        _state.TextAlign = ContentAlignment.MiddleLeft;
        _zoom.Visible = _moveBar.Visible = _pixels.Visible = false;
        _zoom.AccessibleName = "原寸と全体表示を切り替え";
        _zoom.Click += (_, _) =>
        {
            _view.OriginalSize = !_view.OriginalSize;
            if (_view.OriginalSize) FitWindowToFrame();
            UpdateScale();
        };
        _pixels.AccessibleName = "受信解像度と表示倍率";
        _moveBar.AccessibleName = "共有バーを移動";
        _moveBar.Click += (_, _) => _session?.RequestBarMove();
        _view.ClientSizeChanged += (_, _) => UpdateScale();
        ClientSizeChanged += (_, _) => UpdateScale();
        ResizeBegin += (_, _) => _sized = true;
        _endButton = Ui.Button("切断", (_, _) => DisconnectSharing());
        _endButton.Anchor = AnchorStyles.Right;
        _prompt.AutoSize = true;
        _prompt.Font = Ui.Bold;
        _prompt.BackColor = Ui.Sidebar;
        _prompt.ForeColor = Color.White;
        _prompt.UseMnemonic = false;
        _prompt.TextAlign = ContentAlignment.MiddleCenter;
        _prompt.MaximumSize = new Size(395, 0);
        _prompt.Anchor = AnchorStyles.None;
        _prompt.Margin = new Padding(20);
        var bar = new TableLayoutPanel { ColumnCount = 2, RowCount = 1, AutoSize = true,
            Padding = new Padding(12, 6, 1, 6), Dock = DockStyle.Fill, Margin = Padding.Empty };
        bar.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        bar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        bar.Controls.Add(_state, 0, 0);
        var actions = Ui.Row(_pixels, _zoom, _moveBar, _endButton);
        bar.Controls.Add(actions, 1, 0);
        var root = Ui.Vertical(SizeType.AutoSize, SizeType.Percent);
        root.Controls.Add(bar, 0, 0);
        var surface = Ui.Vertical(SizeType.Percent);
        surface.BackColor = Ui.Sidebar;
        surface.Controls.Add(MakeMessagePanel());
        _view.Visible = false;
        var stack = new Panel { Dock = DockStyle.Fill, Margin = Padding.Empty };
        stack.Controls.AddRange([_view, surface]);
        if (webRtc)
        {
            _exchange = new LanRtcExchange { Padding = new Padding(20), BackColor = Ui.Canvas };
            stack.Controls.Add(_exchange);
            _exchange.BringToFront();
        }
        _view.Send += input => _session?.Send(input);
        _view.Engaged += () => PictureEngaged?.Invoke();
        _view.ReturnFocus += () => _endButton.Focus();
        root.Controls.Add(stack, 0, 1);
        Controls.Add(root);
        Deactivate += (_, _) => _view.Release();
        Shown += StartOnce;
        async void StartOnce(object? sender, EventArgs args)
        {
            Shown -= StartOnce;
            await RunAsync();
        }
    }

    private async Task RunAsync()
    {
        CancellationToken cancel = _end.Token;
        try
        {
            LanInvitation? ticket = _ticket;
            _ticket = null;
            _prompt.Text = "共有元に接続しています…";
            using var channel = _exchange is null ? (Stream)await OpenAsync(ticket, cancel) : await OpenRtcAsync(_exchange, cancel);
            cancel.ThrowIfCancellationRequested();
            if (ticket is not null)
                _prompt.Text = "招待コードを確認しました。共有元の承認をお待ちください。";
            ticket = null;
            _state.Text = "共有元の承認待ち（60秒）";
            using var session = new LanSession(channel) { EnableReturn = true };
            _session = session;
            session.ReturnChanged += OnViewerReturnChanged;
            session.ReleaseInput += _view.Release;
            await session.ViewAsync((frame, control) =>
            {
                ShowPicture(frame, control, session.Paused);
            }, cancel);
        }
        catch (OperationCanceledException) when (!cancel.IsCancellationRequested && !IsDisposed && _session is null)
        {
            _prompt.Text = _exchange is null
                ? "共有元に時間内に接続できませんでした。受付状態、LAN アドレスとファイアウォールの受信設定を確認してください。"
                : "WebRTC で接続できませんでした。共有元の PC 名と LAN の状態を確認してください。";
        }
        catch (Exception ex) when (!IsDisposed && !cancel.IsCancellationRequested)
        {
            _prompt.Text = LanMessages.Explain(ex);
        }
        catch (Exception) when (cancel.IsCancellationRequested || IsDisposed) { }
        finally
        {
            Finished = true;
            Sharing = false;
            _session = null;
            if (!IsDisposed && !cancel.IsCancellationRequested)
            {
                _view.Clear();
                _view.Visible = false;
                _zoom.Visible = _moveBar.Visible = _pixels.Visible = false;
                _state.Text = "共有終了";
                _endButton.Text = "閉じる";
                _endButton.Enabled = true;
                _reconnect.Visible = false;
                ResetRestore();
                Changed?.Invoke();
                if (!Visible && !IsDisposed) EndReturn();
            }
        }
    }

    internal void ShowPicture(byte[] frame, bool control, bool paused)
    {
        bool first = !Sharing;
        Sharing = true;
        if (paused)
        {
            _view.Clear();
            _view.Visible = false;
            _zoom.Enabled = _moveBar.Enabled = false;
            _pixels.Visible = false;
            _state.Text = "映像と入力を一時停止中　接続は維持されています";
            _prompt.Text = "共有元の画面を待っています。\n最小化した RDP ウィンドウは元に戻してください。\nUAC の確認は共有元で行ってください。\n通常画面に戻ると自動で再開します。";
            OfferRestore();
        }
        else
        {
            _behind.Visible = _continueBehind.Visible = false;
            _minimized = null;
            _view.Display(frame, control);
            _prompt.Text = "";
            _zoom.Visible = _zoom.Enabled = true;
            _displayControl = control;
            _moveBar.Visible = _moveBar.Enabled = control && _session?.EnhancedHost != false;
            if (!_view.Visible)
            {
                _view.Visible = true;
                _view.BringToFront();
            }
            if (!_sized)
            {
                _sized = true;
                PerformLayout();
                FitWindowToFrame();
            }
            UpdateScale();
        }
        if (first) Changed?.Invoke();
    }

    private void UpdateScale()
    {
        if (!Sharing || _view.FrameSize.IsEmpty) return;
        Size frame = _view.FrameSize;
        int shown = _view.Picture.Width;
        _zoom.Text = _view.OriginalSize ? "全体表示" : "1:1";
        string scale = shown == frame.Width ? "1:1" : $"{(double)shown / frame.Width:P1}";
        _pixels.Text = $"{frame.Width} × {frame.Height}　{scale}";
        _zoom.AccessibleDescription = _pixels.Text;
        bool narrow = ClientSize.Width < LogicalToDeviceUnits(740);
        _pixels.Visible = !narrow;
        _moveBar.Text = narrow ? "バーを移動" : "共有バーを移動";
        _state.Text = (_session?.Blocked == true, _displayControl, narrow) switch
        {
            (true, _, true) => "閲覧のみ・入力制限",
            (true, _, _) => "閲覧のみ　Windows が入力を制限しました。共有元で確認してください。",
            (_, true, true) => "操作できます・F12 で戻る",
            (_, true, _) => "操作できます　画面をクリックして入力 • F12 で手元へ",
            (_, _, true) => "閲覧のみ",
            _ => "閲覧のみ　共有元で操作を許可できます"
        };
    }

    internal static Rectangle FrameWindowBounds(Rectangle current, Rectangle working, Size frame, Size chrome, Size minimum)
    {
        int w = Math.Min(working.Width, Math.Max(minimum.Width, frame.Width + chrome.Width));
        int h = Math.Min(working.Height, Math.Max(minimum.Height, frame.Height + chrome.Height));
        int x = Math.Clamp(current.X + (current.Width - w) / 2, working.Left, working.Right - w);
        int y = Math.Clamp(current.Y + (current.Height - h) / 2, working.Top, working.Bottom - h);
        return new Rectangle(x, y, w, h);
    }

    private void FitWindowToFrame()
    {
        if (WindowState != FormWindowState.Normal || _view.FrameSize.IsEmpty || _view.Width == 0) return;
        // The measured non-picture portion includes borders, toolbar, padding and current monitor DPI.
        Bounds = FrameWindowBounds(Bounds, Screen.FromControl(this).WorkingArea,
            _view.FrameSize, Size - _view.Size, MinimumSize);
    }

    private async Task<Stream> OpenRtcAsync(LanRtcExchange exchange, CancellationToken cancel)
    {
        var invite = _invite;
        _invite = null;
        var target = await LanRtcExchange.ResolveTargetAsync(_profile.Host, invite, cancel);
        var stream = await exchange.ConnectAsync(this, target, false, invite is not null, invite, status =>
        {
            _state.Text = status;
            _prompt.Text = "接続後に共有元と確認番号を照合してください。";
        }, cancel);
        _prompt.Text = $"確認番号　{exchange.Comparison}\n\nこの番号が共有元と一致することを確認してください。";
        return stream;
    }

    private async Task<SslStream> OpenAsync(LanInvitation? ticket, CancellationToken cancel)
    {
        if (ticket is null)
            return await LanInvitation.RequestAsync(_profile.Host, code =>
            {
                if (!cancel.IsCancellationRequested)
                    _prompt.Text = $"確認番号　{code}\n\nこの番号を共有元の人に伝えてください。";
            }, cancel);
        await ticket.CheckTargetAsync(_profile.Host, cancel);
        return await ticket.ConnectAsync(cancel);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && !_end.IsCancellationRequested)
        {
            _end.Cancel();
            _session?.Dispose();
            _ticket = null;
            _invite = null;
            _end.Dispose();
        }
        base.Dispose(disposing);
    }
}

internal sealed class LanScreenView : ScrollableControl
{
    private Bitmap? _frame;
    private bool _originalSize;
    internal Size FrameSize => _frame?.Size ?? Size.Empty;
    internal Rectangle Picture => PictureBounds(FrameSize, ClientSize, OriginalSize, AutoScrollPosition);
    [System.ComponentModel.DefaultValue(false)]
    internal bool OriginalSize
    {
        get => _originalSize;
        set
        {
            if (_originalSize == value) return;
            Release();
            _originalSize = value;
            AutoScrollPosition = Point.Empty;
            AutoScrollMinSize = value ? FrameSize : Size.Empty;
            AutoScroll = value;
            Invalidate();
        }
    }
    private bool _control;
    private bool _engaged;
    private long _lastMove;
    private readonly HashSet<MouseButtons> _pressed = [];
    private readonly HashSet<Keys> _windowsDown = [];
    internal event Action? Engaged;
    internal event Action<LanInput>? Send;
    internal event Action? ReturnFocus;

    internal LanScreenView()
    {
        Dock = DockStyle.Fill;
        BackColor = Ui.Sidebar;
        AccessibleName = "LAN 共有画面";
        SetStyle(ControlStyles.Selectable, true);
        DoubleBuffered = true;
        ResizeRedraw = true;
        ImeMode = ImeMode.Disable;
        TabStop = false;
    }

    internal void Display(byte[] jpeg, bool control)
    {
        var next = LanDesktop.Decode(jpeg);
        if (_control != control) Release();
        _control = control;
        _frame?.Dispose();
        _frame = next;
        if (_originalSize && AutoScrollMinSize != next.Size) AutoScrollMinSize = next.Size;
        Invalidate();
    }

    internal void Clear()
    {
        Release();
        _control = false;
        _frame?.Dispose();
        _frame = null;
        Invalidate();
    }

    internal static Rectangle PictureBounds(Size source, Size client, bool original = false, Point scroll = default)
    {
        if (source.IsEmpty || client.IsEmpty) return Rectangle.Empty;
        Size fit = original || source.Width <= client.Width && source.Height <= client.Height
            ? source : LanDesktop.Fit(source, client);
        return new Rectangle(fit.Width > client.Width ? scroll.X : (client.Width - fit.Width) / 2,
            fit.Height > client.Height ? scroll.Y : (client.Height - fit.Height) / 2, fit.Width, fit.Height);
    }

    protected override void OnScroll(ScrollEventArgs se)
    {
        base.OnScroll(se);
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        if (_frame is null) return;
        var destination = Picture;
        if (destination.Size == _frame.Size)
            e.Graphics.DrawImageUnscaled(_frame, destination.Location);
        else if (!destination.IsEmpty)
        {
            e.Graphics.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
            e.Graphics.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.Half;
            e.Graphics.DrawImage(_frame, destination);
        }
    }

    internal void Release()
    {
        _engaged = false;
        _pressed.Clear();
        _windowsDown.Clear();
        if (Capture) Capture = false;
        if (_control) Send?.Invoke(new(LanEvent.Release));
    }

    private bool Pointer(LanEvent kind, Point point, int value = 0)
    {
        if (!_control || _frame is null || !Focused || (kind != LanEvent.Down && !_engaged)) return false;
        var rect = Picture;
        if (!rect.Contains(point)) return false;
        Send?.Invoke(new(kind, value, (ushort)LanDesktop.Normalize(point.X - rect.Left, rect.Width),
            (ushort)LanDesktop.Normalize(point.Y - rect.Top, rect.Height)));
        return true;
    }

    private static int ButtonId(MouseButtons button) =>
        button switch { MouseButtons.Left => 0, MouseButtons.Middle => 1, MouseButtons.Right => 2, _ => -1 };

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (!_control || ButtonId(e.Button) < 0) return;
        Focus();
        if (Pointer(LanEvent.Down, e.Location, ButtonId(e.Button)))
        {
            bool first = !_engaged;
            _engaged = true;
            _pressed.Add(e.Button);
            if (first) Engaged?.Invoke();
        }
        else Release();
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (Environment.TickCount64 - _lastMove < 16) return;
        _lastMove = Environment.TickCount64;
        Pointer(LanEvent.Move, e.Location);
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        if (_pressed.Remove(e.Button) && !Pointer(LanEvent.Up, e.Location, ButtonId(e.Button))) Release();
        base.OnMouseUp(e);
    }

    protected override void OnMouseWheel(MouseEventArgs e)
    {
        if (!Pointer(LanEvent.Wheel, e.Location, e.Delta)) base.OnMouseWheel(e);
    }

    protected override void OnLostFocus(EventArgs e) { Release(); base.OnLostFocus(e); }
    protected override void OnMouseCaptureChanged(EventArgs e)
    {
        if (!Capture && _pressed.Count != 0) Release();
        base.OnMouseCaptureChanged(e);
    }

    internal bool RouteWindowsKey(Keys key, bool up)
    {
        if (!_control || !_engaged || Send is null || key is not (Keys.LWin or Keys.RWin)) return false;
        if (up)
        {
            if (!_windowsDown.Remove(key)) return false;
        }
        else
        {
            if (_windowsDown.Contains(key)) return true;
            if (NativeInput.KeyWasAlreadyDown(key)) return false;
            _windowsDown.Add(key);
        }
        Send(new(up ? LanEvent.KeyUp : LanEvent.KeyDown, key == Keys.LWin ? 0xe05b : 0xe05c));
        return true;
    }

    private bool KeyMessage(ref Message m)
    {
        if (!_control || !_engaged || !Focused || m.Msg is not (0x100 or 0x101 or 0x104 or 0x105)) return false;
        var key = (Keys)(int)m.WParam;
        bool up = m.Msg is 0x101 or 0x105;
        if (key == Keys.F12)
        {
            if (!up) { Release(); ReturnFocus?.Invoke(); }
            return true;
        }
        // A Win key held before entry belongs to the local PC. Only the
        // foreground hook may claim a new Win press, never relay it twice.
        if (key is Keys.LWin or Keys.RWin) return _windowsDown.Contains(key);
        int scan = NativeInput.KeyMessageScan(key, unchecked((int)m.LParam));
        if (scan != 0) Send?.Invoke(new(up ? LanEvent.KeyUp : LanEvent.KeyDown, scan));
        return true;
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData) =>
        KeyMessage(ref msg) || base.ProcessCmdKey(ref msg, keyData);

    protected override void WndProc(ref Message m)
    {
        if (!KeyMessage(ref m)) base.WndProc(ref m);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _frame?.Dispose();
        base.Dispose(disposing);
    }
}
