using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;
using OleDataObject = System.Runtime.InteropServices.ComTypes.IDataObject;

namespace RdpManager.RemoteDesktop;

internal sealed class RemoteClipboardFiles : OleDataObject
{
    internal sealed record FileEntry(string Name, ulong Size, bool Directory = false);
    internal delegate byte[] ReadRange(int index, long offset, int count);
    internal sealed record Source(FileEntry[] Files, Func<int, long, int, Task<byte[]>> ReadAsync);

    private const int Unsupported = unchecked((int)0x80040064);
    private const int NotImplemented = unchecked((int)0x80004001);
    private const int StreamFailure = unchecked((int)0x8003001e);
    private const int DescriptorSize = 592;
    private static readonly short Descriptors = Format("FileGroupDescriptorW");
    private static readonly short Contents = Format("FileContents");
    private static readonly short DropEffect = Format("Preferred DropEffect");
    private readonly FileEntry[] _files;
    private readonly ReadRange _read;
    private readonly Action _validate;
    private readonly Func<int, long, int, Task<byte[]>> _readAsync;
    [ThreadStatic] private static WeakReference<RemoteClipboardFiles>? _published;

    internal RemoteClipboardFiles(FileEntry[] files, ReadRange read, Action validate,
        Func<int, long, int, Task<byte[]>> readAsync)
    {
        ValidateEntries(files);
        _files = files;
        _read = read;
        _validate = validate;
        _readAsync = readAsync;
    }

    internal Source AsSource() => new(_files, _readAsync);

    private static void ValidateEntries(FileEntry[] files)
    {
        static bool Invalid(string component)
        {
            string stem = component.Split('.')[0].TrimEnd().ToUpperInvariant();
            return component.Length is 0 or > 255 || component.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
                component.EndsWith('.') || component.EndsWith(' ') ||
                stem is "AUX" or "PRN" or "CON" or "NUL" or "CONIN$" or "CONOUT$" or "CLOCK$" ||
                stem.Length == 4 && (stem[..3] is "COM" or "LPT") && "0123456789¹²³".Contains(stem[3]);
        }

        if (files is not { Length: >= 1 and <= 16384 })
            throw new IOException("フォルダーを含め16384件までです。分けてコピーしてください。");
        var seen = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in files)
        {
            if (file.Size > long.MaxValue || file.Name.Length is < 1 or > 259 ||
                file.Name.Split('\\').Any(Invalid) || file.Directory && file.Size != 0 ||
                Path.GetDirectoryName(file.Name) is { Length: > 0 } parent && !seen.GetValueOrDefault(parent) ||
                !seen.TryAdd(file.Name, file.Directory))
                throw new IOException("接続先から無効なファイル情報を受信しました。");
        }
    }

    internal void SetClipboard()
    {
        Marshal.ThrowExceptionForHR(OleSetClipboard(this));
        _published = new(this);
    }

    internal static Source? ReadClipboardSource()
    {
        if (_published is { } published && published.TryGetTarget(out var own) && OleIsCurrentClipboard(own) == 0)
            return own.AsSource();

        uint sequence = GetClipboardSequenceNumber();
        if (OleGetClipboard(out var clipboard) < 0 || clipboard is null) return null;
        var descriptor = Entry(Descriptors, TYMED.TYMED_HGLOBAL);
        if (clipboard.QueryGetData(ref descriptor) != 0) return null;
        clipboard.GetData(ref descriptor, out var medium);
        FileEntry[] files;
        try
        {
            byte[] raw = ReadGlobal(medium.unionmember, 0, sizeof(int));
            int count = System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(raw);
            if (count is < 1 or > 16384) throw new IOException("クリップボードのファイル数が上限を超えました。");
            var bytes = ReadGlobal(medium.unionmember, sizeof(int), count * DescriptorSize);
            files = new FileEntry[count];
            for (int index = 0; index < count; index++)
            {
                int start = index * DescriptorSize;
                uint flags = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(start));
                uint attributes = (flags & 4) == 0 ? 0 : System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(start + 36));
                if ((attributes & 0x400) != 0) throw new IOException("リンクは転送できません。");
                bool directory = (attributes & 0x10) != 0;
                if (!directory && (flags & 0x40) == 0) throw new IOException("コピー元からファイルサイズを取得できません。");
                ulong high = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(start + 64));
                uint low = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(start + 68));
                string name = Encoding.Unicode.GetString(bytes, start + 72, 520).Split('\0', 2)[0];
                files[index] = new(name, directory ? 0 : (high << 32) | low, directory);
            }
            ValidateEntries(files);
        }
        finally { ReleaseStgMedium(ref medium); }

        return GetClipboardSequenceNumber() == sequence ? new Source(files, Read) : null;

        Task<byte[]> Read(int index, long offset, int count)
        {
            if (GetClipboardSequenceNumber() != sequence) throw new IOException("コピー元のクリップボードが変更されました。");
            var content = Entry(Contents, TYMED.TYMED_ISTREAM | TYMED.TYMED_HGLOBAL);
            content.lindex = index;
            clipboard.GetData(ref content, out var contentMedium);
            try
            {
                byte[] result = contentMedium.tymed switch
                {
                    TYMED.TYMED_ISTREAM => ReadStream((IStream)Marshal.GetObjectForIUnknown(contentMedium.unionmember), offset, count),
                    TYMED.TYMED_HGLOBAL => ReadGlobal(contentMedium.unionmember, offset, count),
                    _ => throw new IOException("コピー元が対応していない形式でファイルを返しました。")
                };
                if (GetClipboardSequenceNumber() != sequence) throw new IOException("コピー元のクリップボードが変更されました。");
                return Task.FromResult(result);
            }
            finally { ReleaseStgMedium(ref contentMedium); }
        }
    }

    private static byte[] ReadStream(IStream stream, long offset, int count)
    {
        var bytes = new byte[count];
        nint actual = Marshal.AllocHGlobal(sizeof(int));
        try
        {
            stream.Seek(offset, 0, 0);
            Marshal.WriteInt32(actual, 0);
            stream.Read(bytes, count, actual);
            if (Marshal.ReadInt32(actual) != count) throw new IOException("コピー元のデータが要求した長さに達しませんでした。");
            return bytes;
        }
        finally { Marshal.FreeHGlobal(actual); }
    }

    private static byte[] ReadGlobal(nint handle, long offset, int count)
    {
        if (handle == 0 || offset < 0 || (ulong)offset + (uint)count > GlobalSize(handle))
            throw new IOException("クリップボードが不完全なファイル情報を返しました。");
        nint start = GlobalLock(handle);
        if (start == 0) throw new IOException("クリップボードを読み取れませんでした。");
        try
        {
            var bytes = new byte[count];
            Marshal.Copy(new IntPtr(checked(start.ToInt64() + offset)), bytes, 0, count);
            return bytes;
        }
        finally { GlobalUnlock(handle); }
    }

    [DllImport("ole32.dll")] private static extern int OleGetClipboard([MarshalAs(UnmanagedType.Interface)] out OleDataObject? clipboard);
    [DllImport("ole32.dll")] private static extern void ReleaseStgMedium(ref STGMEDIUM medium);
    [DllImport("kernel32.dll")] private static extern nuint GlobalSize(nint handle);
    [DllImport("user32.dll")] private static extern uint GetClipboardSequenceNumber();

    internal void ReleaseClipboard()
    {
        if (OleIsCurrentClipboard(this) == 0) _ = OleSetClipboard(null);
    }

    public void GetData(ref FORMATETC format, out STGMEDIUM medium)
    {
        medium = default;
        Marshal.ThrowExceptionForHR(QueryGetData(ref format));
        if (format.cfFormat == Contents)
        {
            _validate();
            medium.tymed = TYMED.TYMED_ISTREAM;
            medium.unionmember = Marshal.GetComInterfaceForObject<TransferStream, IStream>(
                new TransferStream(format.lindex, checked((long)_files[format.lindex].Size), _read, _validate));
            return;
        }
        medium.tymed = TYMED.TYMED_HGLOBAL;
        medium.unionmember = GlobalMemory(format.cfFormat == Descriptors ? CreateDescriptors() : [1, 0, 0, 0]);
    }

    internal byte[] CreateDescriptors()
    {
        var bytes = new byte[4 + _files.Length * DescriptorSize];
        Write(0, (uint)_files.Length);
        for (int index = 0; index < _files.Length; index++)
        {
            FileEntry file = _files[index];
            int start = 4 + index * DescriptorSize;
            Write(start, file.Directory ? 0x80000004u : 0x80000044u); // FD_UNICODE | FD_FILESIZE | FD_ATTRIBUTES
            Write(start + 36, file.Directory ? 0x10u : 0x80u);
            Write(start + 64, (uint)(file.Size >> 32));
            Write(start + 68, unchecked((uint)file.Size));
            Encoding.Unicode.GetBytes(file.Name.AsSpan(), bytes.AsSpan(start + 72, 520));
        }
        return bytes;

        void Write(int offset, uint value) =>
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(offset), value);
    }

    public int QueryGetData(ref FORMATETC format)
    {
        if (format.dwAspect != DVASPECT.DVASPECT_CONTENT)
            return Unsupported;
        if (format.cfFormat == Contents)
            return (format.tymed & TYMED.TYMED_ISTREAM) != 0 && (uint)format.lindex < _files.Length ? 0 : Unsupported;
        return (format.cfFormat == Descriptors || format.cfFormat == DropEffect) &&
            (format.tymed & TYMED.TYMED_HGLOBAL) != 0 && format.lindex == -1 ? 0 : Unsupported;
    }

    public IEnumFORMATETC EnumFormatEtc(DATADIR direction) => direction == DATADIR.DATADIR_GET
        ? new FormatEnumerator([Entry(Descriptors, TYMED.TYMED_HGLOBAL), Entry(Contents, TYMED.TYMED_ISTREAM),
            Entry(DropEffect, TYMED.TYMED_HGLOBAL)])
        : throw new COMException(null, NotImplemented);

    private static FORMATETC Entry(short id, TYMED type) =>
        new() { cfFormat = id, tymed = type, dwAspect = DVASPECT.DVASPECT_CONTENT, lindex = -1 };

    public int GetCanonicalFormatEtc(ref FORMATETC input, out FORMATETC output)
    {
        output = input;
        output.ptd = 0;
        return 0x00040130; // DATA_S_SAMEFORMATETC
    }

    public void GetDataHere(ref FORMATETC format, ref STGMEDIUM medium) => throw new COMException(null, NotImplemented);
    public void SetData(ref FORMATETC format, ref STGMEDIUM medium, bool release) => throw new COMException(null, NotImplemented);
    public int DAdvise(ref FORMATETC format, ADVF flags, IAdviseSink sink, out int connection)
    {
        connection = 0;
        return unchecked((int)0x80040003);
    }
    public void DUnadvise(int connection) => throw new COMException(null, unchecked((int)0x80040003));
    public int EnumDAdvise(out IEnumSTATDATA enumerator)
    {
        enumerator = null!;
        return unchecked((int)0x80040003);
    }

    private sealed class FormatEnumerator(FORMATETC[] formats) : IEnumFORMATETC
    {
        private int _position;

        public int Next(int count, FORMATETC[] result, int[] fetched)
        {
            int available = Math.Min(count, formats.Length - _position);
            Array.Copy(formats, _position, result, 0, available);
            _position += available;
            if (fetched is { Length: > 0 }) fetched[0] = available;
            return available == count ? 0 : 1;
        }

        public int Skip(int count)
        {
            int next = _position + count;
            _position = Math.Min(formats.Length, next);
            return next <= formats.Length ? 0 : 1;
        }

        public int Reset() { _position = 0; return 0; }
        public void Clone(out IEnumFORMATETC result) => result = new FormatEnumerator(formats) { _position = _position };
    }

    private sealed class TransferStream(int index, long length, ReadRange read, Action validate) : IStream
    {
        private long _position;
        private const int Chunk = 256 * 1024;

        public void Read(byte[] bytes, int count, nint readCount)
        {
            int copied = 0;
            try
            {
                validate();
                while (copied < count && _position < length)
                {
                    int requested = (int)Math.Min(Math.Min(Chunk, count - copied), length - _position);
                    byte[] data = read(index, _position, requested);
                    if (data.Length is 0 || data.Length > requested) throw new IOException("ファイル範囲の応答が無効です。");
                    data.CopyTo(bytes, copied);
                    copied += data.Length;
                    _position += data.Length;
                }
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or InvalidOperationException or TimeoutException)
            { throw new COMException(ex.Message, StreamFailure); }
            finally { if (readCount != 0) Marshal.WriteInt32(readCount, copied); }
        }

        public void Seek(long offset, int origin, nint newPosition)
        {
            long basis = origin switch { 0 => 0, 1 => _position, 2 => length, _ => -1 };
            if (basis < 0 || offset < -basis || offset > long.MaxValue - basis)
                throw new COMException(null, unchecked((int)0x80030001));
            _position = basis + offset;
            if (newPosition != 0) Marshal.WriteInt64(newPosition, _position);
        }

        public void CopyTo(IStream destination, long count, nint readCount, nint writtenCount)
        {
            var bytes = new byte[Chunk];
            long copied = 0, written = 0;
            nint amount = Marshal.AllocCoTaskMem(sizeof(int));
            try
            {
                while (copied < count)
                {
                    Read(bytes, (int)Math.Min(bytes.Length, count - copied), amount);
                    int chunk = Marshal.ReadInt32(amount);
                    if (chunk == 0) break;
                    copied += chunk;
                    Marshal.WriteInt32(amount, 0);
                    destination.Write(bytes, chunk, amount);
                    written += Marshal.ReadInt32(amount);
                    if (copied != written)
                        throw new COMException(null, unchecked((int)0x8003001d));
                }
            }
            finally
            {
                Marshal.FreeCoTaskMem(amount);
                if (readCount != 0) Marshal.WriteInt64(readCount, copied);
                if (writtenCount != 0) Marshal.WriteInt64(writtenCount, written);
            }
        }

        public void Stat(out STATSTG stat, int options) => stat = new() { type = 2, cbSize = length };
        public void Clone(out IStream result) => result = new TransferStream(index, length, read, validate) { _position = _position };
        public void Commit(int flags) { }
        public void Write(byte[] bytes, int count, nint written) => throw new COMException(null, unchecked((int)0x80030005));
        public void SetSize(long size) => throw new COMException(null, NotImplemented);
        public void Revert() => throw new COMException(null, NotImplemented);
        public void LockRegion(long offset, long count, int type) => throw new COMException(null, NotImplemented);
        public void UnlockRegion(long offset, long count, int type) => throw new COMException(null, NotImplemented);
    }

    private static nint GlobalMemory(byte[] bytes)
    {
        nint memory = GlobalAlloc(2, (nuint)bytes.Length);
        if (memory == 0) throw new OutOfMemoryException();
        nint address = GlobalLock(memory);
        if (address == 0)
        {
            _ = GlobalFree(memory);
            throw new OutOfMemoryException();
        }
        Marshal.Copy(bytes, 0, address, bytes.Length);
        _ = GlobalUnlock(memory);
        return memory;
    }

    private static short Format(string name) => unchecked((short)RegisterClipboardFormat(name));

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint RegisterClipboardFormat(string name);

    [DllImport("ole32.dll")]
    private static extern int OleSetClipboard([MarshalAs(UnmanagedType.Interface)] OleDataObject? data);

    [DllImport("ole32.dll")]
    private static extern int OleIsCurrentClipboard([MarshalAs(UnmanagedType.Interface)] OleDataObject data);

    [DllImport("kernel32.dll")]
    private static extern nint GlobalAlloc(uint flags, nuint bytes);
    [DllImport("kernel32.dll")]
    private static extern nint GlobalLock(nint memory);
    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalUnlock(nint memory);
    [DllImport("kernel32.dll")]
    private static extern nint GlobalFree(nint memory);
}
