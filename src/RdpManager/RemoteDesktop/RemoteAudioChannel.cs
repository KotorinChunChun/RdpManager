using System.Text;
using RdpManager.Core;

namespace RdpManager.RemoteDesktop;

public sealed record RemoteAudioSnapshot(IReadOnlyList<AudioChoice> Devices, string? DefaultId);

internal enum CompressionAction { Status, Apply, Restore }

// A channel belongs to one RdpView. Calls and callbacks are dispatched on its UI thread.
internal sealed class RemoteAudioChannel(Action<string> send, TimeSpan? responseTimeout = null)
{
    internal const string Name = "rdpaud";
    internal const int MaxCallbackLength = 65_536;
    private const int MaxLineLength = 24_000;
    private const int MaxFieldLength = 1_024;
    private const int MaxDevices = 128;
    private const int MaxPending = 4;
    private static readonly Encoding Utf8 = new UTF8Encoding(false, true);
    private readonly Dictionary<string, Request> _pending = new(StringComparer.Ordinal);
    private readonly StringBuilder _line = new();
    private bool _discardLine;
    private readonly Dictionary<string, DataRequest> _dataRequests = new(StringComparer.Ordinal);
    internal const int MaxClipboardBytes = 16_384;

    internal Task<RemoteAudioSnapshot> ListAsync() => SendAsync("LIST", null);

    internal Task<RemoteAudioSnapshot> SelectAsync(string endpointId) =>
        SendAsync("SET", EncodeEndpoint(endpointId));

    internal async Task<string> ClipboardAsync(string command, string? text = null)
    {
        if (_dataRequests.Values.Any(request => request.Kind == "TEXT"))
            throw new InvalidOperationException("クリップボードを同期中です。");
        if (text is not null && Utf8.GetByteCount(text) > MaxClipboardBytes)
            throw new InvalidOperationException("同期するテキストは UTF-8 で16 KBまでです。");
        return Utf8.GetString(await RequestDataAsync("TEXT", command, text is null ? null : Utf8.GetBytes(text),
            "接続先で音声補助プログラムを --clipboard-text 付きで起動してください。"));
    }

    internal Task<byte[]> FileAsync(string command, byte[]? data = null) =>
        RequestDataAsync("FILE", command, data, "接続先で補助プログラムを --file-drop 付きで起動してください。");

    internal async Task<string> CompressionAsync(CompressionAction action)
    {
        bool readOnly = action == CompressionAction.Status;
        string command = action switch
        {
            CompressionAction.Status => "PSTATUS",
            CompressionAction.Apply => "PAPPLY",
            CompressionAction.Restore => "PRESTORE",
            _ => throw new ArgumentOutOfRangeException(nameof(action))
        };
        const string updateHelper = "接続先で最新版の補助プログラムを --rdp-compression 付きで起動してください。";
        try
        {
            return Utf8.GetString(await RequestDataAsync("POLICY", command, null,
                readOnly ? updateHelper : "接続先での承認と更新結果が時間内に届きませんでした。現在値を確認してください。",
                readOnly ? null : TimeSpan.FromMinutes(5)));
        }
        catch (InvalidOperationException ex) when (ex.Message.StartsWith("未対応", StringComparison.Ordinal))
        {
            throw new InvalidOperationException(updateHelper, ex);
        }
    }

    private async Task<byte[]> RequestDataAsync(string kind, string command, byte[]? data, string timeoutMessage,
        TimeSpan? timeout = null)
    {
        if (_dataRequests.Count >= MaxPending || data?.Length > MaxClipboardBytes)
            throw new InvalidOperationException("RDPのデータ転送要求が処理できません。");
        string id = Guid.NewGuid().ToString("N");
        var reply = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        _dataRequests.Add(id, new(kind, reply));
        try
        {
            string frame = data is null ? $"{command}|{id}\n" : $"{command}|{id}|{Convert.ToBase64String(data)}\n";
            const int chunkSize = 750;
            for (int offset = 0; offset < frame.Length; offset += chunkSize)
                send(frame.Substring(offset, Math.Min(chunkSize, frame.Length - offset)));
            return await reply.Task.WaitAsync(timeout ?? TimeSpan.FromSeconds(3));
        }
        catch (TimeoutException ex)
        {
            throw new InvalidOperationException(timeoutMessage, ex);
        }
        finally { _dataRequests.Remove(id); }
    }

    private async Task<RemoteAudioSnapshot> SendAsync(string command, string? argument)
    {
        if (_pending.Count >= MaxPending)
        {
            throw new InvalidOperationException("接続先の再生機器を確認中です。少し待ってからもう一度お試しください。");
        }

        string requestId = Guid.NewGuid().ToString("N");
        var request = new Request();
        _pending.Add(requestId, request);
        try
        {
            send(argument is null ? $"{command}|{requestId}\n" : $"{command}|{requestId}|{argument}\n");
            return await request.Completion.Task.WaitAsync(responseTimeout ?? TimeSpan.FromSeconds(6));
        }
        catch (TimeoutException exception)
        {
            throw new TimeoutException("接続先から応答がありません。接続先の音声補助プログラムが起動しているか確認してください。", exception);
        }
        finally
        {
            _pending.Remove(requestId);
        }
    }

    internal void Receive(string value)
    {
        if (value.Length > MaxCallbackLength)
        {
            _line.Clear();
            _discardLine = true;
            return;
        }

        foreach (char character in value)
        {
            if (character <= 127)
            {
                Append(character);
                continue;
            }

            // A byte-oriented server may deliver two ASCII bytes in one BSTR character.
            int low = character & 255;
            int high = character >> 8;
            if (low <= 127 && high <= 127)
            {
                Append((char)low);
                Append((char)high);
            }
            else
            {
                _discardLine = true;
            }
        }
    }

    internal void ConnectionClosed()
    {
        foreach (var request in _pending.Values)
        {
            request.Completion.TrySetException(new InvalidOperationException(
                "RDP接続が切断されたため、接続先の再生機器を操作できません。"));
        }

        _pending.Clear();
        foreach (var request in _dataRequests.Values)
            request.Reply.TrySetException(new InvalidOperationException("RDP接続が切断されました。"));
        _dataRequests.Clear();
        _line.Clear();
        _discardLine = false;
    }

    private void Append(char character)
    {
        if (character == '\n')
        {
            if (!_discardLine)
            {
                HandleLine(_line.ToString());
            }

            _line.Clear();
            _discardLine = false;
        }
        else if (character is not ('\0' or '\r') && !_discardLine)
        {
            if (_line.Length < MaxLineLength)
            {
                _line.Append(character);
            }
            else
            {
                _discardLine = true;
            }
        }
    }

    private void HandleLine(string line)
    {
        var parts = line.Split('|');
        if (parts.Length == 3 && _dataRequests.TryGetValue(parts[1], out var data))
        {
            try
            {
                byte[] bytes = Convert.FromBase64String(parts[2]);
                if (bytes.Length > MaxClipboardBytes + 12)
                    throw new FormatException();
                if (parts[0] == data.Kind)
                    data.Reply.TrySetResult(bytes);
                else if (parts[0] == "ERR")
                    data.Reply.TrySetException(new InvalidOperationException(Utf8.GetString(bytes)));
            }
            catch (Exception ex) when (ex is FormatException or DecoderFallbackException)
            {
                data.Reply.TrySetException(new InvalidOperationException("RDPからの応答を読み取れません。", ex));
            }
            return;
        }
        if (parts.Length < 2 || !_pending.TryGetValue(parts[1], out var request) || request.Completion.Task.IsCompleted)
        {
            return;
        }

        switch (parts[0])
        {
            case "DEV" when parts.Length == 5:
                AddDevice(parts, request);
                break;
            case "DONE" when parts.Length == 2:
                request.Completion.TrySetResult(new RemoteAudioSnapshot(request.Devices.ToArray(), request.DefaultId));
                break;
            case "ERR" when parts.Length == 3:
                var message = DecodeField(parts[2]) ?? "接続先で再生機器を操作できませんでした。";
                request.Completion.TrySetException(new InvalidOperationException(message));
                break;
        }
    }

    private sealed record DataRequest(string Kind, TaskCompletionSource<byte[]> Reply);

    private static void AddDevice(string[] parts, Request request)
    {
        if (parts[4] is not ("0" or "1") || request.Devices.Count >= MaxDevices)
        {
            return;
        }

        string? id = DecodeField(parts[2]);
        string? name = DecodeField(parts[3]);
        if (id is null || name is null || !request.KnownIds.Add(id))
        {
            return;
        }

        request.Devices.Add(new AudioChoice(id, name));
        if (parts[4] == "1" && request.DefaultId is null)
        {
            request.DefaultId = id;
        }
    }

    private static string EncodeEndpoint(string endpointId)
    {
        if (!IsValidField(endpointId))
        {
            throw new ArgumentException("有効な接続先の再生機器を選んでください。", nameof(endpointId));
        }

        string encoded = Convert.ToBase64String(Utf8.GetBytes(endpointId));
        return encoded.Length + 37 <= MaxLineLength
            ? encoded
            : throw new ArgumentException("接続先の再生機器IDが長すぎます。", nameof(endpointId));
    }

    private static string? DecodeField(string encoded)
    {
        try
        {
            string decoded = Utf8.GetString(Convert.FromBase64String(encoded));
            return IsValidField(decoded) ? decoded : null;
        }
        catch (Exception exception) when (exception is FormatException or DecoderFallbackException)
        {
            return null;
        }
    }

    private static bool IsValidField(string? value) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= MaxFieldLength && !value.Any(char.IsControl);

    private sealed class Request
    {
        internal TaskCompletionSource<RemoteAudioSnapshot> Completion { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal List<AudioChoice> Devices { get; } = [];
        internal HashSet<string> KnownIds { get; } = new(StringComparer.Ordinal);
        internal string? DefaultId { get; set; }
    }
}
