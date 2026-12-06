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

        ResolutionPreset[] starts = [first, new(1280, 720), new(1440, 900), new(2560, 1080), new(750, 1334),
            store.List().First(size => size.RatioGroup == "その他")];
        Require(input.Items.Contains(new ResolutionPreset(1111, 777)), "A custom candidate was not loaded.");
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

        store.SaveChoices(store.List(), [first], favoritesOnly: true);
        field.RefreshChoices();
        var other = new ResolutionPreset(1024, 768);
        Require(input.Items.Contains(ResolutionComboBox.ShowAllChoice) && !input.Items.Contains(other),
            "The filtered picker did not offer its show-all command.");
        using (var compact = field.CreateMenuItem())
        {
            var expand = compact.DropDownItems.OfType<ToolStripMenuItem>()
                .Single(item => item.Text == ResolutionComboBox.ShowAllChoice);
            Require(expand.DropDownItems.OfType<ToolStripMenuItem>()
                .Any(item => item.Text?.StartsWith(other.ToString(), StringComparison.Ordinal) == true),
                "The compact show-all menu is missing a non-favorite.");
        }

        applied = null;
        input.DroppedDown = true;
        Application.DoEvents();
        int action = input.Items.IndexOf(ResolutionComboBox.ShowAllChoice);
        Require(action >= 0 && SendResolutionMessage(list.Handle, 0x0198, action, out _) != -1,
            "The native show-all row could not be located.");
        SendResolutionMessage(list.Handle, 0x0198, action, out TestRect allRow);
        nint allPoint = (allRow.Top + 5) << 16 | 10;
        SendResolutionMessage(list.Handle, 0x0201, 1, allPoint);
        SendResolutionMessage(list.Handle, 0x0202, 0, allPoint);
        Application.DoEvents();
        Require(input.DroppedDown && input.Items.Contains(other) && !input.Items.Contains(ResolutionComboBox.ShowAllChoice) &&
            Equals(input.SelectedItem, first) && applied is null && store.ListForSelection().SequenceEqual([first]),
            "Show all changed the resolution or favorites, or failed to reopen the expanded native list.");
        int otherIndex = input.Items.IndexOf(other);
        Require(otherIndex >= 0 && SendResolutionMessage(list.Handle, 0x0198, otherIndex, out _) != -1,
            "The non-favorite row could not be located.");
        SendResolutionMessage(list.Handle, 0x0198, otherIndex, out TestRect otherRow);
        nint otherPoint = (otherRow.Bottom - 4) << 16 | 10;
        SendResolutionMessage(list.Handle, 0x0201, 1, otherPoint);
        SendResolutionMessage(list.Handle, 0x0202, 0, otherPoint);
        Require(!input.DroppedDown && applied == other, "A revealed non-favorite did not use the normal apply path.");
        input.DroppedDown = true;
        Application.DoEvents();
        Require(input.Items.Contains(ResolutionComboBox.ShowAllChoice) && !input.Items.Contains(other),
            "On reopening the picker its saved filter was not restored.");
        input.DroppedDown = false;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TestRect { internal int Left, Top, Right, Bottom; }

    [DllImport("user32.dll", EntryPoint = "SendMessageW")]
    private static extern nint SendResolutionMessage(nint window, int message, nint wParam, nint lParam);

    [DllImport("user32.dll", EntryPoint = "SendMessageW")]
    private static extern nint SendResolutionMessage(nint window, int message, nint wParam, out TestRect rectangle);
}
