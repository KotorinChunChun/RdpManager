using System.Runtime.InteropServices;

namespace RdpManager.RemoteDesktop;

internal sealed class TextClipboardSync
{
    private RdpView? _view;
    private string? _remoteSequence;
    private uint _localSequence;
    private bool _busy;
    private int _generation;

    internal void Reset()
    {
        _view = null;
        _remoteSequence = null;
        _generation++;
    }

    internal async Task TickAsync(RdpView view, Func<bool> isCurrent)
    {
        if (_busy)
            return;
        _busy = true;
        int generation = _generation;
        try
        {
            if (_view != view)
            {
                _localSequence = GetClipboardSequenceNumber();
                var remote = Parse(await view.RemoteClipboardSequenceAsync());
                if (isCurrent() && generation == _generation)
                {
                    _view = view;
                    _remoteSequence = remote.Sequence;
                }
                return;
            }

            uint local = GetClipboardSequenceNumber();
            if (local != _localSequence)
            {
                string text = Clipboard.GetText(TextDataFormat.UnicodeText);
                if (GetClipboardSequenceNumber() != local)
                    return;
                if (text.Length > 0 && isCurrent())
                    _remoteSequence = Parse(await view.WriteRemoteClipboardAsync(text)).Sequence;
                _localSequence = local;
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
