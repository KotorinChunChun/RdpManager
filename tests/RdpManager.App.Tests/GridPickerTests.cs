using RdpManager;

internal static partial class Program
{
    private static void VerifyGridPickerClose()
    {
        using var owner = new Form { ShowInTaskbar = false, Opacity = 0, StartPosition = FormStartPosition.Manual };
        owner.Show();
        var screens = Enumerable.Repeat(new Rectangle(0, 0, 1024, 768), 4).ToArray();
        Rectangle[]? preview = null, applied = null;
        MonitorGridPicker Open()
        {
            preview = applied = null;
            var picker = new MonitorGridPicker(screens, [true, true, true, true], value => preview = value, value => applied = value);
            picker.Show(owner, Point.Empty);
            return picker;
        }
        void Settle(MonitorGridPicker picker)
        {
            Application.DoEvents();
            Require(picker.IsDisposed && preview is null, "The closed grid picker was not released.");
        }

        var mouse = Open();
        var diagram = mouse.Items.OfType<ToolStripControlHost>().Select(item => item.Control).OfType<Panel>().Single();
        Require(diagram.Width >= 360 && diagram.Height >= 4 * 18 && mouse.ClientRectangle.Contains(
            mouse.RectangleToClient(diagram.RectangleToScreen(diagram.ClientRectangle))),
            $"The grid was not visible in the picker: {mouse.Bounds}, {diagram.Bounds}.");
        nint second = (10 << 16) | (diagram.Width / 6);
        PostMessage(diagram.Handle, 0x0200, 0, second);
        PostMessage(diagram.Handle, 0x0201, 1, second);
        PostMessage(diagram.Handle, 0x0202, 0, second);
        Application.DoEvents();
        Require(applied is not null, "A click did not apply the selected grid.");
        Settle(mouse);

        var cancelled = Open();
        PostMessage(cancelled.Handle, 0x0100, (nint)Keys.Escape, 0);
        Application.DoEvents();
        Require(applied is null, "Esc applied a grid.");
        Settle(cancelled);

        // The destination menu shares the same release after closing.
        foreach (bool choose in new[] { true, false })
        {
            bool clicked = false;
            var menu = new ContextMenuStrip();
            menu.Items.Add("fixture", null, (_, _) => clicked = true);
            Ui.DisposeAfterClose(menu);
            menu.Show(owner, Point.Empty);
            if (choose) menu.Items[0].PerformClick();
            else PostMessage(menu.Handle, 0x0100, (nint)Keys.Escape, 0);
            Application.DoEvents();
            Application.DoEvents();
            Require(clicked == choose && menu.IsDisposed, "The menu did not finish its choice or was not released.");
        }
    }

    private static void VerifyGridPickerKeys()
    {
        using var owner = new Form { ShowInTaskbar = false, Opacity = 0, StartPosition = FormStartPosition.Manual };
        owner.Show();
        Rectangle[]? preview = null, applied = null;
        var screens = Enumerable.Repeat(new Rectangle(0, 0, 1024, 768), 4).ToArray();
        var picker = new MonitorGridPicker(screens, [true, true, true, true], value => preview = value, value => applied = value);
        picker.Show(owner, Point.Empty);
        // Posted keys take the same route as the keyboard: message filters, then command keys, then KeyDown.
        void Press(Keys key)
        {
            PostMessage(picker.Handle, 0x0100, (nint)key, 0);
            Application.DoEvents();
        }
        int Columns() => preview!.Select(screen => screen.X).Distinct().Count();
        Press(Keys.Right);
        Require(preview is not null && Columns() == 1, "The right arrow did not select the first column count.");
        Press(Keys.Right);
        Require(Columns() == 2, "The right arrow did not advance the column count.");
        Press(Keys.Right);
        Press(Keys.Left);
        Require(Columns() == 2, "The left arrow did not go back.");
        Press(Keys.Enter);
        Application.DoEvents();
        Require(applied is not null && applied.Select(screen => screen.X).Distinct().Count() == 2 && picker.IsDisposed,
            "Enter did not apply the selected grid.");
    }
}
