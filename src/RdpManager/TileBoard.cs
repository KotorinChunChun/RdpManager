using RdpManager.Core;
using RdpManager.Windows;

namespace RdpManager;

internal enum ThumbnailSize { Small, Medium, Large }

internal sealed class TileBoard : ScrollableControl
{
    private readonly Func<ConnectionEntry, Color> _connectionBorder;
    private readonly Dictionary<SessionTile, DwmThumbnail> _previews = [];
    private readonly List<TileLayout> _layout = [];
    private IReadOnlyList<ConnectionEntry> _cards = [];
    private ConnectionEntry? _pressedCard;
    private Point _pressedAt;
    private bool _activateOnRelease;
    private int _selected;
    private ThumbnailSize _cardSize = ThumbnailSize.Medium;

    internal event Action<ConnectionEntry>? Activated;
    internal event Action<ConnectionEntry, Point>? MenuRequested;
    internal event Action<SessionTile>? DragRequested;
    internal event Action? SelectionChanged;
    internal ConnectionEntry? Selection => _selected < _cards.Count ? _cards[_selected] : null;
    internal int CardCount => _cards.Count;

    internal TileBoard(Func<ConnectionEntry, Color> connectionBorder)
    {
        _connectionBorder = connectionBorder;
        Dock = DockStyle.Fill;
        BackColor = Ui.Canvas;
        Font = Ui.Body;
        AutoScroll = true;
        TabStop = true;
        AccessibleName = "サムネイル";
        DoubleBuffered = true;
        SetStyle(ControlStyles.ResizeRedraw | ControlStyles.Selectable | ControlStyles.StandardDoubleClick, true);
    }

    internal void SetCards(IReadOnlyList<ConnectionEntry> cards)
    {
        ConnectionEntry? selected = Selection;
        var sessions = cards.Where(card => card.Session is not null).Select(card => card.Session).ToHashSet();
        foreach (SessionTile old in _previews.Keys.Where(tile => !sessions.Contains(tile)).ToArray())
        {
            _previews[old].Dispose();
            _previews.Remove(old);
        }
        bool countChanged = cards.Count != _cards.Count;
        _cards = cards;
        int index = selected is null ? -1 : IndexOf(selected.SameTarget);
        _selected = index >= 0 ? index : Math.Clamp(_selected, 0, Math.Max(0, cards.Count - 1));
        if (countChanged)
            Reflow();
        else
            RefreshPreviews();
        if (selected != Selection)
            SelectionChanged?.Invoke();
    }

    internal void SelectProfile(Guid id)
    {
        int index = IndexOf(card => card.Profile?.Id == id);
        if (index >= 0)
            SelectAndReveal(index);
    }

    internal void SelectEntry(ConnectionEntry entry)
    {
        int index = IndexOf(entry.SameTarget);
        if (index >= 0)
            SelectAndReveal(index);
    }

    private int IndexOf(Predicate<ConnectionEntry> match)
    {
        for (int i = 0; i < _cards.Count; i++)
        {
            if (match(_cards[i]))
                return i;
        }
        return -1;
    }

    internal int Columns { get; private set; } = 1;

    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    internal ThumbnailSize CardSize
    {
        get => _cardSize;
        set
        {
            if (_cardSize == value)
                return;
            _cardSize = value;
            Reflow();
        }
    }

    internal void RefreshPreviews()
    {
        if (IsDisposed)
            return;
        UpdatePreviews();
        Invalidate();
    }

    protected override void OnLayout(LayoutEventArgs levent)
    {
        base.OnLayout(levent);
        Reflow();
    }

    protected override void OnVisibleChanged(EventArgs e)
    {
        base.OnVisibleChanged(e);
        UpdatePreviews();
    }

    protected override void OnScroll(ScrollEventArgs se)
    {
        base.OnScroll(se);
        RefreshPreviews();
    }

    protected override void OnMouseWheel(MouseEventArgs e)
    {
        base.OnMouseWheel(e);
        RefreshPreviews();
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        int selected = HitTest(e.Location);
        if (e.Button == MouseButtons.Left)
        {
            _pressedCard = selected >= 0 ? _cards[selected] : null;
            _pressedAt = e.Location;
            _activateOnRelease = e.Clicks == 2;
        }
        if (selected < 0)
            return;
        if (selected == _selected)
            SelectionChanged?.Invoke();
        else
            SelectIndex(selected);
        Focus();
        Invalidate();
        if (e.Button == MouseButtons.Right)
            MenuRequested?.Invoke(_cards[selected], PointToScreen(e.Location));
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (_pressedCard is null || e.Button != MouseButtons.Left ||
            !SessionTabDrag.ExceededThreshold(_pressedAt, e.Location))
            return;
        var session = _pressedCard.Session;
        _pressedCard = null;
        if (session is { IsAlive: true })
            DragRequested?.Invoke(session);
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (e.Button != MouseButtons.Left)
            return;
        var pressed = _pressedCard;
        _pressedCard = null;
        int released = HitTest(e.Location);
        if (_activateOnRelease && released >= 0 && pressed?.SameTarget(_cards[released]) == true)
            Activated?.Invoke(_cards[released]);
    }

    private int HitTest(Point clientPoint)
    {
        Point contentPoint = new(clientPoint.X - AutoScrollPosition.X, clientPoint.Y - AutoScrollPosition.Y);
        return _layout.FindIndex(tile => tile.Card.Contains(contentPoint));
    }

    protected override bool IsInputKey(Keys keyData) =>
        (keyData & Keys.KeyCode) is Keys.Left or Keys.Right or Keys.Up or Keys.Down or Keys.Enter or Keys.Apps ||
        base.IsInputKey(keyData);

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (_cards.Count == 0)
            return;
        switch (e.KeyCode)
        {
            case Keys.Enter:
                Activated?.Invoke(_cards[_selected]);
                break;
            case Keys.Apps:
                Point point = _layout[_selected].Card.Location;
                point.Offset(AutoScrollPosition);
                MenuRequested?.Invoke(_cards[_selected], PointToScreen(point));
                break;
            case Keys.Left:
            case Keys.Right:
            case Keys.Up:
            case Keys.Down:
                int step = e.KeyCode switch { Keys.Left => -1, Keys.Right => 1, Keys.Up => -Columns, _ => Columns };
                SelectAndReveal(Math.Clamp(_selected + step, 0, _cards.Count - 1));
                break;
            default:
                return;
        }
        e.Handled = true;
        e.SuppressKeyPress = true;
    }

    private void SelectIndex(int index)
    {
        if (_selected == index)
            return;
        _selected = index;
        SelectionChanged?.Invoke();
    }

    private void SelectAndReveal(int index)
    {
        SelectIndex(index);
        Rectangle selected = _layout[index].Card;
        if (selected.Top + AutoScrollPosition.Y < 0)
            AutoScrollPosition = new Point(0, selected.Top);
        else if (selected.Bottom + AutoScrollPosition.Y > ClientSize.Height)
            AutoScrollPosition = new Point(0, selected.Height > ClientSize.Height ? selected.Top : selected.Bottom - ClientSize.Height);
        RefreshPreviews();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        if (_cards.Count == 0)
        {
            TextRenderer.DrawText(e.Graphics, "表示する接続先がありません", Ui.Heading,
                ClientRectangle, Ui.Muted, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
            return;
        }

        Point scroll = AutoScrollPosition;
        using var border = new Pen(Ui.Line);
        using var focus = new Pen(Ui.Accent, 2);
        using var connection = new Pen(Ui.Line, 2);
        using var preview = new SolidBrush(Color.FromArgb(30, 50, 78));
        using var standby = new SolidBrush(Ui.Canvas);
        using var selection = new SolidBrush(Color.FromArgb(218, 231, 255));
        const TextFormatFlags textOptions = TextFormatFlags.Left | TextFormatFlags.VerticalCenter |
            TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix;
        for (int index = 0; index < _layout.Count; index++)
        {
            var geometry = _layout[index];
            var card = Offset(geometry.Card, scroll);
            if (!e.ClipRectangle.IntersectsWith(card))
                continue;
            var entry = _cards[index];
            var tile = entry.Session is { IsAlive: true } session ? session : null;
            var image = Offset(geometry.Image, scroll);
            e.Graphics.FillRectangle(Brushes.White, card);
            e.Graphics.FillRectangle(tile is null ? standby : preview, image);
            var label = Offset(geometry.Label, scroll);
            bool selected = index == _selected;
            if (selected)
                e.Graphics.FillRectangle(selection, Rectangle.FromLTRB(card.Left + 1, card.Top + 1, card.Right, image.Top));
            string? host = entry.Host;
            Color color = _connectionBorder(entry);
            if (color.IsEmpty)
            {
                e.Graphics.DrawRectangle(selected ? focus : border, card);
            }
            else
            {
                connection.Color = color;
                e.Graphics.DrawRectangle(connection, card);
                if (selected && Focused)
                    ControlPaint.DrawFocusRectangle(e.Graphics, label);
            }
            TextRenderer.DrawText(e.Graphics, entry.Name, Ui.Bold, label, Ui.Ink, textOptions);
            TextRenderer.DrawText(e.Graphics, entry.Status, Font, Offset(geometry.Status, scroll), Ui.Muted, textOptions);
            if (tile is null)
            {
                TextRenderer.DrawText(e.Graphics, host, Font, Rectangle.Inflate(image, -5, 0), Ui.Muted,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis |
                    TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);
                continue;
            }
            if (tile.IsMinimized || !_previews.ContainsKey(tile) || !ClientRectangle.Contains(image))
            {
                if (tile.Managed?.Preview is Bitmap cached)
                    e.Graphics.DrawImage(cached, DwmThumbnail.FitDestination(image, cached.Size));
                else
                    TextRenderer.DrawText(e.Graphics, tile.IsHosted ? "結合中" : tile.IsMinimized ? "最小化中" : "プレビュー",
                        Font, image, Ui.SidebarInk, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
            }
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            foreach (var thumbnail in _previews.Values)
                thumbnail.Dispose();
            _previews.Clear();
        }
        base.Dispose(disposing);
    }

    private void Reflow()
    {
        _layout.Clear();
        int padding = LogicalToDeviceUnits(9);
        int top = LogicalToDeviceUnits(32);
        int bottom = LogicalToDeviceUnits(25);
        int available = ClientSize.Width - SystemInformation.VerticalScrollBarWidth - padding;
        int preferredWidth = LogicalToDeviceUnits(CardSize switch
        {
            ThumbnailSize.Small => 160,
            ThumbnailSize.Large => 335,
            _ => 230
        });
        Columns = Math.Max(1, available / (preferredWidth + padding));
        int usableWidth = available - padding * Columns;
        int width = Math.Clamp(usableWidth / Columns, 1, preferredWidth * 5 / 4);
        int height = top + width * 9 / 16 + bottom;
        for (int index = 0; index < _cards.Count; index++)
        {
            int x = padding + index % Columns * (width + padding);
            int y = padding + index / Columns * (height + padding);
            var card = new Rectangle(x, y, width, height);
            var image = new Rectangle(x + 1, y + top, Math.Max(0, width - 1), height - top - bottom);
            var label = new Rectangle(x + padding, y, Math.Max(0, width - padding * 2), top);
            var status = new Rectangle(x + padding, y + height - bottom, Math.Max(0, width - padding * 2), bottom);
            _layout.Add(new TileLayout(card, image, label, status));
        }
        var minSize = new Size(0, _cards.Count == 0 ? 0 : _layout[^1].Card.Bottom + padding);
        if (AutoScrollMinSize != minSize)
            AutoScrollMinSize = minSize;
        RefreshPreviews();
    }

    private void UpdatePreviews()
    {
        Form? host = FindForm();
        if (host is null || !host.IsHandleCreated || !Visible || !IsHandleCreated || host.WindowState == FormWindowState.Minimized)
        {
            foreach (var thumbnail in _previews.Values)
                thumbnail.Hide();
            return;
        }
        Point origin = host.PointToClient(PointToScreen(Point.Empty));
        Point scroll = AutoScrollPosition;
        for (int i = 0; i < _layout.Count; i++)
        {
            if (_cards[i].Session is not SessionTile tile)
                continue;
            Rectangle image = Offset(_layout[i].Image, scroll);
            _previews.TryGetValue(tile, out DwmThumbnail? thumbnail);
            if (tile.IsHosted || tile.Managed is { CanUseLiveThumbnail: false })
            {
                thumbnail?.Dispose();
                _previews.Remove(tile);
                continue;
            }
            if (tile.IsMinimized || !tile.IsAlive || image.IsEmpty || !ClientRectangle.Contains(image))
            {
                thumbnail?.Hide();
                continue;
            }
            thumbnail ??= DwmThumbnail.Attach(host.Handle, tile.CurrentHandle);
            if (thumbnail is null)
                continue;
            _previews[tile] = thumbnail;
            if (!thumbnail.Update(Offset(image, origin)))
            {
                thumbnail.Dispose();
                _previews.Remove(tile);
            }
        }
    }

    private static Rectangle Offset(Rectangle rect, Point offset)
    {
        rect.Offset(offset);
        return rect;
    }

    private sealed record TileLayout(Rectangle Card, Rectangle Image, Rectangle Label, Rectangle Status);
}
