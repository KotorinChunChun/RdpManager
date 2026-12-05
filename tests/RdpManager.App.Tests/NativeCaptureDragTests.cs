using System.Runtime.InteropServices;
using RdpManager;
using RdpManager.Windows;

internal static partial class Program
{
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
            While(() => !toast.IsDisposed, 6200);
            Require(toast.IsDisposed, "The toast did not dismiss after consecutive drags.");
            Require(originals.All(File.Exists), "The drag moved a source file.");
            Console.WriteLine("PASS Two real Explorer drops from the same recording toast and automatic dismissal");
        }
        finally
        {
            if (target is not null && !existing.Contains((int)target.HWND)) target.Quit();
        }
    }

    private static class NativeCaptureMouse
    {
        internal static nint RootAt(Point position) => GetAncestor(WindowFromPoint(position), 2);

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
    }
}
