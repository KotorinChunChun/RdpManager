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

    private bool IsAvailable(Control control) => !_unavailable.Contains(control);

    private static int WidthOf(Control control) => control.Width + control.Margin.Horizontal;

    public override Size GetPreferredSize(Size proposedSize)
    {
        int width = _left.Concat(_right).Where(IsAvailable).Sum(WidthOf) + Padding.Horizontal;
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

    private void ArrangeTools()
    {
        var commands = _left.Concat(_right).Where(IsAvailable).ToArray();
        bool compact = ClientSize.Width < Padding.Horizontal + LogicalToDeviceUnits(34);
        int leftPadding = compact ? 0 : Padding.Left;
        int rightPadding = compact ? 0 : Padding.Right;
        int width = Math.Max(0, ClientSize.Width - leftPadding - rightPadding);
        var shown = new HashSet<Control>();
        bool hasOverflow = commands.Sum(WidthOf) > width;
        if (hasOverflow)
        {
            int remaining = Math.Max(0, width - MoreWidth);
            foreach (Control control in _priority.Where(IsAvailable))
            {
                int needed = WidthOf(control);
                if (needed <= remaining)
                {
                    shown.Add(control);
                    remaining -= needed;
                }
            }
        }
        else
            shown.UnionWith(commands);

        Control[] overflow = commands.Where(control => !shown.Contains(control)).ToArray();
        if (_menu.Visible && !_overflow.SequenceEqual(overflow))
            _menu.Close();
        _overflow = overflow;

        int rightWidth = _right.Where(shown.Contains).Sum(WidthOf);
        int moreWidth = hasOverflow ? Math.Min(MoreWidth, width) : 0;
        int rightX = ClientSize.Width - rightPadding - rightWidth - moreWidth;
        int leftX = leftPadding;
        int centerY = Padding.Top + Math.Max(0, ClientSize.Height - Padding.Vertical) / 2;
        foreach (Control control in _left)
            Place(control, shown.Contains(control), ref leftX);
        if (hasOverflow && moreWidth > 0)
        {
            // When a split pane is dragged to its minimum, keep the menu itself inside it.
            int margin = Math.Min(_more.Margin.Right, Math.Max(0, moreWidth - LogicalToDeviceUnits(34)));
            _more.SetBounds(rightX, centerY - _more.Height / 2, moreWidth - margin, _more.Height);
            rightX += moreWidth;
        }
        _more.Visible = hasOverflow && moreWidth > 0;
        foreach (Control control in _right)
            Place(control, shown.Contains(control), ref rightX);

        void Place(Control control, bool visible, ref int x)
        {
            if (visible)
            {
                control.Location = new Point(x + control.Margin.Left, centerY - control.Height / 2);
                x += WidthOf(control);
            }
            control.Visible = visible;
        }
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
