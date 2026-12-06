using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using RdpManager.Core;

namespace RdpManager.Windows;

internal enum SavedRdpPassword { None, CurrentTarget, OtherTarget }

internal sealed class RdpPasswordStore(bool isTest)
{
    private const uint GenericCredential = 1;
    private const uint PersistOnThisComputer = 2;
    private const int NotFound = 1168;
    private const int MaxPasswordBytes = 2048;

    internal SavedRdpPassword GetStatus(Profile profile) => ReadCredential(profile.Id, SavedRdpPassword.None,
        entry => Matches(profile, entry) ? SavedRdpPassword.CurrentTarget : SavedRdpPassword.OtherTarget);

    internal byte[]? Read(Profile profile) => ReadCredential<byte[]?>(profile.Id, null, entry =>
    {
        if (!Matches(profile, entry))
            return null;
        if (entry.Blob == 0 || entry.BlobSize is 0 or > MaxPasswordBytes)
            throw new InvalidDataException("保存したパスワードを読み取れません。入力し直してください。");
        var password = new byte[entry.BlobSize];
        Marshal.Copy(entry.Blob, password, 0, password.Length);
        return password;
    });

    internal void Save(Profile profile, byte[] password)
    {
        if (password.Length is 0 or > MaxPasswordBytes)
            throw new InvalidDataException("このパスワードは保存できません。");

        GCHandle pinned = GCHandle.Alloc(password, GCHandleType.Pinned);
        try
        {
            var entry = new Credential
            {
                Type = GenericCredential,
                Target = Target(profile.Id),
                Comment = Identity(profile),
                BlobSize = (uint)password.Length,
                Blob = pinned.AddrOfPinnedObject(),
                Persist = PersistOnThisComputer,
                UserName = profile.UserName
            };
            if (!CredWrite(ref entry, 0))
                throw new Win32Exception(Marshal.GetLastWin32Error());
        }
        finally { pinned.Free(); }
    }

    internal sealed record SavedEntry(string? Identity, string Account, long LastWritten)
    {
        internal bool Matches(Profile profile) => Identity == RdpPasswordStore.Identity(profile);
    }

    internal SavedEntry? FindEntry(Guid profileId) => ReadCredential<SavedEntry?>(profileId, null, entry =>
        new(entry.Comment, entry.UserName ?? "", (long)entry.LastWritten.dwHighDateTime << 32 | (uint)entry.LastWritten.dwLowDateTime));

    internal bool DeleteEntry(Guid profileId, SavedEntry entry)
    {
        if (FindEntry(profileId) != entry)
            return false;
        Delete(profileId);
        return true;
    }

    internal void Delete(Guid profileId)
    {
        if (!CredDelete(Target(profileId), GenericCredential, 0))
        {
            int error = Marshal.GetLastWin32Error();
            if (error != NotFound)
                throw new Win32Exception(error);
        }
    }

    private T ReadCredential<T>(Guid profileId, T missing, Func<Credential, T> use)
    {
        if (!CredRead(Target(profileId), GenericCredential, 0, out nint pointer))
        {
            int error = Marshal.GetLastWin32Error();
            if (error == NotFound)
                return missing;
            throw new Win32Exception(error);
        }

        Credential entry = default;
        try
        {
            entry = Marshal.PtrToStructure<Credential>(pointer);
            return use(entry);
        }
        finally
        {
            try
            {
                if (entry.Blob != 0 && entry.BlobSize is > 0 and <= 2560)
                    Marshal.Copy(new byte[entry.BlobSize], 0, entry.Blob, (int)entry.BlobSize);
            }
            finally { CredFree(pointer); }
        }
    }

    private string Target(Guid profileId) => $"RdpManager/RemoteDesktop/{(isTest ? "Test" : "Normal")}/{profileId:D}";

    private static bool Matches(Profile profile, Credential entry) => entry.Comment == Identity(profile);

    private static string Identity(Profile profile) => Convert.ToHexString(SHA256.HashData(
        Encoding.UTF8.GetBytes($"{profile.Address.ToUpperInvariant()}\n{profile.UserName.ToUpperInvariant()}")));

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    internal struct Credential
    {
        internal uint Flags;
        internal uint Type;
        internal string? Target;
        internal string? Comment;
        internal System.Runtime.InteropServices.ComTypes.FILETIME LastWritten;
        internal uint BlobSize;
        internal nint Blob;
        internal uint Persist;
        internal uint AttributeCount;
        internal nint Attributes;
        internal string? TargetAlias;
        internal string? UserName;
    }

    [DllImport("advapi32.dll", EntryPoint = "CredReadW", CharSet = CharSet.Unicode, SetLastError = true)]
    internal static extern bool CredRead(string target, uint type, uint flags, out nint credential);

    [DllImport("advapi32.dll", EntryPoint = "CredWriteW", CharSet = CharSet.Unicode, SetLastError = true)]
    internal static extern bool CredWrite(ref Credential credential, uint flags);

    [DllImport("advapi32.dll", EntryPoint = "CredDeleteW", CharSet = CharSet.Unicode, SetLastError = true)]
    internal static extern bool CredDelete(string target, uint type, uint flags);

    [DllImport("advapi32.dll")]
    internal static extern void CredFree(nint credential);
}
