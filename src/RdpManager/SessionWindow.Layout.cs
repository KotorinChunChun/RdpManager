using System.Runtime.InteropServices;
using RdpManager.Core;
using RdpManager.RemoteDesktop;
using RdpManager.Windows;

namespace RdpManager;

internal sealed partial class SessionWindow
{
    private FullScreenOutput[]? _fullScreenOutputs;
    private string[]? _fullScreenDestinations;
    private MonitorPosition[]? _fullScreenDestinationPositions;
    private string? _fullScreenAnchor;
    private string? _singleOutputMonitor;
    internal Form PlacementOwner => _presentation.FindForm() ?? this;

    internal Rectangle WorkspaceBounds => _fullScreen ? _windowedBounds :
        WindowState == FormWindowState.Normal ? Bounds : RestoreBounds;

    private void ToggleFitWindow()
    {
        RememberResizableBounds();
        _fitWindow = !_fitWindow;
        _fitWindowButton.SetToggle(_fitWindow);
        if (!_fullScreen && _tabHost is null)
            ApplyWindowSize(restoreResizable: !_fitWindow);
        UpdateWindowTools();
        LayoutDesktop();
    }

    private void RememberResizableBounds()
    {
        if (!_fitWindow && !_fullScreen && _tabHost is null && Visible)
            _resizableBounds = WindowState == FormWindowState.Normal ? Bounds : RestoreBounds;
    }

    private void ApplyWindowSize(bool restoreResizable)
    {
        if (_fullScreen || _tabHost is not null)
            return;
        WindowState = FormWindowState.Normal;
        FormBorderStyle = _fitWindow ? FormBorderStyle.FixedSingle : FormBorderStyle.Sizable;
        MaximizeBox = !_fitWindow;
        MinimumSize = _fitWindow ? Size.Empty : new Size(LogicalToDeviceUnits(790), LogicalToDeviceUnits(325));
        if (restoreResizable && !_resizableBounds.IsEmpty)
        {
            Size = _resizableBounds.Size;
            Location = KeepWindowReachable(_resizableBounds.Location, Screen.FromRectangle(_resizableBounds).WorkingArea, Size);
        }
        FitDetachedWindow();
    }

    private void FitDetachedWindow()
    {
        if (!_fitWindow || _tabHost is not null || _fullScreen || _closing || IsDisposed || !Visible ||
            _surface.ClientSize.Width <= 0 || _surface.ClientSize.Height <= 0)
            return;
        Rectangle workArea = Screen.FromControl(this).WorkingArea;
        FitBounds(workArea);
        PerformLayout();
        FitBounds(workArea);
    }

    private void FitBounds(Rectangle workArea)
    {
        Size desired = _desktopSize + (Size - _surface.ClientSize);
        var fit = new Size(Math.Min(workArea.Width, Math.Max(MinimumSize.Width, desired.Width)),
            Math.Min(workArea.Height, Math.Max(MinimumSize.Height, desired.Height)));
        Bounds = new Rectangle(KeepWindowReachable(Location, workArea, fit), fit);
    }

    internal void MoveToTab(Control? tab)
    {
        LeaveFullScreen();
        RememberResizableBounds();
        CachePreview();
        _tabHost = tab;
        (tab ?? this).Controls.Add(_presentation);
        UpdateWindowTools();
        if (tab is not null)
            Hide();
        LayoutDesktop();
    }

    internal void LeaveFullScreen()
    {
        _joint?.Close();
        if (_fullScreen)
            ToggleFullScreen();
    }

    internal void ShowDetached()
    {
        bool newlyVisible = !Visible;
        Show();
        if (WindowState == FormWindowState.Minimized)
            WindowState = FormWindowState.Normal;
        if (newlyVisible && !_fullScreen && _resizableBounds.IsEmpty)
            _resizableBounds = Bounds;
        if (!_fullScreen && (_fitWindow || newlyVisible))
            ApplyWindowSize(restoreResizable: newlyVisible && !_fitWindow);
        Activate();
        FocusLocally();
    }

    internal static Rectangle CenteredBounds(Rectangle area, Size size)
    {
        int width = Math.Min(area.Width, size.Width), height = Math.Min(area.Height, size.Height);
        return new Rectangle(area.Left + (area.Width - width) / 2, area.Top + (area.Height - height) / 2, width, height);
    }

    internal void PlaceInside(Rectangle area)
    {
        WindowState = FormWindowState.Normal;
        Bounds = CenteredBounds(area, Size);
        FitDetachedWindow();
        Bounds = CenteredBounds(area, Size);
        RememberResizableBounds();
    }

    internal void PlaceAt(Point point)
    {
        WindowState = FormWindowState.Normal;
        Location = WindowLocationAt(point, Size);
        FitDetachedWindow();
    }

    internal static Point WindowLocationAt(Point point, Size size) =>
        KeepWindowReachable(new Point(point.X - size.Width / 2, point.Y - SystemInformation.CaptionHeight / 2),
            Screen.FromPoint(point).WorkingArea, size);

    private static Point KeepWindowReachable(Point location, Rectangle area, Size size) =>
        new(Math.Clamp(location.X, area.Left, Math.Max(area.Left, area.Right - Math.Min(size.Width, 64))),
            Math.Clamp(location.Y, area.Top, Math.Max(area.Top, area.Bottom - SystemInformation.CaptionHeight)));

    private void DragOutOfFullScreen(Point pointer)
    {
        ToggleFullScreen();
        if (_tabHost is not null && _detachAt is not null)
            _detachAt(this, pointer);
        else
            PlaceAt(pointer);
        DesktopWindows.ContinueWindowDrag(this, pointer);
    }

    internal void CachePreview()
    {
        if (!HasConnection || _view is not { Visible: true } view)
            return;
        try
        {
            using Bitmap image = SessionCapture.Capture(view);
            var thumbnailSize = DwmThumbnail.FitDestination(new Rectangle(0, 0, 320, 200), image.Size).Size;
            var thumbnail = new Bitmap(image, thumbnailSize);
            _preview?.Dispose();
            _preview = thumbnail;
        }
        catch (Exception ex) when (Expected(ex) || ex is ExternalException)
        {
            // A previously captured thumbnail remains available when the view is covered.
        }
    }

    internal void HidePresentation()
    {
        if (IsInMainWindow)
            return;
        if (_fullScreen)
            ToggleFullScreen();
        CachePreview();
        if (_hideHost is null)
            Hide();
        else
            _hideHost(this);
    }

    private void MinimizePresentation()
    {
        LeaveFullScreen();
        CachePreview();
        PlacementOwner.WindowState = FormWindowState.Minimized;
    }

    private void ToggleFullScreen()
    {
        if (_joint != null) { _joint.Close(); return; }
        if (!_fullScreen && !_assignedOutputs && ExpandSplit()) return;
        if (_fullScreen)
        {
            _assignedOutputs = false;
            _fullScreenOutputs = null;
            _fullScreenAnchor = _singleOutputMonitor = _monitorSwitchOrigin = null;
            ClearMonitorBars();
            _fullScreenBar.Exit();
            _fullScreenBar.SetViewport(null);
            SetFullScreenRegion(null);
            _dualView?.SetOutputs(null, 0);
            _toolbar.SetRemoteResolutionCount(UsesDualMonitor ? RemoteMonitorCount : 0);
            _layout.Controls.Add(_toolbar, 0, 0);
            _fullScreen = false;
            _surface.Margin = new Padding(_surface.LogicalToDeviceUnits(WindowedDesktopMargin));
            FormBorderStyle = FormBorderStyle.Sizable;
            Bounds = _windowedBounds;
            UpdateDetailRow();
            if (_tabHost is not null)
            {
                _tabHost.Controls.Add(_presentation);
                Hide();
                _tabHost.FindForm()?.Activate();
            }
            else
            {
                ApplyWindowSize(restoreResizable: !_fitWindow);
                if (_wasMaximizedBeforeFullScreen && !_fitWindow)
                    WindowState = FormWindowState.Maximized;
            }
        }
        else
        {
            _fullScreenAnchor = Screen.FromControl(_presentation).DeviceName;
            _singleOutputMonitor = null;
            RememberResizableBounds();
            _wasMaximizedBeforeFullScreen = WindowState == FormWindowState.Maximized;
            _windowedBounds = WindowState == FormWindowState.Normal ? Bounds : RestoreBounds;
            _fullScreen = true;
            _surface.Margin = Padding.Empty;
            Controls.Add(_presentation);
            UpdateDetailRow();
            WindowState = FormWindowState.Normal;
            MinimumSize = Size.Empty;
            FormBorderStyle = FormBorderStyle.None;
            _fullScreenBar.Enter();
            UpdateFullScreenOutputs();
            Activate();
            UpdateWindowTools();
        }
        UpdateWindowTools();
        LayoutDesktop();
        LocateDetailRow();
        FocusLocally();
        _updated();
    }

    private async void EditFullScreenDestination(Control? anchor = null)
    {
        if (!_fullScreenDestinationButton.Enabled)
            return;
        var monitors = DesktopMonitorMap.Read();
        SessionOptions options = CurrentOptions;
        EmbeddedMonitorLayout? current = CurrentMonitorLayout;
        if (UsesDualMonitor && current is null)
        {
            try { current = EmbeddedMonitorLayout.FromSession(_profile.Monitors, new Size(options.Width, options.Height), null, monitors); }
            catch (InvalidDataException ex) { ReportError(ex.Message); return; }
        }
        var size = _desktopSize.IsEmpty ? new ResolutionPreset(options.Width, options.Height) :
            new ResolutionPreset(_desktopSize.Width, _desktopSize.Height);
        var originalDestinations = ResolveFullScreenDestinations(monitors);
        using var dialog = new FullScreenDestinationEditor(monitors, originalDestinations,
            _selectedRemoteMonitor, current, size, _resolution.Presets, options.LockAspectRatio,
            new MonitorSelection(UsesDualMonitor ? MonitorMode.EmbeddedDual : MonitorMode.Single),
            recordingActive: _recording is not null) { GatewayConfigured = _profile.GatewayHost.Length > 0 };
        if (await SettingsWindow.ShowAsync(_presentation.FindForm() ?? this, dialog, anchor) != DialogResult.OK || _closing || IsDisposed)
            return;
        if (dialog.SelectionResult.UsesStandardFullScreen)
        {
            if (_switchToStandard is not null)
                await _switchToStandard(this, dialog.SelectionResult);
            else
                ReportError("標準RDPを開くには接続管理から接続してください。");
            return;
        }
        if (_recording is not null && dialog.LayoutResult is { } requested &&
            requested.Monitors.Length > VirtualMonitorLimits.MaximumRecordingCount)
        {
            ReportError($"録画中は{VirtualMonitorLimits.MaximumRecordingCount + 1}枚以上の画面構成に変更できません。録画を停止してから変更してください。{RecordingScreenLimitReason}");
            return;
        }
        var previous = current ?? EmbeddedMonitorLayout.FromGeometry([new Rectangle(0, 0, size.Width, size.Height)],
            [options.LockAspectRatio]);
        ApplyDisplayConfiguration(previous, dialog.LayoutResult!, dialog.Result,
            dialog.SelectionResult.Mode == MonitorMode.EmbeddedDual,
            !originalDestinations.Select(monitor => monitor.DeviceName).SequenceEqual(dialog.Result, StringComparer.OrdinalIgnoreCase));
        FocusLocally();
    }

    internal void ApplyDisplayConfiguration(EmbeddedMonitorLayout previous, EmbeddedMonitorLayout layout, string[] destinations,
        bool? recordingConnection = null, bool destinationsChanged = false)
    {
        var options = CurrentOptions;
        bool embedded = recordingConnection ?? (layout.Monitors.Length > 1 || UsesDualMonitor && previous.Monitors.Length == 1);
        bool sameClient = embedded == UsesDualMonitor;
        bool resolutionOnly = sameClient && !destinationsChanged && IsResolutionOnlyLayout(previous, layout);
        if (sameClient && previous.PrimaryIndex == layout.PrimaryIndex && previous.ScreenIds.SequenceEqual(layout.ScreenIds) &&
            previous.Monitors.SequenceEqual(layout.Monitors))
        {
            if (UsesDualMonitor && !previous.RatioLocks.SequenceEqual(layout.RatioLocks))
                _request = _request with { MonitorLayout = layout, UseEmbeddedMonitor = true };
            if (!UsesDualMonitor && options.LockAspectRatio != layout.RatioLocks[0])
                FinishSettings(_request with { Options = options with { LockAspectRatio = layout.RatioLocks[0] } });
            if (destinationsChanged) SetFullScreenDestinations(destinations);
            else RememberFullScreenDestinations(destinations);
            if (destinationsChanged || !previous.RatioLocks.SequenceEqual(layout.RatioLocks))
                RememberApplied(options, CurrentOptions, CurrentMonitorSelection(layout));
        }
        else if (sameClient && !embedded)
        {
            var fixedSize = layout.Resolutions[0];
            var request = _request with { Options = options with { Width = fixedSize.Width, Height = fixedSize.Height,
                LockAspectRatio = layout.RatioLocks[0] }, MonitorLayout = layout, FullScreenDestinations = destinations,
                SaveDefault = false, MatchWindow = false, MonitorChange = DescribeMonitorChanges(previous, layout),
                ResolutionOnly = resolutionOnly, RememberLayout = true };
            if (!TryRequestDesktopResize(request))
                Reconnect(request);
        }
        else
        {
            var first = layout.Resolutions[0];
            string change = DescribeMonitorChanges(previous, layout);
            if (!sameClient)
            {
                string mode = embedded ? FullScreenDestinationEditor.IronName : FullScreenDestinationEditor.ActiveName;
                change = string.Join("\n", new[] { change, $"アプリ内の接続方式　{mode}" }.Where(line => line.Length > 0));
            }
            Reconnect(_request with
            {
                Options = options with { Width = first.Width, Height = first.Height, LockAspectRatio = layout.RatioLocks[0] },
                SaveDefault = false, MatchWindow = false, MonitorLayout = layout, FullScreenDestinations = destinations,
                UseEmbeddedMonitor = embedded,
                MonitorChange = change, ResolutionOnly = resolutionOnly, RememberLayout = true
            }, beforeDisconnect: () =>
            {
                _layoutBackup = _request;
                return true;
            });
        }
    }

    private static bool IsResolutionOnlyLayout(EmbeddedMonitorLayout previous, EmbeddedMonitorLayout next)
    {
        if (previous.PrimaryIndex != next.PrimaryIndex || !previous.ScreenIds.SequenceEqual(next.ScreenIds) ||
            previous.Resolutions.SequenceEqual(next.Resolutions))
            return false;
        if (previous.Monitors.Select(monitor => monitor.Location).SequenceEqual(next.Monitors.Select(monitor => monitor.Location)))
            return true;
        try { return previous.WithResolutions(next.Resolutions).Monitors.SequenceEqual(next.Monitors); }
        catch (InvalidDataException) { return false; }
    }

    private static string DescribeMonitorChanges(EmbeddedMonitorLayout from, EmbeddedMonitorLayout to)
    {
        ResolutionPreset[] previous = from.Resolutions, next = to.Resolutions;
        var changes = new List<string>();
        if (from.ScreenIds[from.PrimaryIndex] != to.ScreenIds[to.PrimaryIndex])
            changes.Add($"主画面　画面 {from.PrimaryIndex + 1} → 画面 {to.PrimaryIndex + 1}");
        if (previous.Length != next.Length)
            changes.Add($"リモート画面の枚数　{previous.Length}枚 → {next.Length}枚");
        for (int index = 0; index < next.Length; index++)
        {
            if (index >= previous.Length)
                changes.Add($"画面 {index + 1} の解像度　{next[index]}（追加）");
            else
            {
                if (previous[index] != next[index])
                    changes.Add($"画面 {index + 1} の解像度　{previous[index]} → {next[index]}");
                Point oldPosition = from.Monitors[index].Location, position = to.Monitors[index].Location;
                if (oldPosition != position)
                    changes.Add($"画面 {index + 1} の配置　({oldPosition.X}, {oldPosition.Y}) → ({position.X}, {position.Y})");
            }
        }
        return string.Join("\n", changes);
    }

    private void RememberFullScreenDestinations(string[] destinations)
    {
        _fullScreenDestinations = destinations;
        _fullScreenDestinationPositions = DesktopMonitorMap.Resolve(destinations, DesktopMonitorMap.Read())
            .Select(monitor => monitor.Position).ToArray();
    }

    private void SetFullScreenDestinations(string[] destinations)
    {
        RememberFullScreenDestinations(destinations);
        if (_fullScreen)
        {
            _assignedOutputs = true;
            _singleOutputMonitor = _selectedRemoteMonitor is int index && index >= 0 ? destinations.ElementAtOrDefault(index) : null;
            UpdateFullScreenOutputs();
        }
    }

    private DesktopMonitor[] ResolveFullScreenDestinations(DesktopMonitor[] monitors)
    {
        string anchor = _fullScreenAnchor ?? Screen.FromControl(_presentation).DeviceName;
        DesktopMonitor? Find(string? name) => monitors.FirstOrDefault(monitor =>
            StringComparer.OrdinalIgnoreCase.Equals(monitor.DeviceName, name));
        DesktopMonitor fallback = Find(anchor) ?? monitors.FirstOrDefault(monitor => monitor.Primary) ?? monitors[0];
        var selection = _profile.Monitors;
        MonitorDisplay[]? configured = UsesDualMonitor ? selection.Displays ?? CurrentMonitorLayout?.Displays : null;
        string[]? names = _fullScreenDestinations ?? selection.Layout?.Destinations ??
            configured?.Select(display => display.DeviceName).ToArray();
        var positions = _fullScreenDestinations is null ? selection.Positions : _fullScreenDestinationPositions;
        var assigned = names is null ? [] : DesktopMonitorMap.Resolve(names, monitors, positions, fallback);
        return Enumerable.Range(0, RemoteMonitorCount)
            .Select(index => assigned.ElementAtOrDefault(index) ?? fallback).ToArray();
    }

    internal bool RestoreFullScreen(FullScreenDisplayChange change, Rectangle normal, bool remember)
    {
        _windowedBounds = normal;
        if (!_fitWindow) _resizableBounds = normal;

        // Resolve the previous choices before looking at the current DISPLAY numbers.
        // A device may have changed both name and bounds, or temporarily be missing.
        static DesktopMonitor Describe(WindowMonitor monitor, int index) =>
            new(monitor.Name, monitor.Bounds, monitor.Bounds.Contains(Point.Empty), index + 1);
        var monitors = change.Current.Select(Describe).ToArray();
        var oldAssignments = ResolveFullScreenDestinations(change.Previous.Select(Describe).ToArray());
        DesktopMonitor? Follow(string? name) => change.Follow(name) is { } found
            ? monitors.First(m => m.DeviceName == found.Name) : null;
        var anchor = Follow(_fullScreenAnchor);
        var single = Follow(_singleOutputMonitor);
        var mapped = oldAssignments.Select(m => Follow(m.DeviceName)).ToArray();
        var fallback = mapped.FirstOrDefault(m => m != null) ?? anchor ?? monitors.FirstOrDefault(m => m.Primary) ?? monitors[0];
        var assignments = mapped.Select(m => m ?? fallback).ToArray();
        bool complete = remember && anchor != null && (_singleOutputMonitor == null || single != null) && mapped.All(m => m != null);
        if (complete)
        {
            _fullScreenAnchor = anchor!.DeviceName;
            _singleOutputMonitor = single?.DeviceName;
            if (_fullScreenDestinations != null || _profile.Monitors.Layout != null || _profile.Monitors.Displays != null)
            {
                // These are session-only bindings. Never persist a temporary fallback.
                _fullScreenDestinations = assignments.Select(m => m.DeviceName).ToArray();
                _fullScreenDestinationPositions = assignments.Select(m => m.Position).ToArray();
            }
        }
        ApplyFullScreenOutputs(monitors, assignments, anchor?.DeviceName, single?.DeviceName);
        LocateDetailRow();
        return complete;
    }

    private void UpdateFullScreenOutputs()
    {
        DesktopMonitor[] monitors = DesktopMonitorMap.Read();
        if (monitors.Length == 0) return;
        ApplyFullScreenOutputs(monitors, ResolveFullScreenDestinations(monitors), _fullScreenAnchor, _singleOutputMonitor);
    }

    private void ApplyFullScreenOutputs(DesktopMonitor[] monitors, DesktopMonitor[] assignments, string? anchor, string? single)
    {
        int[]? selected = UsesDualMonitor && _selectedRemoteScreens?.All(index => index < assignments.Length) == true
            ? _selectedRemoteScreens : null;
        string? target = !_assignedOutputs ? anchor : selected is [int] ? single : null;
        var requested = monitors.FirstOrDefault(monitor => monitor.DeviceName == target);
        if (!_assignedOutputs) requested ??= monitors.FirstOrDefault(m => m.Primary) ?? monitors[0];
        var outputs = ArrangeOutputs(assignments, selected, requested);
        _updatingMonitorBars = true;
        try
        {
            _fullScreenOutputs = outputs;
            Rectangle screen = DesktopMonitorMap.BoundsOf(outputs.Select(output => output.Bounds));
            Bounds = screen;
            if (!Visible)
                Show();
            if (Bounds != screen)
                Bounds = screen;
            SetFullScreenRegion(UsesDualMonitor ? BuildFullScreenRegion(outputs, screen.Location) : null);
            UpdateMonitorBars(outputs);
        }
        finally { _updatingMonitorBars = false; }
        UpdateOutputReservations();
    }

    internal static FullScreenOutput[] ArrangeOutputs(DesktopMonitor[] assignments, int[]? selected, DesktopMonitor? target) =>
        BuildFullScreenOutputs(target == null ? assignments : Enumerable.Repeat(target, assignments.Length).ToArray(), selected);

    internal static FullScreenOutput[] BuildFullScreenOutputs(DesktopMonitor[] assignments, int selected) =>
        BuildFullScreenOutputs(assignments, selected < 0 ? null : [selected]);

    internal static FullScreenOutput[] BuildFullScreenOutputs(DesktopMonitor[] assignments, int[]? selected) =>
        (selected ?? Enumerable.Range(0, assignments.Length))
            .GroupBy(index => assignments[index].Bounds)
            .Select(group => new FullScreenOutput(group.Key, group.ToArray())).ToArray();

    internal static Region BuildFullScreenRegion(FullScreenOutput[] outputs, Point origin)
    {
        var visible = new Region();
        visible.MakeEmpty();
        foreach (var output in outputs)
        {
            Rectangle area = output.Bounds;
            area.Offset(-origin.X, -origin.Y);
            visible.Union(area);
        }
        return visible;
    }

    private Size MonitorViewport(int index)
    {
        var output = _fullScreenOutputs?.FirstOrDefault(item => item.Sources.Contains(index));
        var size = output?.Bounds.Size ?? _surface.ClientSize;
        if (output is not null)
            size.Height = Math.Max(0, size.Height - BarFor(output.Bounds).ReservedHeight);
        return size;
    }

    private void SetFullScreenRegion(Region? region)
    {
        var previous = Region;
        Region = region;
        previous?.Dispose();
    }

    private void UpdateWindowTools()
    {
        RefreshScreenModes();
        _toolbar.SetAvailable(!_fullScreen && _joint == null, _fullScreenButton);
        _toolbar.SetAvailable(_fullScreen || _joint != null, _exitFullScreenButton);
        _fitWindowButton.Enabled = !_automaticResolution;
        _shrinkButton.Enabled = _enlargeButton.Enabled = !_automaticResolution &&
            _settings.Enabled && (!_fitWindow || _fullScreen);
        RefreshPlacementTools();
    }

    private bool CanStoreFromToolbar => _closeDetached is not null && HasConnection && (!IsInMainWindow || _fullScreen);

    internal void RefreshPlacementTools()
    {
        _hideButton.Enabled = true;
        if (!IsAutomaticReconnectPending)
        {
            string action = CanStoreFromToolbar ? "格納または切断" : "切断";
            _disconnectButton.SetCommand(action, ToolbarIcon.Disconnect, _hint);
        }
    }

    internal void SetDesktopBackground(Color background) => _surface.BackColor = background;

    private void DisplayChanged(int width, int height)
    {
        if (width > 0 && height > 0)
            SetDesktopSize(width, height);
        if (_resizePending is SettingsRequest request && request.Options.Width == width && request.Options.Height == height)
        {
            _resizePending = null;
            _resizeTimer.Stop();
            if (request.MatchWindow)
                FinishSettings(request);
            else
                _ = CompleteSettingsAsync(request, _working);
        }
    }

    private void SetDesktopSize(int width, int height)
    {
        _desktopSize = new Size(width, height);
        _resolution.ShowCurrent(new ResolutionPreset(width, height), _automaticResolution);
        FitDetachedWindow();
        LayoutDesktop();
        if (HasConnection)
            _updated();
    }

    private void SetDisplayScaling(bool shrink, bool enlarge)
    {
        _scaleToFit = shrink;
        _scaleUp = enlarge;
        _shrinkButton.SetToggle(shrink);
        _enlargeButton.SetToggle(enlarge);
        LayoutDesktop();
    }

    private void ApplyDisplayToggle(bool shrink, bool enlarge)
    {
        SessionOptions before = CurrentOptions;
        _request = _request with { Options = _request.Options with { ShrinkToFit = shrink, EnlargeToFit = enlarge } };
        if (_working is not null)
            _working = _working with { ShrinkToFit = shrink, EnlargeToFit = enlarge };
        SetDisplayScaling(shrink, enlarge);
        if (before != CurrentOptions)
            RememberApplied(before, CurrentOptions);
    }

    private bool ShouldFitDesktop => _takingScreenshot || !_automaticResolution &&
        (((!_fitWindow || _fullScreen) && _scaleToFit) || _fullScreenBar.ReservedHeight > 0);

    private void LayoutDesktop()
    {
        if (_view is RdpView view)
            LayoutDesktop(view);
        bool allowScaling = !_fitWindow || _fullScreen;
        _dualView?.SetScaling(_takingScreenshot || (allowScaling && _scaleToFit),
            !_takingScreenshot && allowScaling && _scaleUp);
        if (_updatingMonitorBars) return;
        int margin = _fullScreen && !_automaticResolution ? _view?.Top ?? 0 : 0;
        if (_fullScreenOutputs is { Length: > 0 } outputs && _dualView is { IsHandleCreated: true } dual)
        {
            var projections = dual.Projections().ToArray();
            foreach (var output in outputs)
            {
                FullScreenBar bar = BarFor(output.Bounds);
                if (bar.ReservedHeight > 0) continue;
                Rectangle area = dual.RectangleToClient(output.Bounds);
                int top = projections.Where(item => item.Destination.Height > 0 && area.Contains(item.Clip) &&
                    item.Destination.IntersectsWith(item.Clip)).Select(item => Math.Max(item.Destination.Top, item.Clip.Top))
                    .DefaultIfEmpty(area.Top).Min();
                bar.SetDesktopTopMargin(Math.Max(0, top - area.Top));
            }
        }
        else
            _fullScreenBar.SetDesktopTopMargin(margin);
    }

    private void LayoutDesktop(RdpView view)
    {
        Rectangle area = _surface.ClientRectangle;
        if (area.Width == 0 || area.Height == 0 || _desktopSize.IsEmpty)
        {
            view.Bounds = area;
            return;
        }
        double fit = Math.Min((double)area.Width / _desktopSize.Width, (double)area.Height / _desktopSize.Height);
        bool enlarge = !_automaticResolution && (!_fitWindow || _fullScreen) && _scaleUp && !_takingScreenshot &&
            view.SupportsEnlargement && fit > 1;
        bool smart = ShouldFitDesktop || enlarge;
        if (_smartSizingApplied is bool applied && smart != applied)
        {
            try
            {
                view.SetSmartSizing(smart);
                _smartSizingApplied = smart;
            }
            catch (Exception ex) when (Expected(ex))
            {
                smart = applied;
                ReportError($"表示モードを切り替えられません。{ex.Message}");
            }
        }
        if (!smart)
        {
            view.Bounds = area;
            return;
        }
        double scale = enlarge ? fit : Math.Min(1, fit);
        int width = Math.Max(1, (int)Math.Round(_desktopSize.Width * scale));
        int height = Math.Max(1, (int)Math.Round(_desktopSize.Height * scale));
        view.SetBounds((area.Width - width) / 2, (area.Height - height) / 2, width, height);
    }
}
