using System.Runtime.InteropServices;
using RdpManager.Windows;

namespace RdpManager.Windows.Tests;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        ApplicationConfiguration.Initialize();
        var requireForeground = args.Contains("--require-foreground", StringComparer.Ordinal);

        var cases = new (string Name, Action Run)[]
        {
            ("Two independent DWM thumbnail registrations", TestThumbnails),
            ("DWM rejects a child window as destination", TestChildDestination),
            ("Window placement, identity and disposal", TestPlacement),
            ("Activation restores the intended minimized window", () => TestActivation(requireForeground))
        };

        var failed = 0;
        foreach (var test in cases)
        {
            try
            {
                test.Run();
                Console.WriteLine($"PASS {test.Name}");
            }
            catch (Exception exception)
            {
                failed++;
                Console.Error.WriteLine($"FAIL {test.Name} — {exception.Message}");
            }
        }

        Console.WriteLine($"{cases.Length - failed}/{cases.Length} Windows integration tests passed.");
        return failed == 0 ? 0 : 1;
    }

    private static void TestThumbnails()
    {
        using var left = CreateWindow("ソースA", 20, Color.SteelBlue);
        using var right = CreateWindow("ソースB", 80, Color.DarkSeaGreen);
        var leftBounds = left.Bounds;
        var rightBounds = right.Bounds;
        using (var destination = CreateWindow("サムネイル一覧", 140, Color.White))
        {
            using var leftThumbnail = DwmThumbnail.Attach(destination.Handle, left.Handle)
                ?? throw new InvalidOperationException("Could not register source A.");
            using var rightThumbnail = DwmThumbnail.Attach(destination.Handle, right.Handle)
                ?? throw new InvalidOperationException("Could not register source B.");

            for (var offset = 0; offset < 3; offset++)
            {
                Require(leftThumbnail.Update(new Rectangle(10 + offset, 10, 100, 70)), "Source A update failed.");
                Require(rightThumbnail.Update(new Rectangle(140 - offset, 10, 100, 70)), "Source B update failed.");
                Require(leftThumbnail.Hide() && leftThumbnail.Hide(), "Source A hide failed.");
                Require(rightThumbnail.Hide() && rightThumbnail.Hide(), "Source B hide failed.");
            }

            Require(leftThumbnail.Update(new Rectangle(10, 10, 100, 70)), "Source A did not reappear after hide.");
            Require(rightThumbnail.Update(new Rectangle(140, 10, 100, 70)), "Source B did not reappear after hide.");
            leftThumbnail.Dispose();
            leftThumbnail.Dispose();
            Require(!leftThumbnail.Update(new Rectangle(10, 10, 100, 70)), "Disposed source A remained registered.");
            Require(rightThumbnail.Update(new Rectangle(140, 10, 100, 75)), "Disposing source A affected source B.");
        }

        Require(left.Visible && left.Bounds == leftBounds && left.Owner is null, "Source A placement or ownership changed.");
        Require(right.Visible && right.Bounds == rightBounds && right.Owner is null, "Source B placement or ownership changed.");
        Require(!DesktopWindows.IsMinimized(left.Handle) && !DesktopWindows.IsMinimized(right.Handle),
            "Thumbnail disposal minimized the source.");
    }

    private static void TestChildDestination()
    {
        using var source = CreateWindow("ソース", 20, Color.SteelBlue);
        using var destination = CreateWindow("親ウィンドウ", 80, Color.White);
        using var child = new Panel { Bounds = new Rectangle(0, 0, 150, 60) };
        destination.Controls.Add(child);
        using var invalidThumbnail = DwmThumbnail.Attach(child.Handle, source.Handle);
        Require(invalidThumbnail is null, "DWM accepted a child window as the destination.");
    }

    private static void TestPlacement()
    {
        using var target = CreateWindow("位置の復元", 20, Color.SteelBlue);
        using var other = CreateWindow("もう一つのウィンドウ", 80, Color.DarkSeaGreen);
        var handle = target.Handle;
        var processId = (uint)Environment.ProcessId;
        var originalBounds = target.Bounds;
        var placement = DesktopWindows.GetPlacement(handle)
            ?? throw new InvalidOperationException("Could not capture normal placement.");
        Require(DesktopWindows.IsAlive(handle, processId), "Process ownership was not recognized.");
        Require(!DesktopWindows.IsAlive(handle, processId ^ 1), "Unexpected process identifier matched.");
        Require(!DesktopWindows.RestorePlacement(other.Handle, placement), "Placement was applied to a different window.");

        target.Bounds = new Rectangle(target.Left + 50, target.Top + 40, target.Width + 60, target.Height + 40);
        Require(DesktopWindows.RestorePlacement(handle, placement), "Could not restore normal placement.");
        Application.DoEvents();
        Require(target.Bounds == originalBounds, $"Normal placement differs from its original bounds ({target.Bounds}).");

        target.WindowState = FormWindowState.Maximized;
        var maximized = DesktopWindows.GetPlacement(handle)
            ?? throw new InvalidOperationException("Could not capture maximized placement.");
        target.WindowState = FormWindowState.Normal;
        Require(DesktopWindows.RestorePlacement(handle, maximized), "Could not restore maximized placement.");
        Application.DoEvents();
        Require(target.WindowState == FormWindowState.Maximized, "Original maximized state was lost.");

        target.Close();
        Require(!DesktopWindows.IsAlive(handle, processId), "A closed window remained registered as alive.");
        Require(!DesktopWindows.RestorePlacement(handle, placement), "A closed window accepted placement.");
        Require(other.Visible, "Closing the target affected another window.");
    }

    private static void TestActivation(bool requireForeground)
    {
        using var target = CreateWindow("切り替え先", 20, Color.SteelBlue);
        using var startingWindow = CreateWindow("切り替え元", 80, Color.DarkSeaGreen);
        target.WindowState = FormWindowState.Minimized;
        Application.DoEvents();
        Require(DesktopWindows.IsMinimized(target.Handle), "The test source did not minimize.");

        startingWindow.Activate();
        Application.DoEvents();
        var ownedForeground = GetForegroundWindow() == startingWindow.Handle;
        var activated = DesktopWindows.Activate(target.Handle);
        Application.DoEvents();
        Require(!DesktopWindows.IsMinimized(target.Handle), "Activation kept the source minimized.");
        if (requireForeground || ownedForeground || activated)
        {
            Require(activated && GetForegroundWindow() == target.Handle,
                "The current Windows desktop did not grant foreground activation of the intended window.");
        }
        else
        {
            Console.WriteLine("SKIP Foreground selection (Windows denied foreground activation for the test process).");
        }

        Require(!DesktopWindows.Activate(0), "An invalid window could be activated.");
    }

    private static Form CreateWindow(string title, int offset, Color background)
    {
        var screen = Screen.PrimaryScreen?.WorkingArea.Location ?? Point.Empty;
        var form = new Form
        {
            Text = $"RdpManager 検証 — {title}",
            ShowInTaskbar = false,
            StartPosition = FormStartPosition.Manual,
            Bounds = new Rectangle(screen.X + offset, screen.Y + offset, 320, 210),
            BackColor = background
        };
        form.Show();
        Application.DoEvents();
        return form;
    }

    private static void Require(bool condition, string reason)
    {
        if (!condition)
        {
            throw new InvalidOperationException(reason);
        }
    }

    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();
}
