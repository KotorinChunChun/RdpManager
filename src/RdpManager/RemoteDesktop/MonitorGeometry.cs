using RdpManager.Windows;

namespace RdpManager.RemoteDesktop;

internal static class MonitorGeometry
{
    internal static bool IsValid(IReadOnlyList<Rectangle> screens)
    {
        if (screens.Count == 0)
            return false;
        var reachable = new HashSet<int> { 0 };
        var pending = new Queue<int>();
        pending.Enqueue(0);
        for (int index = 0; index < screens.Count; index++)
            for (int other = index + 1; other < screens.Count; other++)
                if (screens[index].IntersectsWith(screens[other]))
                    return false;
        while (pending.TryDequeue(out int current))
            for (int other = 0; other < screens.Count; other++)
                if (DesktopMonitorMap.Adjacent(screens[current], screens[other]) && reachable.Add(other))
                    pending.Enqueue(other);
        return reachable.Count == screens.Count;
    }

    internal static Point Snap(IReadOnlyList<Rectangle> screens, IReadOnlySet<int> selection, Point delta, int tolerance)
    {
        return Snap(screens, selection, delta, tolerance, out _);
    }

    internal static Point Snap(IReadOnlyList<Rectangle> screens, IReadOnlySet<int> selection, Point delta,
        int tolerance, out bool bothAxes)
    {
        bothAxes = false;
        var x = new HashSet<int>();
        var y = new HashSet<int>();
        var nearbyX = new HashSet<int>();
        var nearbyY = new HashSet<int>();
        foreach (int index in selection)
        {
            Rectangle moving = screens[index];
            moving.Offset(delta);
            for (int other = 0; other < screens.Count; other++)
            {
                if (selection.Contains(other)) continue;
                Rectangle fixedScreen = screens[other];
                // A row or column may line up with a different screen from the one we touch.
                Add(x, moving.Left, moving.Right, fixedScreen.Left, fixedScreen.Right);
                Add(y, moving.Top, moving.Bottom, fixedScreen.Top, fixedScreen.Bottom);
                if (moving.Bottom + tolerance >= fixedScreen.Top && moving.Top - tolerance <= fixedScreen.Bottom)
                    Add(nearbyX, moving.Left, moving.Right, fixedScreen.Left, fixedScreen.Right);
                if (moving.Right + tolerance >= fixedScreen.Left && moving.Left - tolerance <= fixedScreen.Right)
                    Add(nearbyY, moving.Top, moving.Bottom, fixedScreen.Top, fixedScreen.Bottom);
            }
        }

        foreach (var adjustment in from dx in x.Append(0).Distinct()
                                   from dy in y.Append(0).Distinct()
                                   where nearbyX.Contains(dx) || nearbyY.Contains(dy)
                                   orderby (x.Contains(dx) ? 0 : 1) + (y.Contains(dy) ? 0 : 1),
                                           Math.Abs(dx) + Math.Abs(dy)
                                   select new Point(delta.X + dx, delta.Y + dy))
        {
            if (!IsValid(Translate(screens, selection, adjustment))) continue;
            bothAxes = x.Contains(adjustment.X - delta.X) && y.Contains(adjustment.Y - delta.Y);
            return adjustment;
        }
        return delta;

        void Add(HashSet<int> candidates, int start, int end, int referenceStart, int referenceEnd)
        {
            foreach (int offset in new[] { referenceStart - start, referenceEnd - start, referenceStart - end, referenceEnd - end })
                if (Math.Abs(offset) <= tolerance) candidates.Add(offset);
        }
    }

    internal static Rectangle[] Translate(IReadOnlyList<Rectangle> screens, IReadOnlySet<int> selection, Point delta)
    {
        var next = screens.ToArray();
        foreach (int index in selection) next[index].Offset(delta);
        return next;
    }

    internal static Rectangle[] ArrangeLine(IReadOnlyList<Rectangle> screens, IReadOnlyList<int>? order = null, bool vertical = false)
    {
        var next = new Rectangle[screens.Count];
        int offset = 0;
        foreach (int index in order ?? Enumerable.Range(0, screens.Count).ToArray())
        {
            Size size = screens[index].Size;
            next[index] = new Rectangle(vertical ? new Point(0, offset) : new Point(offset, 0), size);
            offset += vertical ? size.Height : size.Width;
        }
        return next;
    }

    internal static Rectangle[] ArrangeGrid(IReadOnlyList<Rectangle> screens, int columns)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(columns, 1);
        var result = new Rectangle[screens.Count];
        int y = 0;
        int nextX = 0;
        for (int start = 0; start < screens.Count; start += columns)
        {
            int end = Math.Min(screens.Count, start + columns);
            int rowWidth = Enumerable.Range(start, end - start).Sum(index => screens[index].Width);
            int x = 0;
            if (start > 0 && rowWidth <= nextX)
                x = nextX;
            int nextY = 0;
            for (int index = start; index < end; index++)
            {
                Size size = screens[index].Size;
                result[index] = new Rectangle(x, y, size.Width, size.Height);
                x += size.Width;
                if (result[index].Bottom > nextY)
                {
                    nextY = result[index].Bottom;
                    nextX = result[index].Left;
                }
            }
            y = nextY;
        }
        return result;
    }

    internal static int GridColumns(IReadOnlyList<Rectangle> screens)
    {
        if (screens.Count < 2) return 0;
        int top = screens.Min(s => s.Top);
        int columns = screens.Count(s => s.Top == top);
        if (columns == screens.Count) return 0; // A single row continues horizontally.
        var ordered = screens.OrderBy(s => s.Top).ThenBy(s => s.Left).ToArray();
        var expected = ArrangeGrid(ordered, columns);
        int dx = ordered[0].Left, dy = ordered[0].Top;
        for (int i = 0; i < ordered.Length; i++)
        {
            expected[i].Offset(dx, dy);
            if (ordered[i] != expected[i]) return 0;
        }
        return columns;
    }

    // Match relative centers, giving each output one screen before starting another round.
    internal static int[] AssignByPosition(IReadOnlyList<Rectangle> remote, IReadOnlyList<Rectangle> local)
    {
        static PointF[] Centers(IReadOnlyList<Rectangle> screens)
        {
            var bounds = screens.Aggregate(Rectangle.Union);
            return screens.Select(r => new PointF(
                (r.Left - bounds.Left + r.Width / 2f) / bounds.Width,
                (r.Top - bounds.Top + r.Height / 2f) / bounds.Height)).ToArray();
        }

        PointF[] sources = Centers(remote), targets = Centers(local);
        double Cost(int i, int j) => Math.Pow(sources[i].X - targets[j].X, 2) +
                                     Math.Pow(sources[i].Y - targets[j].Y, 2);
        var result = Enumerable.Repeat(-1, sources.Length).ToArray();
        var used = new int[targets.Length];
        for (int k = 0; k < result.Length; k++)
        {
            int least = used.Min();
            var best = (from i in Enumerable.Range(0, sources.Length) where result[i] < 0
                        from j in Enumerable.Range(0, targets.Length) where used[j] == least
                        orderby Cost(i, j)
                        select (i, j)).First();
            result[best.i] = best.j;
            used[best.j]++;
        }
        // Improve crossing assignments without changing the number on each output.
        bool changed;
        do
        {
            changed = false;
            for (int i = 0; i < result.Length; i++)
                for (int j = i + 1; j < result.Length; j++)
                {
                    int a = result[i], b = result[j];
                    if (Cost(i, b) + Cost(j, a) + 1e-8 >= Cost(i, a) + Cost(j, b)) continue;
                    (result[i], result[j]) = (b, a);
                    changed = true;
                }
        } while (changed);
        return result;
    }

    internal static bool TryMove(Rectangle[] screens, int index, Point target)
    {
        if (screens.Length < 2)
            return false;
        Rectangle original = screens[index];
        var destinations = new List<Point>();
        for (int other = 0; other < screens.Length; other++)
        {
            if (other == index)
                continue;
            Rectangle reference = screens[other];
            int y = Math.Clamp(target.Y, reference.Top - original.Height + 1, reference.Bottom - 1);
            int x = Math.Clamp(target.X, reference.Left - original.Width + 1, reference.Right - 1);
            destinations.AddRange([new(reference.Right, y), new(reference.Left - original.Width, y),
                new(x, reference.Bottom), new(x, reference.Top - original.Height)]);
        }
        foreach (Point candidate in destinations.OrderBy(point =>
                     Math.Pow(point.X - target.X, 2) + Math.Pow(point.Y - target.Y, 2)))
        {
            screens[index] = new Rectangle(candidate, original.Size);
            if (IsValid(screens))
                return true;
        }
        screens[index] = original;
        return false;
    }

    internal static void Repair(Rectangle[] screens)
    {
        if (IsValid(screens))
            return;
        Rectangle anchor = screens[0];
        int x = anchor.Right;
        for (int index = 1; index < screens.Length; index++)
        {
            screens[index] = new Rectangle(x, anchor.Y, screens[index].Width, screens[index].Height);
            x = screens[index].Right;
        }
    }

    internal static Rectangle[] Resize(IReadOnlyList<Rectangle> current, IReadOnlyList<Size> sizes)
    {
        if (current.Count != sizes.Count)
            throw new ArgumentException("画面の枚数と解像度が一致していません。");
        var resized = new Rectangle[current.Count];
        resized[0] = new Rectangle(current[0].Location, sizes[0]);
        var placed = new HashSet<int> { 0 };
        var pending = new Queue<int>();
        pending.Enqueue(0);
        while (pending.TryDequeue(out int index))
        {
            Rectangle before = current[index], after = resized[index];
            for (int other = 0; other < current.Count; other++)
            {
                Rectangle next = current[other];
                if (placed.Contains(other) || !DesktopMonitorMap.Adjacent(before, next))
                    continue;
                Size size = sizes[other];
                Point position;
                if (before.Right == next.Left || before.Left == next.Right)
                    position = new Point(before.Right == next.Left ? after.Right : after.Left - size.Width,
                        Math.Clamp(next.Y, after.Top - size.Height + 1, after.Bottom - 1));
                else
                    position = new Point(Math.Clamp(next.X, after.Left - size.Width + 1, after.Right - 1),
                        before.Bottom == next.Top ? after.Bottom : after.Top - size.Height);
                resized[other] = new Rectangle(position, size);
                placed.Add(other);
                pending.Enqueue(other);
            }
        }
        if (!IsValid(resized) || placed.Count != resized.Length)
            throw new InvalidDataException("変更後の画面が重なります。リモート画面の配置を調整してください。");
        return resized;
    }
}
