using RdpManager.Windows;

namespace RdpManager;

internal sealed class SessionToolRow : Panel
{
    private readonly HashSet<Control> _resolutions;
    private readonly Control[] _left;
    private readonly Control[] _right;
    private readonly Control[] _priority;
    private readonly HashSet<Control> _unavailable = [];
    private readonly ToolbarButton _more;
    private readonly ContextMenuStrip _menu = new() { Font = Ui.Body };
    private Control[] _overflow = [];
    private bool _arranging;
    private Control? _foldedResolution;
    private Control[] _monitorFields = [];
    private int _remoteResolutionMask;
    private Control? _recordCommand;
    private Control? _recordMenu;
    private Rectangle? _pinGap;

    internal SessionToolRow(IReadOnlyList<QuickResolutionField> resolutions, Control[] left, Control[] right,
        Control[] windowCommands, Control[] priority, Control desktop, ToolTip hint, Action menuClosed)
    {
        _resolutions = resolutions.Select(field => (Control)field.Input).ToHashSet();
        _left = left;
        _right = right;
        _priority = [.. windowCommands, .. priority];
        _more = new ToolbarButton("その他", ToolbarIcon.More, hint, (_, _) => OpenMenu(), opensMenu: true);
        new RemoteClickMenuDismissal(_menu, desktop);
        _menu.Closed += (_, _) => menuClosed();

        SuspendLayout();
        Dock = DockStyle.Fill;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        Margin = Padding.Empty;
        Padding = new Padding(8, 5, 4, 5);
        Controls.AddRange([.. left, _more, .. right]);
        foreach (Control control in Controls)
            control.Anchor = AnchorStyles.Top | AnchorStyles.Left;
        ResumeLayout();
    }

    internal bool IsMenuOpen => _menu.Visible;
    private int MoreWidth => LogicalToDeviceUnits(52) + _more.Margin.Horizontal;

    internal void SetAvailable(bool available, params Control[] commands)
    {
        bool changed = false;
        foreach (Control command in commands)
            changed |= available ? _unavailable.Remove(command) : _unavailable.Add(command);
        if (changed) PerformLayout();
    }

    internal void ConfigureResolutionGroup(Control folded, Control[] fields)
    {
        _foldedResolution = folded;
        _monitorFields = fields;
        PerformLayout();
    }

    internal void PairRecordingCommands(Control command, Control menu)
    {
        _recordCommand = command;
        _recordMenu = menu;
        PerformLayout();
    }

    internal void SetRemoteResolutionCount(int count) =>
        ApplyResolutionMask((1 << Math.Clamp(count, 0, _monitorFields.Length)) - 1);

    internal void SetRemoteResolutionScreens(IEnumerable<int> screens) =>
        ApplyResolutionMask(screens.Aggregate(0, (mask, index) => mask | (1 << index)));

    private void ApplyResolutionMask(int mask)
    {
        if (_remoteResolutionMask == mask) return;
        _remoteResolutionMask = mask;
        PerformLayout();
    }

    internal int ExpandedWidth => Commands(fold: false).Sum(WidthOf) + Padding.Horizontal;

    internal void SetPinGap(Rectangle? gap)
    {
        if (_pinGap == gap) return;
        _pinGap = gap;
        PerformLayout();
    }

    private bool IsAvailable(Control control) => !_unavailable.Contains(control);
    private bool IsVisibleResolution(Control control)
    {
        if (!IsAvailable(control)) return false;
        int index = Array.IndexOf(_monitorFields, control);
        return index < 0 || (_remoteResolutionMask & (1 << index)) != 0;
    }

    private static int WidthOf(Control control) => control.Width + control.Margin.Horizontal;

    public override Size GetPreferredSize(Size proposedSize)
    {
        int width = ExpandedWidth;
        int height = Controls.Cast<Control>().Select(control => control.Height + control.Margin.Vertical)
            .DefaultIfEmpty().Max() + Padding.Vertical;
        return new Size(proposedSize.Width > 0 ? Math.Min(proposedSize.Width, width) : width, height);
    }

    protected override void OnLayout(LayoutEventArgs e)
    {
        if (_arranging || _more is null) return;
        _arranging = true;
        try
        {
            ArrangeTools();
            base.OnLayout(e);
        }
        finally { _arranging = false; }
    }

    protected override void OnDpiChangedAfterParent(EventArgs e)
    {
        base.OnDpiChangedAfterParent(e);
        PerformLayout();
        Parent?.PerformLayout(this, nameof(PreferredSize));
    }

    private Control[] Commands(bool fold) => _left.Concat(_right).Where(control =>
    {
        if (!IsAvailable(control)) return false;
        if (control == _foldedResolution) return fold;
        return !_resolutions.Contains(control) || !fold && IsVisibleResolution(control);
    }).ToArray();

    private Control[][] Blocks(Control[] commands)
    {
        var blocks = new List<Control[]>();
        for (int i = 0; i < commands.Length; i++)
        {
            Control command = commands[i];
            if (_resolutions.Contains(command))
            {
                int start = i;
                while (i + 1 < commands.Length && _resolutions.Contains(commands[i + 1])) i++;
                blocks.Add(commands[start..(i + 1)]);
            }
            else if (command == _recordCommand && i + 1 < commands.Length && commands[i + 1] == _recordMenu)
                blocks.Add([command, commands[++i]]);
            else
                blocks.Add([command]);
        }
        return [.. blocks];
    }

    private void ArrangeTools()
    {
        int leftEdge = ClientSize.Width < Padding.Horizontal + LogicalToDeviceUnits(34) ? 0 : Padding.Left;
        int rightEdge = Math.Max(leftEdge, ClientSize.Width - (leftEdge == 0 ? 0 : Padding.Right));
        int leftEnd = _pinGap is { } gap ? Math.Clamp(gap.Left, leftEdge, rightEdge) : rightEdge;
        int rightStart = _pinGap is { } pin ? Math.Clamp(pin.Right, leftEnd, rightEdge) : rightEdge;
        int leftWidth = leftEnd - leftEdge, rightWidth = rightEdge - rightStart;

        var commands = Commands(fold: false);
        var blocks = Blocks(commands);
        int split = FindSplit(blocks, leftWidth, rightWidth);
        if (split < 0 && _foldedResolution is not null && _resolutions.Any(IsVisibleResolution))
        {
            commands = Commands(fold: true);
            blocks = Blocks(commands);
            split = FindSplit(blocks, leftWidth, rightWidth);
        }

        bool moreOnRight = rightWidth >= MoreWidth && rightWidth >= leftWidth;
        if (split < 0)
        {
            if (!moreOnRight && leftWidth < MoreWidth && rightWidth >= MoreWidth) moreOnRight = true;
            int leftRoom = Math.Max(0, leftWidth - (moreOnRight ? 0 : MoreWidth));
            int rightRoom = Math.Max(0, rightWidth - (moreOnRight ? MoreWidth : 0));
            // In a very narrow pane keep the dedicated resolution control even if "Other" cannot fit with it.
            if (_foldedResolution is not null && WidthOf(_foldedResolution) > Math.Max(leftRoom, rightRoom))
            {
                leftRoom = leftWidth;
                rightRoom = rightWidth;
            }
            var selected = new HashSet<Control[]>();
            foreach (var block in blocks.OrderBy(block => block.Min(Priority)))
            {
                selected.Add(block);
                if (FindSplit(blocks.Where(selected.Contains).ToArray(), leftRoom, rightRoom) < 0)
                    selected.Remove(block);
            }
            blocks = blocks.Where(selected.Contains).ToArray();
            split = FindSplit(blocks, leftRoom, rightRoom);
        }

        Control[] first = blocks.Take(Math.Max(0, split)).SelectMany(block => block).ToArray();
        Control[] second = blocks.Skip(Math.Max(0, split)).SelectMany(block => block).ToArray();
        HashSet<Control> visible = [.. first, .. second];
        Control[] overflow = commands.Where(control => !visible.Contains(control) &&
            control != _foldedResolution && !_resolutions.Contains(control)).ToArray();
        if (_menu.Visible && !_overflow.SequenceEqual(overflow)) _menu.Close();
        _overflow = overflow;
        int leftSpare = leftWidth - first.Sum(WidthOf), rightSpare = rightWidth - second.Sum(WidthOf);
        if (moreOnRight && rightSpare < MoreWidth && leftSpare >= MoreWidth) moreOnRight = false;
        if (!moreOnRight && leftSpare < MoreWidth && rightSpare >= MoreWidth) moreOnRight = true;
        int moreWidth = overflow.Length > 0 && (moreOnRight ? rightSpare : leftSpare) >= MoreWidth ? MoreWidth : 0;
        _more.Visible = moreWidth > 0;
        int centerY = Padding.Top + Math.Max(0, ClientSize.Height - Padding.Vertical) / 2;
        PlaceSection(first, leftEdge, leftEnd, !moreOnRight);
        PlaceSection(second, rightStart, rightEdge, moreOnRight);
        foreach (Control control in _left.Concat(_right))
            control.Visible = visible.Contains(control);

        int Priority(Control control)
        {
            if (control == _foldedResolution) return -1;
            int index = Array.IndexOf(_priority, control);
            return index >= 0 ? index : int.MaxValue;
        }

        void PlaceSection(Control[] section, int start, int end, bool showMore)
        {
            int leftX = start;
            foreach (Control control in section.Where(_left.Contains)) Place(control, ref leftX);
            int rightX = end - section.Where(_right.Contains).Sum(WidthOf);
            if (showMore && moreWidth > 0)
                _more.SetBounds(rightX - moreWidth, centerY - _more.Height / 2, moreWidth - _more.Margin.Right, _more.Height);
            foreach (Control control in section.Where(_right.Contains)) Place(control, ref rightX);
        }

        void Place(Control control, ref int x)
        {
            control.Location = new Point(x + control.Margin.Left, centerY - control.Height / 2);
            x += WidthOf(control);
        }
    }

    private int FindSplit(Control[][] blocks, int leftWidth, int rightWidth)
    {
        int[] widths = blocks.Select(block => block.Sum(WidthOf)).ToArray();
        int total = widths.Sum(), used = 0, best = int.MaxValue, result = -1;
        int preferred = blocks.Count(block => _left.Contains(block[0]));
        for (int index = 0; index <= widths.Length; index++)
        {
            int distance = Math.Abs(index - preferred);
            if (used <= leftWidth && total - used <= rightWidth && distance < best)
            {
                result = index;
                best = distance;
            }
            if (index < widths.Length) used += widths[index];
        }
        return result;
    }

    private void OpenMenu()
    {
        while (_menu.Items.Count > 0) _menu.Items[0].Dispose();
        foreach (ToolbarButton button in _overflow.OfType<ToolbarButton>())
        {
            var item = new ToolStripMenuItem(button.AccessibleName)
            {
                Enabled = button.Enabled,
                Checked = button.ToggleState == true
            };
            item.Click += (_, _) =>
            {
                _menu.Close();
                button.InvokeFromMenu(_more);
            };
            _menu.Items.Add(item);
        }
        if (_menu.Items.Count > 0)
            _menu.Show(_more, new Point(0, _more.Height));
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _menu.Dispose();
        base.Dispose(disposing);
    }
}
