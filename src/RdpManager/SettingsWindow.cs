namespace RdpManager;

internal static class SettingsWindow
{
    internal static Task<DialogResult> ShowAsync(Form parent, Form window, Control? anchor = null)
    {
        var closed = new TaskCompletionSource<DialogResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        window.FormClosed += (_, e) => closed.TrySetResult(parent.Disposing || parent.IsDisposed ||
            e.CloseReason == CloseReason.FormOwnerClosing ? DialogResult.Cancel : window.DialogResult);
        Show(parent, window, _ => { }, anchor);
        return closed.Task;
    }

    internal static void Show(Form parent, Form window, Action<DialogResult> completed, Control? anchor = null)
    {
        if (window is EditorForm editor)
            editor.PlacementAnchor = anchor;
        else
            window.Load += (_, _) => DialogPlacement.Move(window, parent, anchor);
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

internal static class DialogPlacement
{
    internal static Rectangle WorkArea(Form? owner, Control? anchor, Form dialog)
    {
        if (anchor is { IsDisposed: false, IsHandleCreated: true } &&
            owner is SessionWindow { IsFullScreen: true } or SessionGroupWindow { IsFullScreen: true })
            return Screen.FromControl(anchor).WorkingArea;
        return Screen.FromControl(owner ?? dialog).WorkingArea;
    }

    internal static Rectangle Center(Rectangle anchor, Rectangle area, Size size)
    {
        int width = Math.Min(size.Width, area.Width);
        int height = Math.Min(size.Height, area.Height);
        return new Rectangle(Math.Clamp(anchor.Left + (anchor.Width - width) / 2, area.Left, area.Right - width),
            Math.Clamp(anchor.Top + (anchor.Height - height) / 2, area.Top, area.Bottom - height), width, height);
    }

    internal static void Move(Form dialog, Form? owner, Control? anchor = null, Rectangle? workingArea = null)
    {
        Rectangle area = workingArea ?? WorkArea(owner, anchor, dialog);
        Rectangle center = owner is null || owner is SessionWindow { IsFullScreen: true } or SessionGroupWindow { IsFullScreen: true }
            ? area : owner.Bounds;
        dialog.MinimumSize = new Size(Math.Min(dialog.MinimumSize.Width, area.Width), Math.Min(dialog.MinimumSize.Height, area.Height));
        dialog.Bounds = Center(center, area, dialog.Size);
    }
}
