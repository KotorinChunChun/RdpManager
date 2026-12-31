using System.Buffers.Binary;
using System.Net.Security;
using System.Threading.Channels;

namespace RdpManager.Sharing;

internal enum LanPermission : byte { Denied, View, Control }
internal enum LanEvent : byte { Ping, Release, Move, Down, Up, Wheel, HorizontalWheel, KeyDown, KeyUp }

internal readonly record struct LanInput(LanEvent Kind, int Value = 0, ushort X = 0, ushort Y = 0)
{
    internal bool Valid => Kind switch
    {
        LanEvent.Ping or LanEvent.Release or LanEvent.Move => Value == 0,
        LanEvent.Down or LanEvent.Up => Value is >= 0 and <= 2,
        LanEvent.Wheel or LanEvent.HorizontalWheel => Value is >= -1200 and <= 1200 and not 0,
        LanEvent.KeyDown or LanEvent.KeyUp => Value is >= 1 and <= 0x7f or >= 0xe001 and <= 0xe07f,
        _ => false
    };
}

// The authenticated stream is duplex. Only the sharing PC may send pictures or change access.
// Input is bound to the grant observed in the viewer; revoking and regranting invalidates queued input.
internal sealed class LanSession(SslStream stream) : IDisposable
{
    internal const int MaxJpeg = 8 * 1024 * 1024;
    private const int CommandLength = 13;
    private readonly Channel<byte[]> _outgoing = Channel.CreateBounded<byte[]>(96);
    private int _revision;
    private bool _stopped;

    internal bool CanControl => !_stopped && _revision > 0;
    internal event Action? ReleaseInput;

    internal void Grant(bool control)
    {
        if (_stopped) return;
        int next;
        do next = System.Security.Cryptography.RandomNumberGenerator.GetInt32(1, int.MaxValue);
        while (next == Math.Abs(_revision));
        _revision = control ? next : -next;
        ReleaseInput?.Invoke();
    }

    internal async Task PublishAsync(Task<LanPermission> approval, Func<CancellationToken, Task<byte[]>> capture,
        Action<LanInput> apply, CancellationToken cancel)
    {
        // No capture or input before the sharing user approves. Lack of an answer is a refusal.
        LanPermission permission = await WaitForPermissionAsync(approval, cancel);
        cancel.ThrowIfCancellationRequested();
        await stream.WriteAsync(new byte[] { (byte)permission }, cancel);
        if (permission == LanPermission.Denied) return;
        Grant(permission == LanPermission.Control);
        await DuplexAsync(SendPictures, ReceiveInput, cancel);

        async Task SendPictures(CancellationToken active)
        {
            byte[] header = new byte[8];
            byte[]? lastFrame = null;
            int lastGrant = 0;
            long lastSend = 0;
            while (true)
            {
                active.ThrowIfCancellationRequested();
                byte[] image = await capture(active);
                active.ThrowIfCancellationRequested();
                if (image.Length is < 1 or > MaxJpeg) throw new InvalidDataException("共有映像のサイズが上限を超えました。");
                // Suppress identical desktop frames, but send permission changes immediately and
                // keep the viewer's timeout independent of whether the desktop is changing.
                long now = Environment.TickCount64;
                if (lastGrant == _revision && now - lastSend < 2500 &&
                    lastFrame is not null && lastFrame.AsSpan().SequenceEqual(image))
                {
                    await Task.Delay(100, active);
                    continue;
                }
                lastFrame = image;
                lastGrant = _revision;
                lastSend = now;
                BinaryPrimitives.WriteInt32BigEndian(header, lastGrant);
                BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(4), image.Length);
                using var deadline = Timeout(active);
                await stream.WriteAsync(header, deadline.Token);
                await stream.WriteAsync(image, deadline.Token);
                await Task.Delay(80, active);
            }
        }

        async Task ReceiveInput(CancellationToken active)
        {
            byte[] buffer = new byte[CommandLength];
            long period = Environment.TickCount64;
            int count = 0;
            while (true)
            {
                using var deadline = Timeout(active);
                await stream.ReadExactlyAsync(buffer, deadline.Token);
                active.ThrowIfCancellationRequested();
                long now = Environment.TickCount64;
                if (now - period >= 1000) { period = now; count = 0; }
                if (++count > 500) throw new InvalidDataException("入力が集中したため共有を停止しました。");
                var command = new LanInput((LanEvent)buffer[4], BinaryPrimitives.ReadInt32BigEndian(buffer.AsSpan(5)),
                    BinaryPrimitives.ReadUInt16BigEndian(buffer.AsSpan(9)), BinaryPrimitives.ReadUInt16BigEndian(buffer.AsSpan(11)));
                if (!command.Valid) throw new InvalidDataException("受け付けられない操作です。");
                if (CanControl && BinaryPrimitives.ReadInt32BigEndian(buffer) == _revision)
                {
                    if (command.Kind == LanEvent.Release) ReleaseInput?.Invoke();
                    else if (command.Kind != LanEvent.Ping) apply(command);
                }
            }
        }
    }

    // A caller that has already left must not leave a stale approval prompt.
    private async Task<LanPermission> WaitForPermissionAsync(Task<LanPermission> approval, CancellationToken cancel)
    {
        using var waiting = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        var disconnected = stream.ReadAsync(new byte[1], waiting.Token).AsTask();
        var decision = approval.WaitAsync(TimeSpan.FromSeconds(60), waiting.Token);
        await Task.WhenAny(disconnected, decision);
        waiting.Cancel();
        try
        {
            await disconnected;
            throw new EndOfStreamException("承認前に接続が終了しました。");
        }
        catch (OperationCanceledException) when (!cancel.IsCancellationRequested) { }
        try { return await decision; }
        catch (TimeoutException) { return LanPermission.Denied; }
    }

    internal bool Send(LanInput input)
    {
        if (!CanControl || !input.Valid || input.Kind == LanEvent.Ping) return false;
        var buffer = new byte[CommandLength];
        BinaryPrimitives.WriteInt32BigEndian(buffer, _revision);
        buffer[4] = (byte)input.Kind;
        BinaryPrimitives.WriteInt32BigEndian(buffer.AsSpan(5), input.Value);
        BinaryPrimitives.WriteUInt16BigEndian(buffer.AsSpan(9), input.X);
        BinaryPrimitives.WriteUInt16BigEndian(buffer.AsSpan(11), input.Y);
        if (_outgoing.Writer.TryWrite(buffer)) return true;
        // Never silently lose a key-up or mouse-up when the network stalls.
        Dispose();
        return false;
    }

    internal async Task ViewAsync(Action<byte[], bool> display, CancellationToken cancel)
    {
        byte[] reply = new byte[1];
        using (var consent = CancellationTokenSource.CreateLinkedTokenSource(cancel))
        {
            consent.CancelAfter(TimeSpan.FromSeconds(70));
            await stream.ReadExactlyAsync(reply, consent.Token);
        }
        if ((LanPermission)reply[0] is not (LanPermission.View or LanPermission.Control))
            throw new InvalidOperationException("共有が承認されなかったか、承認の時間が切れました。");
        await DuplexAsync(ReceivePictures, SendInput, cancel);

        async Task ReceivePictures(CancellationToken active)
        {
            byte[] header = new byte[8];
            while (true)
            {
                using var deadline = Timeout(active);
                await stream.ReadExactlyAsync(header, deadline.Token);
                int revision = BinaryPrimitives.ReadInt32BigEndian(header);
                int length = BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(4));
                if (revision is 0 or int.MinValue || length is < 1 or > MaxJpeg)
                    throw new InvalidDataException("共有映像の情報が無効です。");
                var frame = new byte[length];
                await stream.ReadExactlyAsync(frame, deadline.Token);
                active.ThrowIfCancellationRequested();
                _revision = revision;
                display(frame, CanControl);
            }
        }

        async Task SendInput(CancellationToken active)
        {
            while (true)
            {
                using var ping = CancellationTokenSource.CreateLinkedTokenSource(active);
                ping.CancelAfter(TimeSpan.FromSeconds(2));
                byte[] packet;
                try { packet = await _outgoing.Reader.ReadAsync(ping.Token); }
                catch (OperationCanceledException) when (!active.IsCancellationRequested)
                {
                    packet = new byte[CommandLength];
                }
                using var deadline = Timeout(active);
                await stream.WriteAsync(packet, deadline.Token);
            }
        }
    }

    private static CancellationTokenSource Timeout(CancellationToken cancel)
    {
        var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        deadline.CancelAfter(TimeSpan.FromSeconds(12));
        return deadline;
    }

    private async Task DuplexAsync(Func<CancellationToken, Task> send, Func<CancellationToken, Task> receive,
        CancellationToken cancel)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        Task a = send(lifetime.Token), b = receive(lifetime.Token);
        var completed = await Task.WhenAny(a, b);
        try { await completed; }
        finally
        {
            lifetime.Cancel();
            Dispose();
            // Preserve the first error, but observe the cancelled half before disposing its resources.
            await Task.WhenAll(a, b).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ContinueOnCapturedContext);
        }
    }

    public void Dispose()
    {
        if (_stopped) return;
        _stopped = true;
        _outgoing.Writer.TryComplete();
        ReleaseInput?.Invoke();
        stream.Dispose();
    }
}
