using System.Drawing.Drawing2D;
using RdpManager.Core;

namespace RdpManager;

internal sealed class ResolutionComparisonPreview : PictureBox
{
    internal static readonly Color SelectionColor = Color.FromArgb(33, 83, 171);
    internal static readonly Color ReferenceColor = Color.FromArgb(146, 62, 22);
    private ResolutionPreset? _selection;
    private ResolutionPreset _reference;

    internal ResolutionComparisonPreview()
    {
        Size = new Size(265, 158);
        BackColor = Color.White;
        AccessibleName = "解像度の比較図";
        AccessibleRole = AccessibleRole.Graphic;
        TabStop = false;
        SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw | ControlStyles.UserPaint, true);
    }

    internal void ShowSizes(ResolutionPreset? selection, ResolutionPreset reference)
    {
        _selection = selection;
        _reference = reference;
        AccessibleDescription = selection is { } size ? $"選択 {size}、比較 {reference} ピクセル" : $"比較 {reference} ピクセル";
        Invalidate();
    }

    internal static (RectangleF Selection, RectangleF Reference) Fit(RectangleF area,
        ResolutionPreset? selection, ResolutionPreset reference)
    {
        int width = Math.Max(selection?.Width ?? 0, reference.Width);
        int height = Math.Max(selection?.Height ?? 0, reference.Height);
        float scale = Math.Min(area.Width / width, area.Height / height);
        var origin = new PointF(area.X + (area.Width - width * scale) / 2, area.Y + (area.Height - height * scale) / 2);
        RectangleF Outline(ResolutionPreset size) => new(origin.X, origin.Y, size.Width * scale, size.Height * scale);
        return (selection is { } size ? Outline(size) : RectangleF.Empty, Outline(reference));
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        int inset = LogicalToDeviceUnits(12);
        var area = Rectangle.Inflate(ClientRectangle, -inset, -inset);
        if (area.Width <= 0 || area.Height <= 0 || !_reference.IsValid)
            return;

        var (selected, reference) = Fit(area, _selection, _reference);
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        using var fill = new SolidBrush(Color.FromArgb(32, SelectionColor));
        using var selectedPen = new Pen(SelectionColor, 2);
        using var referencePen = new Pen(ReferenceColor, 2) { DashStyle = DashStyle.Dash };
        if (!selected.IsEmpty)
        {
            e.Graphics.FillRectangle(fill, selected);
            PaintOutline(selectedPen, selected);
        }
        PaintOutline(referencePen, reference);

        void PaintOutline(Pen pen, RectangleF bounds) =>
            e.Graphics.DrawRectangle(pen, bounds.X, bounds.Y, bounds.Width, bounds.Height);
    }
}
