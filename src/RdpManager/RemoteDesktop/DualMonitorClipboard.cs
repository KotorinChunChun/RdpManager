using System.Collections.Specialized;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using RdpManager.Core;
using RdpManager.Windows;

namespace RdpManager.RemoteDesktop;

internal interface IClipboardDataSource
{
    uint Sequence { get; }
    IDataObject? Read();
    Image? ReadDibImage() => null;
    void Write(DataObject data);
    bool SupportsVirtualFiles => false;
    RemoteClipboardFiles.Source? ReadVirtualFiles() => null;
    void WriteVirtual(RemoteClipboardFiles data) => throw new NotSupportedException();
    void ReleaseVirtual(RemoteClipboardFiles data) { }
}

internal sealed class DualMonitorClipboard : IDisposable
{
    private sealed class WindowsClipboard : IClipboardDataSource
    {
        public uint Sequence => GetClipboardSequenceNumber();
        public bool SupportsVirtualFiles => true;
        public RemoteClipboardFiles.Source? ReadVirtualFiles() => RemoteClipboardFiles.ReadClipboardSource();
        public void WriteVirtual(RemoteClipboardFiles data) => data.SetClipboard();
        public void ReleaseVirtual(RemoteClipboardFiles data) => data.ReleaseClipboard();
        public IDataObject? Read() => Clipboard.GetDataObject();
        public Image? ReadDibImage() => Clipboard.GetImage();
        public void Write(DataObject data) => Clipboard.SetDataObject(data, copy: true, retryTimes: 3, retryDelay: 50);

        [DllImport("user32.dll")]
        private static extern uint GetClipboardSequenceNumber();
    }

    internal sealed record TransferProgress(ulong Bytes, ulong Total, string File,
        [property: System.Text.Json.Serialization.JsonPropertyName("to_remote")] bool ToRemote, bool Pending = true, uint Copy = 0, bool Locked = false);
    private sealed record RelayRequest(uint Source, int Index, long Offset, int Count);
    private sealed record OutgoingRelay(uint Id, uint Sequence, RemoteClipboardFiles.Source Source, Func<bool> IsCurrent);
    private sealed record Notice(string Kind, uint Id, uint Offer, string[] Paths, string? Detail,
        TransferProgress? Progress, RemoteClipboardFiles.FileEntry[]? Files, byte[]? Data, RelayRequest? Relay);
    private readonly TimeSpan _noProgressLimit;
    private static readonly TimeSpan FinishedFileLimit = TimeSpan.FromSeconds(5);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    internal static string DefaultRoot { get; } = Path.Combine(Path.GetTempPath(), "RdpManager.Clipboard");
    internal static TimeSpan StaleRetention { get; } = TimeSpan.FromMinutes(30);
    private readonly IClipboardDataSource _local;
    private readonly Func<byte[], bool> _send;
    private readonly bool _ownsDirectory;
    private readonly FileStream? _lease;
    private uint _sequence, _offer, _seenOffer, _nextId, _pendingId;
    private bool _selected, _disposed, _forwardOnActivation;
    private int _generation;
    private string? _retainedDirectory;
    private uint _retainedSequence;
    private TaskCompletionSource<Notice>? _reply, _rangeReply;
    private CancellationTokenSource? _deadline;
    private ulong _lastBytes;
    private uint _rangeId, _outgoingId, _lastOutgoingClipboardId, _startedOutgoingId;
    private uint? _pendingRemoteOffer;
    // Replaced copies that the remote PC was still pasting. They only finish their reads.
    private readonly HashSet<uint> _retired = [];
    private bool _outgoingPending;
    private CancellationTokenSource? _outgoingDeadline;
    private CancellationTokenRegistration _outgoingTimeout;
    private Action? _revokeVirtual;
    private OutgoingRelay? _relay;
    private readonly SemaphoreSlim _virtualReads = new(1);
    internal Func<bool>? AllowClipboard { get; set; }
    private readonly SynchronizationContext? _dispatcher = SynchronizationContext.Current;
    private readonly int _uiThread = Environment.CurrentManagedThreadId;
    internal event Action<TransferProgress?>? ProgressChanged;
    internal event Action<string>? TransferFailed;
    /// <summary>The copy behind the latest failure: a clipboard number of this PC, or an offer of the remote PC.</summary>
    internal (bool ToRemote, uint Copy) FailedCopy { get; private set; }
    internal bool IsReadingRemoteFile => _rangeId != 0;
    // Request number to the clipboard number of this PC that it sent.
    private readonly Dictionary<uint, uint> _sentCopies = [];
    internal bool CanCancel => _pendingId != 0 || _rangeId != 0 || _outgoingId != 0 || _revokeVirtual is not null;
    internal string DirectoryPath { get; }
    internal ClipboardMode Mode { get; private set; }
    internal bool Ready { get; private set; }
    internal uint RemoteOffer => _offer;
    internal bool HasRemoteContent { get; private set; }
    internal event Action? ReadyChanged;

    internal DualMonitorClipboard(ClipboardMode mode, Func<byte[], bool> send, IClipboardDataSource? local = null,
        string? directory = null, TimeSpan? noProgressLimit = null)
    {
        Mode = mode;
        _noProgressLimit = noProgressLimit ?? TimeSpan.FromSeconds(90);
        _send = send;
        _local = local ?? new WindowsClipboard();
        if (directory is null)
        {
            _ownsDirectory = true;
            LocalDirectorySecurity.EnsureUserDirectory(DefaultRoot);
            DirectoryPath = LocalDirectorySecurity.EnsureUserDirectory(Path.Combine(DefaultRoot, Guid.NewGuid().ToString("N")));
            _lease = new FileStream(Path.Combine(DirectoryPath, ".lease"), FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
        }
        else
        {
            DirectoryPath = Path.GetFullPath(directory);
            CapturePathSafety.EnsureNoReparsePoint(DirectoryPath);
            Directory.CreateDirectory(DirectoryPath);
            CapturePathSafety.EnsureNoReparsePoint(DirectoryPath);
        }
        _sequence = _local.Sequence;
    }

    internal void Receive(ReadOnlySpan<byte> packet)
    {
        Notice? message = JsonSerializer.Deserialize<Notice>(packet, Json);
        if (message is null || _disposed)
            return;
        if (message.Kind == "relay" && message.Relay is { } relay)
        {
            _ = RelayFileAsync(message.Id, relay);
            return;
        }
        if (message.Kind == "ready")
        {
            Ready = true;
            ReadyChanged?.Invoke();
        }
        else if (message.Kind is "offer" or "emptyOffer")
        {
            _offer = message.Offer;
            HasRemoteContent = message.Kind == "offer";
        }
        if (message.Id != 0 && message.Id == _rangeId && message.Kind is "range" or "rangeFailed")
        {
            _rangeReply?.TrySetResult(message);
            return;
        }
        if (message.Kind == "progress" && message.Progress is { } progress)
        {
            if (message.Id != 0 && message.Id == _pendingId && progress.Bytes > _lastBytes)
            {
                _lastBytes = progress.Bytes;
                _deadline?.CancelAfter(_noProgressLimit);
                ProgressChanged?.Invoke(progress with { Copy = progress.ToRemote ? SentCopy(message.Id) : _offer });
            }
            else if (progress.ToRemote && message.Id != 0 && TrackOutgoing(message.Id))
            {
                if (AllowClipboard?.Invoke() == false)
                {
                    CancelTransfer();
                    return;
                }
                if (!_retired.Contains(message.Id)) _startedOutgoingId = message.Id;
                RenewOutgoingDeadline(message.Id, progress.Pending);
                ProgressChanged?.Invoke(progress with { Copy = SentCopy(message.Id) });
            }
            return;
        }
        if (message.Id != 0 && message.Kind is "sendFailed" or "provided" && message.Id != _pendingId)
        {
            if (message.Id == _startedOutgoingId) _startedOutgoingId = 0;
            bool known = _retired.Remove(message.Id) || message.Id == _lastOutgoingClipboardId;
            if (message.Id == _outgoingId) ClearOutgoing(message.Detail);
            else if (known && message.Detail is { } detail) ReportFailure(detail, true, SentCopy(message.Id));
            return;
        }
        if (message.Id != 0 && message.Id == _pendingId)
            _reply?.TrySetResult(message);
    }

    internal void SetMode(ClipboardMode mode)
    {
        Mode = mode;
        Reset();
    }

    internal void Activate()
    {
        Reset(preserveVirtual: true);
        _forwardOnActivation = true;
    }

    internal void Deactivate() => Reset(preserveVirtual: true);

    internal async Task DeactivateForHandoffAsync(Func<bool> destinationCurrent)
    {
        uint sequence = _local.Sequence;
        uint offer = _offer;
        bool unread = Ready && HasRemoteContent && (Mode is ClipboardMode.AutomaticText or ClipboardMode.AutomaticAll) &&
            (offer != _seenOffer || _pendingRemoteOffer == offer) && sequence == _sequence;
        Deactivate();
        int generation = _generation;
        if (!unread) return;

        bool Current() => !_disposed && generation == _generation && _offer == offer &&
            _local.Sequence == sequence && destinationCurrent() && AllowClipboard?.Invoke() != false;
        // Allow an already-published format list to finish before the target sends its copy.
        // This bounded wait is for metadata only; file contents stay on demand.
        for (int attempt = 0; attempt < 4 && Current(); attempt++)
        {
            if (_reply is null && _rangeId == 0)
            {
                try
                {
                    await TransferCoreAsync(false, Current, automatic: true, timeout: TimeSpan.FromMilliseconds(350));
                    return;
                }
                catch (InvalidOperationException) { }
                catch (Exception ex) when (ex is IOException or ExternalException or ArgumentException) { return; }
            }
            await Task.Delay(50);
        }
    }

    internal void Reset() => Reset(preserveVirtual: false);

    private void Reset(bool preserveVirtual)
    {
        _generation++;
        _forwardOnActivation = false;
        _selected = false;
        _sequence = _local.Sequence;
        _seenOffer = _offer;
        CancelTransfer(preserveVirtual, preserveOutgoing: preserveVirtual);
    }

    internal void CancelTransfer() => CancelTransfer(preserveVirtual: false, preserveOutgoing: false);

    private void CancelTransfer(bool preserveVirtual, bool preserveOutgoing)
    {
        preserveOutgoing &= AllowClipboard?.Invoke() != false;
        if (_pendingId != 0)
        {
            Send("cancel", _pendingId);
            _reply?.TrySetCanceled();
        }
        if (!preserveVirtual && _rangeId != 0)
        {
            Send("cancel", _rangeId);
            _rangeReply?.TrySetCanceled();
        }
        // A relayed file belongs to another connection's copy and always ends with it.
        // Files of this PC stay readable for a paste that has already started.
        uint relayed = _relay?.Id ?? 0;
        bool active = preserveOutgoing && _outgoingDeadline is not null && _outgoingId != relayed;
        if (preserveOutgoing && _startedOutgoingId != 0 && _startedOutgoingId != relayed) _retired.Add(_startedOutgoingId);
        _startedOutgoingId = 0;
        foreach (uint id in new[] { _lastOutgoingClipboardId, _outgoingId, relayed }.Distinct().Where(id => id != 0))
            Send(preserveOutgoing && id != relayed ? "retire" : "cancel", id);
        if (!preserveOutgoing)
        {
            foreach (uint id in _retired) Send("cancel", id);
            _retired.Clear();
        }
        _lastOutgoingClipboardId = 0;
        _relay = null;
        if (!active) ClearOutgoing();
        if (!preserveVirtual)
        {
            _revokeVirtual?.Invoke();
            _revokeVirtual = null;
        }
    }

    private uint SentCopy(uint id) => _sentCopies.GetValueOrDefault(id);

    private void ReportFailure(string reason, bool toRemote, uint copy)
    {
        FailedCopy = (toRemote, copy);
        TransferFailed?.Invoke(reason);
    }

    private void ClearOutgoing(string? error = null)
    {
        uint copy = SentCopy(_outgoingId);
        _outgoingId = 0;
        _outgoingTimeout.Dispose();
        _outgoingDeadline?.Dispose();
        _outgoingDeadline = null;
        ProgressChanged?.Invoke(null);
        if (error is not null) ReportFailure(error, true, copy);
    }

    internal async Task TickAsync(Func<bool> isCurrent)
    {
        if (!Ready || Mode is not (ClipboardMode.AutomaticText or ClipboardMode.AutomaticAll) || !isCurrent())
        {
            if (_selected) Deactivate();
            return;
        }
        uint sequence = _local.Sequence;
        ReleaseUnusedFiles(sequence);
        _selected = true;
        if ((_reply is not null || _rangeId != 0) && (sequence == _sequence || _forwardOnActivation))
            return;
        if (sequence != _sequence || _forwardOnActivation)
        {
            if (_reply is not null || _rangeId != 0)
            {
                CancelTransfer(preserveVirtual: false, preserveOutgoing: true);
                return;
            }
            _forwardOnActivation = false;
            CancelTransfer(preserveVirtual: true, preserveOutgoing: true);
            _sequence = sequence;
            if (_local.Sequence == sequence)
                await TransferCoreAsync(toRemote: true, isCurrent, automatic: true);
            else
                _sequence = _local.Sequence;
        }
        else if (_seenOffer != _offer)
        {
            _seenOffer = _offer;
            if (HasRemoteContent)
                await TransferCoreAsync(toRemote: false, isCurrent, automatic: true);
        }
    }

    internal Task<bool> TransferAsync(bool toRemote, Func<bool> isCurrent) =>
        TransferCoreAsync(toRemote, isCurrent, automatic: false);

    private async Task<bool> TransferCoreAsync(bool toRemote, Func<bool> isCurrent, bool automatic, TimeSpan? timeout = null)
    {
        uint copy = toRemote ? _local.Sequence : _offer;
        try { return await RunTransferAsync(toRemote, isCurrent, automatic, timeout); }
        catch
        {
            FailedCopy = (toRemote, copy);
            throw;
        }
    }

    private async Task<bool> RunTransferAsync(bool toRemote, Func<bool> isCurrent, bool automatic, TimeSpan? timeout)
    {
        if (!Ready || !isCurrent() || Mode == ClipboardMode.Off)
            throw new InvalidOperationException("接続先でクリップボードを使用できません。");
        if (_reply is not null)
            throw new InvalidOperationException("クリップボードを同期中です。");
        bool textOnly = Mode is ClipboardMode.ManualText or ClipboardMode.AutomaticText;
        int generation = _generation;
        uint localSequence = _local.Sequence;
        uint remoteOffer = _offer;
        uint id = ++_nextId;
        string? temporary = null;
        bool sendingFiles = false;
        _lastBytes = 0;
        using var deadline = new CancellationTokenSource(timeout ?? _noProgressLimit);
        _deadline = deadline;
        try
        {
            var reply = _reply = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _pendingId = id;
            if (toRemote)
            {
                var (kind, paths, virtualSource) = ReadLocal(id, textOnly);
                if (kind is "text" or "image")
                    temporary = paths[0];
                if (kind.Length == 0)
                {
                    if (automatic) return false;
                    throw new InvalidOperationException("手元に同期できるテキスト・画像・ファイルがありません。");
                }
                if (!isCurrent() || _local.Sequence != localSequence)
                    return false;
                sendingFiles = kind is "files" or "virtual";
                if (_relay is { } oldRelay && oldRelay.Id != id)
                    Send("cancel", oldRelay.Id);
                _relay = virtualSource is null ? null : new(id, localSequence, virtualSource, isCurrent);
                if (!Send("push", id, kind, paths, textOnly, files: virtualSource?.Files))
                    throw new IOException("接続先へ同期要求を送れませんでした。");
                _lastOutgoingClipboardId = id;
                _sentCopies[id] = localSequence;
                foreach (uint old in _sentCopies.Keys.Where(old => old + 64 < id).ToArray()) _sentCopies.Remove(old);
            }
            else
            {
                _pendingRemoteOffer = remoteOffer;
                if (!Send("pull", id, textOnly: textOnly, delayed: automatic && _local.SupportsVirtualFiles))
                    throw new IOException("接続先へ同期要求を送れませんでした。");
            }

            Notice result = await reply.Task.WaitAsync(deadline.Token);
            if (!isCurrent() || _disposed || generation != _generation)
                return false;
            if (result.Kind == "sent" && toRemote)
            {
                if (sendingFiles) WatchOutgoing(id);
                return true;
            }
            if (!toRemote && result.Kind == "virtual" && result.Files is { } files)
            {
                if (textOnly || _local.Sequence != localSequence || result.Offer != _offer || remoteOffer != _offer)
                    return false;
                PublishVirtualFiles(files, remoteOffer);
                return true;
            }
            if (!toRemote && result.Kind is ("text" or "image" or "files"))
            {
                if (_local.Sequence != localSequence || result.Offer != _offer || remoteOffer != _offer)
                    return false;
                _revokeVirtual?.Invoke();
                _revokeVirtual = null;
                if (!Apply(result, textOnly)) return false;
                _sequence = _local.Sequence;
                return true;
            }
            if (automatic && result.Kind == "noOffer")
                return false;
            throw new InvalidOperationException(result.Detail ?? (result.Kind switch
            {
                "noOffer" => "接続先に同期できる形式がありません。",
                "busy" => "接続先のクリップボードが処理中です。",
                "unavailable" => "接続先でクリップボードの転送を利用できません。",
                "sendFailed" => "接続先で形式が許可されていないか、ファイルを読み取れません。",
                _ => "接続先の内容を取得できませんでした。"
            }));
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        {
            Send("cancel", id);
            throw new IOException(_lastBytes == 0 ? "クリップボードの応答が90秒ありませんでした。"
                : "ファイル転送が90秒間進まなかったため中止しました。");
        }
        catch (OperationCanceledException) { return false; }
        finally
        {
            _pendingId = 0;
            _pendingRemoteOffer = null;
            _reply = null;
            _deadline = null;
            if (_relay is { } pending && pending.Id == id && _outgoingId != id)
                _relay = null;
            if (!sendingFiles && _outgoingDeadline is null) ProgressChanged?.Invoke(null);
            if (temporary is not null)
                File.Delete(temporary);
        }
    }

    private (string Kind, string[] Paths, RemoteClipboardFiles.Source? Files) ReadLocal(uint id, bool textOnly)
    {
        IDataObject? data = _local.Read();
        if (!textOnly && data?.GetData(DataFormats.FileDrop) is string[] { Length: > 0 } files)
            return ("files", files, null);
        if (!textOnly && _local.ReadVirtualFiles() is { } virtualFiles)
            return ("virtual", [], virtualFiles);
        // ActiveX can publish CF_DIB without exposing Bitmap through IDataObject.
        var bitmap = textOnly ? null : data?.GetData(DataFormats.Bitmap) as Image;
        using var converted = !textOnly && bitmap is null && data?.GetDataPresent(DataFormats.Dib, false) == true
            ? _local.ReadDibImage() : null;
        if ((bitmap ?? converted) is Image image)
        {
            string path = Path.Combine(DirectoryPath, $"image-{id}.png");
            image.Save(path, ImageFormat.Png);
            return ("image", [path], null);
        }
        if (data?.GetData(DataFormats.UnicodeText) is string { Length: > 0 } text)
        {
            string path = Path.Combine(DirectoryPath, $"text-{id}.txt");
            if (Encoding.UTF8.GetByteCount(text) > 1024 * 1024)
                throw new IOException("同期するテキストが大きすぎます。");
            File.WriteAllText(path, text);
            return ("text", [path], null);
        }
        return ("", [], null);
    }

    private bool Apply(Notice result, bool textOnly)
    {
        string receivedDirectory = Path.Join(Path.GetFullPath(DirectoryPath), $"received-{result.Id}");
        string root = receivedDirectory + Path.DirectorySeparatorChar;
        if (result.Paths.Length is 0 or > 16384 || result.Paths.Any(path =>
            !Path.GetFullPath(path).StartsWith(root, StringComparison.OrdinalIgnoreCase) ||
            (!File.Exists(path) && !(result.Kind == "files" && Directory.Exists(path))) ||
            (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0))
            throw new IOException("受信したクリップボードのファイルを確認できません。");
        var data = new DataObject();
        switch (result.Kind)
        {
            case "text":
                try
                {
                    string text = File.ReadAllText(result.Paths.Single());
                    if (text.Length == 0) return false;
                    data.SetText(text, TextDataFormat.UnicodeText);
                    _local.Write(data);
                }
                finally { TryDeleteDirectory(receivedDirectory); }
                break;
            case "image" when !textOnly:
                try
                {
                    using (var file = new Bitmap(result.Paths.Single()))
                    using (var image = new Bitmap(file))
                    {
                        data.SetImage(image);
                        _local.Write(data);
                    }
                }
                finally { TryDeleteDirectory(receivedDirectory); }
                break;
            case "files" when !textOnly:
                var paths = new StringCollection();
                paths.AddRange(result.Paths);
                data.SetFileDropList(paths);
                _local.Write(data);
                ReleaseUnusedFiles(_local.Sequence);
                _retainedDirectory = receivedDirectory;
                _retainedSequence = _local.Sequence;
                break;
            default: return false;
        }
        return true;
    }

    private bool Send(string action, uint id, string kind = "", string[]? paths = null, bool textOnly = false,
        bool delayed = false, uint offer = 0, int index = 0, long offset = 0, int count = 0,
        RemoteClipboardFiles.FileEntry[]? files = null, byte[]? data = null) =>
        !_disposed && _send(JsonSerializer.SerializeToUtf8Bytes(new
        { action, id, kind, paths = paths ?? [], text_only = textOnly, delayed, offer, index, offset, count,
            files = files?.Select(file => new { name = file.Name, size = file.Size, directory = file.Directory }).ToArray() ?? [], data }));

    private async Task RelayFileAsync(uint id, RelayRequest request)
    {
        var active = _relay;
        byte[]? result = null;
        bool Current() => active is not null && ReferenceEquals(active, _relay) && !_disposed && active.IsCurrent() &&
            AllowClipboard?.Invoke() != false && active.Sequence == _local.Sequence;
        try
        {
            if (active is not null && active.Id == request.Source && Current() &&
                (uint)request.Index < active.Source.Files.Length && request.Count is > 0 and <= 1024 * 1024 &&
                request.Offset >= 0 && (ulong)request.Offset <= active.Source.Files[request.Index].Size &&
                (ulong)request.Count <= active.Source.Files[request.Index].Size - (ulong)request.Offset)
            {
                var bytes = new byte[request.Count];
                int written = 0;
                while (written < bytes.Length && Current())
                {
                    int count = Math.Min(256 * 1024, bytes.Length - written);
                    byte[] part = await active.Source.ReadAsync(request.Index, request.Offset + written, count);
                    if (part.Length != count) break;
                    part.CopyTo(bytes, written);
                    written += count;
                }
                if (written == bytes.Length && Current()) result = bytes;
            }
        }
        catch (Exception error) when (error is IOException or ExternalException or InvalidOperationException or TimeoutException or
            ArgumentException or OperationCanceledException) { }
        Send("relay-range", id, data: result);
    }

    private void PublishVirtualFiles(RemoteClipboardFiles.FileEntry[] files, uint offer)
    {
        uint generation = 0;
        bool revoked = false;
        ulong total = files.Aggregate(0UL, (sum, file) => checked(sum + file.Size));
        var ranges = files.Select(_ => new List<(long Start, long End)>()).ToArray();
        ulong completed = 0;
        long? lastProgress = null;
        var data = new RemoteClipboardFiles(files, (index, offset, count) => WaitForOleRange(ReadRange(index, offset, count)),
            ValidateSequence, ReadRange);
        _local.WriteVirtual(data);
        _revokeVirtual?.Invoke();
        _revokeVirtual = () =>
        {
            revoked = true;
            _local.ReleaseVirtual(data);
        };
        generation = _sequence = _local.Sequence;
        ReleaseUnusedFiles(generation);

        void ValidateSequence()
        {
            if (_disposed || revoked || generation != _local.Sequence || AllowClipboard?.Invoke() == false)
                throw new IOException("クリップボードが切り替わったためファイル転送を中止しました。");
        }

        Task<byte[]> ReadRange(int index, long offset, int count)
        {
            ValidateSequence();
            return AsyncRange();

            async Task<byte[]> AsyncRange()
            {
                if (Environment.CurrentManagedThreadId == _uiThread)
                    return await ReadOnUi();
                var reply = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
                if (_dispatcher is null) throw new InvalidOperationException("ファイル転送を開始できません。");
                _dispatcher.Post(async _ =>
                {
                    try { reply.TrySetResult(await ReadOnUi()); }
                    catch (Exception ex) { reply.TrySetException(ex); }
                }, null);
                return await reply.Task.ConfigureAwait(false);
            }

            async Task<byte[]> ReadOnUi()
            {
                ValidateSequence();
                await _virtualReads.WaitAsync();
                try
                {
                    ValidateSequence();
                    if (_offer != offer || _rangeReply is not null)
                        throw new IOException("接続先のファイル一覧が失効したか、別の転送が進行中です。");
                    var reply = _rangeReply = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    uint id = _rangeId = ++_nextId;
                    try
                    {
                        if (!Send("range", id, offer: offer, index: index, offset: offset, count: count))
                            throw new IOException("ファイルの読み取りを要求できませんでした。");
                        long now = Environment.TickCount64;
                        if (lastProgress is null || completed == total)
                            lastProgress = now;
                        TimeSpan remaining = _noProgressLimit - TimeSpan.FromMilliseconds(now - lastProgress.Value);
                        if (remaining <= TimeSpan.Zero) throw new TimeoutException();
                        Notice result = await reply.Task.WaitAsync(remaining);
                        ValidateSequence();
                        byte[] bytes = result.Data is { Length: > 0 } data && data.Length <= count ? data :
                            throw new IOException(result.Detail ?? "接続先から範囲内のデータを取得できませんでした。");
                        ulong added = AddRange(ranges[index], offset, bytes.Length);
                        if (added > 0)
                        {
                            completed += added;
                            lastProgress = Environment.TickCount64;
                            ProgressChanged?.Invoke(completed == total ? null : new(completed, total, files[index].Name, false, Copy: offer));
                        }
                        return bytes;
                    }
                    catch (TimeoutException)
                    {
                        Send("cancel", id);
                        revoked = true;
                        ReportFailure("ファイル転送が90秒間進まなかったため中止しました。", false, offer);
                        throw;
                    }
                    catch (IOException ex)
                    {
                        ReportFailure(ex.Message, false, offer);
                        throw;
                    }
                    finally
                    {
                        _rangeId = 0;
                        _rangeReply = null;
                    }
                }
                finally { _virtualReads.Release(); }
            }
        }
    }

    internal static ulong AddRange(List<(long Start, long End)> ranges, long start, int count)
    {
        long originalEnd = start + count;
        long mergedStart = start, end = originalEnd;
        ulong added = (ulong)count;
        for (int index = ranges.Count - 1; index >= 0; index--)
        {
            (long left, long right) = ranges[index];
            if (left > end || right < mergedStart) continue;
            long overlap = Math.Min(right, originalEnd) - Math.Max(left, start);
            if (overlap > 0) added -= (ulong)overlap;
            ranges.RemoveAt(index);
            mergedStart = Math.Min(mergedStart, left);
            end = Math.Max(end, right);
        }
        ranges.Add((mergedStart, end));
        return added;
    }

    private static byte[] WaitForOleRange(Task<byte[]> requested)
    {
        if (!requested.IsCompleted && Thread.CurrentThread.GetApartmentState() == ApartmentState.STA)
        {
            WaitHandle handle = ((IAsyncResult)requested).AsyncWaitHandle;
            int result = CoWaitForMultipleHandles(0x18, 95_000, 1, [handle.SafeWaitHandle.DangerousGetHandle()], out _);
            GC.KeepAlive(handle);
            if (result != 0 && !requested.IsCompleted)
                throw new IOException("貼り付け先がファイルの応答を待てませんでした。");
        }
        return requested.WaitAsync(TimeSpan.FromSeconds(95)).GetAwaiter().GetResult();
    }

    [DllImport("ole32.dll")]
    private static extern int CoWaitForMultipleHandles(uint flags, uint timeout, uint count, nint[] handles, out uint index);

    private void WatchOutgoing(uint id)
    {
        // Until the first range request the remote clipboard only contains an offer.
        // Keep showing an earlier paste until this copy is read.
        if (_outgoingDeadline is not null)
        {
            _retired.Add(_outgoingId);
            return;
        }
        ClearOutgoing();
        _outgoingId = id;
    }

    private bool TrackOutgoing(uint id)
    {
        if (id == _outgoingId) return true;
        if (id != _lastOutgoingClipboardId && (!_retired.Contains(id) || _outgoingDeadline is not null)) return false;
        ClearOutgoing();
        _outgoingId = id;
        return true;
    }

    private void RenewOutgoingDeadline(uint id, bool pending)
    {
        _outgoingPending = pending;
        if (_outgoingDeadline is { IsCancellationRequested: true })
        {
            // This progress arrived before the queued expiry was handled, so the transfer is alive.
            _outgoingTimeout.Dispose();
            _outgoingDeadline.Dispose();
            _outgoingDeadline = null;
        }
        if (_outgoingDeadline is null)
        {
            var deadline = _outgoingDeadline = new CancellationTokenSource();
            _outgoingTimeout = deadline.Token.Register(() => _dispatcher?.Post(_ =>
            {
                if (_outgoingId != id || _outgoingDeadline != deadline) return;
                if (!_outgoingPending)
                {
                    // Every started file is complete. The rest may be pasted later, or not at all.
                    ClearOutgoing();
                    return;
                }
                _retired.Remove(id);
                if (_startedOutgoingId == id) _startedOutgoingId = 0;
                Send("cancel", id);
                ClearOutgoing("ファイル転送が90秒間進まなかったため中止しました。");
            }, null));
        }
        _outgoingDeadline.CancelAfter(pending || _noProgressLimit < FinishedFileLimit ? _noProgressLimit : FinishedFileLimit);
    }

    private void ReleaseUnusedFiles(uint sequence)
    {
        if (_retainedDirectory is null || _retainedSequence == sequence) return;
        TryDeleteDirectory(_retainedDirectory);
        _retainedDirectory = null;
    }

    internal static void CleanStale(TimeSpan? maxAge = null)
    {
        try
        {
            if (!Directory.Exists(DefaultRoot)) return;
            CapturePathSafety.EnsureNoReparsePoint(DefaultRoot);
            DateTime cutoff = DateTime.UtcNow - (maxAge ?? StaleRetention);
            foreach (string entry in Directory.EnumerateDirectories(DefaultRoot))
            {
                string name = Path.GetFileName(entry);
                if (!Guid.TryParseExact(name, "N", out _)) continue;
                if ((File.GetAttributes(entry) & FileAttributes.ReparsePoint) != 0) continue;
                if (Directory.GetLastWriteTimeUtc(entry) < cutoff && IsUnused(entry))
                    TryDeleteDirectory(entry);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static bool IsUnused(string directory)
    {
        try
        {
            using var lease = new FileStream(Path.Combine(directory, ".lease"), FileMode.Open, FileAccess.Read,
                FileShare.None);
            return true;
        }
        catch (FileNotFoundException) { return true; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) == 0)
                Directory.Delete(path, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    public void Dispose()
    {
        Reset();
        _disposed = true;
        Ready = false;
        if (_retainedDirectory is not null)
            TryDeleteDirectory(_retainedDirectory);
        _lease?.Dispose();
        if (_ownsDirectory)
            TryDeleteDirectory(DirectoryPath);
    }
}
