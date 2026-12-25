using System;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace RdpManager.FileTransfer
{
    internal static class FileDropStorage
    {
        internal const int ChunkSize = 16 * 1024;
    internal const long MaximumBytes = 1024L * 1024 * 1024;
        internal const int MaximumFiles = 32;
        private static readonly Encoding Utf8 = new UTF8Encoding(false, true);
        private static readonly Guid Downloads = new Guid("374DE290-123F-4565-9164-39C4925E467B");

        internal static string DownloadFolder()
        {
            IntPtr value;
            var id = Downloads;
            Marshal.ThrowExceptionForHR(SHGetKnownFolderPath(ref id, 0, IntPtr.Zero, out value));
            try
            {
                var path = Marshal.PtrToStringUni(value);
                if (path == null)
                    throw new IOException("ダウンロードフォルダーを取得できません。");
                return Path.Combine(path, "RdpManager");
            }
            finally { Marshal.FreeCoTaskMem(value); }
        }

        [DllImport("shell32.dll")]
        private static extern int SHGetKnownFolderPath(ref Guid folder, uint flags, IntPtr token, out IntPtr path);

        internal static byte[] EncodeHeader(string name, long length)
        {
            Validate(name, length);
            return Utf8.GetBytes(length.ToString(CultureInfo.InvariantCulture) + "\n" + name);
        }

        internal static IncomingFile BeginReceive(byte[] header, string folder)
        {
            string value = Utf8.GetString(header);
            int separator = value.IndexOf('\n');
            long length;
            if (separator < 1 || !long.TryParse(value.Substring(0, separator), NumberStyles.None,
                CultureInfo.InvariantCulture, out length))
                throw new InvalidDataException("ファイル情報を読み取れません。");
            string name = value.Substring(separator + 1);
            Validate(name, length);
            Directory.CreateDirectory(folder);
            if ((File.GetAttributes(folder) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("ファイルの保存先にリンクは使用できません。");
            return new IncomingFile(folder, name, length);
        }

        // Keep only identity and offset between network requests, never a source handle.
        internal sealed class Source
        {
            private readonly string path;
            private readonly Identity identity;
            internal readonly long Length;
            internal long Position;
            internal Source(string name)
            {
                path = Path.GetFullPath(name);
                using (var stream = OpenSource(path))
                {
                    Length = stream.Length;
                    identity = Identify(stream);
                }
            }
            internal int Read(byte[] data, int start, int length)
            {
                using (var stream = OpenSource(path))
                {
                    var now = Identify(stream);
                    if (stream.Length != Length || identity.Volume != now.Volume || identity.IdHigh != now.IdHigh ||
                        identity.IdLow != now.IdLow || identity.ModifiedHigh != now.ModifiedHigh || identity.ModifiedLow != now.ModifiedLow)
                        throw new IOException("転送元が変更されました。再度選び直してください。");
                    stream.Position = Position;
                    int count = stream.Read(data, start, length);
                    Position += count;
                    return count;
                }
            }
            [StructLayout(LayoutKind.Sequential)]
            private struct Identity
            {
                public uint Attributes, CreatedLow, CreatedHigh, AccessLow, AccessHigh, ModifiedLow, ModifiedHigh,
                    Volume, SizeHigh, SizeLow, Links, IdHigh, IdLow;
            }
            [DllImport("kernel32", SetLastError = true)]
            private static extern bool GetFileInformationByHandle(Microsoft.Win32.SafeHandles.SafeFileHandle handle, out Identity result);
            private static Identity Identify(FileStream file)
            {
                Identity info;
                if (!GetFileInformationByHandle(file.SafeFileHandle, out info)) throw new IOException("転送元を確認できません。");
                return info;
            }
        }

        internal static FileStream OpenSource(string path)
        {
            var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            try
            {
                Validate(Path.GetFileName(path), stream.Length);
                return stream;
            }
            catch
            {
                stream.Dispose();
                throw;
            }
        }

        private static void Validate(string name, long length)
        {
            if (length < 0 || length > MaximumBytes)
                throw new InvalidDataException("転送できるファイルは1件1 GiBまでです。");
            if (string.IsNullOrWhiteSpace(name) || name.Length > 220 || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
                name.EndsWith(".", StringComparison.Ordinal) || name.EndsWith(" ", StringComparison.Ordinal))
                throw new InvalidDataException("ファイル名に使用できない文字があります。");
            string stem = name.Split('.')[0].TrimEnd().ToUpperInvariant();
            if (stem == "CON" || stem == "PRN" || stem == "AUX" || stem == "NUL" ||
                (stem.Length == 4 && (stem.StartsWith("COM", StringComparison.Ordinal) ||
                stem.StartsWith("LPT", StringComparison.Ordinal)) && "0123456789¹²³".IndexOf(stem[3]) >= 0))
                throw new InvalidDataException("Windowsの予約名はファイル名に使用できません。");
        }
    }

    internal sealed class IncomingFile : IDisposable
    {
        private readonly string folder;
        private readonly string name;
        private readonly string temporary;
        private readonly FileStream output;
        private bool completed;
        internal readonly long Length;
        internal long Received { get; private set; }

        internal IncomingFile(string folder, string name, long length)
        {
            this.folder = folder;
            this.name = name;
            Length = length;
            temporary = Path.Combine(folder, ".partial-" + Guid.NewGuid().ToString("N"));
            output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        }

        internal void Write(byte[] bytes)
        {
            if (bytes.Length == 0 || bytes.Length > FileDropStorage.ChunkSize || Received + bytes.Length > Length)
                throw new InvalidDataException("ファイル転送のサイズが一致しません。");
            output.Write(bytes, 0, bytes.Length);
            Received += bytes.Length;
        }

        internal string Complete()
        {
            if (Received != Length)
                throw new InvalidDataException("ファイルを最後まで受信できませんでした。");
            output.Dispose();
            string stem = Path.GetFileNameWithoutExtension(name);
            string extension = Path.GetExtension(name);
            for (int i = 0; i < 1000; i++)
            {
                string candidate = Path.Combine(folder, i == 0 ? name : stem + " (" + i + ")" + extension);
                try
                {
                    File.Move(temporary, candidate);
                    completed = true;
                    return candidate;
                }
                catch (IOException)
                {
                    if (!File.Exists(candidate) && !Directory.Exists(candidate))
                        throw;
                }
            }
            throw new IOException("保存するファイル名を確保できません。");
        }

        public void Dispose()
        {
            output.Dispose();
            if (!completed)
            {
                try { File.Delete(temporary); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
    }
}
