using System.Reflection;
using RdpManager;
using RdpManager.Core;

internal static partial class Program
{
    private static void VerifySidebarWidth(string directory)
    {
        string first = Path.Combine(directory, "sidebar-source");
        string second = Path.Combine(directory, "sidebar-other-source");
        var firstWidth = new SidebarWidthStore(first);
        var secondWidth = new SidebarWidthStore(second);
        int expected;
        using (var manager = new MainForm(new ProfileStore(Path.Combine(first, "profiles.json")), isTest: true))
        {
            manager.Show();
            Application.DoEvents();
            var split = ControlOf<SplitContainer>(manager);
            int initial = split.LogicalToDeviceUnits(SidebarWidthStore.DefaultWidth);
            Require(split.SplitterDistance == initial, "The default sidebar width is incorrect.");

            // Exercise the real WinForms down/move/up drag handlers without moving the user's cursor.
            const BindingFlags mouseHandler = BindingFlags.Instance | BindingFlags.NonPublic;
            Point grab = new(split.SplitterRectangle.Left + split.SplitterWidth / 2, 15);
            Point release = new(grab.X + split.LogicalToDeviceUnits(90), grab.Y);
            void Mouse(string name, Point at) =>
                split.GetType().GetMethod(name, mouseHandler)!.Invoke(split, [new MouseEventArgs(MouseButtons.Left, 1, at.X, at.Y, 0)]);

            Mouse("OnMouseDown", grab);
            Mouse("OnMouseMove", release);
            Require(firstWidth.Load() == SidebarWidthStore.DefaultWidth, "An in-progress drag saved before release.");
            Mouse("OnMouseUp", release);
            expected = firstWidth.Load();
            Require(expected == 280 && split.SplitterDistance == split.LogicalToDeviceUnits(expected),
                $"The completed drag did not save 280 logical pixels. Stored {expected}, displayed {split.SplitterDistance}.");

            ButtonNamed(manager, "サムネ").PerformClick();
            ButtonNamed(manager, "リスト").PerformClick();
            Require(split.SplitterDistance == split.LogicalToDeviceUnits(expected), "Switching views changed the sidebar width.");

            split.SplitterDistance = initial;
            Require(firstWidth.Load() == expected, "A programmatic splitter change modified the stored width.");
            manager.Width += 60;
            Require(split.SplitterDistance == split.LogicalToDeviceUnits(expected), "Resizing did not restore the preferred width.");
            manager.Close();
        }

        using (var reopened = new MainForm(new ProfileStore(Path.Combine(first, "profiles.json")), isTest: true))
        {
            reopened.Show();
            Application.DoEvents();
            var split = ControlOf<SplitContainer>(reopened);
            Require(split.SplitterDistance == split.LogicalToDeviceUnits(expected), "Reopening lost the saved sidebar width.");
        }

        Require(secondWidth.Load() == SidebarWidthStore.DefaultWidth, "The first source width leaked into another data area.");
        firstWidth.Save(2500);
        using (var narrow = new MainForm(new ProfileStore(Path.Combine(first, "profiles.json")), isTest: true))
        {
            narrow.Show();
            Application.DoEvents();
            var split = ControlOf<SplitContainer>(narrow);
            Require(split.SplitterDistance == split.ClientSize.Width - split.SplitterWidth - split.Panel2MinSize &&
                firstWidth.Load() == 2500, "A narrow viewport failed to clamp the width or overwrote the saved value.");
        }
    }
}
