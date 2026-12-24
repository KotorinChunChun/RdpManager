using System.Runtime.InteropServices;

namespace RdpManager.RemoteDesktop;

internal sealed class TextClipboardSync
{
    private RdpView? _view;
    private string? _remoteSequence;
    private uint _localSequence;
    private bool _busy;
    private bool _forward;
    private int _generation;
    private bool _sending;

    /// <summary>The copy behind the latest failure. A remote copy that could not be read is known by the one before it.</summary>
    internal (bool ToRemote, uint Copy) FailedCopy => _sending ? (true, GetClipboardSequenceNumber()) :
        (false, uint.TryParse(_remoteSequence, out uint remote) ? remote : 0);

    internal void Reset(bool forward = false)
    {
        _forward = forward;
        _view = null;
        _remoteSequence = null;
        _generation++;
    }

    internal async Task DeactivateForHandoffAsync(RdpView view, Func<bool> isCurrent)
    {
        uint local = GetClipboardSequenceNumber();
        string? seen = _view == view && local == _localSequence ? _remoteSequence : null;
        Reset();
        int generation = _generation;
        if (seen is null || !isCurrent())
            return;

        try
        {
            var result = Parse(await view.ReadRemoteClipboardAsync(seen).WaitAsync(TimeSpan.FromMilliseconds(400)));
            if (result.Sequence != seen && result.Text.Length != 0 && generation == _generation &&
                isCurrent() && local == GetClipboardSequenceNumber() && !RdpView.LocalClipboardIsDisabled())
                Clipboard.SetText(result.Text, TextDataFormat.UnicodeText);
        }
        catch (Exception error) when (error is IOException or InvalidOperationException or
            ExternalException or TimeoutException or OperationCanceledException)
        {
            // Continue the handoff with the latest value already present on this PC.
        }
    }

    internal async Task TickAsync(RdpView view, Func<bool> isCurrent)
    {
        if (_busy)
            return;
        _busy = true;
        _sending = false;
        int generation = _generation;
        try
        {
            if (_view != view)
            {
                uint initial = GetClipboardSequenceNumber();
                bool forward = _forward;
                _forward = false;
                var remote = Parse(await view.RemoteClipboardSequenceAsync());
                if (isCurrent() && generation == _generation)
                {
                    _view = view;
                    _remoteSequence = remote.Sequence;
                    _localSequence = initial;
                    if (forward)
                    {
                        string text = Clipboard.GetText(TextDataFormat.UnicodeText);
                        uint sequence = GetClipboardSequenceNumber();
                        if (text.Length != 0 && isCurrent() && generation == _generation)
                        {
                            _sending = true;
                            var sent = Parse(await view.WriteRemoteClipboardAsync(text));
                            if (isCurrent() && generation == _generation)
                                _remoteSequence = sent.Sequence;
                        }
                        if (isCurrent() && generation == _generation) _localSequence = sequence;
                    }
                }
                return;
            }

            uint local = GetClipboardSequenceNumber();
            if (local != _localSequence)
            {
                _sending = true;
                string text = Clipboard.GetText(TextDataFormat.UnicodeText);
                if (GetClipboardSequenceNumber() != local)
                    return;
                if (text.Length > 0 && isCurrent() && generation == _generation)
                {
                    var sent = Parse(await view.WriteRemoteClipboardAsync(text));
                    if (isCurrent() && generation == _generation) _remoteSequence = sent.Sequence;
                }
                if (isCurrent() && generation == _generation) _localSequence = local;
                return;
            }

            var result = Parse(await view.ReadRemoteClipboardAsync(_remoteSequence));
            if (!isCurrent() || generation != _generation || GetClipboardSequenceNumber() != local)
                return;
            if (result.Text.Length > 0 && result.Sequence != _remoteSequence)
            {
                Clipboard.SetText(result.Text, TextDataFormat.UnicodeText);
                _localSequence = GetClipboardSequenceNumber();
            }
            _remoteSequence = result.Sequence;
        }
        finally { _busy = false; }
    }

    internal async Task TransferAsync(RdpView view, bool toRemote, Func<bool> isCurrent)
    {
        if (_busy)
            throw new InvalidOperationException("クリップボードを同期中です。少し待ってからお試しください。");
        _busy = true;
        int generation = _generation;
        try
        {
            if (toRemote)
            {
                string local = Clipboard.GetText(TextDataFormat.UnicodeText);
                if (local.Length == 0)
                    throw new InvalidOperationException("手元に同期できるテキストがありません。");
                uint sequence = GetClipboardSequenceNumber();
                _remoteSequence = Parse(await view.WriteRemoteClipboardAsync(local)).Sequence;
                _localSequence = sequence;
            }
            else
            {
                var remote = Parse(await view.ReadRemoteClipboardAsync());
                if (!isCurrent() || generation != _generation)
                    return;
                if (remote.Text.Length == 0)
                    throw new InvalidOperationException("接続先に同期できるテキストがありません。");
                Clipboard.SetText(remote.Text, TextDataFormat.UnicodeText);
                _localSequence = GetClipboardSequenceNumber();
                _remoteSequence = remote.Sequence;
            }
            if (isCurrent() && generation == _generation)
                _view = view;
        }
        finally { _busy = false; }
    }

    private static (string Sequence, string Text) Parse(string value)
    {
        int separator = value.IndexOf('\n');
        if (separator < 1 || !uint.TryParse(value.AsSpan(0, separator), out _))
            throw new InvalidOperationException("接続先のクリップボード応答を読み取れません。");
        return (value[..separator], value[(separator + 1)..]);
    }

    [DllImport("user32.dll")]
    private static extern uint GetClipboardSequenceNumber();
}
