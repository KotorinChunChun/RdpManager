using RdpManager.Windows;

namespace RdpManager;

internal sealed class SessionToolRow : Panel
{
    private readonly Dictionary<Control, QuickResolutionField> _resolutions;
    private readonly Control[] _left;
    private readonly Control[] _right;
    private readonly Control[] _windowCommands;
    private readonly Control[] _priority;
    private readonly HashSet<Control> _unavailable = [];
    private readonly ToolbarButton _more;
    private readonly ContextMenuStrip _menu = new() { Font = Ui.Body };
    private Control[] _overflow = [];
    private bool _arranging;
    private Control? _destination;
    private Control? _foldedResolution;
    private Control[] _monitorFields = [];
    private int _remoteResolutionCount;
    private Rectangle? _pinGap;

    internal SessionToolRow(IReadOnlyList<QuickResolutionField> resolutions, Control[] left, Control[] right,
        Control[] windowCommands, Control[] priority, Control desktop, ToolTip hint, Action menuClosed)
    {
        _resolutions = resolutions.ToDictionary(field => (Control)field.Input);
        _left = left;
        _right = right;
        _windowCommands = windowCommands;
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

    internal int MinimumVisibleWidth => Padding.Horizontal + MoreWidth +
        _windowCommands.Where(IsAvailable).Sum(WidthOf);

    private int MoreWidth => LogicalToDeviceUnits(52) + _more.Margin.Horizontal;

    internal void SetAvailable(bool available, params Control[] commands)
    {
        bool changed = false;
        foreach (Control command in commands)
            changed |= available ? _unavailable.Remove(command) : _unavailable.Add(command);
        if (changed)
            PerformLayout();
    }

    internal void ConfigureResolutionGroup(Control destination, Control folded, Control[] fields)
    {
        _destination = destination;
        _foldedResolution = folded;
        _monitorFields = fields;
        PerformLayout();
    }

    internal void SetRemoteResolutionCount(int count)
    {
        _remoteResolutionCount = Math.Clamp(count, 0, _monitorFields.Length);
        PerformLayout();
    }

    internal void SetPinGap(Rectangle? gap)
    {
        if (_pinGap == gap)
            return;
        _pinGap = gap;
        PerformLayout();
    }

    private bool IsAvailable(Control control) => !_unavailable.Contains(control);

    private static int WidthOf(Control control) => control.Width + control.Margin.Horizontal;

    public override Size GetPreferredSize(Size proposedSize)
    {
        int width = Commands(fold: false).Sum(WidthOf) + Padding.Horizontal;
        int height = Controls.Cast<Control>().Select(control => control.Height + control.Margin.Vertical)
            .DefaultIfEmpty().Max() + Padding.Vertical;
        return new Size(proposedSize.Width > 0 ? Math.Min(proposedSize.Width, width) : width, height);
    }

    protected override void OnLayout(LayoutEventArgs e)
    {
        if (_arranging || _more is null)
            return;
        _arranging = true;
        try
        {
            ArrangeTools();
            base.OnLayout(e);
        }
        finally
        {
            _arranging = false;
        }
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
        int index = Array.IndexOf(_monitorFields, control);
        return index < 0 || (!fold && index < _remoteResolutionCount);
    }).ToArray();

    private Control[][] Blocks(Control[] commands)
    {
        var result = new List<Control[]>();
        foreach (Control command in commands)
        {
            if (command == _destination)
            {
                result.Add([command, .. commands.SkipWhile(control => control != command).Skip(1)
                    .TakeWhile(control => _resolutions.ContainsKey(control) || control == _foldedResolution)]);
            }
            else if (result.Count == 0 || !result[^1].Contains(command))
                result.Add([command]);
        }
        return result.ToArray();
    }

    private void ArrangeTools()
    {
        int total = ClientSize.Width;
        bool compact = total < Padding.Horizontal + LogicalToDeviceUnits(34);
        int leftPadding = compact ? 0 : Padding.Left;
        int rightEdge = Math.Max(leftPadding, total - (compact ? 0 : Padding.Right));
        int leftWidth = (_pinGap is Rectangle gap ? Math.Clamp(gap.Left, leftPadding, rightEdge) : rightEdge) - leftPadding;
        int rightWidth = _pinGap is Rectangle pin ? rightEdge - Math.Clamp(pin.Right, leftPadding, rightEdge) : 0;

        var commands = Commands(fold: false);
        var blocks = Blocks(commands);
        int split = FindSplit(blocks, leftWidth, rightWidth);
        if (split < 0 && _remoteResolutionCount > 1)
        {
            commands = Commands(fold: true);
            blocks = Blocks(commands);
            split = FindSplit(blocks, leftWidth, rightWidth);
        }
        var left = new HashSet<Control>();
        var right = new HashSet<Control>();
        bool overflowOnRight = _pinGap.HasValue && rightWidth >= leftWidth;
        if (split >= 0)
        {
            left.UnionWith(blocks.Take(split).SelectMany(block => block));
            right.UnionWith(blocks.Skip(split).SelectMany(block => block));
        }
        else
        {
            int leftRemaining = leftWidth - (overflowOnRight ? 0 : MoreWidth);
            int rightRemaining = rightWidth - (overflowOnRight ? MoreWidth : 0);
            foreach (var block in blocks.OrderBy(block => block.Min(control => Array.IndexOf(_priority, control))))
            {
                int needed = block.Sum(WidthOf);
                if (leftRemaining >= needed && (rightRemaining < needed || leftRemaining >= rightRemaining))
                {
                    left.UnionWith(block);
                    leftRemaining -= needed;
                }
                else if (rightRemaining >= needed)
                {
                    right.UnionWith(block);
                    rightRemaining -= needed;
                }
            }
        }

        Control[] overflow = commands.Where(control => !left.Contains(control) && !right.Contains(control)).ToArray();
        if (_menu.Visible && !_overflow.SequenceEqual(overflow))
            _menu.Close();
        _overflow = overflow;

        int moreWidth = overflow.Length == 0 ? 0 : Math.Min(MoreWidth, overflowOnRight ? rightWidth : leftWidth);
        int centerY = Padding.Top + Math.Max(0, ClientSize.Height - Padding.Vertical) / 2;
        if (_pinGap.HasValue)
        {
            int leftX = leftPadding + leftWidth - commands.Where(left.Contains).Sum(WidthOf) -
                (overflowOnRight ? 0 : moreWidth);
            int rightX = rightEdge - rightWidth;
            foreach (Control control in commands)
            {
                if (left.Contains(control)) Place(control, ref leftX);
                if (right.Contains(control)) Place(control, ref rightX);
            }
            PlaceMore(overflowOnRight ? rightX : leftX);
        }
        else
        {
            int leftX = leftPadding;
            int rightX = rightEdge - _right.Where(left.Contains).Sum(WidthOf) - moreWidth;
            foreach (Control control in _left.Where(left.Contains)) Place(control, ref leftX);
            PlaceMore(rightX);
            rightX += moreWidth;
            foreach (Control control in _right.Where(left.Contains)) Place(control, ref rightX);
        }

        foreach (Control control in _left.Concat(_right))
            control.Visible = left.Contains(control) || right.Contains(control);

        void Place(Control control, ref int x)
        {
            control.Location = new Point(x + control.Margin.Left, centerY - control.Height / 2);
            x += WidthOf(control);
        }

        void PlaceMore(int x)
        {
            if (moreWidth > 0)
            {
                int margin = Math.Min(_more.Margin.Right, Math.Max(0, moreWidth - LogicalToDeviceUnits(34)));
                _more.SetBounds(x, centerY - _more.Height / 2, moreWidth - margin, _more.Height);
            }
            _more.Visible = moreWidth > 0;
        }
    }

    private static int FindSplit(Control[][] blocks, int leftWidth, int rightWidth)
    {
        int total = blocks.Sum(block => block.Sum(WidthOf));
        int left = 0;
        int split = -1;
        long best = long.MaxValue;
        for (int index = 0; index <= blocks.Length; index++)
        {
            int right = total - left;
            long difference = Math.Abs((long)left * rightWidth - (long)right * leftWidth);
            if (left <= leftWidth && right <= rightWidth && difference < best)
            {
                split = index;
                best = difference;
            }
            if (index < blocks.Length) left += blocks[index].Sum(WidthOf);
        }
        return split;
    }

    private void OpenMenu()
    {
        while (_menu.Items.Count > 0)
            _menu.Items[0].Dispose();
        foreach (Control command in _overflow)
        {
            if (_resolutions.TryGetValue(command, out var resolution))
            {
                _menu.Items.Add(resolution.CreateMenuItem());
                continue;
            }
            if (command is ToolbarButton button)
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
        }
        if (_menu.Items.Count > 0)
            _menu.Show(_more, new Point(0, _more.Height));
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
            _menu.Dispose();
        base.Dispose(disposing);
    }
}
