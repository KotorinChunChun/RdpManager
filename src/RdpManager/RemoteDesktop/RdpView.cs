using System.Runtime.InteropServices;
using System.Runtime.CompilerServices;
using Microsoft.CSharp.RuntimeBinder;
using Microsoft.Win32;
using RdpManager.Core;
using RdpManager.Windows;

[assembly: InternalsVisibleTo("RdpManager.Rdp.Tests")]

namespace RdpManager.RemoteDesktop;

internal enum RemoteShortcut { SecureAttention, Windows, SwitchApps, Run, TaskManager, CopyActiveWindow, SnipRegion }

public sealed class RdpView : AxHost
{
    private const string MicrosoftRdpClient = "A0C63C30-F08D-4AB4-907C-34905D770C7D";
    private static readonly Guid EventInterface = new("336D5562-EFA8-482E-8CB3-C5C0FC7A7DB6");
    private readonly Dictionary<int, Delegate> _handlers;
    private readonly List<int> _subscribed = [];
    private readonly RemoteAudioChannel _remoteAudio;
    private object? _eventSource;
    internal bool RemoteAudioChannelRegistered { get; private set; }
    internal bool SupportsEnlargement { get; private set; }
    internal ClipboardMode ClipboardMode { get; private set; } = ClipboardMode.Off;
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    internal bool LimitAutomaticClipboardToActiveSession { get; init; }
    private bool _managedClipboardActive;

    public event EventHandler? LoginCompleted;
    public event Action<int>? Disconnected;
    public event Action<int>? FatalError;
    public event Action<int, int>? RemoteDesktopSizeChanged;

    public RdpView() : base(MicrosoftRdpClient)
    {
        _remoteAudio = new RemoteAudioChannel(SendRemoteAudioRequest);
        _handlers = new Dictionary<int, Delegate>
        {
            [3] = (Action)(() => Post(() => LoginCompleted?.Invoke(this, EventArgs.Empty))),
            [4] = (Action<int>)(reason => Post(() =>
            {
                _remoteAudio.ConnectionClosed();
                Disconnected?.Invoke(reason);
            })),
            [7] = (Action<string, string>)ReceiveChannelData,
            [22] = (Action<int>)(code =>
            {
                if (RdpDisconnectInfo.IsLockCode(code))
                    Post(() => Disconnected?.Invoke(RdpDisconnectInfo.LockedNtStatus));
            }),
            [10] = (Action<int>)(code => Post(() => FatalError?.Invoke(code))),
            [12] = (Action<int, int>)((width, height) => Post(() => RemoteDesktopSizeChanged?.Invoke(width, height))),
        };
    }

    public bool IsConnected => IsHandleCreated && GetOcx() is object client && (short)((dynamic)client).Connected == 1;

    internal RdpDisconnectInfo GetDisconnectInfo(int reason)
    {
        // A failure to read COM state must not turn an unclassified failure into a retryable one.
        int extended = -1;
        string? detail = null;
        try
        {
            if (GetOcx() is not object source)
                return new RdpDisconnectInfo(reason, extended, detail);
            dynamic client = source;
            extended = (int)client.ExtendedDisconnectReason;
            detail = (string?)client.GetErrorDescription((uint)reason, (uint)extended);
        }
        catch (Exception ex) when (ex is COMException or RuntimeBinderException or InvalidOperationException) { }
        return new RdpDisconnectInfo(reason, extended, detail);
    }

    public void Connect(Profile profile, SessionOptions options, bool scaleToFit = true, bool shortcutsToRemote = true,
        ClipboardMode clipboardMode = ClipboardMode.Off)
    {
        ConnectWithPassword(profile, options, scaleToFit, shortcutsToRemote, clipboardMode, null);
    }

    internal void ConnectWithPassword(Profile profile, SessionOptions options, bool scaleToFit, bool shortcutsToRemote,
        ClipboardMode clipboardMode, byte[]? password)
    {
        object client = Configure(profile, options, scaleToFit, shortcutsToRemote, clipboardMode);
        if (password is not null)
            ((IRdpClientNonScriptable)client).SetClearTextPassword(System.Text.Encoding.UTF8.GetString(password));
        ((dynamic)client).Connect();
    }

    internal void SetSmartSizing(bool scaleToFit)
    {
        dynamic client = GetOcx() ?? throw new InvalidOperationException("WindowsのRDPコントロールを読み込めません。");
        client.AdvancedSettings9.SmartSizing = scaleToFit;
    }

    internal void SendShortcut(RemoteShortcut shortcut, nint host) => SendShortcut(host, shortcut, null);

    internal void SendShortcut(KeyboardScan[] chord, nint host) => SendShortcut(host, null, chord);

    private void SendShortcut(nint host, RemoteShortcut? shortcut, KeyboardScan[]? chord)
    {
        if (!IsConnected)
            throw new InvalidOperationException("RDP接続が切断されています。");
        nint focus = NativeInput.FocusedWindow;
        if (NativeInput.GetForegroundWindow() != host || focus == Handle ||
            !NativeInput.IsFocusWithin(Handle, focus))
            throw new InvalidOperationException("接続先に入力フォーカスを移せません。");
        if (shortcut == RemoteShortcut.SecureAttention)
        {
            if (GetOcx() is not IRdpClientNonScriptable input)
                throw new InvalidOperationException("RDPのセキュリティ画面を呼び出せません。");
            short[] release = [0, 0, 0, -1, -1, -1];
            // The installed RDP control accepts plain PC scan codes on this interface.
            int[] scans = [0x1d, 0x38, 0x53, 0x53, 0x38, 0x1d];
            input.SendKeys(scans.Length, release, scans);
            return;
        }
        if (shortcut == RemoteShortcut.SwitchApps)
        {
            const int remoteSessionActionAppSwitch = 4;
            dynamic client = GetOcx() ?? throw new InvalidOperationException("RDP接続が切断されています。");
            client.SendRemoteAction(remoteSessionActionAppSwitch);
            return;
        }

        NativeInput.PostChord(focus, chord ?? ShortcutChord(shortcut!.Value));
    }

    internal static KeyboardScan[] ShortcutChord(RemoteShortcut shortcut) => shortcut switch
    {
        RemoteShortcut.SecureAttention => [new(Keys.LControlKey, 0x1d), new(Keys.LMenu, 0x38), new(Keys.Delete, 0x153)],
        RemoteShortcut.SwitchApps => [new(Keys.LMenu, 0x38), new(Keys.Tab, 0x0f)],
        RemoteShortcut.Windows => [new(Keys.LWin, 0x15b)],
        RemoteShortcut.Run => [new(Keys.LWin, 0x15b), new(Keys.R, 0x13)],
        RemoteShortcut.TaskManager => [new(Keys.LControlKey, 0x1d), new(Keys.LShiftKey, 0x2a), new(Keys.Escape, 0x01)],
        RemoteShortcut.CopyActiveWindow => [new(Keys.Menu, 0x38), new(Keys.Snapshot, 0x137)],
        RemoteShortcut.SnipRegion => [new(Keys.LWin, 0x15b), new(Keys.ShiftKey, 0x2a), new(Keys.S, 0x1f)],
        _ => throw new ArgumentOutOfRangeException(nameof(shortcut))
    };

    public void Disconnect()
    {
        _remoteAudio.ConnectionClosed();
        if (IsHandleCreated && GetOcx() is object source)
        {
            dynamic client = source;
            if ((short)client.Connected != 0)
            {
                client.Disconnect();
            }
        }
    }

    public Task<RemoteAudioSnapshot> ListRemoteAudioAsync() => _remoteAudio.ListAsync();

    public Task<RemoteAudioSnapshot> SelectRemoteAudioAsync(string endpointId) => _remoteAudio.SelectAsync(endpointId);

    private void ReceiveChannelData(string name, string data)
    {
        if (string.Equals(name, RemoteAudioChannel.Name, StringComparison.OrdinalIgnoreCase) &&
            data is not null && data.Length <= RemoteAudioChannel.MaxCallbackLength)
        {
            Post(() => _remoteAudio.Receive(data));
        }
    }

    private void SendRemoteAudioRequest(string frame)
    {
        if (!IsConnected)
        {
            throw new InvalidOperationException("接続先の再生機器を表示するには、先にRDPで接続してください。");
        }

        if (!RemoteAudioChannelRegistered)
        {
            throw new InvalidOperationException("RDPの音声設定用チャネルを利用できません。");
        }

        try
        {
            dynamic client = GetOcx() ?? throw new InvalidOperationException("RDP接続が切断されています。");
            client.SendOnVirtualChannel(RemoteAudioChannel.Name, frame);
        }
        catch (Exception exception) when (exception is COMException or RuntimeBinderException)
        {
            throw new InvalidOperationException("接続先の音声補助プログラムに要求を送信できません。", exception);
        }
    }

    public bool TryResize(int width, int height)
    {
        if (!IsConnected)
        {
            return false;
        }

        if (GetOcx() is not object source)
            return false;
        dynamic client = source;
        try
        {
            // Single-monitor display settings. Physical dimensions are specified in millimeters.
            uint physicalWidth = (uint)Math.Max(10, Math.Round(width * 25.4 / DeviceDpi));
            uint physicalHeight = (uint)Math.Max(10, Math.Round(height * 25.4 / DeviceDpi));
            client.UpdateSessionDisplaySettings((uint)width, (uint)height, physicalWidth, physicalHeight, 0u, 100u, 100u);
            return true;
        }
        catch (Exception exception) when (exception is COMException or RuntimeBinderException)
        {
            return false;
        }
    }

    internal object Configure(Profile profile, SessionOptions options, bool scaleToFit = true, bool shortcutsToRemote = true,
        ClipboardMode clipboardMode = ClipboardMode.Off)
    {
        ValidateAudioDevices(options);
        _ = Handle;
        object source = GetOcx() ?? throw new InvalidOperationException("WindowsのRDPコントロールを読み込めません。");
        if (_eventSource is null)
        {
            throw new InvalidOperationException("WindowsのRDPコントロールから接続状態を取得できません。");
        }

        dynamic client = source;
        client.Server = profile.Host;
        int domainSeparator = profile.UserName.IndexOf('\\');
        client.Domain = domainSeparator < 0 ? "" : profile.UserName[..domainSeparator];
        client.UserName = domainSeparator < 0 ? profile.UserName : profile.UserName[(domainSeparator + 1)..];
        client.DesktopWidth = options.Width;
        client.DesktopHeight = options.Height;
        client.ColorDepth = 32;
        client.SecuredSettings2.KeyboardHookMode = shortcutsToRemote ? 1 : 0;
        if (profile.GatewayHost.Length > 0)
        {
            dynamic gateway = client.TransportSettings;
            if ((uint)gateway.GatewayIsSupported == 0)
                throw new InvalidOperationException("この Windows のRDPクライアントでは RD Gateway を利用できません。");
            gateway.GatewayHostname = profile.GatewayHost;
            gateway.GatewayProfileUsageMethod = 1u;
            gateway.GatewayUsageMethod = 1u;
            gateway.GatewayCredsSource = 4u;
        }

        dynamic advanced = client.AdvancedSettings9;
        advanced.RDPPort = profile.Port;
        advanced.AuthenticationLevel = 2u;  // Windows shows the certificate warning when needed.
        advanced.EnableCredSspSupport = true;
        advanced.SmartSizing = scaleToFit;
        advanced.EnableAutoReconnect = false;
        advanced.RedirectDrives = false;
        advanced.RedirectPrinters = false;
        advanced.RedirectPorts = false;
        advanced.RedirectSmartCards = false;
        advanced.RedirectClipboard = false;
        advanced.AudioCaptureRedirectionMode = options.Microphone.Id != AudioChoice.Disabled.Id;
        bool playOnRemoteComputer = options.Speaker.Id == AudioChoice.RemotePlayback.Id;
        advanced.AudioRedirectionMode = playOnRemoteComputer ? 1u
            : options.Speaker.Id == AudioChoice.Disabled.Id ? 2u
            : 0u;

        // The RDP engine accepts the Windows endpoint ID documented by Core Audio.
        var extended = (IRdpExtendedSettings)source;
        ClipboardMode = clipboardMode != ClipboardMode.Off && LocalClipboardIsDisabled()
            ? ClipboardMode.Off : clipboardMode;
        if (ClipboardMode == ClipboardMode.Manual)
        {
            try
            {
                if (RdpClipboard.SupportsManualSync(source))
                    advanced.RedirectClipboard = true;
                object manual = true;
                extended.SetProperty("ManualClipboardSyncEnabled", ref manual);
            }
            catch (COMException) { advanced.RedirectClipboard = false; }
        }
        else if (ClipboardMode == ClipboardMode.AutomaticAll)
        {
            advanced.RedirectClipboard = true;
            _managedClipboardActive = false;
            if (LimitAutomaticClipboardToActiveSession)
            {
                try
                {
                    if (!RdpClipboard.SupportsManualSync(source))
                        throw new COMException("Manual clipboard unavailable");
                    object manual = true;
                    extended.SetProperty("ManualClipboardSyncEnabled", ref manual);
                }
                catch (COMException) { advanced.RedirectClipboard = false; _clipboardInitFailed = true; }
            }
        }
        try
        {
            // Enable SmartSizing above 100% before connecting. The viewport controls when enlargement is used.
            object enableZoom = true;
            extended.SetProperty("EnableZoom", ref enableZoom);
            SupportsEnlargement = true;
        }
        catch (COMException)
        {
            SupportsEnlargement = false;
        }
        SetAudioDevice(extended, "AudioCaptureDevice", "マイク", options.Microphone);
        if (!playOnRemoteComputer)
        {
            SetAudioDevice(extended, "AudioPlaybackDevice", "スピーカー", options.Speaker);
        }
        if (!RemoteAudioChannelRegistered)
        {
            try
            {
                client.CreateVirtualChannels(RemoteAudioChannel.Name);
                RemoteAudioChannelRegistered = true;
            }
            catch (Exception exception) when (exception is COMException or RuntimeBinderException)
            {
                // Remote desktop and the standard sound modes remain available.
            }
        }
        return source;
    }

    internal static bool LocalClipboardIsDisabled()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"Software\Microsoft\Terminal Server Client");
            return Equals(key?.GetValue("DisableClipboardRedirection"), 1);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return true;
        }
    }

    internal bool TransferClipboard(bool toRemote)
    {
        if (GetOcx() is not IRdpExtendedSettings extended)
            return false;
        if (ClipboardMode == ClipboardMode.Manual || (LimitAutomaticClipboardToActiveSession && ClipboardMode == ClipboardMode.AutomaticAll))
            return RdpClipboard.Transfer(extended, toRemote);
        if (ClipboardMode != ClipboardMode.AutomaticAll)
            return false;
        object manual = true;
        extended.SetProperty("ManualClipboardSyncEnabled", ref manual);
        try { return RdpClipboard.Transfer(extended, toRemote); }
        finally
        {
            manual = false;
            extended.SetProperty("ManualClipboardSyncEnabled", ref manual);
        }
    }

    [DllImport("user32.dll")]
    internal static extern uint GetClipboardSequenceNumber();
    [DllImport("user32.dll")] private static extern nint GetClipboardOwner();
    // Query the advertised formats, without materializing a delayed image or file.
    // Win32's raw format count also includes OLE bookkeeping.
    internal static bool IsMetadataOnly(string[]? formats) =>
        formats is [] or ["Terminal Services Private Data"];

    private static bool IsEmptyClipboard(uint sequence)
    {
        try
        {
            var formats = Clipboard.GetDataObject()?.GetFormats(autoConvert: false);
            return IsMetadataOnly(formats) && sequence == GetClipboardSequenceNumber();
        }
        catch (ExternalException) { return false; }
    }

    private readonly ActiveClipboardState _sync = new();
    private bool _clipboardInitFailed;
    internal string? SyncWarning => _clipboardInitFailed ? "ActiveXで同期を初期化できません。再接続してください。" : _sync.Warning;
    /// <summary>A warning about the present copy, as opposed to a clipboard that is unavailable for the whole connection.</summary>
    internal string? CopyWarning => _clipboardInitFailed || !_sync.CopyFailed ? null : _sync.Warning;
    internal sealed class ActiveClipboardState
    {
        internal uint Sequence { get; private set; }
        internal string? Warning { get; private set; }
        private bool _forward;
        private bool _receiving;
        private uint? _received;

        internal void Received(uint sequence)
        {
            Activate(sequence, false);
            _received = sequence;
        }
        internal void Activate(uint sequence, bool forward)
        {
            Sequence = sequence;
            _forward = forward && sequence != _received;
            _receiving = false;
            Warning = null;
        }
        internal bool CopyFailed { get; private set; }
        internal void Fail(string reason, bool copyFailed = true) => (Warning, CopyFailed) = (reason, copyFailed);

        internal bool Tick(uint current, Func<bool, bool> transfer, bool fromClient = false, Func<uint, bool>? empty = null)
        {
            if (_receiving && current != Sequence)
            {
                _receiving = false;
                if (fromClient)
                {
                    Received(current);
                    return false;
                }
            }
            if (_forward || current != Sequence)
            {
                if (!transfer(true))
                {
                    // ActiveX can invalidate its previous delayed formats before offering
                    // a new remote copy. Do not let an empty local update starve the receive.
                    if (empty?.Invoke(current) == true && transfer(false))
                    {
                        Activate(current, false);
                        _receiving = true;
                        return true;
                    }
                    Fail("手元のコピーを送信できません。再試行します。");
                    return false;
                }
                _forward = false;
                Sequence = current;
                Warning = null;
                return false;
            }
            if (!transfer(false)) return false;
            Warning = null;
            _receiving = true;
            return true;
        }
    }
    private long _clipboardWaitUntil;

    internal void SetAutomaticClipboardActive(bool active, bool forward = false)
    {
        if (!LimitAutomaticClipboardToActiveSession || ClipboardMode != ClipboardMode.AutomaticAll ||
            (_managedClipboardActive == active && !forward)) return;
        _managedClipboardActive = active && !LocalClipboardIsDisabled();
        _sync.Activate(GetClipboardSequenceNumber(), forward);
        _clipboardWaitUntil = 0;
        if (_managedClipboardActive && forward)
            SyncAutomaticClipboard(forward: true);
    }

    // Keep ActiveX in manual mode. Its CanSync flags identify outstanding clipboard changes.
    internal void SyncAutomaticClipboard(bool forward = false)
    {
        if (!_managedClipboardActive || !IsConnected || LocalClipboardIsDisabled()) return;
        uint current = GetClipboardSequenceNumber();
        try
        {
            if (_clipboardInitFailed) return;
            if (!CanUseNativeManualClipboard())
            {
                _sync.Fail("ActiveXのクリップボードを利用できません。接続先の転送設定を確認してください。", copyFailed: false);
                return;
            }
            if (Environment.TickCount64 >= _clipboardWaitUntil && _sync.Tick(current, TransferClipboard,
                DesktopWindows.GetProcessId(GetClipboardOwner()) == Environment.ProcessId, IsEmptyClipboard))
            {
                uint received = GetClipboardSequenceNumber();
                if (received != current) _sync.Received(received);
                _clipboardWaitUntil = received == current ? Environment.TickCount64 + 400 : 0;
            }
        }
        catch (COMException ex) { _sync.Fail($"同期に失敗しました（0x{ex.HResult:X8}）。再試行します。"); }
    }

    internal async Task FinishClipboardHandoffAsync(Func<bool> current)
    {
        if (!_managedClipboardActive || !current()) return;
        if (_sync.Sequence == GetClipboardSequenceNumber()) SyncAutomaticClipboard();
        uint before = _sync.Sequence;
        long deadline = _clipboardWaitUntil;
        SetAutomaticClipboardActive(false);
        while (Environment.TickCount64 < deadline && current() && GetClipboardSequenceNumber() == before)
            await Task.Delay(20);
    }

    internal bool CanUseNativeManualClipboard() => GetOcx() is object client && RdpClipboard.IsAvailable(client);

    internal bool EnableNativeManualClipboard()
    {
        if (GetOcx() is not IRdpExtendedSettings extended)
            return false;
        object value = true;
        try
        {
            extended.SetProperty("ManualClipboardSyncEnabled", ref value);
            return CanUseNativeManualClipboard();
        }
        catch (COMException) { return false; }
    }

    internal Task<string> RemoteClipboardSequenceAsync() => _remoteAudio.ClipboardAsync("TSEQ");
    internal Task<string> ReadRemoteClipboardAsync(string? after = null) => _remoteAudio.ClipboardAsync("TGET", after);
    internal Task<string> WriteRemoteClipboardAsync(string value) => _remoteAudio.ClipboardAsync("TSET", value);
    internal Task<string> RemoteCompressionAsync(CompressionAction action)
    {
        if (!IsConnected || !RemoteAudioChannelRegistered)
            throw new InvalidOperationException("RDPの接続状態を確認してください。");
        return _remoteAudio.CompressionAsync(action);
    }

    internal Task<byte[]> TransferFileAsync(string command, byte[]? data = null)
    {
        if (LocalClipboardIsDisabled())
            throw new InvalidOperationException("手元PCのWindowsポリシーで転送は禁止されています。");
        return _remoteAudio.FileAsync(command, data);
    }

    internal async Task<RemoteHelperStatus> CheckRemoteHelperAsync()
    {
        if (LocalClipboardIsDisabled())
            return new("手元のポリシーで転送禁止", "手元PCのWindowsポリシーを確認してください。");
        try
        {
            if (!IsConnected || !RemoteAudioChannelRegistered)
                return new("接続先を確認できません", "RDPの接続状態を確認してください。");
            return RemoteHelperStatus.Parse(System.Text.Encoding.UTF8.GetString(await _remoteAudio.FileAsync("HINFO")));
        }
        catch (InvalidOperationException ex) when (ex.InnerException is TimeoutException)
        {
            return new("補助プログラムの起動待ち", "接続先のRDPセッションで補助プログラムを起動してください。");
        }
        catch (InvalidOperationException ex) when (ex.Message.StartsWith("未対応", StringComparison.Ordinal))
        {
            return RemoteHelperStatus.UpdateRequired;
        }
        catch (Exception ex) when (ex is InvalidOperationException or COMException or RuntimeBinderException)
        {
            return new("補助プログラムを確認できません", ex.Message);
        }
    }

    public static void ValidateAudioDevices(SessionOptions options)
    {
        EnsureAudioDeviceAvailable(options.Microphone, capture: true, "マイク");
        EnsureAudioDeviceAvailable(options.Speaker, capture: false, "スピーカー");
    }

    private static void EnsureAudioDeviceAvailable(AudioChoice choice, bool capture, string label)
    {
        if (choice.Id == AudioChoice.RemotePlayback.Id)
        {
            if (capture)
            {
                throw new InvalidOperationException("マイクには接続先での再生を指定できません。");
            }
            return;
        }

        if (choice.Id == AudioChoice.Default.Id || choice.Id == AudioChoice.Disabled.Id)
        {
            return;
        }

        if (!AudioDevices.List(capture).Any(available => available.Id == choice.Id))
        {
            throw new InvalidOperationException($"{label}「{choice.Name}」を利用できません。機器を接続するか選び直してください。");
        }
    }

    private static void SetAudioDevice(IRdpExtendedSettings settings, string property, string label, AudioChoice choice)
    {
        object deviceId = choice.Id;
        try
        {
            settings.SetProperty(property, ref deviceId);
        }
        catch (COMException exception)
        {
            throw new InvalidOperationException($"{label}「{choice.Name}」をRDP接続に設定できません。", exception);
        }
    }

    protected override void CreateSink()
    {
        var source = GetOcx() ?? throw new InvalidOperationException("WindowsのRDPコントロールを読み込めません。");
        _eventSource = source;
        try
        {
            foreach (var (dispatchId, handler) in _handlers)
            {
                ComEventsHelper.Combine(source, EventInterface, dispatchId, handler);
                _subscribed.Add(dispatchId);
            }
        }
        catch
        {
            DetachSink();
            throw;
        }
    }

    protected override void DetachSink()
    {
        _remoteAudio.ConnectionClosed();
        RemoteAudioChannelRegistered = false;
        if (_eventSource is null)
        {
            return;
        }

        foreach (int dispatchId in _subscribed)
        {
            ComEventsHelper.Remove(_eventSource, EventInterface, dispatchId, _handlers[dispatchId]);
        }

        _subscribed.Clear();
        _eventSource = null;
    }

    private void Post(Action action)
    {
        // A subscriber may disconnect or dispose the control. Leave the COM callback first.
        if (!IsDisposed && IsHandleCreated)
        {
            BeginInvoke(action);
        }
    }

    [ComImport]
    [Guid("302D8188-0052-4807-806A-362B628F9AC5")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IRdpExtendedSettings
    {
        void SetProperty([MarshalAs(UnmanagedType.BStr)] string propertyName,
            [In, MarshalAs(UnmanagedType.Struct)] ref object value);
    }

    [ComImport]
    [Guid("2F079C4C-87B2-4AFD-97AB-20CDB43038AE")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IRdpClientNonScriptable
    {
        // The password setter is the first IMsTscNonScriptable method.
        void SetClearTextPassword([MarshalAs(UnmanagedType.BStr)] string password);

        // The remaining nine IMsTscNonScriptable methods and NotifyRedirectDeviceChange.
        void _VtblGap1_10();

        void SendKeys(int keyCount,
            [In, MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 0)] short[] keyUp,
            [In, MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 0)] int[] keyData);
    }
}
