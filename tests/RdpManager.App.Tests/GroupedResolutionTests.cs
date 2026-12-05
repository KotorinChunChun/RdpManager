using System.Reflection;
using System.Runtime.InteropServices;
using RdpManager;
using RdpManager.Core;

internal static partial class Program
{
    private static void VerifyGroupedResolutionPopup()
    {
        var area = new Rectangle(-1100, 50, 1600, 920);
        var top = new Rectangle(-100, 80, 130, 24);
        var bottom = new Rectangle(420, 912, 130, 24);
        var small = ResolutionComboBox.PopupBounds(top, area, 24, 5, 240);
        var large = ResolutionComboBox.PopupBounds(top, area, 24, 45, 240);
        var highDpi = ResolutionComboBox.PopupBounds(bottom, area, 36, 45, 350);
        Require(small.Top == top.Bottom && small.Height == 122 && large.Height == 770 &&
            area.Contains(small) && area.Contains(large) && area.Contains(highDpi) && highDpi.Bottom == bottom.Top,
            "Resolution list height did not adapt to the count, work area or device-pixel row height.");
        var store = new ResolutionPresetStore();
        store.Add(new ResolutionPreset(1111, 777));
        ResolutionPreset? applied = null;
        using var field = new QuickResolutionField(store, choice => applied = choice, () => { }, _ => { });
        using var form = new Form();
        form.Controls.Add(field.Input);
        form.Show();
        var input = field.Input;
        var first = new ResolutionPreset(800, 600);
        field.ShowCurrent(first);
        input.DroppedDown = true;
        Application.DoEvents();

        ResolutionPreset[] starts = [first, new(1280, 720), new(1440, 900), new(2560, 1080), new(750, 1334), new(1111, 777)];
        string[] captions = ["4:3", "16:9", "16:10", "21:9", "9:16", "その他"];
        var heading = typeof(ResolutionComboBox).GetMethod("Heading", BindingFlags.Instance | BindingFlags.NonPublic)!;
        for (int index = 0; index < starts.Length; index++)
        {
            int position = input.Items.IndexOf(starts[index]);
            Require(position >= 0 && Equals(heading.Invoke(input, [position]), captions[index]),
                $"The group for {starts[index]} is missing.");
        }
        Require(!input.Items.Contains(new ResolutionPreset(2580, 1200)) &&
            input.Items.Contains(new ResolutionPreset(5120, 2160)) &&
            input.Items.Contains(new ResolutionPreset(2532, 1170)) &&
            input.Items.Contains(new ResolutionPreset(2622, 1206)), "A revised preset was not loaded.");
        foreach (ResolutionPreset preset in new ResolutionPreset[] { new(1280, 960), new(1400, 1050), new(1600, 1200) })
        {
            int index = input.Items.IndexOf(preset);
            Require(index > 0 && index < input.Items.IndexOf(new ResolutionPreset(1280, 720)),
                $"The 4:3 preset {preset} is missing from its group.");
        }

        var list = (NativeWindow)typeof(ResolutionComboBox).GetField("_popup", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(input)!;
        int firstPreset = input.Items.IndexOf(first);
        Require(list.Handle != 0 && firstPreset == 1 && input.GetItemHeight(firstPreset) >= 2 * input.GetItemHeight(0),
            "The native popup did not reserve room for the heading after the automatic option.");
        Require(SendResolutionMessage(list.Handle, 0x0198, firstPreset, out TestRect row) != -1, "The heading row could not be located.");
        nint headingPoint = (row.Top + 4) << 16 | 8;
        // Opening the native list can highlight the row underneath the current pointer.
        object? highlighted = input.SelectedItem;
        SendResolutionMessage(list.Handle, 0x0201, 1, headingPoint);
        SendResolutionMessage(list.Handle, 0x0202, 0, headingPoint);
        Require(input.DroppedDown && applied is null && Equals(input.SelectedItem, highlighted),
            "Clicking the heading changed the highlighted row or committed a resolution.");

        nint optionPoint = (row.Bottom - 4) << 16 | 8;
        SendResolutionMessage(list.Handle, 0x0201, 1, optionPoint);
        SendResolutionMessage(list.Handle, 0x0202, 0, optionPoint);
        Require(!input.DroppedDown && (applied is null || applied == first), "Clicking the actual row did not close the popup.");

        input.DroppedDown = true;
        SendResolutionMessage(input.Handle, 0x0100, (nint)Keys.Down, 0);
        Require(input.SelectedItem is ResolutionPreset, "The keyboard entered a heading.");
        input.DroppedDown = false;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TestRect { internal int Left, Top, Right, Bottom; }

    [DllImport("user32.dll", EntryPoint = "SendMessageW")]
    private static extern nint SendResolutionMessage(nint window, int message, nint wParam, nint lParam);

    [DllImport("user32.dll", EntryPoint = "SendMessageW")]
    private static extern nint SendResolutionMessage(nint window, int message, nint wParam, out TestRect rectangle);
}
