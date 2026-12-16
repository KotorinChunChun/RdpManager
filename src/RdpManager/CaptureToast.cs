using System.ComponentModel;
using System.Drawing.Imaging;
using RdpManager.Windows;
using System.Runtime.InteropServices;

namespace RdpManager;

internal sealed record CaptureToastItem(string Label, Bitmap? Preview, string? File = null, Bitmap? Screenshot = null)
{
    internal DataObject CreateDragData(out string? temporaryFile)
    {
        temporaryFile = null;
        var data = new DataObject();
        string? file = File;
        if (Screenshot is { } screenshot)
        {
            data.SetImage(screenshot);
            file ??= temporaryFile = ScreenshotDragFiles.Create(screenshot);
        }
        if (file is not null)
            data.SetData(DataFormats.FileDrop, new[] { file });
        return data;
    }

}

internal static class ScreenshotDragFiles
{
    internal static TimeSpan ReadGrace { get; } = TimeSpan.FromMinutes(5);
    internal static string Root { get; } = Path.Combine(Path.GetTempPath(), "RdpManager", "screenshot-drag");

    internal static string Create(Bitmap image)
    {
        LocalDirectorySecurity.EnsureUserDirectory(Root);
        string file = Path.Combine(Root, $"rdp-capture-{Guid.NewGuid():N}.png");
        try
        {
            using var output = new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            image.Save(output, ImageFormat.Png);
            return file;
        }
        catch
        {
            TryDelete(file);
            throw;
        }
    }

    internal static void Release(string file, TimeSpan? grace = null)
    {
        try { File.SetLastWriteTimeUtc(file, DateTime.UtcNow); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        _ = DeleteAfterAsync(file, grace ?? ReadGrace);
    }

    private static async Task DeleteAfterAsync(string file, TimeSpan grace)
    {
        await Task.Delay(grace).ConfigureAwait(false);
        for (int attempt = 0; attempt < 3 && !TryDelete(file); attempt++)
            await Task.Delay(TimeSpan.FromMinutes(1)).ConfigureAwait(false);
    }

    internal static void CleanStale()
    {
        try
        {
            if (!Directory.Exists(Root)) return;
            RdpManager.Core.CapturePathSafety.EnsureNoReparsePoint(Root);
            foreach (string file in Directory.EnumerateFiles(Root, "rdp-capture-*.png"))
            {
                string name = Path.GetFileNameWithoutExtension(file);
                if (Guid.TryParseExact(name["rdp-capture-".Length..], "N", out _) &&
                    File.GetLastWriteTimeUtc(file) < DateTime.UtcNow - 2 * ReadGrace)
                    TryDelete(file);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static bool TryDelete(string file)
    {
        try { File.Delete(file); return true; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }
}

internal sealed class CaptureToast : Form
{
    private static readonly List<CaptureToast> Active = [];
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 50 };
    private readonly ToolTip _hint = new();
    private readonly CaptureToastItem[] _items;
    private readonly Rectangle _area;
    private long _remaining = 5000;
    private long _lastTick;
    private static CaptureToast? _dragOwner;
    private bool _closeAfterDrag;
    private bool IsDragging => _dragOwner == this;

    internal CaptureToast(Rectangle area, string message, params CaptureToastItem[] items)
    {
        _items = items;
        _area = area;
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        AutoScaleMode = AutoScaleMode.Dpi;
        Font = Ui.Body;
        BackColor = Ui.Sidebar;
        ForeColor = Color.White;
        var layout = Ui.Vertical(SizeType.AutoSize, SizeType.AutoSize);
        layout.Padding = new Padding(10, 7, 10, 7);
        var close = new Label
        {
            Text = "×", Size = new Size(28, 26), Margin = Padding.Empty, TextAlign = ContentAlignment.MiddleCenter,
            AccessibleName = "通知を閉じる", AccessibleRole = AccessibleRole.PushButton, Cursor = Cursors.Hand
        };
        close.Click += (_, _) => Close();
        var title = new Label
        {
            AutoSize = true, ForeColor = ForeColor, Text = message, Margin = new Padding(0, 3, 5, 0),
            MaximumSize = new Size(370, 0)
        };
        string? folder = items.Select(item => Path.GetDirectoryName(item.File)).FirstOrDefault(Directory.Exists);
        var heading = new TableLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, ColumnCount = 3 };
        heading.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        heading.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        heading.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        heading.Controls.Add(title, 0, 0);
        if (folder is not null)
        {
            var openFolder = new ToolbarButton("保存フォルダを開く", ToolbarIcon.Folder, _hint,
                (_, _) => OpenSavedPath(folder, title))
                { Size = new Size(30, 28), Margin = new Padding(3, 0, 2, 0), BackColor = BackColor, ForeColor = ForeColor };
            openFolder.FlatAppearance.BorderSize = 0;
            openFolder.FlatAppearance.MouseOverBackColor = ControlPaint.Light(BackColor, 0.25f);
            openFolder.FlatAppearance.MouseDownBackColor = ControlPaint.Light(BackColor, 0.35f);
            heading.Controls.Add(openFolder, 1, 0);
        }
        heading.Controls.Add(close, 2, 0);
        var previews = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, WrapContents = false };
        foreach (var item in items)
        {
            var picture = new PictureBox
            {
                Size = new Size(items.Length == 1 ? 180 : 94, 74), Image = item.Preview,
                SizeMode = PictureBoxSizeMode.Zoom, BackColor = Color.FromArgb(13, 21, 36),
                Cursor = item.File is not null || item.Screenshot is not null ? Cursors.Hand : Cursors.Default,
                AccessibleName = item.Label
            };
            var panel = new FlowLayoutPanel { AutoSize = true, FlowDirection = FlowDirection.TopDown, WrapContents = false };
            panel.Controls.Add(picture);
            if (items.Length > 1) panel.Controls.Add(new Label { Text = item.Label, AutoSize = true });
            if (item.File is not null || item.Screenshot is not null)
            {
                EnableDrag(picture, item, title);
                picture.MouseDoubleClick += (_, e) =>
                {
                    if (e.Button != MouseButtons.Left) return;
                    if (item.File is { } file) OpenSavedPath(file, title);
                    else if (item.Screenshot is { } screenshot) ShowPreview(screenshot);
                };
            }
            previews.Controls.Add(panel);
        }
        layout.Controls.Add(heading, 0, 0);
        layout.Controls.Add(previews, 0, 1);
        Controls.Add(layout);
        ClientSize = layout.GetPreferredSize(Size.Empty);
        SizeChanged += (_, _) => Locate();
        Locate();
        _timer.Tick += (_, _) => Advance(Environment.TickCount64, Bounds.Contains(Cursor.Position));
    }

    private static void OpenSavedPath(string path, Label status)
    {
        try
        {
            if (!File.Exists(path) && !Directory.Exists(path))
                throw new FileNotFoundException("保存先が見つかりません。", path);
            ExplorerSelection.OpenPath(path);
        }
        catch (Exception ex) when (ex is Win32Exception or IOException or InvalidDataException or UnauthorizedAccessException or InvalidOperationException)
        {
            status.Text = $"保存先を開けません。{ex.Message}";
        }
    }

    private void ShowPreview(Bitmap screenshot)
    {
        Rectangle area = Screen.FromRectangle(Bounds).WorkingArea;
        var image = new Bitmap(screenshot);
        var window = new Form
        {
            Text = WindowTitle.Create("スクリーンショット"), StartPosition = FormStartPosition.Manual,
            BackColor = Ui.Sidebar, AutoScaleMode = AutoScaleMode.Dpi, MinimumSize = new Size(280, 160)
        };
        window.Size = new Size(Math.Min(area.Width, Math.Max(window.MinimumSize.Width, image.Width + 20)),
            Math.Min(area.Height, Math.Max(window.MinimumSize.Height, image.Height + 55)));
        window.Location = new Point(area.X + (area.Width - window.Width) / 2, area.Y + (area.Height - window.Height) / 2);
        window.Controls.Add(new PictureBox { Dock = DockStyle.Fill, Image = image, SizeMode = PictureBoxSizeMode.Zoom });
        window.Disposed += (_, _) => image.Dispose();
        try { window.Show(); }
        catch { window.Dispose(); throw; }
    }

    private void Locate()
    {
        int gap = LogicalToDeviceUnits(8);
        int bottom = _area.Bottom - LogicalToDeviceUnits(12);
        foreach (var prior in Active.Where(toast => toast._area == _area).TakeWhile(toast => toast != this))
            bottom -= prior.Height + gap;
        Location = new Point(Math.Max(_area.Left, _area.Right - Width - LogicalToDeviceUnits(12)),
            Math.Max(_area.Top, bottom - Height));
    }

    internal static void Display(Rectangle area, string message, params CaptureToastItem[] items)
    {
        var toast = new CaptureToast(area, message, items);
        toast.Show();
    }

    internal static T WithoutToasts<T>(Func<T> capture)
    {
        var hidden = Active.Where(toast => toast.Visible && !toast.IsDragging).ToArray();
        foreach (var toast in hidden) toast.Hide();
        if (hidden.Length > 0) _ = DwmFlush();
        try { return capture(); }
        finally
        {
            foreach (var toast in hidden)
                if (!toast.IsDisposed) toast.Show();
        }
    }

    protected override bool ShowWithoutActivation => true;

    protected override CreateParams CreateParams
    {
        get
        {
            var parameters = base.CreateParams;
            // WinForms focuses a Form whose TopMost property is set. Use the native styles instead.
            parameters.ExStyle |= 0x08000000 | 0x00000080 | 0x00000008; // NOACTIVATE, TOOLWINDOW, TOPMOST
            return parameters;
        }
    }

    protected override void WndProc(ref Message message)
    {
        if (message.Msg == 0x0021) // WM_MOUSEACTIVATE
        {
            message.Result = 3; // MA_NOACTIVATE
            return;
        }
        base.WndProc(ref message);
    }

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        Active.Add(this);
        Locate();
        _lastTick = Environment.TickCount64;
        _timer.Start();
    }

    internal void Advance(long now, bool hovered)
    {
        long elapsed = Math.Max(0, now - _lastTick);
        _lastTick = now;
        if (IsDragging || hovered || !Visible) return;
        _remaining -= elapsed;
        if (_remaining <= 0) Close();
    }

    private void EnableDrag(PictureBox picture, CaptureToastItem item, Label results)
    {
        Point? pressed = null;
        picture.MouseDown += (_, e) =>
        {
            if (e.Button != MouseButtons.Left || _dragOwner is not null) return;
            pressed = e.Location;
            picture.Capture = true;
        };
        picture.MouseUp += (_, _) => pressed = null;
        picture.QueryContinueDrag += (_, e) => e.Action = DragDecision(_closeAfterDrag, e.EscapePressed, e.KeyState);
        picture.MouseMove += (_, e) =>
        {
            if (pressed is not Point point || e.Button != MouseButtons.Left || _dragOwner is not null) return;
            Size threshold = SystemInformation.DragSize;
            if (new Rectangle(point.X - threshold.Width / 2, point.Y - threshold.Height / 2,
                threshold.Width, threshold.Height).Contains(e.Location)) return;
            pressed = null;
            try { Transfer(item, data => picture.DoDragDrop(data, DragDropEffects.Copy)); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ExternalException)
            {
                if (!IsDisposed) results.Text = $"ドラッグできません。{ex.Message}";
            }
            finally { if (!picture.IsDisposed) picture.Capture = false; }
        };
    }

    internal static DragAction DragDecision(bool closing, bool escape, int keyState) =>
        closing || escape ? DragAction.Cancel : (keyState & 1) == 0 ? DragAction.Drop : DragAction.Continue;

    internal DragDropEffects Transfer(CaptureToastItem item, Func<DataObject, DragDropEffects> drop)
    {
        if (_dragOwner is not null) return DragDropEffects.None;
        _dragOwner = this;
        string? temporaryFile = null;
        try { return drop(item.CreateDragData(out temporaryFile)); }
        finally
        {
            if (temporaryFile is not null) ScreenshotDragFiles.Release(temporaryFile);
            _dragOwner = null;
            _lastTick = Environment.TickCount64;
            if (_closeAfterDrag && !IsDisposed) Close();
        }
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (IsDragging && e.CloseReason == CloseReason.UserClosing)
        {
            _closeAfterDrag = true;
            e.Cancel = true;
        }
        base.OnFormClosing(e);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            if (Active.Remove(this))
                foreach (var toast in Active.Where(toast => toast._area == _area)) toast.Locate();
            _timer.Dispose();
            _hint.Dispose();
            foreach (var item in _items)
            {
                item.Preview?.Dispose();
                if (!ReferenceEquals(item.Preview, item.Screenshot)) item.Screenshot?.Dispose();
            }
        }
        base.Dispose(disposing);
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmFlush();
}
