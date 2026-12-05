using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows.Automation;
using RdpManager.Recording;
using RdpManager;
using RdpManager.Windows;

internal static partial class Program
{
    private static void VerifySavedCaptureOpen(string root)
    {
        string folder = Directory.CreateDirectory(Path.Combine(root, "保存済みキャプチャ")).FullName;
        string id = Guid.NewGuid().ToString("N")[..8];
        string screenshot = Path.Combine(folder, $"RdpManager-QA-Screenshot-{id}.png");
        string recording = Path.Combine(folder, $"RdpManager-QA-Recording-{id}.gif");
        using (var frame = FixtureFrame(new Size(320, 240), variant: true))
        {
            frame.Save(screenshot, System.Drawing.Imaging.ImageFormat.Png);
            using var writer = new GifWriter(recording, frame.Size, 5);
            writer.Add(RecordingSegment.ReadPixels(frame), 5);
            using var next = FixtureFrame(frame.Size, variant: false);
            writer.Add(RecordingSegment.ReadPixels(next), 5);
            writer.Finish();
        }

        DesktopMonitor screen = DesktopMonitorMap.Read().OrderBy(monitor => monitor.Bounds.Left).Last();
        Rectangle area = Screen.FromRectangle(screen.Bounds).WorkingArea;
        dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("Shell.Application")!)!;
        var existingExplorer = new HashSet<int>();
        foreach (dynamic window in shell.Windows()) existingExplorer.Add((int)window.HWND);
        nint explorer = 0;
        using var toast = new CaptureToast(area, "保存済みファイルの起動試験",
            new("スクリーンショット", new Bitmap(screenshot), screenshot),
            new("録画", null, recording));
        toast.Show();
        Application.DoEvents();
        try
        {
            var folderButton = ButtonNamed(toast, "保存フォルダを開く");
            Click(folderButton, count: 1);
            While(() =>
            {
                foreach (dynamic window in shell.Windows())
                {
                    try
                    {
                        if (!string.Equals((string)window.Document.Folder.Self.Path, folder, StringComparison.OrdinalIgnoreCase))
                            continue;
                        explorer = (int)window.HWND;
                        return false;
                    }
                    catch (COMException) { }
                    catch (Microsoft.CSharp.RuntimeBinder.RuntimeBinderException) { }
                }
                return true;
            }, 5000);
            Require(explorer != 0, "The folder button did not open the saved capture directory in Explorer.");
            Console.WriteLine("PASS Saved capture folder opened in Windows Explorer from the real toast button.");
            Open("スクリーンショット", screenshot);
            Open("録画", recording);
        }
        finally
        {
            if (explorer != 0 && !existingExplorer.Contains((int)explorer))
                NativeCaptureMouse.CloseWindow(explorer);
        }

        void Open(string label, string file)
        {
            var existing = AutomationElement.RootElement.FindAll(TreeScope.Children, Condition.TrueCondition)
                .Cast<AutomationElement>().Select(window => window.Current.NativeWindowHandle).ToHashSet();
            string title = Path.GetFileName(file);
            var picture = ControlOf<PictureBox>(toast, item => item.AccessibleName == label);
            Click(picture, count: 2);
            (nint Handle, string App, bool Identified) opened = default;
            While(() =>
            {
                opened = FindMediaWindow(title, existing);
                return opened.Handle == 0 || !opened.Identified;
            }, 8000);
            try
            {
                Require(opened.Handle != 0 && opened.Identified,
                    $"The file {Path.GetExtension(file)} was not identified in its associated app (window: {opened.App}, notification: {string.Join(" ", Children(toast).OfType<Label>().Select(label => label.Text))}).");
                Console.WriteLine($"PASS {Path.GetExtension(file)} opened in {opened.App} with the fixture file identified.");
            }
            finally
            {
                if (opened.Handle != 0 && !existing.Contains((int)opened.Handle))
                    NativeCaptureMouse.CloseWindow(opened.Handle);
            }
        }

        void Click(Control control, int count)
        {
            Point point = control.PointToScreen(new Point(control.Width / 2, control.Height / 2));
            Require(NativeCaptureMouse.RootAt(point) == toast.Handle, "An unrelated window obstructed the toast. No click was sent.");
            Task click = Task.Run(() => NativeCaptureMouse.Click(point, count));
            While(() => !click.IsCompleted, 1600);
            click.GetAwaiter().GetResult();
        }
    }

    private static (nint Handle, string App, bool Identified) FindMediaWindow(string file, HashSet<int> previous)
    {
        string stem = Path.GetFileNameWithoutExtension(file);
        (nint Handle, string App, bool Identified) pending = default;
        foreach (AutomationElement item in AutomationElement.RootElement.FindAll(TreeScope.Children, Condition.TrueCondition))
        {
            try
            {
                var window = item.Current;
                using var process = Process.GetProcessById(window.ProcessId);
                string app = process.ProcessName;
                if (window.Name.Contains(stem, StringComparison.OrdinalIgnoreCase))
                    return (window.NativeWindowHandle, app, true);
                if (app is not ("Photos" or "PhotosApp" or "Microsoft.Photos" or "Microsoft.Media.Player" or "Microsoft.MediaPlayer" or
                    "MediaPlayer" or "Video.UI" or "wmplayer" or "ApplicationFrameHost" or "Microsoft.ZuneMusic"))
                    continue;
                if (app != "ApplicationFrameHost" || new[] { "フォト", "Photos", "メディア プレーヤー", "Media Player" }
                    .Any(label => window.Name.Contains(label, StringComparison.OrdinalIgnoreCase)))
                {
                    var mediaName = new OrCondition(new PropertyCondition(AutomationElement.NameProperty, file),
                        new PropertyCondition(AutomationElement.NameProperty, stem));
                    if (item.FindFirst(TreeScope.Descendants, mediaName) is not null)
                        return (window.NativeWindowHandle, app, true);
                    if (!previous.Contains(window.NativeWindowHandle)) pending = (window.NativeWindowHandle, app, false);
                }
            }
            catch (Exception ex) when (ex is ElementNotAvailableException or InvalidOperationException or ArgumentException or COMException) { }
        }
        return pending;
    }

    private static void VerifyNativeConsecutiveCaptureDrag(string root)
    {
        string source = Path.Combine(root, "capture-source");
        string destination = Path.Combine(root, $"capture-drop-{Guid.NewGuid():N}");
        Directory.CreateDirectory(source);
        Directory.CreateDirectory(destination);
        string[] names = ["画面01-区間001.apng", "画面02-区間001.apng"];
        string[] originals = names.Select(name => Path.Combine(source, name)).ToArray();
        File.WriteAllText(originals[0], "source-screen-1");
        File.WriteAllText(originals[1], "source-screen-2");
        string marker = Path.Combine(destination, "drop-target.txt");
        File.WriteAllText(marker, "");
        dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("Shell.Application")!)!;
        var existing = new HashSet<int>();
        foreach (dynamic window in shell.Windows()) existing.Add((int)window.HWND);
        ExplorerSelection.Open([marker]);
        dynamic? target = null;
        try
        {
            While(() =>
            {
                foreach (dynamic window in shell.Windows())
                {
                    try
                    {
                        if (Path.GetFileName((string)window.Document.Folder.Self.Path) != Path.GetFileName(destination)) continue;
                        target = window;
                        return false;
                    }
                    catch (COMException) { }
                    catch (Microsoft.CSharp.RuntimeBinder.RuntimeBinderException) { }
                }
                return true;
            }, 5500);
            Require(target is not null, "Explorer did not open the isolated destination.");
            nint handle = (int)target!.HWND;
            Rectangle area = Screen.FromHandle(handle).WorkingArea;
            Require(area.Width >= 900 && area.Height >= 550, "Desktop is too small to lay out the two QA windows.");
            NativeCaptureMouse.MoveWindow(handle, area.Left + 4, area.Top + 26, 475, 420, true);
            Point drop = new(area.Left + 380, area.Top + 345);
            using var owner = new Form { StartPosition = FormStartPosition.Manual,
                Bounds = new Rectangle(area.Left + 520, area.Top + 40, 360, 180), Text = "録画ドラッグの試験元" };
            owner.Show();
            owner.Activate();
            Application.DoEvents();
            using var toast = new CaptureToast(area, "連続ドラッグの試験",
                new("画面 1", null, originals[0]), new("画面 2", null, originals[1]));
            toast.Show();
            Application.DoEvents();
            var previews = Children(toast).OfType<PictureBox>().ToArray();
            Require(previews.Length == 2, "Expected two drag surfaces.");
            for (int index = 0; index < previews.Length; index++)
            {
                PictureBox picture = previews.Single(picture => picture.AccessibleName == $"画面 {index + 1}");
                Point start = picture.PointToScreen(new Point(picture.Width / 2, picture.Height / 2));
                Require(NativeCaptureMouse.RootAt(start) == toast.Handle && NativeCaptureMouse.RootAt(drop) == handle,
                    "An unrelated window obstructed the drag. No click was sent.");
                Task mouse = Task.Run(() => NativeCaptureMouse.Drag(start, drop));
                string copied = Path.Combine(destination, names[index]);
                While(() => !mouse.IsCompleted || !File.Exists(copied), 4200);
                Require(mouse.IsCompleted && File.Exists(copied), $"Explorer did not copy screen {index + 1}. {string.Join(" ", Children(toast).OfType<Label>().Select(label => label.Text))}");
                mouse.GetAwaiter().GetResult();
                Require(File.ReadAllText(copied) == File.ReadAllText(originals[index]), "Explorer copied the wrong screen.");
            }
            var screenshot = FixtureFrame(new Size(73, 65), variant: true);
            Color expectedPixel = screenshot.GetPixel(20, 20);
            string[] before = Directory.GetFiles(destination, "*.png");
            using var capture = new CaptureToast(area, "クリップボード撮影のドラッグ試験", new CaptureToastItem(
                "スクリーンショット", screenshot, Screenshot: screenshot));
            capture.Show();
            Application.DoEvents();
            var preview = ControlOf<PictureBox>(capture);
            Point captureStart = preview.PointToScreen(new Point(preview.Width / 2, preview.Height / 2));
            Require(NativeCaptureMouse.RootAt(captureStart) == capture.Handle && NativeCaptureMouse.RootAt(drop) == handle,
                "An unrelated window obstructed the screenshot drag. No click was sent.");
            Task screenshotDrag = Task.Run(() => NativeCaptureMouse.Drag(captureStart, drop));
            string[] copiedScreenshots = [];
            While(() => !screenshotDrag.IsCompleted || (copiedScreenshots = Directory.GetFiles(destination, "*.png").Except(before).ToArray()).Length == 0, 4200);
            screenshotDrag.GetAwaiter().GetResult();
            Require(copiedScreenshots.Length == 1, "Explorer did not copy the clipboard-only screenshot.");
            While(() => !toast.IsDisposed || !capture.IsDisposed, 6200);
            Require(toast.IsDisposed && capture.IsDisposed, "The capture toasts did not dismiss after their drags.");
            string png = copiedScreenshots.Single();
            using (var image = new Bitmap(png))
                Require(image.Size == new Size(73, 65) && image.GetPixel(20, 20) == expectedPixel,
                    "The Explorer copy was unreadable after the notification closed.");
            string temporary = Path.Combine(ScreenshotDragFiles.Root, Path.GetFileName(png));
            Require(File.Exists(temporary) && originals.All(File.Exists), "A drag moved a source file or removed the retained PNG.");
            ScreenshotDragFiles.Release(temporary, TimeSpan.FromMilliseconds(150));
            Console.WriteLine("PASS Two real Explorer recording drops and a clipboard PNG readable after toast dismissal");
        }
        finally
        {
            if (target is not null && !existing.Contains((int)target.HWND)) target.Quit();
        }
    }

    private static class NativeCaptureMouse
    {
        internal static nint RootAt(Point position) => GetAncestor(WindowFromPoint(position), 2);

        internal static void Click(Point position, int count)
        {
            SetCursorPos(position.X, position.Y);
            for (int index = 0; index < count; index++)
            {
                mouse_event(2, 0, 0, 0, 0);
                Thread.Sleep(35);
                mouse_event(4, 0, 0, 0, 0);
                Thread.Sleep(75);
            }
        }

        internal static void CloseWindow(nint handle) => _ = PostMessage(handle, 0x0010, nint.Zero, nint.Zero);

        internal static void Drag(Point from, Point to)
        {
            SetCursorPos(from.X, from.Y);
            Thread.Sleep(90);
            mouse_event(2, 0, 0, 0, 0);
            try
            {
                Thread.Sleep(90);
                SetCursorPos(from.X - 18, from.Y);
                Thread.Sleep(170);
                for (int step = 1; step <= 20; step++)
                {
                    SetCursorPos(from.X + (to.X - from.X) * step / 20, from.Y + (to.Y - from.Y) * step / 20);
                    Thread.Sleep(18);
                }
                Thread.Sleep(200);
            }
            finally { mouse_event(4, 0, 0, 0, 0); }
        }

        [DllImport("user32.dll")] internal static extern bool MoveWindow(nint window, int x, int y, int w, int h, bool repaint);
        [DllImport("user32.dll")] private static extern bool SetCursorPos(int x, int y);
        [DllImport("user32.dll")] private static extern void mouse_event(uint flags, uint x, uint y, uint data, nuint extra);
        [DllImport("user32.dll")] private static extern nint WindowFromPoint(Point point);
        [DllImport("user32.dll")] private static extern nint GetAncestor(nint window, uint kind);
        [DllImport("user32.dll")] private static extern bool PostMessage(nint window, uint message, nint wParam, nint lParam);
    }
}
