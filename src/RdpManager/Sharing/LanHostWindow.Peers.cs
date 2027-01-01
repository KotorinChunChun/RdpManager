using System.Net;

namespace RdpManager.Sharing;

internal sealed partial class LanHostWindow
{
    // A remembered peer is a live, already authenticated channel, never an IP lookup.
    // All state transitions run on the UI thread. Only the selected peer can publish.
    private sealed record Peer(int Number, IPAddress Address, LanSession Session, Task Completion)
    {
        internal string Label => $"端末 {Number}　{Address}";
        public override string ToString() => $"{Label}　{ModeCaption(Session.ReturnMode)}";
    }

    private readonly List<Peer> _peers = [];
    private readonly ComboBox _waitingPeers = Choice("再接続を受け付ける端末");
    private readonly Button _addPeer = Ui.Button("別の端末を追加");
    private readonly Button _forgetPeer = Ui.Button("この端末を解除");
    private readonly Button _cancelAdd = Ui.Button("追加をキャンセル");
    private readonly TableLayoutPanel _peerList;
    private TaskCompletionSource? _addRequest;
    private CancellationTokenSource? _adding;
    private int _peerNumber;

    private string PeerLabel => _peers.Find(p => p.Session == _session)?.Label ?? $"端末 {_peerNumber + 1}　{_peer}";
    private string StopReceptionCaption => _peers.Count > 0 ? "すべての受付を停止" :
        _requests ? "受付を停止" : "招待を取り消す";

    private TableLayoutPanel CreatePeerList()
    {
        var list = Stack(_waitingPeers, Ui.Row(_addPeer, _forgetPeer));
        list.Visible = _cancelAdd.Visible = false;
        _waitingPeers.SelectionChangeCommitted += (_, _) =>
        {
            if (_waitingPeers.SelectedItem is Peer peer && peer.Session.CanSelect(_session))
                SelectWaiting(peer);
        };
        _addPeer.Click += (_, _) =>
        {
            if (_session?.ReturnState == LanReturnState.Waiting && _policyDialog is null)
                _addRequest?.TrySetResult();
        };
        _forgetPeer.Click += (_, _) =>
        {
            if (_session is { ReturnState: LanReturnState.Waiting } peer)
                peer.Dispose();
        };
        _cancelAdd.Click += (_, _) => _adding?.Cancel();
        return list;
    }

    private void RefreshPeers()
    {
        if (IsDisposed || _session?.ReturnState != LanReturnState.Waiting) return;
        _waitingPeers.BeginUpdate();
        try
        {
            _waitingPeers.Items.Clear();
            foreach (var peer in _peers.Where(p => !p.Completion.IsCompleted))
            {
                int index = _waitingPeers.Items.Add(peer);
                if (peer.Session == _session) _waitingPeers.SelectedIndex = index;
            }
        }
        finally { _waitingPeers.EndUpdate(); }
        _addPeer.Text = _requests ? "別の端末を追加" : "別の端末を招待";
        _peerList.Visible = true;
    }

    private void SelectWaiting(Peer peer)
    {
        _session = peer.Session;
        _peer = peer.Address;
        UpdateReturnButton(peer.Session);
        ShowWaitingForReturn(peer.Session);
    }

    private bool SelectRequester(LanSession session)
    {
        var peer = _peers.Find(p => p.Session == session);
        if (peer is null || !session.TryClaimReturn(_session, _policyDialog is not null ||
            _addRequest?.Task.IsCompleted == true || _adding is not null, _desktop?.State ?? LanSurfaceState.Ended))
            return false;
        _session = session;
        _peer = peer.Address;
        _peerList.Visible = false;
        return true;
    }

    private async Task<string> RunReceptionAsync(IPAddress address, Output output, LanDesktop desktop,
        CancellationToken cancel)
    {
        _peerNumber = 0;
        bool add = true;
        string result = "共有を終了しました。";
        try
        {
            while (true)
            {
                cancel.ThrowIfCancellationRequested();
                if (add)
                {
                    await RegisterPeerAsync(address, output, desktop, cancel);
                    add = false;
                }
                cancel.ThrowIfCancellationRequested();
                if (_peers.Count == 0)
                {
                    if (!_requests) return result;
                    add = true;
                    continue;
                }

                _addRequest = new(TaskCreationOptions.RunContinuationsAsynchronously);
                var ended = await Task.WhenAny(_peers.Select(p => p.Completion).Append(_addRequest.Task))
                    .WaitAsync(cancel);
                bool adding = _addRequest.Task.IsCompleted;
                _addRequest = null;
                if (adding && _session is { ReturnState: LanReturnState.Waiting })
                {
                    // Keep each old peer on standby. A new peer always requires fresh consent.
                    EndViewer();
                    add = true;
                    continue;
                }
                var peer = _peers.Find(p => p.Completion == ended);
                if (peer is null) continue;
                _peers.Remove(peer);
                bool selected = _session == peer.Session;
                if (selected) EndViewer();
                try
                {
                    await peer.Completion;
                    result = peer.Session.ReturnState == LanReturnState.Refused
                        ? "再接続は拒否されたか、承認の時間が切れました。" : "共有は許可されませんでした。";
                }
                catch (Exception ex) when (!cancel.IsCancellationRequested &&
                    ex is IOException or OperationCanceledException or ObjectDisposedException)
                {
                    result = LanMessages.Explain(ex);
                }
                cancel.ThrowIfCancellationRequested();
                if (selected && _peers.Find(p => p.Session.CanSelect(null)) is { } next)
                    SelectWaiting(next);
                else if (!selected && Sharing) UpdateSharedState();
                else RefreshPeers();
            }
        }
        finally
        {
            _addRequest = null;
            foreach (var peer in _peers) peer.Session.Dispose();
            await Task.WhenAll(_peers.Select(p => p.Completion))
                .ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ContinueOnCapturedContext);
            _peers.Clear();
            EndViewer();
        }
    }

    private async Task RegisterPeerAsync(IPAddress address, Output output, LanDesktop desktop, CancellationToken cancel)
    {
        bool additional = _peers.Count > 0;
        using var attempt = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        if (additional)
        {
            _adding = attempt;
            _cancelAdd.Visible = true;
        }
        try
        {
            using var listener = _transport.SelectedIndex == 1 ? new LanListener(address, _requests) : null;
            Stream channel = listener is null
                ? await OpenRtcAsync(address, _requests, attempt.Token)
                : await AcceptDirectAsync(listener, output.Number, attempt.Token);
            var session = new LanSession(channel) { EnableReturn = true };
            try
            {
                attempt.Token.ThrowIfCancellationRequested();
                _session = session;
                session.BarMoveRequested += () => { if (_session == session) MoveSharedBar(); };
                session.ReleaseInput += () => { if (_session == session) desktop.Release(); };
                session.ReturnChanged += () => OnHostReturnChanged(session);
                var answer = new TaskCompletionSource<LanPermission>(TaskCreationOptions.RunContinuationsAsynchronously);
                _answer = answer;
                ShowRequest(listener is null ? _exchange.Comparison : _requests ? listener.Invitation.Verification : null,
                    output.Number);
                Task completion = PublishToPeerAsync(session, answer.Task, desktop, cancel);
                _peers.Add(new(++_peerNumber, _peer!, session, completion));
            }
            catch { session.Dispose(); throw; }
        }
        catch (Exception ex) when (additional && !cancel.IsCancellationRequested)
        {
            EndViewer();
            _invitation.Visible = false;
            _code.Clear();
            if (_peers.Find(p => p.Session.CanSelect(null)) is { } next)
            {
                SelectWaiting(next);
                if (!attempt.IsCancellationRequested) _status.Text += "\n追加できませんでした。" + LanMessages.Explain(ex);
            }
        }
        finally
        {
            _adding = null;
            if (!IsDisposed) _cancelAdd.Visible = false;
        }
    }

    private async Task PublishToPeerAsync(LanSession session, Task<LanPermission> answer, LanDesktop desktop,
        CancellationToken cancel)
    {
        using (session)
        {
            await session.PublishAsync(answer, async token =>
            {
                if (_session != session) throw new InvalidOperationException("共有相手が切り替わりました。");
                if (!Sharing)
                {
                    Sharing = true;
                    _approval.Visible = _peerList.Visible = false;
                    _control.Visible = true;
                    UpdateReturnButton(session);
                    _hotkey = RegisterHotKey(Handle, StopHotkey, 0x4003, (uint)Keys.F12);
                    SetSharingTopMost(true);
                    ShowSharedBar();
                    Changed?.Invoke();
                }
                return await CaptureAsync(session, desktop, token);
            }, input =>
            {
                if (_session == session) ApplyInput(session, desktop, input);
            }, cancel);
        }
    }
}
