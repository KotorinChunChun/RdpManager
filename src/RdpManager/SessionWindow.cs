using System.Runtime.InteropServices;
using Microsoft.CSharp.RuntimeBinder;
using RdpManager.Core;
using RdpManager.RemoteDesktop;
using RdpManager.Windows;

namespace RdpManager;

internal sealed partial class SessionWindow : Form
{
    private readonly Profile _profile;
    private readonly RdpPasswordStore _passwords;
    private readonly Action<Guid> _markConnected;
    private readonly Func<Guid, SessionOptions, bool> _saveDefaults;
    private readonly Func<SessionOptions, SessionOptions, MonitorSelection?, bool?, bool>? _rememberApplied;
    private bool _rememberAutomaticWhenApplied;
    private readonly Action _updated;
    private readonly Action<SessionWindow>? _hideHost;
    private readonly Action<SessionWindow>? _closeDetached;
    private readonly Action<SessionWindow, Point>? _detachAt;
    private readonly Func<Guid, bool, bool>? _saveClipboardOverride;
    private readonly ScreenshotPreferences? _screenshots;
    private readonly Func<GlobalPreferences> _preferences;
    private readonly Action<string, string>? _recordHistory;
    private static readonly int[] RetryDelaysSeconds = [2, 5, 10];
    private const long RestartWaitMilliseconds = 5 * 60 * 1000;
    private const int WindowedDesktopMargin = 3;
    private readonly System.Windows.Forms.Timer _networkRetryTimer = new() { Interval = 250 };
    private long _retryAt;
    private long _restartDeadline;
    private int _retryAttempt;
    private int _retrySeconds;
    private readonly Action<SessionWindow, bool>? _selectClipboardTarget;
    private readonly Func<SessionWindow, bool>? _isClipboardTarget;
    private readonly System.Windows.Forms.Timer _clipboardTimer = new() { Interval = 900 };
    private readonly TextClipboardSync _textClipboard = new();
    private readonly UserControl _presentation = new() { Dock = DockStyle.Fill };
    private readonly DesktopFocusPanel _surface = new()
    {
        Dock = DockStyle.Fill, BackColor = Ui.Sidebar, Margin = new Padding(WindowedDesktopMargin)
    };
    private readonly Label _detail = new()
    {
        AutoSize = true, Dock = DockStyle.Fill, ForeColor = Color.Firebrick, TextAlign = ContentAlignment.MiddleLeft,
        AccessibleName = "接続状態のメッセージ", Margin = new Padding(0, 0, 10, 0)
    };
    private readonly TableLayoutPanel _detailRow;
    private readonly Button _detailRetry;
    private readonly Button _editTarget;
    private readonly Button _diagnose;
    private readonly Button _networkLog;
    private readonly Button _restoreSettings;
    private readonly FlowLayoutPanel _recoveryButtons;
    private RdpDisconnectInfo? _lastFailure;
    internal event Action? EditTarget;
    internal event Action? DiagnoseTarget;
    internal event Action? OpenNetworkLog;
    internal event Func<bool>? RetryChangedTarget;

    private bool RetryUpdatedRegistration() => CanEditFailedTarget && RetryChangedTarget?.Invoke() == true;
    internal bool CanEditFailedTarget => HasConnectionFailure && !HasConnection && !IsAwaitingCredentials &&
        !_accountLocked && !HasPendingConnection && !_closing && !IsDisposed;
    private bool CanRestoreSettings => _layoutBackup is not null && _layoutBackup != _request ||
        _backup is not null && _backup != _request.Options;
    private readonly Button _cancelCredentials;
    private readonly SessionNotices _notices;
    private readonly ToolTip _hint = new();
    // Kept apart so that the details of a transfer stay visible for as long as the pointer rests on the button.
    private readonly ToolTip _clipboardHint = new() { AutoPopDelay = 30_000, InitialDelay = 300 };
    private readonly Button _retry;
    private readonly Button _rollback;
    private readonly ToolbarButton _disconnectButton;
    private readonly ToolbarButton _hideButton;
    private readonly Button _settings;
    private readonly Button _dockGrip;
    private readonly ToolbarButton _fitWindowButton;
    private readonly ToolbarButton _shrinkButton;
    private readonly ToolbarButton _enlargeButton;
    private readonly Button _fullScreenButton;
    private readonly Button _fullScreenDestinationButton;
    private readonly Button _exitFullScreenButton;
    private readonly Button _captureButton;
    private readonly Button _keyButton;
    private readonly ToolbarButton _dualLayoutButton;
    private readonly ToolbarButton? _monitorResolutionButton;
    private readonly Button _clipboardSend;
    private readonly Button _clipboardReceive;
    private readonly ToolbarButton _clipboardToggle;
    private readonly ContextMenuStrip _keyMenu = new() { Font = Ui.Body };
    private readonly ContextMenuStrip _dualLayoutMenu = new() { Font = Ui.Body };
    private readonly ContextMenuStrip _monitorResolutionMenu = new() { Font = Ui.Body };
    private readonly SessionToolRow _toolbar;
    private readonly TableLayoutPanel _layout;
    private readonly FullScreenBar _fullScreenBar;
    private readonly QuickResolutionField _resolution;
    private readonly QuickResolutionField[] _monitorResolutions;
    private readonly QuickAudioControls _audio;
    private readonly System.Windows.Forms.Timer _resizeTimer = new() { Interval = 3000 };
    private readonly System.Windows.Forms.Timer _automaticResizeTimer = new() { Interval = 300 };
    private RdpView? _view;
    private DualMonitorView? _dualView;
    private FileDropWindow? _fileDrop;
    private Size _desktopSize;
    private bool _scaleToFit = true;
    private bool _scaleUp;
    private bool _automaticResolution;
    private bool? _smartSizingApplied;
    private SettingsRequest _request;
    private SessionOptions? _working;
    private SessionOptions? _backup;
    private SettingsRequest? _layoutBackup;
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
    private bool _wasMaximizedBeforeFullScreen;
    private Bitmap? _preview;
    internal Guid ProfileId => _profile.Id;
    internal string ProfileName => _profile.Name;
    internal bool IsRestarting => _restartDeadline != 0;
    private bool _credentialRecovery;

    internal const string CredentialEntryCommand = "資格情報を入力して接続";
    internal const string CredentialRetryCommand = "資格情報を入力して再接続";
    private const string CredentialRequired = "資格情報の確認が必要";
    internal bool IsAwaitingCredentials => _credentialRecovery && Status == CredentialRequired;
    internal string TabCaption => _accountLocked ? $"{ProfileName}（{LockedStatus}）" : IsAwaitingCredentials ? $"{ProfileName}（資格情報待ち）" : IsRestarting ? $"{ProfileName}（再起動中…）" : Status switch
    {
        "自動再接続待ち" => $"{ProfileName}（再接続待ち…）",
        "自動再接続中" => $"{ProfileName}（再接続中…）",
        _ => HasConnectionFailure ? $"{ProfileName}（接続失敗）" : ProfileName
    };
    internal bool HasConnectionFailure { get; private set; }
    internal string ConnectionFailureText => HasConnectionFailure ? _detail.Text : "";
    private MonitorSelection? _appliedMonitorSelection;
    internal Profile Target => _appliedMonitorSelection is { } selection ? _profile with { Monitors = selection } : _profile;
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    internal Profile? Registration { get; init; }
    private string? _manualAccount;
    private string? _requestedRdpAccount;
    internal string? RequestedRdpAccount => _requestedRdpAccount;
    internal Profile OfficialProfile => Target with { Options = CurrentOptions };
    internal string? DisconnectDetail { get; private set; }
    internal bool HasConnection { get; private set; }
    internal bool UsesDualMonitor => UsesEmbeddedMonitor(_request);
    private bool UsesEmbeddedMonitor(SettingsRequest request) => request.UseEmbeddedMonitor ??
        (request.MonitorLayout is { } layout ? layout.Monitors.Length > 1 : _profile.Monitors.Mode == MonitorMode.EmbeddedDual);
    private readonly Func<SessionWindow, MonitorSelection, Task>? _switchToStandard;
    internal bool HasPendingConnection => IsAutomaticReconnectPending ||
        Status is "接続待ち" or "接続処理中" or "再接続の準備中";
    internal bool IsAutomaticReconnectPending =>
        !HasConnection && Status is ("自動再接続待ち" or "自動再接続中" or "再起動中");
    internal const string StopReconnectCommand = "再接続を中止";
    internal bool CanTransferClipboard => HasConnection && PreferredClipboardMode != ClipboardMode.Off &&
        (_view is { ClipboardMode: ClipboardMode.Manual or ClipboardMode.ManualText } ||
         _dualView?.NativeClipboard is { Ready: true, Mode: ClipboardMode.Manual or ClipboardMode.ManualText });
    internal string Status { get; private set; } = "接続待ち";
    internal Size DesktopSize => _desktopSize;
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    internal bool PrefersTab { get; set; }
    internal bool PresentationFocused => _presentation.ContainsFocus;
    internal bool ReleaseFocusWithAltCtrl => CurrentOptions.ReleaseFocusWithAltCtrl;
    internal DualMonitorView? KeyboardRedirectView => HasConnection && CurrentOptions.ShortcutsToRemote ? _dualView : null;
    internal bool CanUseLiveThumbnail => Visible && _presentation.Parent == this;
    internal bool IsFullScreen => _fullScreen;
    internal bool IsInMainWindow => _tabHost?.FindForm() is MainForm;
    internal Bitmap? Preview => _preview;
    internal Button DockGrip => _dockGrip;
    internal Control DockArea => _toolbar;
    internal Control DesktopDropArea => _surface;

    internal SessionWindow(Profile profile, SessionOptions initial, bool saveDefault,
        Action<Guid> markConnected, Func<Guid, SessionOptions, bool> saveDefaults, Action updated,
        ResolutionPresetStore? resolutions = null, Action<SessionWindow>? hideHost = null, bool isTest = false,
        ScreenshotPreferences? screenshots = null, Func<bool>? connectionMenuOpen = null,
        Func<GlobalPreferences>? preferences = null, Action<SessionWindow, bool>? selectClipboardTarget = null,
        Func<SessionWindow, bool>? isClipboardTarget = null, Action<string, string>? recordHistory = null,
        Action<SessionWindow>? closeDetached = null, Action<SessionWindow, Point>? detachAt = null,
        Func<Guid, bool, bool>? saveClipboardOverride = null, Func<Guid, int?, bool>? savePinColor = null,
        LastRecordingStore? lastRecordings = null, Control? noticeHost = null,
        Func<SessionWindow, MonitorSelection, Task>? switchToStandard = null, CaptureHistoryStore? captureHistory = null,
        Action<RemoteKeyFavorite[]>? saveRemoteKeyFavorites = null,
        Func<SessionOptions, SessionOptions, MonitorSelection?, bool?, bool>? rememberApplied = null)
    {
        _profile = profile;
        _fullScreenPinColor = profile.FullScreenPinRgb;
        _saveFullScreenPinColor = savePinColor;
        _lastRecordings = lastRecordings;
        _captureHistory = captureHistory;
        _noticeHost = noticeHost;
        _passwords = new RdpPasswordStore(isTest);
        _request = new SettingsRequest(initial, saveDefault);
        _switchToStandard = switchToStandard;
        _scaleToFit = initial.ShrinkToFit;
        _scaleUp = initial.EnlargeToFit;
        _markConnected = markConnected;
        _saveDefaults = saveDefaults;
        _rememberApplied = rememberApplied;
        _updated = updated;
        _hideHost = hideHost;
        _closeDetached = closeDetached;
        _detachAt = detachAt;
        _saveClipboardOverride = saveClipboardOverride;
        _clipboardOverride = profile.AutomaticClipboard;
        _screenshots = screenshots;
        _preferences = preferences ?? (() => new GlobalPreferences(ClipboardMode.Off));
        SetDesktopBackground(Ui.DesktopBackground(_preferences().DesktopBackgroundRgb));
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
        _fitWindowButton = new ToolbarButton("原寸表示（1:1）", ToolbarIcon.None, _hint, (_, _) => ToggleFitWindow())
        {
            Text = "1:1"
        };
        _hint.SetToolTip(_fitWindowButton, "ウィンドウ表示中にリモート画面を原寸（1:1）で表示します。\n独立ウィンドウでは接続先の解像度に合わせてサイズを固定します。\n収まらない部分はスクロールで表示します。");
        _fitWindowButton.SetToggle(false);
        _shrinkButton = new ToolbarButton("縮小表示", ToolbarIcon.Shrink, _hint, (_, _) => ApplyDisplayToggle(!_scaleToFit, _scaleUp));
        _enlargeButton = new ToolbarButton("拡大表示", ToolbarIcon.Enlarge, _hint, (_, _) => ApplyDisplayToggle(_scaleToFit, !_scaleUp));
        _shrinkButton.Width = _enlargeButton.Width = 32;
        _shrinkButton.SetToggle(_scaleToFit);
        _enlargeButton.SetToggle(_scaleUp);
        _screenModesButton = new ToolbarButton("全画面の表示方法", ToolbarIcon.DownArrow, _hint,
            (sender, _) => ShowScreenModes(((ToolbarButton)sender!).CommandAnchor)) { Width = 24 };
        new RemoteClickMenuDismissal(_screenModes, _surface);
        _fullScreenButton = new ToolbarButton("全画面", ToolbarIcon.FullScreen, _hint, (_, _) => ToggleFullScreen());
        _hint.SetToolTip(_fullScreenButton, "全画面表示します。Ctrl+Alt+F10 でウィンドウ表示に戻ります。");
        _fullScreenDestinationButton = new ToolbarButton("画面構成・表示先", ToolbarIcon.MonitorTarget, _hint,
            (sender, _) => EditFullScreenDestination(((ToolbarButton)sender!).CommandAnchor));
        _hint.SetToolTip(_fullScreenDestinationButton, "リモート画面の枚数・解像度と、手元のモニターへの割り当てを選びます。");
        _exitFullScreenButton = new ToolbarButton("全画面解除", ToolbarIcon.Restore, _hint, (_, _) => ToggleFullScreen());
        _captureButton = new ToolbarButton("スクリーンショット", ToolbarIcon.Camera, _hint, async (_, _) => await SaveScreenshotAsync());
        _recordButton = new ToolbarButton("録画", ToolbarIcon.Record, _hint, async (source, _) => await ToggleRecordingAsync(((ToolbarButton)source!).CommandAnchor));
        _recordButton.Margin = Padding.Empty;
        _recordMenuButton = new ToolbarButton("録画メニュー", ToolbarIcon.DownArrow, _hint,
            (sender, _) => ShowRecordingMenu(((ToolbarButton)sender!).CommandAnchor)) { Width = 24 };
        new RemoteClickMenuDismissal(_recordMenu, _surface);
        _recordingTimer.Tick += (_, _) => CaptureRecordingTick();
        _clipboardSend = new ToolbarButton("クリップボードを手元から接続先へ", ToolbarIcon.ClipboardSend, _hint,
            async (_, _) => await TransferClipboardAsync(toRemote: true));
        _clipboardReceive = new ToolbarButton("クリップボードを接続先から手元へ", ToolbarIcon.ClipboardReceive, _hint,
            async (_, _) => await TransferClipboardAsync(toRemote: false));
        _clipboardToggle = new ToolbarButton("クリップボードの常時双方向同期", ToolbarIcon.ClipboardSync, _clipboardHint, (_, _) => ToggleClipboard());
        ConfigureClipboardTransfer();
        _keyButton = new ToolbarButton("キー送信", ToolbarIcon.Keys, _hint, (sender, _) =>
        {
            var anchor = ((ToolbarButton)sender!).CommandAnchor;
            _keyMenu.Show(anchor, new Point(0, anchor.Height));
        }, opensMenu: true);
        new RemoteClickMenuDismissal(_keyMenu, _surface);
        AddShortcut("Alt+Ctrl+Deleteを送信", RemoteShortcut.SecureAttention);
        AddShortcut("Windowsキーを送信", RemoteShortcut.Windows);
        AddShortcut("Alt+Tabを送信", RemoteShortcut.SwitchApps);
        AddShortcut("Windows+Rを送信", RemoteShortcut.Run);
        AddShortcut("Ctrl+Shift+Escを送信", RemoteShortcut.TaskManager);
        _keyMenu.Items.Add(new ToolStripSeparator());
        AddShortcut("接続先のアクティブウィンドウをコピー（Alt+PrintScreen）", RemoteShortcut.CopyActiveWindow);
        AddShortcut("接続先で範囲を切り取る（Win+Shift+S）", RemoteShortcut.SnipRegion);
        ConfigureRemoteKeyFavorites(saveRemoteKeyFavorites);
        _dualLayoutButton = new ToolbarButton("リモート画面を切り替える", ToolbarIcon.Thumbnails, _hint,
            (sender, _) => ShowMonitorSwitch((ToolbarButton)sender!), opensMenu: true);
        new RemoteClickMenuDismissal(_dualLayoutMenu, _surface);
        _resolution = new QuickResolutionField(resolutions ?? new ResolutionPresetStore(),
            SelectFixedResolution, () => SetAutomaticResolution(true, remember: true),
            ReportError);
        _resolution.GetViewport = () => _surface.ClientSize;
        _resolution.Input.Margin = new Padding(0, 0, 6, 0);
        _resolution.Input.DropDownClosed += (_, _) => ScheduleAutomaticResize();
        _monitorResolutions = Enumerable.Range(0, VirtualMonitorLimits.MaximumCount).Select(index =>
            new QuickResolutionField(_resolution.Presets, size => SelectMonitorResolution(index, size), null,
                ReportError, monitorNumber: index + 1) { GetViewport = () => MonitorViewport(index) }).ToArray();
        _monitorResolutionButton = new ToolbarButton("解像度", ToolbarIcon.ScreenResolution, _hint,
            (sender, _) => ShowMonitorResolutionMenu(((ToolbarButton)sender!).CommandAnchor), opensMenu: true);
        _hint.SetToolTip(_monitorResolutionButton, "画面ごとの解像度を表示・変更します。");
        new RemoteClickMenuDismissal(_monitorResolutionMenu, _surface);
        Control[] resolutionControls = [_dualLayoutButton, _fullScreenDestinationButton, .. _monitorResolutions.Select(field => field.Input),
            _monitorResolutionButton, _resolution.Input];
        _audio = new QuickAudioControls(_surface, () => CurrentOptions,
            () => _view?.ListRemoteAudioAsync() ??
                  Task.FromException<RemoteAudioSnapshot>(new InvalidOperationException("接続先が切断されています。")),
            options => ChangeSettings(options, false), () => _view is not null);
        _retry = new ToolbarButton("再接続", ToolbarIcon.Reconnect, _hint, (_, _) => Start(_request), primary: true);
        _rollback = new ToolbarButton("元の設定で再接続", ToolbarIcon.Undo, _hint, (_, _) => RestoreSettings());
        _disconnectButton = new ToolbarButton("切断", ToolbarIcon.Disconnect, _hint, (_, _) => RequestToolbarClose());
        _hideButton = new ToolbarButton("最小化", ToolbarIcon.Hide, _hint, (_, _) => MinimizePresentation());
        _toolbar = new SessionToolRow([_resolution, .. _monitorResolutions], [_dockGrip, _settings, _keyButton,
            _audio.Microphone, _audio.Speaker, _clipboardToggle, _clipboardSend, _clipboardReceive, _captureButton, _recordButton, _recordMenuButton, _retry, _rollback],
            [.. resolutionControls, _fitWindowButton, _shrinkButton, _enlargeButton, _hideButton,
                _fullScreenButton, _screenModesButton, _exitFullScreenButton,
                _disconnectButton],
            [_fullScreenButton, _screenModesButton, _exitFullScreenButton, _disconnectButton, _dockGrip, _settings],
            [.. resolutionControls, _dockGrip, _keyButton, _audio.Microphone, _audio.Speaker, _retry, _rollback,
                _clipboardToggle, _fitWindowButton, _hideButton,
                _clipboardSend, _clipboardReceive, _captureButton, _recordButton, _recordMenuButton, _shrinkButton, _enlargeButton], _surface, _hint, ScheduleAutomaticResize);
        _toolbar.ConfigureResolutionGroup(_monitorResolutionButton, _monitorResolutions.Select(field => (Control)field.Input).ToArray());
        _toolbar.PairRecordingCommands(_recordButton, _recordMenuButton);
        _toolbar.SetAvailable(hideHost is not null, _dockGrip);
        UpdateRemoteMonitorCommands();
        _detailRetry = Ui.Button("再接続", (_, _) => ReconnectFromMenu(), primary: true);
        _detailRetry.Visible = false;
        _editTarget = Ui.Button("接続先を編集", (_, _) => EditTarget?.Invoke());
        _diagnose = Ui.Button("再診断", (_, _) => DiagnoseTarget?.Invoke());
        _networkLog = Ui.Button("通信ログ", (_, _) => OpenNetworkLog?.Invoke());
        _restoreSettings = Ui.Button("元の設定で再接続", (_, _) => RestoreSettings());
        _schedule = Ui.Button("10分後に再接続 ▼", (_, _) => ScheduleRetry());
        _schedule.Visible = false;
        _cancelCredentials = Ui.Button("中止", (_, _) => RequestDisconnect());
        _cancelCredentials.Visible = false;
        _detailRow = new TableLayoutPanel
        {
            AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, BackColor = Ui.Canvas,
            CellBorderStyle = TableLayoutPanelCellBorderStyle.None, Padding = new Padding(10, 6, 3, 6),
            ColumnCount = 2, RowCount = 1, Visible = false
        };
        _detailRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        _detailRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        _detailRow.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        _detailRow.Controls.Add(_detail, 0, 0);
        _recoveryButtons = Ui.Row(_detailRetry, _restoreSettings, _editTarget, _diagnose, _networkLog, _schedule, _cancelCredentials);
        _detailRow.Controls.Add(_recoveryButtons, 1, 0);
        _layout = Ui.Vertical(SizeType.AutoSize, SizeType.Percent);
        _layout.Controls.Add(_toolbar, 0, 0);
        _layout.Controls.Add(_surface, 0, 1);
        _presentation.Controls.Add(_layout);
        // The state and the notices lie over the desktop. A row in the layout would resize the remote screen.
        _presentation.Controls.Add(_detailRow);
        _presentation.ClientSizeChanged += (_, _) => LocateDetailRow();
        _notices = new SessionNotices(_presentation, NoticeArea);
        _fullScreenBar = new FullScreenBar(_presentation, _toolbar, _profile.Name, ToggleFullScreen,
            () => _takingScreenshot || _resolution.Input.DroppedDown || _monitorResolutions.Any(field => field.Input.DroppedDown) ||
                _toolbar.IsMenuOpen || _recordMenu.Visible || _monitorResolutionMenu.Visible || _audio.IsOpen ||
                _screenModes.Visible || _keyMenu.Visible || _dualLayoutMenu.Visible || _clipboardMenu.Visible || connectionMenuOpen?.Invoke() == true,
            DragOutOfFullScreen, exitInToolbar: true,
            sourceName: () => _preferences().FullScreenSourceName ?? Environment.MachineName,
            pinRgb: _fullScreenPinColor, savePinColor: UpdatePinColor);
        _fullScreenBar.ReservedHeightChanged += height =>
        {
            _layout.Padding = UsesDualMonitor ? Padding.Empty : new Padding(0, height, 0, 0);
            UpdateOutputReservations();
        };
        Controls.Add(_presentation);

        _surface.ClientSizeChanged += (_, _) =>
        {
            LocateDetailRow();
            LayoutDesktop();
            ScheduleAutomaticResize();
        };
        _surface.VisibleChanged += (_, _) => ScheduleAutomaticResize();
        _surface.EnterRemote += () =>
        {
            ActivateClipboardInput();
            _view?.Focus();
            _dualView?.Focus();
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
        Resize += CheckMaximize;
        VisibleChanged += (_, _) => RefreshNeighbors();
        LocationChanged += (_, _) => { if (Visible && _tabHost == null) RefreshNeighbors(); };
        _clipboardTimer.Tick += async (_, _) => await SyncClipboardAsync();
        _networkRetryTimer.Tick += (_, _) => TickNetworkRetry();
        SetDesktopSize(initial.Width, initial.Height);
        _resizeTimer.Tick += (_, _) => ResizeTimedOut();
        _automaticResizeTimer.Tick += (_, _) => ApplyAutomaticResolution();
        Shown += (_, _) => BeginInvoke(StartInitialConnection);
        SetStatus("接続待ち", notify: false);
    }

    internal void OnRegistrationChanged()
    {
        // A rollback from the previous endpoint must never be applied to the new one.
        _layoutBackup = null;
        _backup = null;
        _toolbar.SetAvailable(false, _rollback);
        UpdateDetailRow();
    }

    private void RestoreSettings()
    {
        if (!CanEditFailedTarget) return;
        if (_layoutBackup is { } layout)
            Start(layout with { SaveDefault = false, MatchWindow = false });
        else if (_backup is not null)
            Start(_request with { Options = _backup, SaveDefault = false, MatchWindow = false });
    }

    internal void FocusLocally() => _surface.Focus();

    private void ActivateClipboardInput()
    {
        if (HasConnection && _presentation.Visible)
            _selectClipboardTarget?.Invoke(this, true);
    }

    internal event Action? RemoteInputFocused;

    internal bool HasRemoteFocus(nint focusedWindow)
    {
        Control? view = _view ?? (Control?)_dualView;
        return view is { IsHandleCreated: true, Visible: true } && NativeInput.IsFocusWithin(view.Handle, focusedWindow);
    }

    protected override void OnActivated(EventArgs e)
    {
        base.OnActivated(e);
        RefreshScreenModes();
        if (!RestoringPlacement && _presentation.Parent == this)
            FocusLocally();
    }

    private void SetStatus(string status, string? detail = null, bool notify = true)
    {
        Status = status;
        HasConnectionFailure = status is LockedStatus or "接続できません" or CredentialRequired ||
            status == "切断済み" && detail is not null;
        if (status is "自動再接続中" or "再起動中")
            ShowState($"{status}　{detail}", error: false);
        else if (status == "接続処理中" && detail is null)
            ShowState($"接続処理中　{_profile.Address}　{_profile.UserName}", error: false);
        else if (status == "接続中")
        {
            ShowState("");
            if (detail is not null) ReportError(detail);
        }
        else
            ShowState(detail is null ? "" : $"{status}　{detail}");
        bool busy = status is "接続処理中" or "再接続の準備中" or "解像度を変更中" or "再生機器を切り替え中"
            or "自動再接続待ち" or "自動再接続中" or "再起動中";

        _settings.Enabled = !busy && !IsAwaitingCredentials;
        _fullScreenDestinationButton.Enabled = !busy && !IsAwaitingCredentials;
        _disconnectButton.SetCommand(IsAutomaticReconnectPending ? StopReconnectCommand : "切断",
            IsAutomaticReconnectPending ? ToolbarIcon.StopReconnect : ToolbarIcon.Disconnect, _hint);
        UpdateWindowTools();
        _resolution.Input.Enabled = !busy && !UsesDualMonitor;
        foreach (var field in _monitorResolutions)
            field.Input.Enabled = !busy && HasConnection;
        if (_monitorResolutionButton is not null)
            _monitorResolutionButton.Enabled = !busy && (!UsesDualMonitor || HasConnection);
        _audio.Sync(HasConnection && !busy);
        _dualLayoutButton.Enabled = UsesDualMonitor && HasConnection && !busy;
        SyncAdditionalMonitorTools();
        SyncCaptureCommand();
        SyncRecordingCommand();
        UpdateClipboardTools(busy);
        _keyButton.Enabled = HasConnection && !busy;
        if (!_keyButton.Enabled)
            _keyMenu.Close();
        bool canRetry = !HasConnection && !busy && !IsAwaitingCredentials;
        _toolbar.SetAvailable(canRetry, _retry);
        _toolbar.SetAvailable(canRetry && !_accountLocked && CanRestoreSettings, _rollback);
        ScheduleAutomaticResize();
        if (notify)
            _updated();
    }

    /// <summary>A warning or a failed operation. It disappears by itself and never replaces the connection state.</summary>
    private void ReportError(string message) => _notices.Show(message);

    /// <summary>The state of a connection that is not usable. It stays with its commands until the state changes.</summary>
    private void ShowState(string message, bool error = true)
    {
        _detail.ForeColor = error ? Color.Firebrick : Ui.Ink;
        _detail.Text = message;
        UpdateDetailRow();
    }

    private Rectangle OverlayArea()
    {
        Rectangle area = _fullScreen && _fullScreenOutputs is { Length: > 0 }
            ? _presentation.RectangleToClient(CaptureOutputBounds()!.Value)
            : _presentation.RectangleToClient(_surface.RectangleToScreen(_surface.ClientRectangle));
        // Leave room for the bar that opens at the top edge of the full screen.
        int top = _presentation.LogicalToDeviceUnits(_fullScreen ? 52 : 8), side = _presentation.LogicalToDeviceUnits(8);
        return new Rectangle(area.Left + side, area.Top + top, Math.Max(1, area.Width - 2 * side), Math.Max(1, area.Height - top));
    }

    private Rectangle NoticeArea()
    {
        Rectangle area = OverlayArea();
        int used = _detailRow.Visible ? _detailRow.Bottom + _presentation.LogicalToDeviceUnits(6) - area.Top : 0;
        return new Rectangle(area.Left, area.Top + used, area.Width, area.Height);
    }

    private void LocateDetailRow()
    {
        if (Disposing || IsDisposed) return;
        if (_detail.Text.Length > 0)
        {
            Rectangle area = OverlayArea();
            int width = Math.Min(area.Width, _presentation.LogicalToDeviceUnits(1100));
            _recoveryButtons.MaximumSize = new Size(Math.Max(1, width - _presentation.LogicalToDeviceUnits(22)), 0);
            bool stack = width < _presentation.LogicalToDeviceUnits(780);
            _recoveryButtons.WrapContents = stack;
            if (_detailRow.GetRow(_recoveryButtons) != (stack ? 1 : 0))
            {
                if (stack) _detailRow.RowCount = 2;
                else _detailRow.SetColumnSpan(_recoveryButtons, 1);
                _detailRow.SetCellPosition(_recoveryButtons, stack ? new(0, 1) : new(1, 0));
                if (stack) _detailRow.SetColumnSpan(_recoveryButtons, 2);
                else _detailRow.RowCount = 1;
            }
            _detailRow.MinimumSize = _detailRow.MaximumSize = new Size(width, 0);
            _detailRow.Location = new Point(area.Left + (area.Width - width) / 2, area.Top);
            _detailRow.BringToFront();
        }
        _notices.Locate();
    }

    private void UpdateDetailRow()
    {
        bool show = _detail.Text.Length > 0;
        bool retry = show && HasConnectionFailure && !HasConnection;
        _schedule.Visible = retry && _accountLocked;
        _schedule.Text = _reservation.HasValue ? "予約を取り消す" : "10分後に再接続 ▼";
        _cancelCredentials.Text = _accountLocked ? "切断" : IsAutomaticReconnectPending ? StopReconnectCommand : "中止";
        _detailRetry.Text = _accountLocked ? "今すぐ再接続" : IsAwaitingCredentials ? CredentialRetryCommand : "再接続";
        _detailRetry.Visible = retry;
        bool recovery = retry && CanEditFailedTarget;
        _editTarget.Visible = recovery && EditTarget is not null && _lastFailure?.NameResolutionFailed == true;
        _diagnose.Visible = recovery && DiagnoseTarget is not null;
        _networkLog.Visible = recovery && OpenNetworkLog is not null && _lastFailure?.NameResolutionFailed != true;
        _restoreSettings.Visible = recovery && CanRestoreSettings;
        _cancelCredentials.Visible = show && IsAutomaticReconnectPending || retry && (IsAwaitingCredentials || _accountLocked);
        _detailRow.Visible = show;
        LocateDetailRow();
    }

    private void ReleaseView(bool keepNativeShare = false)
    {
        if (keepNativeShare)
            _shareWindow?.PauseSource();
        else
            StopWebRtcShare();
        _recording?.Pause();
        _fileDrop?.Close();
        _transferWindow?.EndSession();
        _transferWindow = null;
        _clipboardTimer.Stop();
        _textClipboard.Reset();
        EndClipboardTransfer();
        if (_dualView is { } dual)
        {
            _dualView = null;
            _surface.Controls.Remove(dual);
            dual.Dispose();
        }
        if (_view is null)
            return;
        _pendingDisconnect?.Dispose();
        _pendingDisconnect = null;
        RdpView view = _view;
        _view = null;
        if (_fullScreen && !Disposing)
            _fullScreenBar.SetDesktopTopMargin(0);
        _smartSizingApplied = null;
        _surface.Controls.Remove(view);
        if (_closing && view.IsHandleCreated)
            ActiveXShutdown.Release(view);
        else
            view.Dispose();
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        _joint?.Close();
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
        StopRecordingBeforeClose();
        if (_networkRetryTimer.Enabled || _retryAttempt > 0)
            _recordHistory?.Invoke("自動再接続を中止", "");
        else if (HasConnection || Status == "接続処理中")
            _recordHistory?.Invoke("手元から切断", "");
        _networkRetryTimer.Stop();
        if (_presentation.Parent != this)
            Controls.Add(_presentation);
        _resizeTimer.Stop();
        _automaticResizeTimer.Stop();
        StopWebRtcShare();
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
            StopWebRtcShare();
            _joint?.Close();
            _screenModes.Dispose();
            _resolution.Dispose();
            foreach (var field in _monitorResolutions)
                field.Dispose();
            _audio.Dispose();
            _keyMenu.Dispose();
            _recordMenu.Dispose();
            _dualLayoutMenu.Dispose();
            _monitorResolutionMenu.Dispose();
            _hint.Dispose();
            _notices.Dispose();
            ClearMonitorBars();
            _fullScreenBar.Dispose();
            _resizeTimer.Dispose();
            _automaticResizeTimer.Dispose();
            ReleaseRetry();
            _networkRetryTimer.Dispose();
            StopRecordingBeforeClose();
            _recordingTimer.Dispose();
            _preview?.Dispose();
            ReleaseView();
            _clipboardTimer.Dispose();
            _transferTimer.Dispose();
            _clipboardMenu.Dispose();
            _clipboardHint.Dispose();
        }
        base.Dispose(disposing);
    }

    private static bool Expected(Exception ex) =>
        ex is COMException or RuntimeBinderException or InvalidOperationException or InvalidDataException or
            ArgumentException or UnauthorizedAccessException;

    private sealed record SettingsRequest(SessionOptions Options, bool SaveDefault, bool MatchWindow = false,
        EmbeddedMonitorLayout? MonitorLayout = null, string[]? FullScreenDestinations = null)
    {
        internal string? MonitorChange { get; init; }
        internal bool? UseEmbeddedMonitor { get; init; }
        internal bool ResolutionOnly { get; init; }
        internal bool FixedResolution { get; init; }
        internal bool RememberLayout { get; init; }
    }

}
