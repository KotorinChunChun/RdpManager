using RdpManager.RemoteDesktop;
using RdpManager.Sharing;
using RdpManager.Windows;

namespace RdpManager;

internal sealed partial class SessionWindow
{
    private ScreenShareWindow? _shareWindow;
    internal bool IsWebRtcSharing { get; private set; }

    internal void ShowWebRtcShare()
    {
        if (!HasConnection || _view is not RdpView view)
            return;
        _shareWindow ??= CreateShareWindow(view);
        _shareWindow.Show();
        _shareWindow.Activate();
    }

    private ScreenShareWindow CreateShareWindow(RdpView view)
    {
        var input = new RdpSharedInput(view);
        (nint Window, Rectangle Area)? lastFrame = null;
        var window = new ScreenShareWindow(ProfileName, _presentation, () =>
        {
            if (view != _view || !HasConnection || !view.IsConnected)
                throw new InvalidOperationException("RDP接続が切断されています。");
            Bitmap image = SessionCapture.Capture(view, out var viewport, sharing: true);
            lastFrame = viewport;
            return image;
        }, command =>
        {
            if (command.Kind == "release")
            {
                input.Release();
                return;
            }
            if (view == _view && HasConnection &&
                lastFrame == SessionCapture.GetUnobstructedViewport(view, sharing: true) &&
                lastFrame is { } frame)
                input.Apply(command, frame.Area);
        }, active =>
        {
            IsWebRtcSharing = active;
            if (_dockGrip is ToolbarButton button && !button.IsDisposed && !Disposing)
            {
                button.SetToggle(active);
                _hint.SetToolTip(button, active ? "WebRTCで共有中・接続メニューから停止できます。" : button.AccessibleDescription);
            }
        });
        window.FormClosed += (_, _) => { if (_shareWindow == window) _shareWindow = null; };
        return window;
    }

    private void StopWebRtcShare()
    {
        ScreenShareWindow? window = _shareWindow;
        _shareWindow = null;
        window?.Close();
    }
}
