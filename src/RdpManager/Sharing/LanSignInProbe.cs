using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using RdpManager.Core;

namespace RdpManager.Sharing;

internal enum LanSignIn { Unknown, NoSession, Disconnected, Active, ExistingConnection }

// WTS is a best-effort indication, not a prerequisite for RDP. Never read saved
// credentials or send an account name to a host to decide whether it is in use.
internal static class LanSignInProbe
{
    // An RPC can outlive the dialog. Bound that work as well as the UI wait.
    private static readonly SemaphoreSlim Slots = new(2);

    internal static async Task<LanSignIn> CheckAsync(Profile target, CancellationToken cancel)
    {
        if (target.GatewayHost.Length != 0 || target.Host.Length == 0) return LanSignIn.Unknown;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        deadline.CancelAfter(TimeSpan.FromSeconds(2));
        LanSignIn fallback = LanSignIn.Unknown;
        try
        {
            IPAddress[] addresses = await LanInvitation.ResolveAsync(target.Host, deadline.Token).ConfigureAwait(false);
            // Don't query a public address, loopback, or another machine in a DNS round-robin pool.
            if (addresses.Length != 1 || !LanInvitation.IsLan(addresses[0])) return fallback;
            IPAddress address = addresses[0];
            if (LanInvitation.Addresses().Contains(address)) return fallback;
            if (HasConnection(address, target.Port)) fallback = LanSignIn.ExistingConnection;
            if (!Slots.Wait(0)) return fallback;
            var probe = Task.Run(() =>
            {
                try { return Query(address); }
                catch (Exception e) when (e is ExternalException or InvalidOperationException or UnauthorizedAccessException)
                {
                    return LanSignIn.Unknown;
                }
                finally { Slots.Release(); }
            });
            var result = await probe.WaitAsync(deadline.Token).ConfigureAwait(false);
            return result == LanSignIn.Unknown ? fallback : result;
        }
        catch (Exception e) when (e is SocketException or OperationCanceledException or NetworkInformationException or
            UnauthorizedAccessException or ArgumentException or InvalidOperationException)
        {
            return fallback;
        }
    }

    private static bool HasConnection(IPAddress address, int port)
    {
        try
        {
            return IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpConnections().Any(t =>
                t.State == TcpState.Established && t.RemoteEndPoint.Port == port &&
                t.RemoteEndPoint.Address.MapToIPv6().Equals(address.MapToIPv6()));
        }
        catch (NetworkInformationException) { return false; }
    }

    internal static string Describe(LanSignIn state) => state switch
    {
        LanSignIn.Active => "サインイン中です。今の画面を維持するには「LAN 画面共有」をおすすめします。",
        LanSignIn.Disconnected => "切断中のセッションがあります。画面共有には共有元での操作が必要です。",
        LanSignIn.ExistingConnection => "同じ接続先と通信中です。サインインは未確認です。画面を保つには「LAN 画面共有」をお試しください。",
        LanSignIn.NoSession => "照会できた範囲にサインイン中のセッションはありません。",
        _ => "サインイン状態は確認できません。相手が画面を使用中なら「LAN 画面共有」を選べます。"
    };

    private static LanSignIn Query(IPAddress address)
    {
        nint server = WTSOpenServerW(address.ToString());
        if (server == 0) return LanSignIn.Unknown;
        try { return ReadSessions(server); }
        finally { WTSCloseServer(server); }
    }

    internal static LanSignIn ReadSessions(nint server)
    {
        if (!WTSEnumerateSessionsW(server, 0, 1, out nint buffer, out int count)) return LanSignIn.Unknown;
        try
        {
            var result = LanSignIn.NoSession;
            for (int i = 0; i < count; i++)
            {
                var info = Marshal.PtrToStructure<SessionInfo>(buffer + i * Marshal.SizeOf<SessionInfo>());
                if (info.Id == 0 || info.State is not (0 or 4)) continue; // WTSActive, WTSDisconnected
                if (!WTSQuerySessionInformationW(server, info.Id, 5, out nint name, out int length)) // WTSUserName
                {
                    if (result == LanSignIn.NoSession) result = LanSignIn.Unknown;
                    continue;
                }
                try
                {
                    // A listener or an unoccupied sign-in screen is not an authenticated session.
                    if (length <= 2 || name == 0 || Marshal.ReadInt16(name) == 0) continue;
                    if (info.State == 0) return LanSignIn.Active;
                    result = LanSignIn.Disconnected;
                }
                finally { WTSFreeMemory(name); }
            }
            return result;
        }
        finally { WTSFreeMemory(buffer); }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SessionInfo
    {
        internal uint Id;
        internal nint Station;
        internal int State;
    }

    [DllImport("wtsapi32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern nint WTSOpenServerW(string server);
    [DllImport("wtsapi32.dll")]
    private static extern void WTSCloseServer(nint server);
    [DllImport("wtsapi32.dll", ExactSpelling = true)]
    private static extern bool WTSEnumerateSessionsW(nint server, int reserved, int version, out nint info, out int count);
    [DllImport("wtsapi32.dll", ExactSpelling = true)]
    private static extern bool WTSQuerySessionInformationW(nint server, uint id, int kind, out nint data, out int size);
    [DllImport("wtsapi32.dll")]
    private static extern void WTSFreeMemory(nint buffer);
}
