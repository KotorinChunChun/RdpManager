using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;

namespace RdpManager.Recording;

internal interface IRecordingWriter : IDisposable
{
    void Add(byte[] frame, int count);
    void Finish();
}

internal abstract class AnimationWriter : IRecordingWriter
{
    protected readonly FileStream Output;
    protected readonly Size Dimensions;
    private readonly int _fps;
    private byte[]? _previous;
    private byte[]? _current;
    private int _hold;
    private bool _finished;

    protected AnimationWriter(string path, Size dimensions, int fps)
    {
        Dimensions = dimensions;
        _fps = fps;
        Output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
    }

    public void Add(byte[] frame, int count)
    {
        if (_current is not null && !_current.AsSpan().SequenceEqual(frame))
            Flush();
        _current = frame;
        _hold = checked(_hold + count);
        while (_hold >= _fps * 600)
            WritePending(_fps * 600);
    }

    public void Finish()
    {
        if (_finished)
            return;
        Flush();
        Complete();
        Output.Flush();
        _finished = true;
    }

    private void Flush()
    {
        if (_hold > 0) WritePending(_hold);
    }

    private void WritePending(int count)
    {
        byte[] frame = _current!;
        Rectangle delta = Difference(_previous, frame);
        WriteFrame(frame, delta, count, _fps);
        _previous = frame;
        _hold -= count;
    }

    private Rectangle Difference(byte[]? previous, byte[] frame)
    {
        if (previous is null) return new Rectangle(Point.Empty, Dimensions);
        int left = Dimensions.Width, right = -1, top = Dimensions.Height, bottom = -1;
        var first = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, int>(previous);
        var second = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, int>(frame);
        for (int y = 0; y < Dimensions.Height; y++)
        {
            int row = y * Dimensions.Width;
            if (first.Slice(row, Dimensions.Width).SequenceEqual(second.Slice(row, Dimensions.Width)))
                continue;
            top = Math.Min(top, y);
            bottom = y;
            for (int x = 0; x < Dimensions.Width; x++)
                if (first[row + x] != second[row + x])
                {
                    left = Math.Min(left, x);
                    right = Math.Max(right, x);
                }
        }
        return right < 0 ? new Rectangle(0, 0, 1, 1) : Rectangle.FromLTRB(left, top, right + 1, bottom + 1);
    }

    protected abstract void WriteFrame(byte[] frame, Rectangle delta, int count, int fps);
    protected abstract void Complete();
    public void Dispose() => Output.Dispose();
}

internal sealed class ApngWriter : AnimationWriter
{
    private readonly long _controlPosition;
    private uint _frameCount;
    private uint _sequence;

    internal ApngWriter(string path, Size size, int fps) : base(path, size, fps)
    {
        Output.Write([137, 80, 78, 71, 13, 10, 26, 10]);
        Span<byte> header = stackalloc byte[13];
        header.Clear();
        BinaryPrimitives.WriteInt32BigEndian(header, size.Width);
        BinaryPrimitives.WriteInt32BigEndian(header[4..], size.Height);
        header[8] = 8;
        header[9] = 2;
        Chunk("IHDR"u8, header);
        _controlPosition = Output.Position;
        Chunk("acTL"u8, new byte[8]);
    }

    protected override void WriteFrame(byte[] frame, Rectangle delta, int count, int fps)
    {
        Span<byte> control = stackalloc byte[26];
        control.Clear();
        BinaryPrimitives.WriteUInt32BigEndian(control, _sequence++);
        BinaryPrimitives.WriteInt32BigEndian(control[4..], delta.Width);
        BinaryPrimitives.WriteInt32BigEndian(control[8..], delta.Height);
        BinaryPrimitives.WriteInt32BigEndian(control[12..], delta.X);
        BinaryPrimitives.WriteInt32BigEndian(control[16..], delta.Y);
        BinaryPrimitives.WriteUInt16BigEndian(control[20..], checked((ushort)count));
        BinaryPrimitives.WriteUInt16BigEndian(control[22..], checked((ushort)fps));
        Chunk("fcTL"u8, control);
        using var compressed = new MemoryStream();
        using (var zlib = new ZLibStream(compressed, CompressionLevel.Fastest, leaveOpen: true))
        {
            var row = new byte[delta.Width * 3 + 1];
            for (int y = delta.Top; y < delta.Bottom; y++)
            {
                int source = (y * Dimensions.Width + delta.Left) * 4;
                for (int x = 0, i = 1; x < delta.Width; x++, i += 3, source += 4)
                {
                    row[i] = frame[source + 2];
                    row[i + 1] = frame[source + 1];
                    row[i + 2] = frame[source];
                }
                zlib.Write(row);
            }
        }
        var data = compressed.GetBuffer().AsSpan(0, (int)compressed.Length);
        if (_frameCount++ == 0)
            Chunk("IDAT"u8, data);
        else
        {
            Span<byte> number = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(number, _sequence++);
            Chunk("fdAT"u8, number, data);
        }
    }

    protected override void Complete()
    {
        Span<byte> animation = stackalloc byte[8];
        animation.Clear();
        BinaryPrimitives.WriteUInt32BigEndian(animation, _frameCount);
        Output.Position = _controlPosition;
        Chunk("acTL"u8, animation);
        Output.Seek(0, SeekOrigin.End);
        Chunk("IEND"u8, []);
    }

    private void Chunk(ReadOnlySpan<byte> kind, ReadOnlySpan<byte> data, ReadOnlySpan<byte> more = default)
    {
        Span<byte> number = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(number, data.Length + more.Length);
        Output.Write(number);
        Output.Write(kind);
        Output.Write(data);
        Output.Write(more);
        uint crc = Crc(Crc(Crc(uint.MaxValue, kind), data), more) ^ uint.MaxValue;
        BinaryPrimitives.WriteUInt32BigEndian(number, crc);
        Output.Write(number);
    }

    private static readonly uint[] CrcTable = Enumerable.Range(0, 256).Select(index =>
    {
        uint entry = (uint)index;
        for (int bit = 0; bit < 8; bit++)
            entry = (entry & 1) == 0 ? entry >> 1 : (entry >> 1) ^ 0xedb88320u;
        return entry;
    }).ToArray();

    private static uint Crc(uint crc, ReadOnlySpan<byte> bytes)
    {
        foreach (byte value in bytes)
            crc = CrcTable[(crc ^ value) & 255] ^ (crc >> 8);
        return crc;
    }
}

internal sealed class GifWriter : AnimationWriter
{
    internal GifWriter(string path, Size size, int fps) : base(path, size, fps)
    {
        Output.Write("GIF89a"u8);
        Word(size.Width);
        Word(size.Height);
        Output.Write([0xf7, 0, 0]);
        for (int value = 0; value < 256; value++)
            Output.Write([(byte)((value >> 5) * 255 / 7), (byte)(((value >> 2) & 7) * 255 / 7), (byte)((value & 3) * 255 / 3)]);
        Output.Write([0x21, 0xff, 11]);
        Output.Write("NETSCAPE2.0"u8);
        Output.Write([3, 1, 0, 0, 0]);
    }

    protected override void WriteFrame(byte[] frame, Rectangle delta, int count, int fps)
    {
        Output.Write([0x21, 0xf9, 4, 4]);
        Word(count * 100 / fps);
        Output.Write([0, 0, 0x2c]);
        Word(delta.X);
        Word(delta.Y);
        Word(delta.Width);
        Word(delta.Height);
        Output.Write([0, 8]);
        var table = new Dictionary<int, int>();
        var block = new byte[255];
        int used = 0, pending = 0, bits = 0, width = 9, next = 258, prefix = -1;
        Code(256);
        for (int y = delta.Top; y < delta.Bottom; y++)
            for (int x = delta.Left; x < delta.Right; x++)
            {
                int offset = (y * Dimensions.Width + x) * 4;
                int value = (frame[offset + 2] & 0xe0) | ((frame[offset + 1] & 0xe0) >> 3) | (frame[offset] >> 6);
                if (prefix < 0) { prefix = value; continue; }
                int key = (prefix << 8) | value;
                if (table.TryGetValue(key, out int indexed)) { prefix = indexed; continue; }
                Code(prefix);
                if (next < 4096)
                {
                    if (next == (1 << width)) width++;
                    table.Add(key, next++);
                }
                else
                {
                    Code(256);
                    table.Clear();
                    next = 258;
                    width = 9;
                }
                prefix = value;
            }
        Code(prefix);
        if (next == (1 << width) && width < 12) width++;
        Code(257);
        if (bits > 0) Byte((byte)pending);
        Block();
        Output.WriteByte(0);

        void Code(int value)
        {
            pending |= value << bits;
            bits += width;
            while (bits >= 8)
            {
                Byte((byte)pending);
                pending >>= 8;
                bits -= 8;
            }
        }

        void Byte(byte value)
        {
            block[used++] = value;
            if (used == block.Length) Block();
        }

        void Block()
        {
            if (used == 0) return;
            Output.WriteByte((byte)used);
            Output.Write(block.AsSpan(0, used));
            used = 0;
        }
    }

    protected override void Complete() => Output.WriteByte(0x3b);

    private void Word(int value)
    {
        Span<byte> bytes = stackalloc byte[2];
        BinaryPrimitives.WriteUInt16LittleEndian(bytes, checked((ushort)value));
        Output.Write(bytes);
    }
}
