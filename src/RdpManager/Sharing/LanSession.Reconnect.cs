namespace RdpManager.Sharing;

// This is a second consent on the *same* encrypted connection. Nothing identifies
// a caller by IP, and nothing is saved for the next WebRTC/TLS handshake.
internal enum LanReturnState { Live, Leaving, Waiting, Requesting, Refused }
internal enum LanReturnMode { Ask, View, Control }

internal sealed partial class LanSession
{
    // Only advertise new frame flags after the viewer opts in with a legacy-safe ping.
    private const ushort SupportsReturn = 3, Leave = 4, RequestReturn = 5;
    private const int CanReturnFlag = 1 << 28, WaitingFlag = 1 << 27, RequestingFlag = 1 << 26;
    private const int ReturnStateMask = WaitingFlag | RequestingFlag;
    private long _returnStarted;
    private bool _publisher;

    internal bool EnableReturn { get; init; }
    internal bool SupportsReconnect { get; private set; }
    internal LanReturnState ReturnState { get; private set; }
    internal LanReturnMode ReturnMode { get; private set; }
    internal bool MayAutoControl { get; private set; }
    internal bool PublisherBusy { get; private set; }
    internal bool IsLive => ReturnState == LanReturnState.Live && !_stopped;
    internal bool CanReconnect => !_stopped && !_publisher && SupportsReconnect &&
        ReturnState == LanReturnState.Waiting;
    internal event Action? ReturnChanged;

    internal bool SetReturnMode(LanReturnMode mode)
    {
        if (!_publisher || !SupportsReconnect || _stopped || !Enum.IsDefined(mode) ||
            ReturnState is not (LanReturnState.Live or LanReturnState.Waiting) ||
            mode == LanReturnMode.Control && !MayAutoControl) return false;
        ReturnMode = mode;
        return true;
    }

    internal LanPermission? AutomaticPermission => ReturnMode switch
    {
        LanReturnMode.View => LanPermission.View,
        LanReturnMode.Control when MayAutoControl => LanPermission.Control,
        _ => null
    };

    internal bool LeaveSharing()
    {
        if (_publisher || !SupportsReconnect || !IsLive) return false;
        if (!Enqueue(new(LanEvent.Ping, 0, Extension, Leave))) return false;
        ChangeViewerState(LanReturnState.Leaving);
        return true;
    }

    internal bool RequestReconnect()
    {
        if (!CanReconnect || !Enqueue(new(LanEvent.Ping, 0, Extension, RequestReturn))) return false;
        ChangeViewerState(LanReturnState.Requesting);
        return true;
    }

    private void ChangeViewerState(LanReturnState state)
    {
        if (ReturnState == state) return;
        ReturnState = state;
        _returnStarted = Environment.TickCount64;
        if (!IsLive)
        {
            Paused = Blocked = false;
            ReleaseInput?.Invoke();
        }
        ReturnChanged?.Invoke();
    }

    private void SetHostState(LanReturnState state, bool control = false)
    {
        ReturnState = state;
        _returnStarted = Environment.TickCount64;
        Paused = Blocked = false;
        ControlAllowed = control;
        if (state == LanReturnState.Refused) ClearReturnMode();
        RenewGrant();
        ReturnChanged?.Invoke();
    }

    private void ClearReturnMode()
    {
        MayAutoControl = false;
        ReturnMode = LanReturnMode.Ask;
    }

    // Leaving is always safe, including a race with pause/revocation. A new
    // request must echo the exact, fresh, negative waiting grant.
    private void ReceiveReturnCommand(ushort action, int revision)
    {
        if (!EnableReturn || !EnhancedViewer || _stopped) return;
        if (action == SupportsReturn && !SupportsReconnect)
        {
            SupportsReconnect = true;
            ReturnChanged?.Invoke();
        }
        if (!SupportsReconnect) return;
        if (action == Leave && IsLive)
            SetHostState(LanReturnState.Waiting);
        else if (action == RequestReturn && ReturnState == LanReturnState.Waiting &&
            revision < 0 && revision == _revision)
            SetHostState(LanReturnState.Requesting);
    }

    internal bool CanSelect(LanSession? current) => !_stopped && _publisher &&
        ReturnState == LanReturnState.Waiting && (current is null || current.ReturnState == LanReturnState.Waiting);

    // Do not steal the active screen or prompt while another pairing is in progress.
    // A new waiting revision tells this caller to retry explicitly, without queuing a grant.
    internal bool TryClaimReturn(LanSession? current, bool changing, LanSurfaceState surface)
    {
        if (_stopped || !_publisher || ReturnState != LanReturnState.Requesting) return false;
        // A protected desktop cannot accept even a pre-approved request. Keep the
        // verified channel idle and require an explicit retry on a usable desktop.
        if (surface == LanSurfaceState.Ready && !changing &&
            current != null && (current == this || current.CanSelect(null))) return true;
        SetHostState(LanReturnState.Waiting);
        return false;
    }

    internal bool AnswerReconnect(LanPermission answer)
    {
        if (!_publisher || _stopped || ReturnState != LanReturnState.Requesting) return false;
        if (Environment.TickCount64 - _returnStarted >= 60_000 ||
            answer is not (LanPermission.Control or LanPermission.View))
            SetHostState(LanReturnState.Refused);
        else
        {
            MayAutoControl = answer == LanPermission.Control;
            if (!MayAutoControl && ReturnMode == LanReturnMode.Control) ClearReturnMode();
            SetHostState(LanReturnState.Live, MayAutoControl);
        }
        return true;
    }

    internal void CheckReturnDeadline(long now)
    {
        if (ReturnState == LanReturnState.Requesting && now - _returnStarted >= (_publisher ? 60_000 : 70_000))
        {
            if (_publisher) AnswerReconnect(LanPermission.Denied);
            else throw new TimeoutException("再接続の承認待ちがタイムアウトしました。");
        }
        if (ReturnState == LanReturnState.Leaving && now - _returnStarted >= 12_000)
            throw new TimeoutException("切断を確認できなかったため、通信を終了しました。");
    }

    private int ReturnFlags => !SupportsReconnect ? 0 : CanReturnFlag | (ReturnState switch
    {
        LanReturnState.Waiting => WaitingFlag,
        LanReturnState.Requesting => RequestingFlag,
        LanReturnState.Refused => ReturnStateMask,
        _ => 0
    });

    private bool ReceiveReturnHeader(int encoded, int length, int revision)
    {
        bool supported = (encoded & CanReturnFlag) != 0;
        int state = encoded & ReturnStateMask;
        if (supported && (!EnableReturn || (encoded & ExtendedPicture) == 0) ||
            !supported && (state != 0 || SupportsReconnect) ||
            state != 0 && (length != 0 || revision >= 0 || (encoded & InputRejected) != 0))
            throw new InvalidDataException("再接続の状態が無効です。");

        if (supported && !SupportsReconnect)
        {
            SupportsReconnect = true;
            ReturnChanged?.Invoke();
        }
        CheckReturnDeadline(Environment.TickCount64);
        if (state == ReturnStateMask)
        {
            ChangeViewerState(LanReturnState.Refused);
            throw new InvalidOperationException("再接続が拒否されたか、承認の時間が切れました。");
        }
        if (state == WaitingFlag)
        {
            if (ReturnState == LanReturnState.Requesting && revision == _revision) return false;
            if (ReturnState == LanReturnState.Requesting) PublisherBusy = true;
            else if (ReturnState == LanReturnState.Leaving) PublisherBusy = false;
            else if (ReturnState != LanReturnState.Waiting)
                throw new InvalidDataException("予期しない再接続待ちです。");
            _revision = revision;
            ChangeViewerState(LanReturnState.Waiting);
            return false;
        }
        if (state == RequestingFlag)
        {
            if (ReturnState != LanReturnState.Requesting)
                throw new InvalidDataException("申請していない再接続です。");
            return false;
        }
        if (ReturnState == LanReturnState.Leaving) return false; // Discard pictures already in flight.
        if (ReturnState == LanReturnState.Waiting)
            throw new InvalidDataException("再接続の申請前に映像を受信しました。");
        PublisherBusy = false;
        ChangeViewerState(LanReturnState.Live);
        return true;
    }
}
