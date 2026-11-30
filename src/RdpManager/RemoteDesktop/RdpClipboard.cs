using System.Runtime.InteropServices;

namespace RdpManager.RemoteDesktop;

internal static class RdpClipboard
{
    private static readonly Guid NonScriptable7 = new("71B4A60A-FE21-46D8-A39B-8E32BA0C5ECC");

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetClipboard(nint instance, out nint clipboard);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int CanSync(nint instance, out short canSync);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int Sync(nint instance);

    internal static bool IsAvailable(object client) => WithClipboard(client, _ => true);

    internal static bool SupportsManualSync(object client)
    {
        nint unknown = Marshal.GetIUnknownForObject(client);
        nint control = 0;
        try
        {
            var iid = NonScriptable7;
            return Marshal.QueryInterface(unknown, in iid, out control) >= 0;
        }
        finally
        {
            if (control != 0) Marshal.Release(control);
            Marshal.Release(unknown);
        }
    }

    internal static bool Transfer(object client, bool toRemote) => WithClipboard(client, clipboard =>
    {
        // MsTscAx's type library defines CanSync/Sync in local-to-remote then remote-to-local order.
        int slot = toRemote ? 3 : 5;
        Marshal.ThrowExceptionForHR(Method<CanSync>(clipboard, slot)(clipboard, out short allowed));
        if (allowed == 0)
            return false;
        Marshal.ThrowExceptionForHR(Method<Sync>(clipboard, slot + 1)(clipboard));
        return true;
    });

    private static bool WithClipboard(object client, Func<nint, bool> use)
    {
        nint unknown = Marshal.GetIUnknownForObject(client);
        nint control = 0, clipboard = 0;
        try
        {
            var iid = NonScriptable7;
            if (Marshal.QueryInterface(unknown, in iid, out control) < 0)
                return false;
            // IMsRdpClientNonScriptable7::get_Clipboard is slot 69, including inherited methods.
            Marshal.ThrowExceptionForHR(Method<GetClipboard>(control, 69)(control, out clipboard));
            return clipboard != 0 && use(clipboard);
        }
        finally
        {
            if (clipboard != 0) Marshal.Release(clipboard);
            if (control != 0) Marshal.Release(control);
            Marshal.Release(unknown);
        }
    }

    private static T Method<T>(nint instance, int slot) where T : Delegate =>
        Marshal.GetDelegateForFunctionPointer<T>(Marshal.ReadIntPtr(Marshal.ReadIntPtr(instance), slot * IntPtr.Size));
}
