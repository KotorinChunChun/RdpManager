using System.Diagnostics;
using System.Runtime.InteropServices;
using RdpManager.Windows;

namespace RdpManager.Sharing;

// The catalog and the attended publisher may be in different processes.
// Only the catalog registers itself. Owned dialogs and the sharing bar each
// have their own root HWND and never inherit this property.
internal static class LanInputTargets
{
    private const string CatalogButton = "RdpManager.LanInput.CatalogShareButton.1";

    internal static void Register(MainForm catalog, Button share)
    {
        nint marked = 0;
        void Clear(object? sender, EventArgs args)
        {
            if (marked != 0) RemovePropW(marked, CatalogButton);
            marked = 0;
        }
        void Refresh(object? sender, EventArgs args)
        {
            Clear(sender, args);
            if (catalog.IsHandleCreated && share.IsHandleCreated &&
                SetPropW(catalog.Handle, CatalogButton, share.Handle))
                marked = catalog.Handle;
        }
        catalog.HandleCreated += Refresh;
        share.HandleCreated += Refresh;
        share.HandleDestroyed += Clear;
        catalog.HandleDestroyed += Clear;
        Refresh(null, EventArgs.Empty);
    }

    internal static bool Allows(nint window, nint focus = 0)
    {
        if (window == 0) return false;
        uint pid = DesktopWindows.GetProcessId(window);
        if (pid == 0) return false;
        if (pid != Environment.ProcessId)
        {
            try
            {
                using var process = Process.GetProcessById((int)pid);
                if (!process.ProcessName.Equals("RdpManager", StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            catch (Exception error) when (error is ArgumentException or InvalidOperationException or
                System.ComponentModel.Win32Exception or UnauthorizedAccessException)
            {
                return false;
            }
        }

        const uint rootWindow = 2; // GA_ROOT, not GA_ROOTOWNER
        var root = GetAncestor(window, rootWindow);
        if (root == 0 || !IsWindowEnabled(root) || DesktopWindows.GetProcessId(root) != pid ||
            pid == Environment.ProcessId && Control.FromHandle(root) is not MainForm)
            return false;

        var share = GetPropW(root, CatalogButton);
        if (share == 0 || share == root || DesktopWindows.GetProcessId(share) != pid ||
            !NativeInput.IsFocusWithin(root, share) || NativeInput.IsFocusWithin(share, window))
            return false;
        return focus == 0 ||
            NativeInput.IsFocusWithin(root, focus) && !NativeInput.IsFocusWithin(share, focus);
    }

    [DllImport("user32.dll")]
    private static extern nint GetAncestor(nint window, uint flags);

    [DllImport("user32.dll")]
    private static extern bool IsWindowEnabled(nint window);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern bool SetPropW(nint window, string name, nint value);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern nint GetPropW(nint window, string name);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern nint RemovePropW(nint window, string name);
}
