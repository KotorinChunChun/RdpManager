using RdpManager.RemoteDesktop;

namespace RdpManager;

internal sealed class MonitorGridPicker : ToolStripDropDown
{
    internal sealed record Choice(int Columns, int Rows, Rectangle[] Geometry, string? Error)
    {
        internal int Empty => Columns * Rows - Geometry.Length;
        internal string Caption => $"{Columns}列 × {Rows}行　{Geometry.Length}画面　空き{Empty}枠";
    }

    private readonly Func<Keys, bool> _key;

    // The drop-down uses the arrow keys for its own item navigation before KeyDown is raised.
    protected override bool ProcessCmdKey(ref Message message, Keys keyData) =>
        _key(keyData) || base.ProcessCmdKey(ref message, keyData);

    internal static Choice[] Choices(IReadOnlyList<Rectangle> screens, bool[] locks) =>
        Enumerable.Range(1, screens.Count).Select(columns =>
        {
            Rectangle[] geometry = MonitorGeometry.ArrangeGrid(screens, columns);
            string? issue = null;
            try { _ = EmbeddedMonitorLayout.FromGeometry(geometry, locks); }
            catch (InvalidDataException ex) { issue = ex.Message; }
            return new Choice(columns, (screens.Count + columns - 1) / columns, geometry, issue);
        }).ToArray();

    internal MonitorGridPicker(IReadOnlyList<Rectangle> screens, bool[] locks, Action<Rectangle[]?> preview,
        Action<Rectangle[]> apply)
    {
        Choice[] choices = Choices(screens, locks);
        int unit = Math.Max(18, TextRenderer.MeasureText("00", SystemFonts.MessageBoxFont).Width);
        var diagram = new Panel
        {
            Size = new Size(Math.Max(360, unit * choices.Length + 12), unit * choices.Length + 8),
            AccessibleName = "配置の列数"
        };
        var status = new Label { AutoSize = false, Width = diagram.Width, Height = 48, Text = "格子の列数を選択" };
        int active = -1;
        Padding = new Padding(5);
        // An auto-sized host collapses a panel without children to nothing.
        foreach (Control part in new Control[] { status, diagram })
            Items.Add(new ToolStripControlHost(part) { Margin = Padding.Empty, AutoSize = false, Size = part.Size });
        diagram.Paint += (_, e) =>
        {
            Choice? choice = active >= 0 ? choices[active] : null;
            for (int row = 0; row < choices.Length; row++)
                for (int col = 0; col < choices.Length; col++)
                {
                    var box = new Rectangle(5 + col * unit, 4 + row * unit, unit - 2, unit - 2);
                    bool highlighted = choice is not null && row < choice.Rows && col < choice.Columns;
                    Brush brush = highlighted
                        ? choice!.Error is not null ? Brushes.LightCoral : choice.Empty > 0 ? Brushes.LightSkyBlue : Brushes.RoyalBlue
                        : Brushes.White;
                    e.Graphics.FillRectangle(brush, box);
                    e.Graphics.DrawRectangle(Pens.SlateGray, box);
                }
        };
        diagram.MouseMove += (_, e) => SelectColumn(Math.Clamp((e.X - 5) / unit, 0, choices.Length - 1));
        diagram.MouseClick += (_, e) => { if (e.Button == MouseButtons.Left) Confirm(); };
        _key = key =>
        {
            if (key is Keys.Left or Keys.Right)
                SelectColumn(Math.Clamp(active + (key == Keys.Left ? -1 : 1), 0, choices.Length - 1));
            else if (key == Keys.Enter)
                Confirm();
            else
                return false;
            return true;
        };
        Closed += (_, _) => preview(null);
        Ui.DisposeAfterClose(this);

        void SelectColumn(int index)
        {
            if (active == index) return;
            active = index;
            Choice choice = choices[index];
            status.Text = choice.Error is null ? choice.Caption : choice.Caption + "\n" + choice.Error;
            preview(choice.Geometry);
            diagram.Invalidate();
        }

        void Confirm()
        {
            if (active < 0 || choices[active].Error is not null) return;
            apply(choices[active].Geometry);
            Close();
        }
    }
}
