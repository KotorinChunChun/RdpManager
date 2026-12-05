using RdpManager.RemoteDesktop;
using RdpManager.Sharing;
using RdpManager.Windows;

namespace RdpManager;

internal sealed partial class SessionWindow
{
    private ScreenShareWindow? _shareWindow;
    internal bool IsWebRtcSharing { get; private set; }

    internal bool CanShareWebRtc => _shareWindow is not null || HasConnection &&
        (_view is not null || _dualView is { HasRecordingFrame: true });

    internal void ShowWebRtcShare()
    {
        if (!CanShareWebRtc)
            return;
        if (_shareWindow is null)
        {
            if (_view is { } activeX)
                _shareWindow = CreateShareWindow(activeX);
            else if (_dualView is { } native)
            {
                int[]? screens = ChooseShareScreens(_presentation.FindForm() ?? this, native, [0]);
                if (screens is null) return;
                _shareWindow = CreateNativeShareWindow(native, screens);
            }
        }
        if (_shareWindow is null) return;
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
        }, ShareStateChanged);
        return TrackShareWindow(window);
    }

    private ScreenShareWindow CreateNativeShareWindow(DualMonitorView view, IReadOnlyList<int> screens)
    {
        Rectangle[] monitors = screens.Select(view.MonitorLayout.Source).ToArray();
        Rectangle source = DesktopMonitorMap.BoundsOf(monitors);
        var input = new NativeSharedInput(source, monitors, view.SendSharedInput);
        (nint Window, Rectangle Area)? lastFrame = null;
        var window = new ScreenShareWindow(ProfileName, _presentation, () =>
        {
            if (view != _dualView || !HasConnection || !view.HasRecordingFrame)
                throw new InvalidOperationException("共有対象の画面を取得できません。");
            lastFrame = SessionCapture.GetUnobstructedViewport(view, sharing: true, allowMultipleMonitors: true);
            return view.CopyShareFrame(source, monitors);
        }, command =>
        {
            if (command.Kind == "release" || view != _dualView || !HasConnection || lastFrame is null)
            {
                input.Release();
                return;
            }
            try
            {
                if (lastFrame == SessionCapture.GetUnobstructedViewport(view, sharing: true, allowMultipleMonitors: true))
                    input.Apply(command);
                else
                    input.Release();
            }
            catch (InvalidOperationException) { input.Release(); }
        }, ShareStateChanged, nativeResolution: true, source: Describe(),
        changeSource: owner =>
        {
            if (!HasConnection || _dualView is not { HasRecordingFrame: true } current)
                return null;
            int[]? chosen = ChooseShareScreens(owner, current, screens);
            if (chosen is null)
                return null;
            input.Release();
            view = current;
            screens = chosen;
            monitors = screens.Select(view.MonitorLayout.Source).ToArray();
            source = DesktopMonitorMap.BoundsOf(monitors);
            lastFrame = null;
            input = new NativeSharedInput(source, monitors, view.SendSharedInput);
            return Describe();
        });
        return TrackShareWindow(window);

        string Describe() => string.Join("、", screens.Select(index => $"画面 {index + 1}（{view.MonitorLayout.Resolutions[index]}）"));
    }

    private static int[]? ChooseShareScreens(Form owner, DualMonitorView view, IReadOnlyList<int> selected)
    {
        if (view.MonitorLayout.Monitors.Length == 1)
            return [0];
        using var picker = new MonitorTargetEditor("WebRTCの共有対象", view.MonitorLayout.Monitors, selected);
        return picker.ShowDialog(owner) == DialogResult.OK ? picker.Result : null;
    }

    private ScreenShareWindow TrackShareWindow(ScreenShareWindow window)
    {
        window.FormClosed += (_, _) => { if (_shareWindow == window) _shareWindow = null; };
        return window;
    }

    private void ShareStateChanged(bool active)
    {
        IsWebRtcSharing = active;
        if (_dockGrip is ToolbarButton button && !button.IsDisposed && !Disposing)
        {
            button.SetToggle(active);
            _hint.SetToolTip(button, active ? "WebRTCで共有中・接続メニューから停止できます。" : button.AccessibleDescription);
        }
    }

    private void StopWebRtcShare()
    {
        ScreenShareWindow? window = _shareWindow;
        _shareWindow = null;
        window?.Close();
    }
}
