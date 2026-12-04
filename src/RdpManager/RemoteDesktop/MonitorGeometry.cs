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
