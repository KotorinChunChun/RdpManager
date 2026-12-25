using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace RdpManager.FileTransfer
{
    // The payload travels through the negotiated RDP file channel. No listener or redirected drive.
    internal sealed class TransferPackage
    {
        internal const long Limit = 16L * 1024 * 1024 * 1024;
        internal const int MaxEntries = 16384;
        internal readonly string Name, Digest;
        internal readonly long Length;
        internal readonly bool Zip;
        internal string Marker { get { return "RdpManager-1-" + (Zip ? "zip-" : "raw-") + Digest + ".sha256"; } }

        internal TransferPackage(string name, long length, string digest, bool zip)
        {
            CheckName(name);
            if (length < 0 || length > Limit || digest.Length != 64 || !digest.All(Uri.IsHexDigit))
                throw new InvalidDataException("サイズまたは SHA-256 が不正です。上限は 16 GiB です。");
            Name = name;
            Length = length;
            Digest = digest.ToUpperInvariant();
            Zip = zip;
        }

        internal static string Hex(byte[] hash) { return BitConverter.ToString(hash).Replace("-", ""); }
        internal static string Hash(string path, Action check)
        {
            using (var stream = File.OpenRead(path))
            using (var hash = SHA256.Create())
            {
                byte[] bytes = new byte[524288];
                int count;
                while ((count = stream.Read(bytes, 0, bytes.Length)) > 0)
                {
                    check();
                    hash.TransformBlock(bytes, 0, count, null, 0);
                }
                hash.TransformFinalBlock(new byte[0], 0, 0);
                return Hex(hash.Hash ?? new byte[0]);
            }
        }

        internal static void CheckName(string name)
        {
            string stem = name.Split('.')[0].TrimEnd().ToUpperInvariant();
            if (name.Length == 0 || name.Length > 255 || name.EndsWith(" ") || name.EndsWith(".") ||
                name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
                new[] { "CON", "PRN", "AUX", "NUL", "CLOCK$", "CONOUT$", "CONIN$" }.Contains(stem) ||
                stem.Length == 4 && (stem.StartsWith("COM") || stem.StartsWith("LPT")) && "0123456789¹²³".Contains(stem[3]))
                throw new InvalidDataException("使用できないファイル名です。");
        }

        internal static void Regular(string path)
        {
            for (string p = Path.GetFullPath(path); !String.IsNullOrEmpty(p); p = Path.GetDirectoryName(p) ?? "")
                if ((File.GetAttributes(p) & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("リンクや再解析ポイントを含む場所は使用できません。");
        }

        internal static TransferPackage Prepare(string source, bool zip, string temporary, Action check, out string payload)
        {
            Regular(source);
            string name = Path.GetFileName(source);
            CheckName(name);
            payload = source;
            if (zip)
            {
                if (!Directory.Exists(source)) throw new IOException("ZIP ではフォルダーを選択してください。");
                payload = Path.Combine(temporary, name + ".zip");
                using (var output = new FileStream(payload, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                using (var writer = new ZipArchive(output, ZipArchiveMode.Create))
                {
                    int count = 0;
                    long total = 0;
                    AddTree(writer, source, name, check, ref count, ref total, new byte[131072]);
                }
                name += ".zip";
            }
            long length = new FileInfo(payload).Length;
            if (length > Limit) throw new IOException("ファイルの上限は 16 GiB です。");
            return new TransferPackage(name, length, Hash(payload, check), zip);
        }

        // The archive digest identifies partial downloads, including after a fresh offer.
        private static ZipArchiveEntry CreateEntry(ZipArchive writer, string entry, string path, CompressionLevel level)
        {
            var item = writer.CreateEntry(entry, level);
            var modified = File.GetLastWriteTime(path);
            item.LastWriteTime = modified.Year >= 1980 && modified.Year <= 2107
                ? new DateTimeOffset(modified) : new DateTimeOffset(1980, 1, 1, 0, 0, 0, TimeSpan.Zero);
            return item;
        }

        private static void AddTree(ZipArchive writer, string path, string entry, Action check,
            ref int count, ref long total, byte[] buffer)
        {
            check();
            if (++count > MaxEntries || entry.Length > 259) throw new IOException("16384項目、相対パス259文字までです。");
            Regular(path);
            CheckName(Path.GetFileName(path));
            if (Directory.Exists(path))
            {
                CreateEntry(writer, entry + "/", path, CompressionLevel.NoCompression);
                foreach (var child in Directory.EnumerateFileSystemEntries(path)
                    .Take(MaxEntries - count + 1).OrderBy(p => p, StringComparer.Ordinal))
                    AddTree(writer, child, entry + "/" + Path.GetFileName(child), check, ref count, ref total, buffer);
                return;
            }
            var level = "|.zip|.7z|.png|.jpg|.jpeg|.mp4|.m4a|.webp|".Contains("|" + Path.GetExtension(path).ToLowerInvariant() + "|")
                ? CompressionLevel.NoCompression : CompressionLevel.Fastest;
            using (var input = File.OpenRead(path))
            using (var output = CreateEntry(writer, entry, path, level).Open())
            {
                if (input.Length > Limit - total) throw new IOException("展開サイズが16 GiBを超えます。");
                total += input.Length;
                CopyExactly(input, output, input.Length, buffer, check);
            }
        }

        private static void CopyExactly(Stream input, Stream output, long size, byte[] buffer, Action check)
        {
            while (size > 0)
            {
                check();
                int read = input.Read(buffer, 0, (int)Math.Min(size, buffer.Length));
                if (read == 0) throw new EndOfStreamException();
                output.Write(buffer, 0, read);
                size -= read;
            }
            if (input.ReadByte() >= 0) throw new InvalidDataException("ファイルサイズが一致しません。");
        }

        internal void Unpack(string archive, string target, Action check)
        {
            using (var input = File.OpenRead(archive))
            using (var zip = new ZipArchive(input, ZipArchiveMode.Read))
            {
                if (zip.Entries.Count < 1 || zip.Entries.Count > MaxEntries)
                    throw new InvalidDataException("ZIP の件数が不正です。");
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                long left = Limit;
                byte[] buffer = new byte[131072];
                foreach (var entry in zip.Entries)
                {
                    check();
                    bool dir = entry.FullName.EndsWith("/");
                    string relative = dir ? entry.FullName.Substring(0, entry.FullName.Length - 1) : entry.FullName;
                    string[] parts = relative.Split('/');
                    foreach (var part in parts) CheckName(part);
                    if (parts[0] != Path.GetFileNameWithoutExtension(Name) || relative.Length > 259 ||
                        !seen.Add(relative) || (parts.Length == 1 && !dir) || entry.Length > left || dir && entry.Length != 0)
                        throw new InvalidDataException("ZIP の構成・重複・展開サイズを確認してください。");
                    left -= entry.Length;
                    string path = parts.Skip(1).Aggregate(target, Path.Combine);
                    if (path == target) continue;
                    Regular(Path.GetDirectoryName(path) ?? target);
                    if (dir) { Directory.CreateDirectory(path); Regular(path); continue; }
                    using (var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    using (var stream = entry.Open()) CopyExactly(stream, output, entry.Length, buffer, check);
                }
            }
        }

        // Request one bounded range at a time. Slow writes apply back pressure before the next request.
        internal string Receive(string folder, string peer, Func<long, int, byte[]> read,
            Action check, Action<long> progress, int limitMiB, Func<bool> interacting)
        {
            check();
            Regular(folder);
            if (limitMiB < 0 || limitMiB > 1024) throw new ArgumentOutOfRangeException("limitMiB");
            if (String.IsNullOrWhiteSpace(peer)) throw new IOException("転送元を確認できません。");
            string stem = Zip ? Path.GetFileNameWithoutExtension(Name) : Name;
            CheckName(stem);
            string destination = Path.Combine(folder, stem);
            if (File.Exists(destination) || Directory.Exists(destination)) throw new IOException("同名の保存先があります。別のフォルダーを選択してください。");
            string key;
            using (var sha = SHA256.Create())
                key = Hex(sha.ComputeHash(Encoding.UTF8.GetBytes(peer + "\0" + Name + "\0" + Length + "\0" + Marker)));
            string temporary = Path.Combine(folder, ".rdp-" + key + ".partial");
            if (File.Exists(temporary)) Regular(temporary);
            if (String.Equals(temporary, destination, StringComparison.OrdinalIgnoreCase))
                throw new IOException("保存先が一時ファイルと重複しています。");
            long offset;
            using (var stream = new FileStream(temporary, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
            {
                offset = stream.Length;
                if (offset > Length) throw new IOException("途中ファイルの長さが不正です。");
                string drive = Path.GetPathRoot(temporary) ?? "";
                if (drive.Length == 3 && new DriveInfo(drive).AvailableFreeSpace < Length - offset)
                    throw new IOException("保存先の空き容量が不足しています。");
                stream.Position = offset;
                progress(offset);
                var timer = Stopwatch.StartNew();
                while (offset < Length)
                {
                    check();
                    bool busy = interacting();
                    int count = (int)Math.Min(Length - offset, busy ? 65536 : 524288);
                    timer.Restart();
                    byte[] bytes = read(offset, count);
                    check();
                    if (bytes.Length != count) throw new IOException("転送途中にデータが途切れました。");
                    stream.Write(bytes, 0, count);
                    offset += count;
                    progress(offset);
                    double delay = limitMiB > 0 ? count * 1000.0 / (limitMiB * 1048576.0) : 0;
                    if (busy) delay = Math.Max(delay, 12);
                    while (timer.Elapsed.TotalMilliseconds < delay) { check(); Thread.Sleep(2); }
                }
                stream.Flush(true);
            }
            if (Hash(temporary, check) != Digest)
            {
                File.Move(temporary, temporary + "." + Guid.NewGuid().ToString("N") + ".invalid");
                throw new InvalidDataException("SHA-256 が不一致です。転送元を確認し、最初から転送してください。");
            }
            check();
            if (!Zip) File.Move(temporary, destination);
            else
            {
                string staging = temporary + Guid.NewGuid().ToString("N");
                Directory.CreateDirectory(staging);
                try
                {
                    Unpack(temporary, staging, check);
                    check();
                    Directory.Move(staging, destination);
                }
                finally { if (Directory.Exists(staging)) Directory.Delete(staging, true); }
                File.Delete(temporary);
            }
            return destination;
        }
    }
}
