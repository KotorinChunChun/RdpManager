using System.Buffers.Binary;
using System.Diagnostics;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using RdpManager;

internal sealed class MonitorProbeForm : Form
{
    private const int ScreenWidth = 800;
    private const int ScreenHeight = 600;
    private const int DesktopWidth = ScreenWidth * 2;
    private static readonly Color LeftColor = Color.FromArgb(0x14, 0x68, 0x70);
    private static readonly Color RightColor = Color.FromArgb(0x92, 0x36, 0x7b);

    private readonly Process process;
    private readonly bool check;
    private readonly Canvas canvas = new() { Dock = DockStyle.Fill, BackColor = Ui.Sidebar };
    private readonly Button[] modes = [Ui.Button("左右表示"), Ui.Button("左画面"), Ui.Button("右画面")];
    private readonly Label status = Ui.Label("試験用のRDPセッションに接続中…");
    private readonly CancellationTokenSource cancellation = new();
    private readonly TaskCompletionSource<Point> firstClick = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource<Point> secondClick = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Bitmap? frame;
    private bool hasBothScreens;
    private int connections;
    private int remoteMonitors;
    private int mode;
    private int clicks;
    private bool startedCheck;
    private int exitCode = 1;

    private MonitorProbeForm(Process process, bool check)
    {
        this.process = process;
        this.check = check;
        Text = WindowTitle.Create("[検証用] 1枚でRDPの2画面を表示");
        Icon = Ui.AppIcon;
        ClientSize = new Size(1000, 520);
        MinimumSize = new Size(490, 240);
        StartPosition = FormStartPosition.CenterScreen;
        BackColor = Ui.Canvas;
        var toolbar = Ui.Row(modes.Cast<Control>().Append(status).ToArray());
        toolbar.Padding = new Padding(6);
        status.Margin = new Padding(8, 0, 0, 0);
        var layout = Ui.Vertical(SizeType.AutoSize, SizeType.Percent);
        layout.Controls.Add(toolbar, 0, 0);
        layout.Controls.Add(canvas, 0, 1);
        Controls.Add(layout);
        for (int i = 0; i < modes.Length; i++)
        {
            int view = i;
            modes[i].Click += (_, _) => SetMode(view);
        }
        SetMode(0);
        canvas.Paint += (_, e) => DrawRemote(e.Graphics);
        canvas.MouseClick += (_, e) =>
        {
            if (e.Button == MouseButtons.Left)
                SendClick(e.Location);
        };
        Shown += async (_, _) =>
        {
            _ = WatchConnectionStartup();
            await ReadSession();
        };
        FormClosed += (_, _) => cancellation.Cancel();
    }

    public static int Run(string path, bool check)
    {
        using var child = new Process
        {
            StartInfo = new ProcessStartInfo(Path.GetFullPath(path))
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            }
        };
        child.Start();
        Task<string> errors = child.StandardError.ReadToEndAsync();
        using var form = new MonitorProbeForm(child, check);
        Application.Run(form);
        child.StandardInput.Close();
        if (!child.WaitForExit(3000))
        {
            child.Kill();
            child.WaitForExit();
        }
        Console.Write(errors.GetAwaiter().GetResult());
        return child.ExitCode == 0 ? form.exitCode : 1;
    }

    private void SetMode(int value)
    {
        mode = value;
        for (int i = 0; i < modes.Length; i++)
        {
            modes[i].BackColor = i == mode ? Ui.Accent : Color.White;
            modes[i].ForeColor = i == mode ? Color.White : Ui.Ink;
        }
        canvas.Invalidate();
    }

    private Rectangle Source => mode switch
    {
        1 => new Rectangle(0, 0, ScreenWidth, ScreenHeight),
        2 => new Rectangle(ScreenWidth, 0, ScreenWidth, ScreenHeight),
        _ => new Rectangle(0, 0, DesktopWidth, ScreenHeight)
    };

    private Rectangle Destination
    {
        get
        {
            Rectangle source = Source;
            Size available = canvas.ClientSize;
            double scale = Math.Min((double)available.Width / source.Width, (double)available.Height / source.Height);
            int width = (int)(source.Width * scale);
            int height = (int)(source.Height * scale);
            return new Rectangle((available.Width - width) / 2, (available.Height - height) / 2, width, height);
        }
    }

    private void DrawRemote(Graphics graphics)
    {
        if (frame is null)
            return;
        graphics.InterpolationMode = InterpolationMode.NearestNeighbor;
        graphics.PixelOffsetMode = PixelOffsetMode.Half;
        graphics.DrawImage(frame, Destination, Source, GraphicsUnit.Pixel);
    }

    private void SendClick(Point position)
    {
        Rectangle destination = Destination;
        if (connections != 1 || !hasBothScreens || !destination.Contains(position))
            return;
        Rectangle source = Source;
        int x = source.X + (position.X - destination.X) * source.Width / destination.Width;
        int y = source.Y + (position.Y - destination.Y) * source.Height / destination.Height;
        process.StandardInput.WriteLine(FormattableString.Invariant($"{x} {y}"));
    }

    private async Task ReadSession()
    {
        try
        {
            using Stream output = process.StandardOutput.BaseStream;
            var header = new byte[4];
            while (!cancellation.IsCancellationRequested)
            {
                await output.ReadExactlyAsync(header.AsMemory(0, 1), cancellation.Token);
                switch (header[0])
                {
                    case (byte)'C':
                        await output.ReadExactlyAsync(header, cancellation.Token);
                        connections = BinaryPrimitives.ReadInt32LittleEndian(header);
                        break;
                    case (byte)'L':
                        await output.ReadExactlyAsync(header.AsMemory(0, 1), cancellation.Token);
                        remoteMonitors = header[0];
                        break;
                    case (byte)'I':
                        await output.ReadExactlyAsync(header, cancellation.Token);
                        if (BinaryPrimitives.ReadUInt16LittleEndian(header) != DesktopWidth ||
                            BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(2)) != ScreenHeight)
                            throw new InvalidDataException("受信画面の大きさが試験用の2画面と一致しません。");
                        await ReadFrame(output);
                        break;
                    case (byte)'P':
                        await output.ReadExactlyAsync(header, cancellation.Token);
                        var point = new Point(BinaryPrimitives.ReadUInt16LittleEndian(header),
                            BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(2)));
                        if (++clicks == 1)
                            firstClick.TrySetResult(point);
                        else if (clicks == 2)
                            secondClick.TrySetResult(point);
                        status.Text = point.X < ScreenWidth ? "左画面で入力を受信" : "右画面で入力を受信";
                        continue;
                    default:
                        throw new InvalidDataException("検証クライアントの応答を読み取れません。");
                }
                if (connections == 1 && remoteMonitors == 2 && hasBothScreens && !startedCheck)
                {
                    startedCheck = true;
                    exitCode = 0;
                    status.Text = "RDP接続 1件　リモート画面 2枚";
                    if (check)
                        BeginInvoke(VerifyViews);
                }
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (Exception error)
        {
            status.Text = "検証失敗";
            Console.Error.WriteLine(error.Message);
            exitCode = 1;
            if (check)
                Close();
        }
    }

    private async Task WatchConnectionStartup()
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(15), cancellation.Token);
            if (startedCheck)
                return;
            status.Text = "試験用のRDP接続がタイムアウトしました";
            Console.Error.WriteLine(status.Text);
            if (check)
                Close();
        }
        catch (OperationCanceledException) { }
    }

    private async Task ReadFrame(Stream output)
    {
        var bytes = new byte[DesktopWidth * ScreenHeight * 4];
        await output.ReadExactlyAsync(bytes, cancellation.Token);
        frame ??= new Bitmap(DesktopWidth, ScreenHeight, PixelFormat.Format32bppRgb);
        var data = frame.LockBits(new Rectangle(0, 0, DesktopWidth, ScreenHeight),
            ImageLockMode.WriteOnly, frame.PixelFormat);
        try
        {
            Marshal.Copy(bytes, 0, data.Scan0, bytes.Length);
        }
        finally
        {
            frame.UnlockBits(data);
        }
        hasBothScreens = CloseColor(frame.GetPixel(ScreenWidth / 2, ScreenHeight / 2), LeftColor) &&
            CloseColor(frame.GetPixel(ScreenWidth + ScreenWidth / 2, ScreenHeight / 2), RightColor);
        canvas.Invalidate();
    }

    private static bool CloseColor(Color actual, Color expected) =>
        Math.Abs(actual.R - expected.R) < 8 &&
        Math.Abs(actual.G - expected.G) < 8 &&
        Math.Abs(actual.B - expected.B) < 8;

    private async void VerifyViews()
    {
        try
        {
            if (canvas.ClientSize.Width <= 0 || canvas.ClientSize.Height <= 0 ||
                modes.Any(button => !button.Visible || button.Width <= 0))
                throw new InvalidOperationException("Probe controls are not visible");
            using var bitmap = new Bitmap(canvas.Width, canvas.Height);
            AssertPaintedColors(bitmap, LeftColor, RightColor);
            Point left = SelectAndClick(1, bitmap, LeftColor);
            Point leftReceipt = await firstClick.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Point right = SelectAndClick(2, bitmap, RightColor);
            Point rightReceipt = await secondClick.Task.WaitAsync(TimeSpan.FromSeconds(5));
            modes[0].PerformClick();
            AssertPaintedColors(bitmap, LeftColor, RightColor);
            if (leftReceipt != left || rightReceipt != right || connections != 1 || remoteMonitors != 2)
                throw new InvalidOperationException($"Unexpected session or input: {leftReceipt}, {rightReceipt}");
            Console.WriteLine($"PASS {Screen.AllScreens.Length} local monitor(s), {connections} RDP connection, {remoteMonitors} remote monitors; both → left → right → both; server received {leftReceipt} and {rightReceipt}");
        }
        catch (Exception error)
        {
            exitCode = 1;
            Console.Error.WriteLine(error.Message);
        }
        finally
        {
            Close();
        }
    }

    private void AssertPaintedColors(Bitmap bitmap, Color left, Color right)
    {
        canvas.DrawToBitmap(bitmap, canvas.ClientRectangle);
        Rectangle view = Destination;
        int y = view.Top + view.Height / 2;
        if (!CloseColor(bitmap.GetPixel(view.Left + view.Width / 4, y), left) ||
            !CloseColor(bitmap.GetPixel(view.Right - view.Width / 4, y), right))
            throw new InvalidOperationException("The remote monitor pixels were not painted in the selected view");
    }

    private Point SelectAndClick(int view, Bitmap bitmap, Color expected)
    {
        modes[view].PerformClick();
        AssertPaintedColors(bitmap, expected, expected);
        Rectangle destination = Destination;
        Point center = new(destination.Left + destination.Width / 2, destination.Top + destination.Height / 2);
        SendClick(center);
        return new Point((view - 1) * ScreenWidth + (destination.Width / 2) * ScreenWidth / destination.Width,
            (destination.Height / 2) * ScreenHeight / destination.Height);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            frame?.Dispose();
            cancellation.Dispose();
        }
        base.Dispose(disposing);
    }

    private sealed class Canvas : Panel
    {
        public Canvas() => DoubleBuffered = true;
    }
}
