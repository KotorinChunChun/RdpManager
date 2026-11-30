using System.Runtime.InteropServices;
using Microsoft.CSharp.RuntimeBinder;
using RdpManager.Core;
using RdpManager.RemoteDesktop;
using RdpManager.Windows;

namespace RdpManager;

internal sealed class SessionWindow : Form
{
    private readonly Profile _profile;
    private readonly Action<Guid> _markConnected;
    private readonly Func<Guid, SessionOptions, bool> _saveDefaults;
    private readonly Action _updated;
    private readonly Action<SessionWindow>? _hideHost;
    private readonly Action<SessionWindow>? _closeDetached;
    private readonly Action<SessionWindow, Point>? _detachAt;
    private readonly Func<Guid, bool, bool>? _saveClipboardOverride;
    private readonly ScreenshotPreferences? _screenshots;
    private readonly Func<GlobalPreferences> _preferences;
    private readonly Action<string, string>? _recordHistory;
    private static readonly int[] RetryDelaysSeconds = [2, 5, 10];
    private readonly System.Windows.Forms.Timer _networkRetryTimer = new() { Interval = 250 };
    private long _retryAt;
    private int _retryAttempt;
    private int _retrySeconds;
    private readonly Action<SessionWindow>? _selectClipboardTarget;
    private readonly Func<SessionWindow, bool>? _isClipboardTarget;
    private readonly System.Windows.Forms.Timer _clipboardTimer = new() { Interval = 900 };
    private readonly TextClipboardSync _textClipboard = new();
    private readonly UserControl _presentation = new() { Dock = DockStyle.Fill };
    private readonly DesktopFocusPanel _surface = new() { Dock = DockStyle.Fill, BackColor = Ui.Sidebar };
    private readonly Label _detail = new() { AutoSize = true, ForeColor = Color.Firebrick, Visible = false };
    private readonly ToolTip _hint = new();
    private readonly Button _retry;
    private readonly Button _rollback;
    private readonly Button _settings;
    private readonly Button _dockGrip;
    private readonly ToolbarButton _fitWindowButton;
    private readonly ToolbarButton _shrinkButton;
    private readonly ToolbarButton _enlargeButton;
    private readonly Button _fullScreenButton;
    private readonly Button _exitFullScreenButton;
    private readonly Button _captureButton;
    private readonly Button _keyButton;
    private readonly Button _clipboardSend;
    private readonly Button _clipboardReceive;
    private readonly ToolbarButton _clipboardToggle;
    private readonly ContextMenuStrip _keyMenu = new() { Font = Ui.Body };
    private readonly SessionToolRow _toolbar;
    private readonly TableLayoutPanel _layout;
    private readonly FullScreenBar _fullScreenBar;
    private readonly QuickResolutionField _resolution;
    private readonly QuickAudioControls _audio;
    private readonly System.Windows.Forms.Timer _resizeTimer = new() { Interval = 3000 };
    private RdpView? _view;
    private FileDropWindow? _fileDrop;
    private Size _desktopSize;
    private bool _scaleToFit = true;
    private bool _scaleUp;
    private bool? _smartSizingApplied;
    private SettingsRequest _request;
    private SessionOptions? _working;
    private SessionOptions? _backup;
    private SettingsRequest? _resizePending;
    private SettingsRequest? _afterDisconnect;
    private string? _fatalError;
    private bool _closing;
    private bool _closeRequested;
    private bool _takingScreenshot;
    private bool _initialStarted;
    private Control? _tabHost;
    private Rectangle _windowedBounds;
    private Rectangle _resizableBounds;
    private bool _fitWindow;
    private bool? _clipboardOverride;
    private bool _fullScreen;
    private bool _maximizeQueued;
    private Bitmap? _preview;
    internal Guid ProfileId => _profile.Id;
    internal string ProfileName => _profile.Name;
    internal Profile Target => _profile;
    internal Profile OfficialProfile => _profile with { Options = CurrentOptions };
    internal string? DisconnectDetail { get; private set; }
    internal bool HasConnection { get; private set; }
    internal bool CanTransferClipboard => HasConnection && _view is { ClipboardMode: ClipboardMode.Manual or ClipboardMode.ManualText };
    internal string Status { get; private set; } = "接続待ち";
    internal Size DesktopSize => _desktopSize;
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    internal bool PrefersTab { get; set; }
    internal bool PresentationFocused => _presentation.ContainsFocus;
    internal bool ReleaseFocusWithAltCtrl => CurrentOptions.ReleaseFocusWithAltCtrl;
    internal bool CanUseLiveThumbnail => Visible && _presentation.Parent == this;
    internal bool IsFullScreen => _fullScreen;
    internal Bitmap? Preview => _preview;
    internal Button DockGrip => _dockGrip;
    internal Control DockArea => _toolbar;
    internal Control DesktopDropArea => _surface;

    internal SessionWindow(Profile profile, SessionOptions initial, bool saveDefault,
        Action<Guid> markConnected, Func<Guid, SessionOptions, bool> saveDefaults, Action updated,
        ResolutionPresetStore? resolutions = null, Action<SessionWindow>? hideHost = null, bool isTest = false,
        ScreenshotPreferences? screenshots = null, Func<bool>? connectionMenuOpen = null,
        Func<GlobalPreferences>? preferences = null, Action<SessionWindow>? selectClipboardTarget = null,
        Func<SessionWindow, bool>? isClipboardTarget = null, Action<string, string>? recordHistory = null,
        Action<SessionWindow>? closeDetached = null, Action<SessionWindow, Point>? detachAt = null,
        Func<Guid, bool, bool>? saveClipboardOverride = null)
    {
        _profile = profile;
        _request = new SettingsRequest(initial, saveDefault);
        _scaleToFit = initial.ShrinkToFit;
        _scaleUp = initial.EnlargeToFit;
        _markConnected = markConnected;
        _saveDefaults = saveDefaults;
        _updated = updated;
        _hideHost = hideHost;
        _closeDetached = closeDetached;
        _detachAt = detachAt;
        _saveClipboardOverride = saveClipboardOverride;
        _clipboardOverride = profile.AutomaticClipboard;
        _screenshots = screenshots;
        _preferences = preferences ?? (() => new GlobalPreferences(ClipboardMode.Off));
        _recordHistory = recordHistory;
        _selectClipboardTarget = selectClipboardTarget;
        _isClipboardTarget = isClipboardTarget;
        Text = (isTest ? "［検証用］" : "") + WindowTitle.Create(profile.Name);
        Icon = Ui.AppIcon;
        Font = Ui.Body;
        BackColor = Ui.Canvas;
        ForeColor = Ui.Ink;
        AutoScaleMode = AutoScaleMode.Dpi;
        ClientSize = new Size(1040, 650);
        MinimumSize = new Size(790, 325);
        StartPosition = FormStartPosition.CenterScreen;

        _settings = new ToolbarButton("設定", ToolbarIcon.Settings, _hint, (_, _) => EditSettings());
        _dockGrip = Ui.ConnectionMenuButton(_hint);
        _dockGrip.Visible = hideHost is not null;
        _fitWindowButton = new ToolbarButton("画面に合わせる", ToolbarIcon.Fit, _hint, (_, _) => ToggleFitWindow());
        _fitWindowButton.SetToggle(false);
        _shrinkButton = new ToolbarButton("縮小表示", ToolbarIcon.Shrink, _hint, (_, _) => ApplyDisplayToggle(!_scaleToFit, _scaleUp));
        _enlargeButton = new ToolbarButton("拡大表示", ToolbarIcon.Enlarge, _hint, (_, _) => ApplyDisplayToggle(_scaleToFit, !_scaleUp));
        _shrinkButton.Width = _enlargeButton.Width = 32;
        _shrinkButton.SetToggle(_scaleToFit);
        _enlargeButton.SetToggle(_scaleUp);
        _fullScreenButton = new ToolbarButton("全画面", ToolbarIcon.FullScreen, _hint, (_, _) => ToggleFullScreen());
        _exitFullScreenButton = new ToolbarButton("全画面解除", ToolbarIcon.Restore, _hint, (_, _) => ToggleFullScreen()) { Visible = false };
        _captureButton = new ToolbarButton("スクリーンショット", ToolbarIcon.Camera, _hint, async (_, _) => await SaveScreenshotAsync());
        _clipboardSend = new ToolbarButton("クリップボードを手元から接続先へ", ToolbarIcon.ClipboardSend, _hint,
            async (_, _) => await TransferClipboardAsync(toRemote: true));
        _clipboardReceive = new ToolbarButton("クリップボードを接続先から手元へ", ToolbarIcon.ClipboardReceive, _hint,
            async (_, _) => await TransferClipboardAsync(toRemote: false));
        _clipboardToggle = new ToolbarButton("クリップボードの常時双方向同期", ToolbarIcon.ClipboardSync, _hint, (_, _) => ToggleClipboard());
        _keyButton = new ToolbarButton("キー送信", ToolbarIcon.Keys, _hint, (sender, _) =>
        {
            var anchor = (Control)sender!;
            _keyMenu.Show(anchor, new Point(0, anchor.Height));
        }, opensMenu: true);
        AddShortcut("Alt+Ctrl+Delete", RemoteShortcut.SecureAttention);
        AddShortcut("Windowsキー", RemoteShortcut.Windows);
        AddShortcut("Alt+Tab", RemoteShortcut.SwitchApps);
        AddShortcut("Windows+R", RemoteShortcut.Run);
        AddShortcut("Ctrl+Shift+Esc", RemoteShortcut.TaskManager);
        _resolution = new QuickResolutionField(resolutions ?? new ResolutionPresetStore(),
            preset => ChangeSettings(CurrentOptions with { Width = preset.Width, Height = preset.Height }, false),
            ReportError);
        _resolution.Input.Margin = new Padding(0, 0, 6, 0);
        _audio = new QuickAudioControls(_surface, () => CurrentOptions,
            () => _view?.ListRemoteAudioAsync() ??
                  Task.FromException<RemoteAudioSnapshot>(new InvalidOperationException("接続先が切断されています。")),
            options => ChangeSettings(options, false));
        _retry = new ToolbarButton("再接続", ToolbarIcon.Reconnect, _hint, (_, _) => Start(_request), primary: true);
        _rollback = new ToolbarButton("元の設定で再接続", ToolbarIcon.Undo, _hint, (_, _) =>
        {
            if (_backup is not null)
                Start(new SettingsRequest(_backup, false));
        });
        _toolbar = new SessionToolRow([_dockGrip, _resolution.Input, _fitWindowButton, _shrinkButton, _enlargeButton, _keyButton,
            _audio.Microphone, _audio.Speaker, _clipboardToggle, _clipboardSend, _clipboardReceive, _captureButton, _retry, _rollback],
            [new ToolbarButton("非表示", ToolbarIcon.Hide, _hint, (_, _) => HidePresentation()), _fullScreenButton, _exitFullScreenButton,
                new ToolbarButton("切断", ToolbarIcon.Disconnect, _hint, (_, _) => RequestDisconnect()), _settings]);
        _detail.Margin = new Padding(10, 2, 10, 6);
        _layout = Ui.Vertical(SizeType.AutoSize, SizeType.AutoSize, SizeType.Percent);
        _layout.Controls.Add(_toolbar, 0, 0);
        _layout.Controls.Add(_detail, 0, 1);
        _layout.Controls.Add(_surface, 0, 2);
        _presentation.Controls.Add(_layout);
        _fullScreenBar = new FullScreenBar(_presentation, _toolbar, _profile.Name, ToggleFullScreen,
            () => _takingScreenshot || _resolution.Input.DroppedDown || _audio.IsOpen || _keyMenu.Visible || connectionMenuOpen?.Invoke() == true,
            DragOutOfFullScreen, exitInToolbar: true);
        _fullScreenBar.ReservedHeightChanged += height =>
        {
            _layout.Padding = new Padding(0, height, 0, 0);
            LayoutDesktop();
        };
        Controls.Add(_presentation);

        _surface.ClientSizeChanged += (_, _) => LayoutDesktop();
        _detail.VisibleChanged += (_, _) => FitDetachedWindow();
        _surface.EnterRemote += () =>
        {
            _selectClipboardTarget?.Invoke(this);
            _view?.Focus();
        };
        _surface.DragEnter += AcceptFileDrop;
        _surface.DragOver += AcceptFileDrop;
        _surface.DragDrop += async (_, e) =>
        {
            if (HasConnection && e.Data?.GetData(DataFormats.FileDrop) is string[] files)
            {
                ShowFileDropWindow();
                if (_fileDrop is { IsDisposed: false } window)
                    await window.SendDroppedAsync(files);
            }
        };
        _clipboardTimer.Tick += async (_, _) => await SyncTextClipboardAsync();
        _networkRetryTimer.Tick += (_, _) => TickNetworkRetry();
        SetDesktopSize(initial.Width, initial.Height);
        _resizeTimer.Tick += (_, _) =>
        {
            _resizeTimer.Stop();
            if (_resizePending is SettingsRequest change)
            {
                _resizePending = null;
                Reconnect(change);
            }
        };
        Shown += (_, _) => BeginInvoke(StartInitialConnection);
        SetStatus("接続待ち", notify: false);
    }

    internal void EditSettings()
    {
        if (!_settings.Enabled)
            return;
        SessionOptions options = CurrentOptions;
        Func<Task<RemoteAudioSnapshot>>? loadRemoteOutput = HasConnection && _view is { } view &&
            options.Speaker.Id == AudioChoice.RemotePlayback.Id ? view.ListRemoteAudioAsync : null;
        var currentDisplay = new SessionDisplaySettings(_scaleToFit, _scaleUp, options.ShortcutsToRemote, options.ReleaseFocusWithAltCtrl);
        using var editor = new SessionOptionsEditor($"{_profile.Name}　{_profile.Host}　{_profile.UserName}", options, loadRemoteOutput, currentDisplay, _screenshots);
        if (editor.ShowDialog(_presentation.FindForm() ?? this) != DialogResult.OK)
            return;
        var changed = editor.Result with { ShrinkToFit = editor.Display.Shrink, EnlargeToFit = editor.Display.Enlarge,
            ShortcutsToRemote = editor.Display.ShortcutsToRemote, ReleaseFocusWithAltCtrl = editor.Display.ReleaseFocusWithAltCtrl };
        if (changed != options || editor.SaveDefault)
            ChangeSettings(changed, editor.SaveDefault);
    }

    private SessionOptions CurrentOptions => HasConnection ? _working ?? _request.Options : _request.Options;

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

    internal void StartInitialConnection()
    {
        if (!_initialStarted && !_closing && !IsDisposed)
            Start(_request);
    }

    internal void FocusLocally()
    {
        _selectClipboardTarget?.Invoke(this);
        _surface.Focus();
    }

    internal void ResetClipboardSync() => _textClipboard.Reset();

    internal void ShowFileDropWindow()
    {
        if (!HasConnection || _view is not { } view)
            return;
        if (_fileDrop is { IsDisposed: false } open)
        {
            open.Activate();
            return;
        }
        try
        {
            var window = new FileDropWindow(ProfileName, view);
            _fileDrop = window;
            window.FormClosed += (_, _) => _fileDrop = null;
            window.Show(_presentation.FindForm() ?? this);
        }
        catch (Exception ex) when (Expected(ex) || ex is IOException)
        {
            ReportError($"ファイルの受け渡しを開けません。{ex.Message}");
        }
    }

    internal async Task ShowRemoteHelperStatusAsync()
    {
        if (!HasConnection || _view is not { } view)
            return;
        var status = await view.CheckRemoteHelperAsync();
        if (!IsDisposed && _view == view)
        {
            using var dialog = new NoticeDialog($"{status.Summary}\n\n{status.Details}")
            { Text = WindowTitle.Create("補助プログラムの状態"), ClientSize = new Size(570, 230) };
            dialog.ShowDialog(_presentation.FindForm() ?? this);
        }
    }

    private void AcceptFileDrop(object? sender, DragEventArgs e)
    {
        if (HasConnection && (e.AllowedEffect & DragDropEffects.Copy) != 0 &&
            e.Data?.GetDataPresent(DataFormats.FileDrop) == true)
            e.Effect = DragDropEffects.Copy;
    }

    internal bool HasRemoteFocus(nint focusedWindow) => _view is { IsHandleCreated: true, Visible: true } view &&
        NativeInput.IsFocusWithin(view.Handle, focusedWindow);

    protected override void OnActivated(EventArgs e)
    {
        base.OnActivated(e);
        if (_presentation.Parent == this)
            FocusLocally();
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
        _shrinkButton.Enabled = _enlargeButton.Enabled = _settings.Enabled && (!_fitWindow || _fullScreen);
    }

    internal async Task TransferClipboardAsync(bool toRemote)
    {
        if (!CanTransferClipboard || _view is not { } view)
            return;
        _selectClipboardTarget?.Invoke(this);
        try
        {
            if (view.ClipboardMode == ClipboardMode.ManualText ||
                (!view.CanUseNativeManualClipboard() && !view.EnableNativeManualClipboard()))
                await _textClipboard.TransferAsync(view, toRemote, () => IsClipboardTarget(view));
            else if (!view.TransferClipboard(toRemote))
            {
                ReportError("同期できるクリップボード項目がないか、接続先で転送が許可されていません。");
                return;
            }
            if (IsClipboardTarget(view))
                ReportError("クリップボードを同期しました。", error: false);
        }
        catch (Exception ex) when (Expected(ex) || ex is ExternalException or ArgumentException)
        {
            if (IsClipboardTarget(view))
                ReportError($"クリップボードを同期できません。{ex.Message}");
        }
    }

    internal static ClipboardMode ResolveClipboardMode(ClipboardMode global, bool? automatic) => (global, automatic) switch
    {
        (ClipboardMode.Off, _) => ClipboardMode.Off,
        (ClipboardMode.AutomaticText, false) => ClipboardMode.ManualText,
        (_, false) => ClipboardMode.Manual,
        (ClipboardMode.Manual, true) => ClipboardMode.AutomaticText,
        _ => global
    };

    private ClipboardMode PreferredClipboardMode => ResolveClipboardMode(_preferences().Clipboard, _clipboardOverride);

    private static bool IsAutomatic(ClipboardMode mode) => mode is ClipboardMode.AutomaticText or ClipboardMode.AutomaticAll;

    private void ToggleClipboard()
    {
        if (!_clipboardToggle.Enabled)
            return;
        bool automatic = !IsAutomatic(_view?.ClipboardMode ?? PreferredClipboardMode);
        bool SaveChoice()
        {
            if (_saveClipboardOverride?.Invoke(ProfileId, automatic) == false)
            {
                ReportError("接続先のクリップボード設定を保存できませんでした。");
                return false;
            }
            _clipboardOverride = automatic;
            return true;
        }
        if (HasConnection)
            Reconnect(new SettingsRequest(CurrentOptions, false), SaveChoice);
        else if (SaveChoice())
            UpdateClipboardTools(busy: false);
    }

    private void UpdateClipboardTools(bool busy)
    {
        ClipboardMode mode = _view?.ClipboardMode ?? PreferredClipboardMode;
        _clipboardToggle.SetToggle(IsAutomatic(mode));
        _clipboardToggle.Enabled = !busy && mode != ClipboardMode.Off;
        _clipboardSend.Visible = _clipboardReceive.Visible = mode is ClipboardMode.Manual or ClipboardMode.ManualText;
        _clipboardSend.Enabled = _clipboardReceive.Enabled = !busy && CanTransferClipboard;
    }

    private bool IsClipboardTarget(RdpView view) =>
        HasConnection && _view == view && _presentation.Visible && _isClipboardTarget?.Invoke(this) != false;

    private async Task SyncTextClipboardAsync()
    {
        if (_view is not { ClipboardMode: ClipboardMode.AutomaticText } view || !IsClipboardTarget(view))
        {
            _textClipboard.Reset();
            return;
        }
        try
        {
            await _textClipboard.TickAsync(view, () => IsClipboardTarget(view));
        }
        catch (Exception ex) when (Expected(ex) || ex is ExternalException or ArgumentException)
        {
            if (IsClipboardTarget(view))
                ReportError($"テキストを同期できません。{ex.Message}");
        }
    }

    private async Task SaveScreenshotAsync()
    {
        if (!HasConnection || _view is not RdpView view || _takingScreenshot)
            return;
        try
        {
            _takingScreenshot = true;
            _hint.Hide(_captureButton);
            _captureButton.Enabled = false;
            if (_fullScreen)
                _fullScreenBar.HideUnpinnedForCapture();
            LayoutDesktop();
            await Task.Delay(180);
            if (view == _view && HasConnection)
            {
                using Bitmap image = SessionCapture.Capture(view);
                Clipboard.SetImage(image);
                try
                {
                    if (_screenshots?.Folder() is { Length: > 0 } folder)
                        SessionCapture.SavePng(image, _profile.Name, folder);
                }
                catch (Exception ex) when (Expected(ex) || ex is IOException or ExternalException)
                {
                    ReportError($"クリップボードにコピーしました。PNGを保存できません。{ex.Message}");
                    return;
                }
                ReportError("");
                if (_captureButton.Visible)
                    _hint.Show("クリップボードにコピーしました。", _captureButton, _captureButton.Width / 2, _captureButton.Height, 1800);
            }
        }
        catch (Exception ex) when (Expected(ex) || ex is IOException or ExternalException)
        {
            if (!IsDisposed)
                ReportError($"スクリーンショットを保存できません。{ex.Message}");
        }
        finally
        {
            _takingScreenshot = false;
            if (!IsDisposed)
            {
                LayoutDesktop();
                _captureButton.Enabled = HasConnection;
            }
        }
    }

    private void AddShortcut(string name, RemoteShortcut shortcut)
    {
        _keyMenu.Items.Add($"{name}を送信", null, (_, _) =>
        {
            if (!HasConnection || !_keyButton.Enabled || _view is not RdpView view || _presentation.FindForm() is not Form host)
                return;
            // ToolStrip restores focus when its popup closes. Give the RDP control focus afterwards.
            host.BeginInvoke(() =>
            {
                if (view != _view || !HasConnection || !_keyButton.Enabled || NativeInput.GetForegroundWindow() != host.Handle)
                    return;
                try
                {
                    view.Focus();
                    view.SendShortcut(shortcut, host.Handle);
                    ReportError("");
                }
                catch (Exception ex) when (Expected(ex))
                {
                    ReportError($"{name}を送信できません。{ex.Message}");
                }
            });
        });
    }

    internal void ReconnectFromMenu()
    {
        if (_settings.Enabled)
            Reconnect(new SettingsRequest(CurrentOptions, false));
    }

    internal void RequestDisconnect(Form? owner = null)
    {
        if (!_closing && !IsDisposed &&
            NoticeDialog.ConfirmDisconnect(owner ?? _presentation.FindForm() ?? this, ProfileName) &&
            !_closing && !IsDisposed)
            DisconnectAndClose();
    }

    internal void DisconnectAndClose()
    {
        _closeRequested = true;
        Close();
        if (!IsDisposed)
            _closeRequested = false;
    }

    internal void ChangeSettings(SessionOptions options, bool save)
    {
        if (!_settings.Enabled)
            return;
        try
        {
            RdpView.ValidateAudioDevices(options);
        }
        catch (Exception ex) when (Expected(ex))
        {
            ReportError(ex.Message);
            _audio.Sync(HasConnection);
            return;
        }

        var change = new SettingsRequest(options, save);
        if (!HasConnection || _working is not SessionOptions previous)
        {
            Start(change);
            return;
        }
        bool sameRouting = previous.Microphone.Id == options.Microphone.Id && previous.Speaker.Id == options.Speaker.Id;
        if (options.ShortcutsToRemote != previous.ShortcutsToRemote)
        {
            _backup = previous;
            Reconnect(change);
            return;
        }
        if (sameRouting && previous.Width == options.Width && previous.Height == options.Height)
        {
            if (string.Equals(previous.RemoteSpeaker?.Id, options.RemoteSpeaker?.Id, StringComparison.OrdinalIgnoreCase))
                FinishSettings(change);
            else
                _ = CompleteSettingsAsync(change, previous);
            return;
        }
        _backup = previous;
        if (sameRouting && _view is not null && _view.TryResize(options.Width, options.Height))
        {
            _resizePending = change;
            SetStatus("解像度を変更中");
            _resizeTimer.Start();
            return;
        }
        Reconnect(change);
    }

    private void Start(SettingsRequest request, bool automatic = false)
    {
        if (_closing)
            return;
        _networkRetryTimer.Stop();
        if (!automatic)
            _retryAttempt = 0;
        _initialStarted = true;
        _request = request;
        _afterDisconnect = null;
        _fatalError = null;
        HasConnection = false;
        ReleaseView();
        SetDisplayScaling(request.Options.ShrinkToFit, request.Options.EnlargeToFit);
        SetDesktopSize(request.Options.Width, request.Options.Height);
        SetStatus(automatic ? "自動再接続中" : "接続処理中",
            automatic ? $"{_retryAttempt} / {RetryDelaysSeconds.Length} 回目" : null);
        _recordHistory?.Invoke(automatic ? "自動再接続" : "接続を開始", automatic ? $"{_retryAttempt} 回目" : "");
        try
        {
            var view = new RdpView { AccessibleName = "リモート画面", TabStop = false };
            _view = view;
            view.Enter += (_, _) => _selectClipboardTarget?.Invoke(this);
            view.LoginCompleted += (_, _) => { if (_view == view) LoginCompleted(); };
            view.Disconnected += reason => { if (_view == view) Disconnected(view.GetDisconnectInfo(reason)); };
            view.FatalError += code =>
            {
                if (_view == view)
                {
                    _fatalError = $"RDPクライアントのエラー（{code}）";
                    ReportError(_fatalError);
                }
            };
            view.RemoteDesktopSizeChanged += (width, height) => { if (_view == view) DisplayChanged(width, height); };
            _surface.Controls.Add(view);
            LayoutDesktop();
            bool smart = ShouldFitDesktop;
            view.Connect(_profile, request.Options, smart, request.Options.ShortcutsToRemote, PreferredClipboardMode);
            _smartSizingApplied = smart;
            LayoutDesktop();
        }
        catch (Exception ex) when (Expected(ex))
        {
            ReleaseView();
            SetStatus("接続できません", ex.Message);
            _recordHistory?.Invoke("接続失敗", $"RDPの開始に失敗（0x{ex.HResult:X8}）");
        }
    }

    private void LoginCompleted()
    {
        if (_closing || HasConnection)
            return;
        HasConnection = true;
        _retryAttempt = 0;
        _recordHistory?.Invoke("ログオン成功", "");
        _clipboardTimer.Enabled = _view?.ClipboardMode == ClipboardMode.AutomaticText;
        LayoutDesktop();
        _markConnected(_profile.Id);
        _ = CompleteSettingsAsync(_request, _working);
    }

    private async Task CompleteSettingsAsync(SettingsRequest request, SessionOptions? previous)
    {
        RdpView? view = _view;
        if (view is null || !HasConnection || _closing)
            return;
        if (request.Options.RemoteSpeaker is AudioChoice speaker)
        {
            SetStatus("再生機器を切り替え中");
            try
            {
                RemoteAudioSnapshot snapshot = await view.SelectRemoteAudioAsync(speaker.Id);
                if (!string.Equals(snapshot.DefaultId, speaker.Id, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("接続先が再生機器の変更を確認できませんでした。");
            }
            catch (Exception ex) when (Expected(ex) || ex is TimeoutException or OperationCanceledException or IOException)
            {
                if (view == _view && HasConnection && !_closing)
                {
                    _working = request.Options with { RemoteSpeaker = previous?.RemoteSpeaker };
                    _request = request with { Options = _working, SaveDefault = false };
                    SetDisplayScaling(_working.ShrinkToFit, _working.EnlargeToFit);
                    SetStatus("接続中", ex.Message);
                }
                return;
            }
        }
        if (view != _view || !HasConnection || _closing)
            return;
        FinishSettings(request);
    }

    private void FinishSettings(SettingsRequest request)
    {
        _working = request.Options;
        _request = request with { SaveDefault = false };
        SetDisplayScaling(request.Options.ShrinkToFit, request.Options.EnlargeToFit);
        SetStatus("接続中");
        SaveIfRequested(request);
    }

    private void SaveIfRequested(SettingsRequest request)
    {
        if (request.SaveDefault && !_saveDefaults(_profile.Id, request.Options))
            ReportError("設定を次回の既定値として保存できませんでした。");
    }

    private void Reconnect(SettingsRequest request, Func<bool>? beforeDisconnect = null)
    {
        if (!HasConnection || _view is null)
        {
            if (beforeDisconnect?.Invoke() != false)
                Start(request);
            return;
        }
        RdpView view = _view;
        if (_preferences().ConfirmReconnect && !NoticeDialog.ConfirmReconnect(_presentation.FindForm() ?? this, ProfileName))
        {
            if (!_closing && HasConnection && _view == view)
            {
                SetDesktopSize(_desktopSize.Width, _desktopSize.Height);
                SetStatus("接続中");
            }
            return;
        }
        if (_closing || !HasConnection || _view != view)
            return;
        if (beforeDisconnect?.Invoke() == false)
            return;
        _afterDisconnect = request;
        SetStatus("再接続の準備中");
        try
        {
            if (_view.IsConnected)
                _view.Disconnect();
            else
                Start(request);
        }
        catch (Exception ex) when (Expected(ex))
        {
            _afterDisconnect = null;
            SetStatus("接続中", $"再接続を開始できません。{ex.Message}");
        }
    }

    private void Disconnected(RdpDisconnectInfo info)
    {
        if (_closing)
            return;
        bool wasConnected = HasConnection;
        HasConnection = false;
        _resizeTimer.Stop();
        _resizePending = null;
        if (_afterDisconnect is SettingsRequest restart)
        {
            _recordHistory?.Invoke("設定変更で再接続", "");
            Start(restart);
            return;
        }
        string detail = _fatalError ?? info.Detail;
        _recordHistory?.Invoke(wasConnected ? "切断" : "接続失敗", detail);
        if ((wasConnected || _retryAttempt > 0) && _fatalError is null && info.Retryable &&
            _preferences().AutoReconnect && _retryAttempt < RetryDelaysSeconds.Length)
        {
            ReleaseView();
            _retryAt = Environment.TickCount64 + RetryDelaysSeconds[_retryAttempt] * 1000L;
            _retrySeconds = -1;
            SetStatus("自動再接続待ち");
            _networkRetryTimer.Start();
            TickNetworkRetry();
            return;
        }
        if (_retryAttempt > 0)
        {
            _retryAttempt = 0;
            ReleaseView();
            SetStatus("切断済み", $"自動再接続を終了しました。{detail}");
            return;
        }
        if (wasConnected)
        {
            DisconnectDetail = detail;
            DisconnectAndClose();
            return;
        }
        ReleaseView();
        SetStatus("切断済み", detail);
    }

    private void TickNetworkRetry()
    {
        if (_closing || !_preferences().AutoReconnect)
        {
            _networkRetryTimer.Stop();
            _retryAttempt = 0;
            if (!_closing)
                SetStatus("切断済み", "自動再接続を中止しました。");
            return;
        }
        int seconds = (int)Math.Max(0, (_retryAt - Environment.TickCount64 + 999) / 1000);
        if (seconds == 0)
        {
            _retryAttempt++;
            Start(_request, automatic: true);
        }
        else if (seconds != _retrySeconds)
        {
            _retrySeconds = seconds;
            ReportError($"自動再接続まで {seconds} 秒　{_retryAttempt + 1} / {RetryDelaysSeconds.Length} 回目", error: false);
        }
    }

    private void DisplayChanged(int width, int height)
    {
        if (width > 0 && height > 0)
            SetDesktopSize(width, height);
        if (_resizePending is SettingsRequest request && request.Options.Width == width && request.Options.Height == height)
        {
            _resizePending = null;
            _resizeTimer.Stop();
            _ = CompleteSettingsAsync(request, _working);
        }
    }

    private void SetDesktopSize(int width, int height)
    {
        _desktopSize = new Size(width, height);
        _resolution.ShowCurrent(new ResolutionPreset(width, height));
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

    private bool ShouldFitDesktop => (!_fitWindow || _fullScreen) && _scaleToFit ||
        _takingScreenshot || _fullScreenBar.ReservedHeight > 0;

    private void LayoutDesktop()
    {
        if (_view is not RdpView view)
            return;
        Rectangle area = _surface.ClientRectangle;
        if (area.Width == 0 || area.Height == 0 || _desktopSize.IsEmpty)
        {
            view.Bounds = area;
            return;
        }
        double fit = Math.Min((double)area.Width / _desktopSize.Width, (double)area.Height / _desktopSize.Height);
        bool enlarge = (!_fitWindow || _fullScreen) && _scaleUp && !_takingScreenshot && view.SupportsEnlargement && fit > 1;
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

    private void SetStatus(string status, string? detail = null, bool notify = true)
    {
        Status = status;
        if (status == "自動再接続中")
            ReportError($"自動再接続中　{detail}", error: false);
        else if (status == "接続処理中" && detail is null)
            ReportError($"接続処理中　{_profile.Address}　{_profile.UserName}", error: false);
        else
            ReportError(detail is null ? "" : $"{status}　{detail}");
        bool busy = status is "接続処理中" or "再接続の準備中" or "解像度を変更中" or "再生機器を切り替え中"
            or "自動再接続待ち" or "自動再接続中";
        _settings.Enabled = !busy;
        UpdateWindowTools();
        _resolution.Input.Enabled = !busy;
        _audio.Sync(HasConnection && !busy);
        _captureButton.Enabled = HasConnection && !_takingScreenshot;
        UpdateClipboardTools(busy);
        _keyButton.Enabled = HasConnection && !busy;
        if (!_keyButton.Enabled)
            _keyMenu.Close();
        _retry.Visible = !HasConnection && !busy;
        _rollback.Visible = _retry.Visible && _backup is not null && _backup != _request.Options;
        if (notify)
            _updated();
    }

    private void ReportError(string message) => ReportError(message, error: true);

    private void ReportError(string message, bool error)
    {
        _detail.ForeColor = error ? Color.Firebrick : Ui.Ink;
        _detail.Text = message;
        _detail.Visible = !_fullScreen && message.Length != 0;
        if (_fullScreen && message.Length != 0 && _presentation.Visible)
            _hint.Show(message, _presentation, 16, 52, 5000);
    }

    private void ReleaseView()
    {
        _fileDrop?.Close();
        _clipboardTimer.Stop();
        _textClipboard.Reset();
        if (_view is null)
            return;
        RdpView view = _view;
        _view = null;
        _smartSizingApplied = null;
        _surface.Controls.Remove(view);
        view.Dispose();
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (!_closeRequested && e.CloseReason is CloseReason.UserClosing or CloseReason.TaskManagerClosing)
        {
            e.Cancel = true;
            if (_closeDetached is not null)
                _closeDetached(this);
            else
                HidePresentation();
            return;
        }
        base.OnFormClosing(e);
        if (e.Cancel)
            return;
        _closing = true;
        if (_networkRetryTimer.Enabled || _retryAttempt > 0)
            _recordHistory?.Invoke("自動再接続を中止", "");
        else if (HasConnection || Status == "接続処理中")
            _recordHistory?.Invoke("手元から切断", "");
        _networkRetryTimer.Stop();
        if (_presentation.Parent != this)
            Controls.Add(_presentation);
        _resizeTimer.Stop();
        try
        {
            _view?.Disconnect();
        }
        catch (Exception ex) when (Expected(ex))
        {
            // Disposing this view also releases its client connection.
        }
        ReleaseView();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _resolution.Dispose();
            _audio.Dispose();
            _keyMenu.Dispose();
            _hint.Dispose();
            _fullScreenBar.Dispose();
            _resizeTimer.Dispose();
            _networkRetryTimer.Dispose();
            _preview?.Dispose();
            ReleaseView();
            _clipboardTimer.Dispose();
        }
        base.Dispose(disposing);
    }

    private static bool Expected(Exception ex) =>
        ex is COMException or RuntimeBinderException or InvalidOperationException or InvalidDataException or
            ArgumentException or UnauthorizedAccessException;

    private sealed record SettingsRequest(SessionOptions Options, bool SaveDefault);

    private sealed class SessionToolRow : TableLayoutPanel
    {
        private readonly SingleLineTools _left = new();
        private readonly FlowLayoutPanel _right;

        internal SessionToolRow(Control[] left, Control[] right)
        {
            Dock = DockStyle.Fill;
            AutoSize = true;
            ColumnCount = 2;
            RowCount = 1;
            Margin = Padding.Empty;
            Padding = new Padding(8, 5, 4, 5);
            ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            _left.Controls.AddRange(left);
            _right = Ui.Row(right);
            Controls.Add(_left, 0, 0);
            Controls.Add(_right, 1, 0);
        }

        public override Size GetPreferredSize(Size proposedSize)
        {
            Size left = _left.NaturalSize;
            Size right = _right.GetPreferredSize(Size.Empty);
            int preferredWidth = left.Width + right.Width + Padding.Horizontal;
            int width = proposedSize.Width > 0 ? proposedSize.Width : ClientSize.Width;
            int leftHeight = left.Height + (width > 0 && width < preferredWidth ? SystemInformation.HorizontalScrollBarHeight : 0);
            return new Size(width > 0 ? Math.Min(width, preferredWidth) : preferredWidth, Math.Max(leftHeight, right.Height) + Padding.Vertical);
        }
    }

    private sealed class SingleLineTools : FlowLayoutPanel
    {
        internal Size NaturalSize => base.GetPreferredSize(Size.Empty);
        internal SingleLineTools()
        {
            Dock = DockStyle.Fill;
            AutoSize = true;
            AutoScroll = true;
            Margin = Padding.Empty;
            WrapContents = false;
        }

        public override Size GetPreferredSize(Size proposedSize)
        {
            Size preferred = base.GetPreferredSize(Size.Empty);
            int width = proposedSize.Width > 0 ? proposedSize.Width : ClientSize.Width;
            return width > 0 && preferred.Width > width
                ? new Size(width, preferred.Height + SystemInformation.HorizontalScrollBarHeight)
                : preferred;
        }
    }
}
