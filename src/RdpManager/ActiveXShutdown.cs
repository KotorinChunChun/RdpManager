using RdpManager.RemoteDesktop;

namespace RdpManager;

// Keep the STA pumping after Disconnect. Deactivating the native window from
// FormClosing itself can deadlock even after the TCP connection has closed.
internal static class ActiveXShutdown
{
    [ThreadStatic] private static int _pending;
    [ThreadStatic] private static Action? _exit;

    // A posted delegate can still run inside a native callback. Use a short UI
    // timer so queued control messages can run, including in a nested message loop.
    internal static System.Windows.Forms.Timer AfterCallback(Action action)
    {
        var timer = new System.Windows.Forms.Timer { Interval = 250 };
        timer.Tick += (_, _) =>
        {
            timer.Dispose();
            action();
        };
        timer.Start();
        return timer;
    }

    internal static void Release(RdpView view)
    {
        _pending++;
        AfterCallback(() =>
        {
            try { view.Dispose(); }
            finally
            {
                if (--_pending == 0)
                {
                    var exit = _exit;
                    _exit = null;
                    exit?.Invoke();
                }
            }
        });
    }

    internal static void ExitWhenReady(Action exit)
    {
        if (_pending == 0) exit();
        else _exit = exit;
    }
}
