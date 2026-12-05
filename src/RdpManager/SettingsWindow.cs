namespace RdpManager;

internal static class SettingsWindow
{
    internal static void Show(Form parent, Form window, Action<DialogResult> completed)
    {
        bool enabled = parent.Enabled;
        void Restore()
        {
            if (parent.IsDisposed || parent.Disposing) return;
            parent.Enabled = enabled;
            if (enabled && parent.Visible) parent.Activate();
        }

        window.FormClosed += (_, _) =>
        {
            Restore();
            if (!parent.IsDisposed && !parent.Disposing)
                completed(window.DialogResult);
        };
        parent.Enabled = false;
        try { window.Show(parent); }
        catch
        {
            Restore();
            window.Dispose();
            throw;
        }
    }
}
