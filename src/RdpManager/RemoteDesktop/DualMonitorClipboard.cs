using System.Collections.Specialized;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using RdpManager.Core;

namespace RdpManager.RemoteDesktop;

internal interface IClipboardDataSource
{
    uint Sequence { get; }
    IDataObject? Read();
    void Write(DataObject data);
}

internal sealed class DualMonitorClipboard : IDisposable
{
    private sealed class WindowsClipboard : IClipboardDataSource
    {
        public uint Sequence => GetClipboardSequenceNumber();
        public IDataObject? Read() => Clipboard.GetDataObject();
        public void Write(DataObject data) => Clipboard.SetDataObject(data, copy: true, retryTimes: 3, retryDelay: 50);

        [DllImport("user32.dll")]
        private static extern uint GetClipboardSequenceNumber();
    }

    private sealed record Notice(string Kind, uint Id, uint Offer, string[] Paths);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly IClipboardDataSource _local;
    private readonly Func<byte[], bool> _send;
    private uint _sequence, _offer, _seenOffer, _nextId, _pendingId;
    private bool _selected, _disposed;
    private TaskCompletionSource<Notice>? _reply;
    internal string DirectoryPath { get; }
    internal ClipboardMode Mode { get; private set; }
    internal bool Ready { get; private set; }
    internal uint RemoteOffer => _offer;
    internal event Action? ReadyChanged;

    internal DualMonitorClipboard(ClipboardMode mode, Func<byte[], bool> send, IClipboardDataSource? local = null,
        string? directory = null)
    {
        Mode = mode;
        _send = send;
        _local = local ?? new WindowsClipboard();
        DirectoryPath = directory ?? Path.Combine(Path.GetTempPath(), "RdpManager.Clipboard", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(DirectoryPath);
        _sequence = _local.Sequence;
    }

    internal void Receive(ReadOnlySpan<byte> packet)
    {
        Notice? message = JsonSerializer.Deserialize<Notice>(packet, Json);
        if (message is null || _disposed)
            return;
        if (message.Kind == "ready")
        {
            Ready = true;
            ReadyChanged?.Invoke();
        }
        else
            _offer = message.Offer;
        if (message.Id != 0 && message.Id == _pendingId)
            _reply?.TrySetResult(message);
    }

    internal void SetMode(ClipboardMode mode)
    {
        Mode = mode;
        Reset();
    }

    internal void Reset()
    {
        _selected = false;
        _sequence = _local.Sequence;
        _seenOffer = _offer;
        if (_pendingId == 0)
            return;
        Send("cancel", _pendingId);
        _reply?.TrySetCanceled();
    }

    internal async Task TickAsync(Func<bool> isCurrent)
    {
        if (!Ready || Mode is not (ClipboardMode.AutomaticText or ClipboardMode.AutomaticAll) || !isCurrent())
        {
            if (_selected) Reset();
            return;
        }
        if (_reply is not null)
            return;

        uint sequence = _local.Sequence;
        _selected = true;
        if (sequence != _sequence)
        {
            _sequence = sequence;
            await TransferCoreAsync(toRemote: true, isCurrent, automatic: true);
        }
        else if (_seenOffer != _offer)
        {
            _seenOffer = _offer;
            await TransferCoreAsync(toRemote: false, isCurrent, automatic: true);
        }
    }

    internal Task<bool> TransferAsync(bool toRemote, Func<bool> isCurrent) =>
        TransferCoreAsync(toRemote, isCurrent, automatic: false);

    private async Task<bool> TransferCoreAsync(bool toRemote, Func<bool> isCurrent, bool automatic)
    {
        if (!Ready || !isCurrent() || Mode == ClipboardMode.Off)
            throw new InvalidOperationException("接続先でクリップボードを使用できません。");
        if (_reply is not null)
            throw new InvalidOperationException("クリップボードを同期中です。");
        bool textOnly = Mode is ClipboardMode.ManualText or ClipboardMode.AutomaticText;
        uint localSequence = _local.Sequence;
        uint remoteOffer = _offer;
        uint id = ++_nextId;
        string? temporary = null;
        try
        {
            var reply = _reply = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _pendingId = id;
            if (toRemote)
            {
                var (kind, paths) = ReadLocal(id, textOnly);
                if (kind is "text" or "image")
                    temporary = paths[0];
                if (kind.Length == 0)
                {
                    if (automatic) return false;
                    throw new InvalidOperationException("手元に同期できるテキスト・画像・ファイルがありません。");
                }
                if (!isCurrent() || _local.Sequence != localSequence)
                    return false;
                if (!Send("push", id, kind, paths, textOnly))
                    throw new IOException("接続先へ同期要求を送れませんでした。");
            }
            else if (!Send("pull", id, textOnly: textOnly))
                throw new IOException("接続先へ同期要求を送れませんでした。");

            Notice result = await reply.Task.WaitAsync(TimeSpan.FromSeconds(90));
            if (!isCurrent() || _disposed)
                return false;
            if (result.Kind == "sent" && toRemote)
                return true;
            if (!toRemote && result.Kind is ("text" or "image" or "files"))
            {
                if (_local.Sequence != localSequence || result.Offer != _offer || remoteOffer != _offer)
                    return false;
                Apply(result, textOnly);
                _sequence = _local.Sequence;
                return true;
            }
            if (automatic && result.Kind == "noOffer")
                return false;
            throw new InvalidOperationException(result.Kind switch
            {
                "noOffer" => "接続先に同期できる形式がありません。",
                "busy" => "接続先のクリップボードが処理中です。",
                "unavailable" => "接続先でクリップボードの転送を利用できません。",
                "sendFailed" => "接続先で形式が許可されていないか、ファイルを読み取れません。",
                _ => "接続先の内容を取得できませんでした。"
            });
        }
        catch (OperationCanceledException) { return false; }
        catch (TimeoutException)
        {
            Send("cancel", id);
            throw new IOException("クリップボードの同期がタイムアウトしました。");
        }
        finally
        {
            _pendingId = 0;
            _reply = null;
            if (temporary is not null)
                File.Delete(temporary);
        }
    }

    private (string Kind, string[] Paths) ReadLocal(uint id, bool textOnly)
    {
        IDataObject? data = _local.Read();
        if (!textOnly && data?.GetData(DataFormats.FileDrop) is string[] { Length: > 0 } files)
            return ("files", files);
        if (!textOnly && data?.GetData(DataFormats.Bitmap) is Image image)
        {
            string path = Path.Combine(DirectoryPath, $"image-{id}.png");
            image.Save(path, ImageFormat.Png);
            return ("image", [path]);
        }
        if (data?.GetData(DataFormats.UnicodeText) is string { Length: > 0 } text)
        {
            string path = Path.Combine(DirectoryPath, $"text-{id}.txt");
            if (Encoding.UTF8.GetByteCount(text) > 1024 * 1024)
                throw new IOException("同期するテキストが大きすぎます。");
            File.WriteAllText(path, text);
            return ("text", [path]);
        }
        return ("", []);
    }

    private void Apply(Notice result, bool textOnly)
    {
        string root = Path.Join(Path.GetFullPath(DirectoryPath), $"received-{result.Id}") + Path.DirectorySeparatorChar;
        if (result.Paths.Length is 0 or > 32 || result.Paths.Any(path =>
            !Path.GetFullPath(path).StartsWith(root, StringComparison.OrdinalIgnoreCase) || !File.Exists(path)))
            throw new IOException("受信したクリップボードのファイルを確認できません。");
        var data = new DataObject();
        switch (result.Kind)
        {
            case "text":
                data.SetText(File.ReadAllText(result.Paths.Single()), TextDataFormat.UnicodeText);
                _local.Write(data);
                break;
            case "image" when !textOnly:
                using (var file = new Bitmap(result.Paths.Single()))
                using (var image = new Bitmap(file))
                {
                    data.SetImage(image);
                    _local.Write(data);
                }
                break;
            case "files" when !textOnly:
                var paths = new StringCollection();
                paths.AddRange(result.Paths);
                data.SetFileDropList(paths);
                _local.Write(data);
                break;
        }
    }

    private bool Send(string action, uint id, string kind = "", string[]? paths = null, bool textOnly = false) =>
        !_disposed && _send(JsonSerializer.SerializeToUtf8Bytes(new { action, id, kind, paths = paths ?? [], text_only = textOnly }));

    public void Dispose()
    {
        Reset();
        _disposed = true;
        Ready = false;
    }
}
