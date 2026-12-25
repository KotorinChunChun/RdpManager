using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;
using System.Windows.Forms;
using OleObject = System.Runtime.InteropServices.ComTypes.IDataObject;

namespace RdpManager.FileTransfer
{
    // One RDP IStream plus a content-addressed, empty companion. Never accept a path from the sender.
    internal sealed class TransferReader : IDisposable
    {
        [DllImport("ole32.dll")] private static extern int OleGetClipboard([MarshalAs(UnmanagedType.Interface)] out OleObject clipboard);
        [DllImport("ole32.dll")] private static extern void ReleaseStgMedium(ref STGMEDIUM medium);
        [DllImport("kernel32.dll")] private static extern UIntPtr GlobalSize(IntPtr handle);
        [DllImport("kernel32.dll")] private static extern IntPtr GlobalLock(IntPtr handle);
        [DllImport("kernel32.dll")] private static extern bool GlobalUnlock(IntPtr handle);
        [DllImport("user32.dll")] internal static extern uint GetClipboardSequenceNumber();

        internal readonly TransferPackage Package;
        private readonly uint sequence;
        private readonly OleObject clipboard;
        private readonly int index;

        private static FORMATETC Format(string name, TYMED medium, int i)
        {
            return new FORMATETC { cfFormat = unchecked((short)DataFormats.GetFormat(name).Id),
                lindex = i, dwAspect = DVASPECT.DVASPECT_CONTENT, tymed = medium };
        }

        internal TransferReader()
        {
            Application.OleRequired();
            sequence = GetClipboardSequenceNumber();
            Marshal.ThrowExceptionForHR(OleGetClipboard(out clipboard));
            var format = Format("FileGroupDescriptorW", TYMED.TYMED_HGLOBAL, -1);
            if (clipboard.QueryGetData(ref format) != 0)
                throw new IOException("受信待ちのデータがありません。送信側で準備してからもう一度操作してください。");
            STGMEDIUM data;
            clipboard.GetData(ref format, out data);
            byte[] bytes = new byte[4 + 2 * 592];
            try
            {
                if (GlobalSize(data.unionmember).ToUInt64() < (ulong)bytes.Length) throw new InvalidDataException();
                var pointer = GlobalLock(data.unionmember);
                if (pointer == IntPtr.Zero) throw new IOException("転送情報を開けません。");
                try { Marshal.Copy(pointer, bytes, 0, bytes.Length); }
                finally { GlobalUnlock(data.unionmember); }
            }
            finally { ReleaseStgMedium(ref data); }
            if (BitConverter.ToInt32(bytes, 0) != 2) throw new InvalidDataException("専用転送のデータではありません。");
            var names = new string[2];
            long[] lengths = new long[2];
            for (int i = 0; i < 2; i++)
            {
                int start = 4 + i * 592;
                if ((bytes[start] & 64) == 0 || (BitConverter.ToUInt32(bytes, start + 36) & 0x410) != 0)
                    throw new InvalidDataException("通常ファイルのみ受け取れます。");
                names[i] = Encoding.Unicode.GetString(bytes, start + 72, 520).Split('\0')[0];
                TransferPackage.CheckName(names[i]);
                lengths[i] = ((long)BitConverter.ToUInt32(bytes, start + 64) << 32) | BitConverter.ToUInt32(bytes, start + 68);
            }
            index = names[0].StartsWith("RdpManager-1-", StringComparison.Ordinal) && lengths[0] == 0 ? 1 : 0;
            string marker = names[1 - index];
            if (marker.Length != 17 + 64 + 7 || lengths[1 - index] != 0) throw new InvalidDataException("転送情報が一致しません。");
            Package = new TransferPackage(names[index], lengths[index], marker.Substring(17, 64), marker.StartsWith("RdpManager-1-zip-", StringComparison.Ordinal));
            if (marker != Package.Marker || Package.Zip && !Package.Name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("転送情報が一致しません。");
        }

        internal byte[] Read(long offset, int count)
        {
            if (sequence != GetClipboardSequenceNumber()) throw new IOException("コピー内容が変更されました。再度送信を準備してください。");
            var format = Format("FileContents", TYMED.TYMED_ISTREAM, index);
            STGMEDIUM medium;
            clipboard.GetData(ref format, out medium);
            try
            {
                var stream = (IStream)Marshal.GetObjectForIUnknown(medium.unionmember);
                IntPtr actual = Marshal.AllocHGlobal(8);
                try
                {
                    stream.Seek(offset, 0, actual);
                    if (Marshal.ReadInt64(actual) != offset) throw new IOException("転送元は再開位置に移動できません。");
                    byte[] data = new byte[count];
                    stream.Read(data, count, actual);
                    if (Marshal.ReadInt32(actual) != count) throw new EndOfStreamException();
                    return data;
                }
                finally
                {
                    Marshal.FreeHGlobal(actual);
                    if (Marshal.IsComObject(stream)) Marshal.ReleaseComObject(stream);
                }
            }
            finally { ReleaseStgMedium(ref medium); }
        }

        public void Dispose()
        {
            if (Marshal.IsComObject(clipboard)) Marshal.ReleaseComObject(clipboard);
        }
    }
}
