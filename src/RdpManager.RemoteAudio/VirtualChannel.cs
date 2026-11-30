using System;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace RdpManager.RemoteAudio
{
    internal sealed class VirtualChannel : IDisposable
    {
        private const uint CurrentSession = uint.MaxValue;
        private const int VirtualFileHandle = 1;
        private const int ShutdownCheckMilliseconds = 500;
        private const int WriteTimeoutMilliseconds = 2000;
        private const int ErrorIoPending = 997;
        private const int MaximumChunk = 1600;
        private readonly IntPtr channel;
        private readonly IntPtr file;

        private VirtualChannel(IntPtr channel, IntPtr file)
        {
            this.channel = channel;
            this.file = file;
        }

        internal static VirtualChannel TryOpen(string name)
        {
            IntPtr channel = WTSVirtualChannelOpen(IntPtr.Zero, CurrentSession, name);
            if (channel == IntPtr.Zero)
                return null;

            IntPtr result;
            uint size;
            IntPtr file = IntPtr.Zero;
            if (WTSVirtualChannelQuery(channel, VirtualFileHandle, out result, out size))
            {
                try
                {
                    if (result != IntPtr.Zero && size >= IntPtr.Size)
                        file = Marshal.ReadIntPtr(result);
                }
                finally
                {
                    WTSFreeMemory(result);
                }
            }
            if (file != IntPtr.Zero && file != new IntPtr(-1))
                return new VirtualChannel(channel, file);

            WTSVirtualChannelClose(channel);
            return null;
        }

        internal int Read(byte[] buffer, Func<bool> isRunning)
        {
            var pin = GCHandle.Alloc(buffer, GCHandleType.Pinned);
            try
            {
                return Transfer(ReadFile, pin.AddrOfPinnedObject(), buffer.Length, completed =>
                {
                    // Keep the same read pending while idle so an arriving packet cannot be lost.
                    while (isRunning())
                    {
                        if (completed.WaitOne(ShutdownCheckMilliseconds))
                            return true;
                    }
                    return false;
                });
            }
            finally
            {
                pin.Free();
            }
        }

        internal bool Write(string line, Func<bool> isRunning)
        {
            // The RDP ActiveX callback's channel value is a BSTR.
            var bytes = Encoding.Unicode.GetBytes(line);
            var pin = GCHandle.Alloc(bytes, GCHandleType.Pinned);
            try
            {
                for (int offset = 0; offset < bytes.Length;)
                {
                    if (!isRunning()) return false;
                    int length = Math.Min(MaximumChunk, bytes.Length - offset);
                    int written = Transfer(WriteFile, IntPtr.Add(pin.AddrOfPinnedObject(), offset), length,
                        completed => completed.WaitOne(WriteTimeoutMilliseconds));
                    if (written <= 0 || written % 2 != 0)
                        return false;
                    offset += written;
                }
            }
            finally
            {
                pin.Free();
            }
            return true;
        }

        private delegate bool FileOperation(IntPtr file, IntPtr bytes, uint count, out uint transferred, IntPtr operation);

        private int Transfer(FileOperation operation, IntPtr bytes, int length, Func<WaitHandle, bool> wait)
        {
            using (var completed = new ManualResetEvent(false))
            {
                var overlap = new OverlappedOperation { Event = completed.SafeWaitHandle.DangerousGetHandle() };
                IntPtr native = Marshal.AllocHGlobal(Marshal.SizeOf(typeof(OverlappedOperation)));
                try
                {
                    Marshal.StructureToPtr(overlap, native, false);
                    uint transferred;
                    if (operation(file, bytes, (uint)length, out transferred, native))
                        return (int)transferred;
                    if (Marshal.GetLastWin32Error() != ErrorIoPending)
                        return -1;

                    if (wait(completed))
                        return GetOverlappedResult(file, native, out transferred, false) ? (int)transferred : -1;

                    // The driver must finish or acknowledge cancellation before freeing the buffers.
                    CancelIoEx(file, native);
                    GetOverlappedResult(file, native, out transferred, true);
                    return -1;
                }
                finally
                {
                    Marshal.FreeHGlobal(native);
                }
            }
        }

        public void Dispose()
        {
            // Closing the WTS channel also closes the file handle returned by WTSVirtualChannelQuery.
            WTSVirtualChannelClose(channel);
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct OverlappedOperation
        {
            internal UIntPtr Internal;
            internal UIntPtr InternalHigh;
            internal uint Offset;
            internal uint OffsetHigh;
            internal IntPtr Event;
        }

        [DllImport("wtsapi32.dll", ExactSpelling = true, CharSet = CharSet.Ansi, SetLastError = true)]
        private static extern IntPtr WTSVirtualChannelOpen(IntPtr server, uint sessionId, string name);

        [DllImport("wtsapi32.dll", ExactSpelling = true, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool WTSVirtualChannelQuery(IntPtr channel, int query, out IntPtr result, out uint size);

        [DllImport("wtsapi32.dll", ExactSpelling = true)]
        private static extern void WTSFreeMemory(IntPtr result);

        [DllImport("wtsapi32.dll", ExactSpelling = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool WTSVirtualChannelClose(IntPtr channel);

        [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool ReadFile(IntPtr file, IntPtr bytes, uint count, out uint read, IntPtr operation);

        [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool WriteFile(IntPtr file, IntPtr bytes, uint count, out uint written, IntPtr operation);

        [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetOverlappedResult(IntPtr file, IntPtr operation, out uint written, [MarshalAs(UnmanagedType.Bool)] bool wait);

        [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CancelIoEx(IntPtr file, IntPtr operation);
    }
}
