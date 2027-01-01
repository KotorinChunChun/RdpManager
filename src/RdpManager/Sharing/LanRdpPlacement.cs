using System.Net;
using System.Runtime.InteropServices;
using RdpManager.Core;
using RdpManager.Windows;

namespace RdpManager.Sharing;

// Deliberately leave the registry and mstsc settings alone. Only a unique,
// minimized, standalone client for this host and port is eligible.
internal static class LanRdpPlacement
{
    internal static ExternalWindow? Match(IEnumerable<ExternalWindow> windows, Profile target, IPAddress? peer)
    {
        ExternalWindow? result = null;
        foreach (var window in windows)
        {
            if (RunningRdpSettings.TitleAddress(window.Title) is not { } endpoint ||
                endpoint.Port != target.Port ||
                !(endpoint.Host.Equals(target.Host, StringComparison.OrdinalIgnoreCase) ||
                  peer != null && IPAddress.TryParse(endpoint.Host, out var address) && peer.Equals(address)))
                continue;
            if (result is not null) return null;
            result = window;
        }
        return result;
    }

    internal static ExternalWindow? Find(Profile target, IPAddress? peer)
    {
        var window = Match(DesktopWindows.FindRdpWindows(), target, peer);
        return window is not null && DesktopWindows.IsMinimized(window.Handle) &&
            Eligible(window) ? window : null;
    }

    private static bool Eligible(ExternalWindow target)
    {
        const int exStyle = -20, topmost = 8;
        return DesktopWindows.IsRdpWindow(target.Handle, target.ProcessId) &&
            DesktopWindows.IsRemoteDesktopProcess(target.ProcessId) &&
            (GetWindowLongW(target.Handle, exStyle) & topmost) == 0;
    }

    internal static async Task<bool> RestoreAsync(ExternalWindow target, Profile profile, IPAddress? peer,
        CancellationToken cancel)
    {
        const int normalNoActivate = 4, bottom = 1;
        const uint noSize = 1, noMove = 2, noActivate = 0x10, noOwnerChange = 0x200, asyncPosition = 0x4000;
        if (cancel.IsCancellationRequested || Find(profile, peer) != target ||
            !ShowWindowAsync(target.Handle, normalNoActivate)) return false;
        for (int i = 0; i < 20 && DesktopWindows.IsMinimized(target.Handle); ++i)
            await Task.Delay(40, cancel);
        cancel.ThrowIfCancellationRequested();
        return Eligible(target) && !DesktopWindows.IsMinimized(target.Handle) &&
            NativeInput.GetForegroundWindow() != target.Handle &&
            Match(DesktopWindows.FindRdpWindows(), profile, peer) == target &&
            SetWindowPos(target.Handle, bottom, 0, 0, 0, 0, noSize | noMove | noActivate | noOwnerChange | asyncPosition);
    }

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern int GetWindowLongW(nint handle, int index);
    [DllImport("user32.dll")]
    private static extern bool ShowWindowAsync(nint handle, int command);
    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(nint handle, nint after, int x, int y, int w, int h, uint flags);
}
