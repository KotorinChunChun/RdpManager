using RdpManager.Windows;

namespace RdpManager;

internal sealed class ExternalRdpPage : TabPage
{
    private readonly NativeRdpDock _dock;
    private readonly DesktopFocusPanel _surface = new MixedDpiSurface { Dock = DockStyle.Fill, BackColor = Ui.Sidebar };
    private readonly ToolTip _hint = new();
    internal SessionTile Tile { get; }
    internal Button DockGrip { get; }

    internal ExternalRdpPage(SessionTile tile) : base(tile.Caption)
    {
        Tile = tile;
        Tag = tile;
        Padding = Padding.Empty;
        _dock = new NativeRdpDock(tile.Handle, tile.ProcessId);
        DockGrip = Ui.ConnectionMenuButton(_hint);
        var tools = Ui.Row(DockGrip);
        tools.Padding = new Padding(8, 5, 4, 5);
        var layout = Ui.Vertical(SizeType.AutoSize, SizeType.Percent);
        layout.Controls.Add(tools, 0, 0);
        layout.Controls.Add(_surface, 0, 1);
        Controls.Add(layout);
        _surface.ClientSizeChanged += (_, _) => _dock.Resize(_surface.ClientSize);
        _surface.EnterRemote += _dock.EnterRemote;
    }

    internal bool TryAttach()
    {
        PerformLayout();
        return _dock.TryAttach(_surface.Handle, _surface.ClientSize);
    }

    internal bool Release() => _dock.Release();
    internal bool RestoresMinimized => _dock.RestoresMinimized;

    internal void SetDesktopBackground(Color background) => _surface.BackColor = background;

    internal void FocusLocally() => _surface.Focus();

    internal bool HasRemoteFocus(nint focusedWindow) => Visible && NativeInput.IsFocusWithin(Tile.Handle, focusedWindow);

    protected override void Dispose(bool disposing)
    {
        if (disposing)
            _hint.Dispose();
        base.Dispose(disposing);
    }

    private sealed class MixedDpiSurface : DesktopFocusPanel
    {
        protected override void CreateHandle()
        {
            int previous = OperatingSystem.IsWindowsVersionAtLeast(10, 0, 17134)
                ? NativeRdpDock.SetThreadDpiHostingBehavior(1) : -1;
            try
            {
                base.CreateHandle();
            }
            finally
            {
                if (previous >= 0)
                    NativeRdpDock.SetThreadDpiHostingBehavior(previous);
            }
        }
    }
}
