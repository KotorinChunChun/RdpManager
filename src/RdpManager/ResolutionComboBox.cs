using System.Runtime.InteropServices;
using RdpManager.Core;

namespace RdpManager;

internal sealed class ResolutionComboBox : ComboBox
{
    internal const string AutomaticChoice = "自動";
    internal const string ShowAllChoice = "すべて表示";
    internal const string CustomChoice = "カスタム…";
    private int RowHeight => Math.Max(Font.Height + 5, DeviceDpi * 23 / 96);
    private readonly Dictionary<ResolutionPreset, string> _headings = [];
    private IReadOnlyDictionary<ResolutionPreset, string> _labels = ResolutionPresetStore.DefaultLabels;
    private readonly PopupList _popup;
    private IReadOnlyList<ResolutionPreset>? _allChoices;
    private IReadOnlyList<ResolutionPreset> _filteredChoices = [];
    private bool _customExpanded;
    private IReadOnlyList<string>? _groupOrder;
    private bool _includeAutomatic;
    private bool _includeCustom;
    private bool _reopening;
    private object? _selectionBeforeOpen;
    private string? _textBeforeOpen;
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
        new[] { _labels.GetValueOrDefault(size, ""), DescribeFit(size, CandidateViewport) }.Where(value => value.Length > 0));

    internal ResolutionComboBox()
    {
        DrawMode = DrawMode.OwnerDrawVariable;
        IntegralHeight = false;
        MaxDropDownItems = 32;
        _popup = new PopupList(this);
    }

    internal void LoadChoices(ResolutionPresetStore store, ResolutionPreset? current = null,
        bool includeCustom = false, bool includeAutomatic = false)
    {
        IReadOnlyList<ResolutionPreset> choices;
        IReadOnlyList<string> groups;
        IReadOnlyDictionary<ResolutionPreset, string> labels;
        IReadOnlyList<ResolutionPreset>? allChoices = null;
        try
        {
            (choices, groups, labels) = store.GetSelection(out allChoices);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or System.Text.Json.JsonException)
        {
            choices = ResolutionPresetStore.DefaultSizes;
            groups = ResolutionPresetStore.DefaultGroupOrder;
            labels = ResolutionPresetStore.DefaultLabels;
        }
        if (current is { } size && !choices.Contains(size) && (!includeCustom || allChoices?.Contains(size) == true))
            choices = [.. choices, size];
        SetChoices(choices, includeAutomatic, groups, labels, allChoices, includeCustom);
        SelectedItem = current is { } selected && Items.Contains(selected) ? selected : includeCustom ? CustomChoice : null;
    }

    internal void SetChoices(IReadOnlyList<ResolutionPreset> choices, bool includeAutomatic = false,
        IReadOnlyList<string>? groupOrder = null, IReadOnlyDictionary<ResolutionPreset, string>? labels = null,
        IReadOnlyList<ResolutionPreset>? allChoices = null, bool includeCustom = false)
    {
        _labels = labels ?? ResolutionPresetStore.DefaultLabels;
        _groupOrder = groupOrder;
        _includeAutomatic = includeAutomatic;
        _includeCustom = includeCustom;
        _allChoices = allChoices is not null && allChoices.Except(choices).Any() ? allChoices : null;
        _filteredChoices = choices;
        _customExpanded = false;
        Populate(choices, _allChoices is not null);
    }

    internal void SetCustomExpansion(bool expanded)
    {
        var all = _allChoices;
        if (_customExpanded == expanded || all is null || !_includeCustom) return;
        object? selected = SelectedItem;
        _customExpanded = expanded;
        Populate(WithCurrent(expanded ? all : _filteredChoices, selected), showAll: !expanded);
        SelectedItem = selected;
    }

    private void Populate(IReadOnlyList<ResolutionPreset> choices, bool showAll)
    {
        Items.Clear();
        _headings.Clear();
        if (_includeAutomatic)
            Items.Add(AutomaticChoice);
        if (showAll)
            Items.Add(ShowAllChoice);
        if (_includeCustom)
            Items.Add(CustomChoice);
        foreach (var group in OrderedGroups(choices))
        {
            _headings.Add(group.First(), group.Key);
            foreach (var choice in group)
                Items.Add(choice);
        }
    }

    private string? Heading(int index) => index >= 0 && index < Items.Count && Items[index] is ResolutionPreset size &&
        _headings.TryGetValue(size, out string? heading) ? heading : null;

    private IEnumerable<IGrouping<string, ResolutionPreset>> OrderedGroups(IEnumerable<ResolutionPreset> choices)
    {
        var groups = (_groupOrder ?? ResolutionPresetStore.DefaultGroupOrder).ToArray();
        return choices.GroupBy(size => size.RatioGroup).OrderBy(group => Array.IndexOf(groups, group.Key));
    }

    internal void AddMenuChoices(ToolStripMenuItem menu, Action<object> apply)
    {
        if (_includeAutomatic)
            AddChoice(menu, AutomaticChoice, AutomaticChoice);
        if (_allChoices is { } all)
        {
            var showAll = new ToolStripMenuItem(ShowAllChoice);
            menu.DropDownItems.Add(showAll);
            AddGroups(showAll, WithCurrent(all, SelectedItem), inline: true);
        }
        AddGroups(menu, Items.OfType<ResolutionPreset>());

        void AddGroups(ToolStripMenuItem parent, IEnumerable<ResolutionPreset> resolutions, bool inline = false)
        {
            foreach (var group in OrderedGroups(resolutions))
            {
                ToolStripMenuItem target = parent;
                if (inline)
                    parent.DropDownItems.Add(new ToolStripLabel(group.Key) { ForeColor = SystemColors.GrayText });
                else
                {
                    target = new ToolStripMenuItem(group.Key);
                    parent.DropDownItems.Add(target);
                }
                foreach (var size in group)
                {
                    string suffix = CandidateDetails(size);
                    AddChoice(target, size, suffix.Length == 0 ? size.ToString() : $"{size}　{suffix}");
                }
            }
        }

        void AddChoice(ToolStripMenuItem parent, object choice, string label)
        {
            var entry = new ToolStripMenuItem(label) { Checked = Equals(choice, SelectedItem) };
            entry.Click += (_, _) => apply(choice);
            parent.DropDownItems.Add(entry);
        }
    }

    private static IReadOnlyList<ResolutionPreset> WithCurrent(IReadOnlyList<ResolutionPreset> choices, object? current) =>
        current is ResolutionPreset size && !choices.Contains(size) ? [.. choices, size] : choices;

    protected override void OnSelectionChangeCommitted(EventArgs e)
    {
        if (!Equals(SelectedItem, ShowAllChoice) || _allChoices is not { } all)
        {
            base.OnSelectionChangeCommitted(e);
            SetCustomExpansion(Equals(SelectedItem, CustomChoice));
            return;
        }

        // A native combo closes after a selection commits. Expand and reopen after that message finishes.
        object? previous = _selectionBeforeOpen;
        string? previousText = _textBeforeOpen;
        BeginInvoke(() =>
        {
            _reopening = true;
            try
            {
                SetChoices(WithCurrent(all, previous), _includeAutomatic, _groupOrder, _labels, includeCustom: _includeCustom);
                SelectedItem = previous;
                if (previous is null && DropDownStyle != ComboBoxStyle.DropDownList)
                    Text = previousText ?? "";
                DroppedDown = true;
            }
            finally { _reopening = false; }
        });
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
            string? label = list ? CandidateDetails(size) : _labels.GetValueOrDefault(size);
            caption = size.WithLabel(label);
        }
        else if (Equals(Items[e.Index], ShowAllChoice))
        {
            caption = ShowAllChoice;
        }
        else if (Equals(Items[e.Index], CustomChoice))
        {
            caption = CustomChoice;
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
        if (!_reopening)
            base.OnDropDown(e);
        _selectionBeforeOpen = SelectedItem;
        _textBeforeOpen = Text;
        var info = new ComboInfo { Size = Marshal.SizeOf<ComboInfo>() };
        if (GetComboBoxInfo(Handle, ref info) && info.List != 0)
        {
            if (_popup.Handle == 0) _popup.AssignHandle(info.List);
            BeginInvoke(() => { if (DroppedDown && _popup.Handle != 0) SizePopup(_popup.Handle); });
        }
    }

    private void SizePopup(nint list)
    {
        Rectangle combo = RectangleToScreen(ClientRectangle);
        Rectangle area = Screen.FromRectangle(combo).WorkingArea;
        Rectangle popup = PopupBounds(combo, area, RowHeight, Items.Count + _headings.Count, DropDownWidth);
        if (!popup.IsEmpty)
            SetWindowPos(list, 0, popup.X, popup.Y, popup.Width, popup.Height, 0x0014);
    }

    internal static Rectangle PopupBounds(Rectangle combo, Rectangle area, int rowHeight, int rows, int widthRequested)
    {
        int desired = Math.Min(32, rows) * rowHeight + 2;
        int below = Math.Max(0, area.Bottom - combo.Bottom);
        int above = Math.Max(0, combo.Top - area.Top);
        bool up = desired > below && above > below;
        int height = Math.Min(desired, up ? above : below);
        int width = Math.Min(widthRequested, area.Width);
        int left = Math.Clamp(combo.Left, area.Left, area.Right - width);
        return rows > 0 && height > 0 && width > 0
            ? new Rectangle(left, up ? combo.Top - height : combo.Bottom, width, height) : Rectangle.Empty;
    }

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(nint window, nint after, int x, int y, int width, int height, uint flags);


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
