using System.Runtime.InteropServices;
using RdpManager.Core;

namespace RdpManager;

internal sealed class ResolutionComboBox : ComboBox
{
    internal const string AutomaticChoice = "自動";
    private int RowHeight => Math.Max(Font.Height + 5, DeviceDpi * 23 / 96);
    private readonly Dictionary<ResolutionPreset, string> _headings = [];
    private readonly PopupList _popup;
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    internal string SelectionPrefix { get; set; } = "";
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    internal Size CandidateViewport { get; set; }

    internal static string DescribeFit(ResolutionPreset size, Size viewport)
    {
        if (viewport.Width <= 0 || viewport.Height <= 0) return "";
        int width = Math.Max(0, size.Width - viewport.Width);
        int height = Math.Max(0, size.Height - viewport.Height);
        return width == 0 && height == 0 ? "1:1で収まる" : $"不足 横{width}px・縦{height}px";
    }

    private string CandidateDetails(ResolutionPreset size) => string.Join("　",
        new[] { PhoneLabel(size), DescribeFit(size, CandidateViewport) }.Where(value => value.Length > 0));

    internal ResolutionComboBox()
    {
        DrawMode = DrawMode.OwnerDrawVariable;
        _popup = new PopupList(this);
    }

    internal void SetChoices(IReadOnlyList<ResolutionPreset> choices, bool includeAutomatic = false)
    {
        Items.Clear();
        _headings.Clear();
        if (includeAutomatic)
            Items.Add(AutomaticChoice);
        foreach (var group in choices.GroupBy(Category).OrderBy(group => Array.IndexOf(Categories, group.Key)))
        {
            _headings.Add(group.First(), group.Key);
            foreach (var choice in group)
                Items.Add(choice);
        }
    }

    private static readonly string[] Categories = ["4:3", "16:9", "16:10", "21:9", "9:16", "その他"];

    private static string PhoneLabel(ResolutionPreset value) => value switch
    {
        (750, 1334) => "iPhone SE3",
        (1080, 1920) => "FHD",
        (2532, 1170) => "iPhone 16e",
        (2622, 1206) => "iPhone Pro",
        _ => ""
    };

    private static string Category(ResolutionPreset value)
    {
        var (width, height) = value;
        if (PhoneLabel(value).Length > 0 || width * 16 == height * 9) return "9:16";
        if (width * 3 == height * 4) return "4:3";
        if (width * 9 == height * 16 || value is (1366, 768)) return "16:9";
        if (width * 10 == height * 16) return "16:10";
        if (width * 9 == height * 21 || value is (2560, 1080) or (3440, 1440) or (5120, 2160)) return "21:9";
        return "その他";
    }

    private string? Heading(int index) => index >= 0 && index < Items.Count && Items[index] is ResolutionPreset size &&
        _headings.TryGetValue(size, out string? heading) ? heading : null;

    internal void AddMenuChoices(ToolStripMenuItem menu, Action<object> apply)
    {
        var group = menu;
        for (int index = 0; index < Items.Count; index++)
        {
            if (Heading(index) is string heading)
            {
                group = new ToolStripMenuItem(heading);
                menu.DropDownItems.Add(group);
            }
            object choice = Items[index]!;
            string suffix = choice is ResolutionPreset size ? CandidateDetails(size) : "";
            string name = suffix.Length == 0 ? choice.ToString()! : $"{choice}　{suffix}";
            var entry = new ToolStripMenuItem(name) { Checked = Equals(choice, SelectedItem) };
            entry.Click += (_, _) => apply(choice);
            group.DropDownItems.Add(entry);
        }
    }

    protected override void OnMeasureItem(MeasureItemEventArgs e) =>
        e.ItemHeight = Heading(e.Index) is null ? RowHeight : RowHeight * 2;

    protected override void OnDrawItem(DrawItemEventArgs e)
    {
        if (e.Index < 0 || e.Index >= Items.Count)
            return;
        bool list = (e.State & DrawItemState.ComboBoxEdit) == 0;
        Rectangle row = e.Bounds;
        if (list && Heading(e.Index) is string heading)
        {
            Rectangle headingBounds = new(row.X, row.Y, row.Width, RowHeight);
            e.Graphics.FillRectangle(SystemBrushes.Control, headingBounds);
            DrawText(heading, headingBounds, SystemColors.ControlText, 7);
            row.Y += RowHeight;
            row.Height -= RowHeight;
        }
        bool selected = (e.State & DrawItemState.Selected) != 0;
        e.Graphics.FillRectangle(selected ? SystemBrushes.Highlight : SystemBrushes.Window, row);
        string caption = AutomaticChoice;
        if (Items[e.Index] is ResolutionPreset size)
        {
            string label = list ? CandidateDetails(size) : "";
            caption = label.Length == 0 ? size.ToString() : $"{size}　{label}";
        }
        else if (list)
        {
            caption = "自動（ウィンドウに合わせる）";
        }
        DrawText(list ? caption : SelectionPrefix + caption, row,
            selected ? SystemColors.HighlightText : SystemColors.WindowText, list ? 15 : 2);
        if (selected && (e.State & DrawItemState.Focus) != 0)
            ControlPaint.DrawFocusRectangle(e.Graphics, row);

        void DrawText(string text, Rectangle bounds, Color color, int indent)
        {
            int padding = indent * DeviceDpi / 96;
            bounds.X += padding;
            bounds.Width -= padding;
            TextRenderer.DrawText(e.Graphics, text, Font, bounds, color,
                TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis);
        }
    }

    protected override void OnDropDown(EventArgs e)
    {
        base.OnDropDown(e);
        var info = new ComboInfo { Size = Marshal.SizeOf<ComboInfo>() };
        if (GetComboBoxInfo(Handle, ref info) && info.List != 0 && _popup.Handle == 0)
            _popup.AssignHandle(info.List);
    }

    protected override void OnDropDownClosed(EventArgs e)
    {
        _popup.ReleaseHandle();
        base.OnDropDownClosed(e);
    }

    protected override void OnHandleDestroyed(EventArgs e)
    {
        _popup.ReleaseHandle();
        base.OnHandleDestroyed(e);
    }

    // The native list contains only resolutions. The top portion of a group's first row is decorative.
    private sealed class PopupList(ResolutionComboBox owner) : NativeWindow
    {
        private const int ItemFromPoint = 0x01A9;
        private const int GetItemRect = 0x0198;

        protected override void WndProc(ref Message m)
        {
            if (m.Msg is 0x0200 or 0x0201 or 0x0202 or 0x0203)
            {
                int item = (int)SendMessage(Handle, ItemFromPoint, 0, m.LParam);
                if ((item >> 16) == 0 && owner.Heading(item & 0xffff) is not null &&
                    SendMessage(Handle, GetItemRect, item, out NativeRect rect) != -1)
                {
                    int y = (short)((long)m.LParam >> 16);
                    if (y >= rect.Top && y < rect.Top + owner.RowHeight)
                        return;
                }
            }
            base.WndProc(ref m);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect { internal int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct ComboInfo
    {
        internal int Size;
        internal NativeRect Item, Button;
        internal int ButtonState;
        internal nint Combo, Edit, List;
    }

    [DllImport("user32.dll")]
    private static extern bool GetComboBoxInfo(nint combo, ref ComboInfo info);

    [DllImport("user32.dll", EntryPoint = "SendMessageW")]
    private static extern nint SendMessage(nint window, int message, nint wParam, nint lParam);

    [DllImport("user32.dll", EntryPoint = "SendMessageW")]
    private static extern nint SendMessage(nint window, int message, nint wParam, out NativeRect rectangle);
}
