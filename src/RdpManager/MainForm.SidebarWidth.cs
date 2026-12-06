namespace RdpManager;

internal sealed partial class MainForm
{
    private void ApplySidebarWidth()
    {
        int maximum = _root.ClientSize.Width - _root.SplitterWidth - _root.Panel2MinSize;
        if (maximum < _root.Panel1MinSize)
            return;

        double deviceWidth = Math.Round(_sidebarWidth * (_root.DeviceDpi / 96d));
        int width = (int)Math.Clamp(deviceWidth, _root.Panel1MinSize, maximum);
        if (_root.SplitterDistance != width)
            _root.SplitterDistance = width;
    }

    private void SaveSidebarWidth(int deviceWidth)
    {
        _sidebarWidth = (int)Math.Round(deviceWidth * (96d / _root.DeviceDpi));
        try { _sidebarWidthStore.Save(_sidebarWidth); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ShowFailure($"左ペインの幅を保存できませんでした。{ex.Message}");
        }
    }

    private sealed class SidebarSplitContainer : SplitContainer
    {
        internal event Action<int>? DragCompleted;

        protected override void OnMouseUp(MouseEventArgs e)
        {
            int previousWidth = SplitterDistance;
            base.OnMouseUp(e);
            // WinForms commits a mouse drag in OnMouseUp, after raising the MouseUp event.
            if (e.Button == MouseButtons.Left && SplitterDistance != previousWidth)
                DragCompleted?.Invoke(SplitterDistance);
        }
    }
}
