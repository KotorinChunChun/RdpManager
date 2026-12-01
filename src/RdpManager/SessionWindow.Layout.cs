using System.Runtime.InteropServices;
using RdpManager.Core;
using RdpManager.RemoteDesktop;
using RdpManager.Windows;

namespace RdpManager;

internal sealed partial class SessionWindow
{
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

    private void ToggleFullScreen()
    {
        if (_fullScreen)
        {
            _fullScreenBar.Exit();
            _layout.Controls.Add(_toolbar, 0, 0);
            _fullScreen = false;
            _surface.Margin = new Padding(_surface.LogicalToDeviceUnits(WindowedDesktopMargin));
            FormBorderStyle = FormBorderStyle.Sizable;
            Bounds = _windowedBounds;
            _detail.Visible = _detail.Text.Length != 0;
            if (_tabHost is not null)
            {
                _tabHost.Controls.Add(_presentation);
                Hide();
                _tabHost.FindForm()?.Activate();
            }
            else
                ApplyWindowSize(restoreResizable: !_fitWindow);
        }
        else
        {
            Rectangle screen = Screen.FromControl(_presentation).Bounds;
            RememberResizableBounds();
            _windowedBounds = WindowState == FormWindowState.Normal ? Bounds : RestoreBounds;
            _fullScreen = true;
            _surface.Margin = Padding.Empty;
            Controls.Add(_presentation);
            _detail.Visible = false;
            WindowState = FormWindowState.Normal;
            MinimumSize = Size.Empty;
            FormBorderStyle = FormBorderStyle.None;
            Bounds = screen;
            Show();
            Activate();
            UpdateWindowTools();
            _fullScreenBar.Enter();
        }
        UpdateWindowTools();
        LayoutDesktop();
        FocusLocally();
        _updated();
    }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        if (_maximizeQueued || _fullScreen || _fitWindow || _tabHost is not null || _closing || !IsHandleCreated ||
            WindowState != FormWindowState.Maximized || _preferences?.Invoke().FullScreenOnMaximize != true)
            return;
        _maximizeQueued = true;
        BeginInvoke(() =>
        {
            _maximizeQueued = false;
            if (_fullScreen || _tabHost is not null || _closing || !Visible || WindowState != FormWindowState.Maximized ||
                !_preferences().FullScreenOnMaximize)
                return;
            WindowState = FormWindowState.Normal;
            ToggleFullScreen();
        });
    }

    private void UpdateWindowTools()
    {
        _fullScreenButton.Visible = !_fullScreen;
        _exitFullScreenButton.Visible = _fullScreen;
        _fitWindowButton.Enabled = !_automaticResolution;
        _shrinkButton.Enabled = _enlargeButton.Enabled = !_automaticResolution && _settings.Enabled && (!_fitWindow || _fullScreen);
        RefreshPlacementTools();
    }

    internal void RefreshPlacementTools()
    {
        _hideButton.Enabled = !IsInMainWindow;
        _hideButton.SetCommand(IsInMainWindow || _hideHost is null ? "非表示" : "メインウィンドウに格納", ToolbarIcon.Hide, _hint);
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
        _request = _request with { Options = _request.Options with { ShrinkToFit = shrink, EnlargeToFit = enlarge } };
        if (_working is not null)
            _working = _working with { ShrinkToFit = shrink, EnlargeToFit = enlarge };
        SetDisplayScaling(shrink, enlarge);
    }

    private bool ShouldFitDesktop => _takingScreenshot || !_automaticResolution &&
        (((!_fitWindow || _fullScreen) && _scaleToFit) || _fullScreenBar.ReservedHeight > 0);

    private void LayoutDesktop()
    {
        if (_view is RdpView view)
            LayoutDesktop(view);
        _fullScreenBar.SetDesktopTopMargin(_fullScreen && !_automaticResolution ? _view?.Top ?? 0 : 0);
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
