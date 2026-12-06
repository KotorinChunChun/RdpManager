using RdpManager.Core;
using RdpManager.RemoteDesktop;

namespace RdpManager;

internal sealed partial class SessionWindow
{
    private sealed record MonitorBar(FullScreenBar Bar, ToolbarButton Switch, ToolbarButton Configuration,
        ToolbarButton Resolutions, ToolbarButton Capture, ToolbarButton Record, QuickResolutionField[] Fields, int[] Screens);

    private readonly Dictionary<Rectangle, MonitorBar> _monitorBars = [];
    private bool _updatingMonitorBars;
    private readonly Func<Guid, int?, bool>? _saveFullScreenPinColor;
    private int? _fullScreenPinColor;

    private bool UpdatePinColor(int? rgb)
    {
        if (_saveFullScreenPinColor?.Invoke(ProfileId, rgb) == false)
            return false;
        _fullScreenPinColor = rgb;
        _fullScreenBar.SetPinColor(rgb);
        foreach (var bar in _monitorBars.Values)
            bar.Bar.SetPinColor(rgb);
        return true;
    }

    private FullScreenBar BarFor(Rectangle bounds) => _monitorBars.GetValueOrDefault(bounds)?.Bar ?? _fullScreenBar;

    internal void RefreshFullScreenSourceName()
    {
        _fullScreenBar.RefreshHeader();
        foreach (var bar in _monitorBars.Values)
            bar.Bar.RefreshHeader();
    }

    private void SetMonitorBarsCapturing(bool capturing)
    {
        _fullScreenBar.SetCapturing(capturing);
        foreach (var bar in _monitorBars.Values)
            bar.Bar.SetCapturing(capturing);
    }

    private void UpdateMonitorBars(FullScreenOutput[] outputs)
    {
        var extras = outputs.Skip(1).ToDictionary(output => output.Bounds);
        foreach (var (bounds, bar) in _monitorBars.ToArray())
            if (!extras.TryGetValue(bounds, out var output) || !bar.Screens.SequenceEqual(output.Sources))
                RemoveMonitorBar(bounds, bar);

        _toolbar.SetRemoteResolutionScreens(UsesDualMonitor ? outputs[0].Sources : []);
        _fullScreenBar.SetViewport(_presentation.RectangleToClient(outputs[0].Bounds));
        foreach (var output in extras.Values)
        {
            if (!_monitorBars.TryGetValue(output.Bounds, out var bar))
            {
                bar = CreateMonitorBar(output);
                _monitorBars.Add(output.Bounds, bar);
                bar.Bar.SetViewport(_presentation.RectangleToClient(output.Bounds));
                bar.Bar.Enter();
            }
            else
                bar.Bar.SetViewport(_presentation.RectangleToClient(output.Bounds));
        }
        SyncAdditionalMonitorTools();
        SyncCaptureCommand();
        SyncRecordingCommand();
    }

    private MonitorBar CreateMonitorBar(FullScreenOutput output)
    {
        var fields = output.Sources.Select(index =>
            new QuickResolutionField(_resolution.Presets, size => SelectMonitorResolution(index, size), null,
                ReportError, monitorNumber: index + 1) { GetViewport = () => MonitorViewport(index) }).ToArray();
        var resolutions = CurrentMonitorLayout?.Resolutions;
        for (int i = 0; i < fields.Length; i++)
            if (resolutions?.ElementAtOrDefault(output.Sources[i]) is { IsValid: true } size)
                fields[i].ShowCurrent(size);

        var switchScreen = new ToolbarButton("リモート画面を切り替える", ToolbarIcon.Thumbnails, _hint,
            (sender, _) => ShowMonitorSwitch((ToolbarButton)sender!), opensMenu: true);
        var configuration = new ToolbarButton("画面構成・表示先", ToolbarIcon.MonitorTarget, _hint,
            (sender, _) => EditFullScreenDestination(((ToolbarButton)sender!).CommandAnchor));
        _hint.SetToolTip(configuration, _fullScreenDestinationButton.AccessibleDescription ??
            "リモート画面の枚数・解像度と、手元のモニターへの割り当てを選びます。");
        var picker = new ToolbarButton("解像度", ToolbarIcon.ScreenResolution, _hint,
            (sender, _) => ShowMonitorResolutionMenu(((ToolbarButton)sender!).CommandAnchor, fields), opensMenu: true);
        var capture = new ToolbarButton("スクリーンショット", ToolbarIcon.Camera, _hint,
            async (sender, _) => await SaveScreenshotAsync(((ToolbarButton)sender!).CommandAnchor));
        var record = new ToolbarButton("録画", ToolbarIcon.Record, _hint, async (source, _) => await ToggleRecordingAsync(((ToolbarButton)source!).CommandAnchor));
        var exit = new ToolbarButton("全画面解除", ToolbarIcon.Restore, _hint, (_, _) => ToggleFullScreen());
        Control[] inputs = fields.Select(field => (Control)field.Input).ToArray();
        var toolbar = new SessionToolRow(fields, [capture, record], [switchScreen, configuration, .. inputs, picker, exit],
            [exit], [switchScreen, configuration, .. inputs, picker, capture, record], _surface, _hint, ScheduleAutomaticResize);
        toolbar.ConfigureResolutionGroup(configuration, picker, inputs, switchScreen);
        toolbar.SetRemoteResolutionCount(fields.Length);
        var bar = new FullScreenBar(_presentation, toolbar, _profile.Name, ToggleFullScreen,
            () => _takingScreenshot || _openingRecording || toolbar.IsMenuOpen || _dualLayoutMenu.Visible || _monitorResolutionMenu.Visible ||
                fields.Any(field => field.Input.DroppedDown), DragOutOfFullScreen, exitInToolbar: true,
            sourceName: () => _preferences().FullScreenSourceName ?? Environment.MachineName,
            pinRgb: _fullScreenPinColor, savePinColor: UpdatePinColor);
        bar.ReservedHeightChanged += _ => UpdateOutputReservations();
        return new MonitorBar(bar, switchScreen, configuration, picker, capture, record, fields, output.Sources);
    }

    private void SyncAdditionalMonitorTools()
    {
        foreach (var bar in _monitorBars.Values)
        {
            bar.Switch.Enabled = _dualLayoutButton.Enabled;
            bar.Configuration.Enabled = _fullScreenDestinationButton.Enabled;
            bar.Resolutions.Enabled = _monitorResolutionButton?.Enabled == true;
            for (int index = 0; index < bar.Fields.Length; index++)
                bar.Fields[index].Input.Enabled = _monitorResolutions[bar.Screens[index]].Input.Enabled;
        }
    }

    private void ShowMonitorResolution(int screen, ResolutionPreset size)
    {
        _monitorResolutions[screen].ShowCurrent(size);
        foreach (var bar in _monitorBars.Values)
        {
            int index = Array.IndexOf(bar.Screens, screen);
            if (index >= 0)
                bar.Fields[index].ShowCurrent(size);
        }
    }

    private void ClearMonitorBars()
    {
        foreach (var (bounds, bar) in _monitorBars.ToArray())
            RemoveMonitorBar(bounds, bar);
    }

    private void RemoveMonitorBar(Rectangle bounds, MonitorBar bar)
    {
        _monitorBars.Remove(bounds);
        foreach (var field in bar.Fields)
            field.Dispose();
        bar.Bar.Dispose();
    }

    private void UpdateOutputReservations()
    {
        if (_updatingMonitorBars || Disposing || IsDisposed) return;
        if (_dualView is { } view)
        {
            var outputs = _fullScreenOutputs;
            view.SetOutputReservations(outputs, outputs?.Select(output => BarFor(output.Bounds).ReservedHeight).ToArray() ?? []);
        }
        LayoutDesktop();
    }
}
