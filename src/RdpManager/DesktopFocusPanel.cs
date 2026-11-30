namespace RdpManager;

internal class DesktopFocusPanel : Panel
{
    internal event Action? EnterRemote;

    internal DesktopFocusPanel()
    {
        SetStyle(ControlStyles.Selectable, true);
        TabStop = true;
        AccessibleName = "リモート表示領域";
        AccessibleDescription = "クリックまたはEnterでリモート画面の操作を開始";
    }

    protected override bool IsInputKey(Keys keyData) => keyData == Keys.Enter || base.IsInputKey(keyData);

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.KeyData == Keys.Enter)
        {
            e.Handled = true;
            e.SuppressKeyPress = true;
            EnterRemote?.Invoke();
        }
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button == MouseButtons.Left)
            EnterRemote?.Invoke();
    }
}
