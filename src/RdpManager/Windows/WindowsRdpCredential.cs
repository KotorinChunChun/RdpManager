using System.ComponentModel;
using System.Runtime.InteropServices;
using RdpManager.Core;

namespace RdpManager.Windows;

internal sealed record WindowsRdpCredential(string Target, uint Type, string Account, long LastWritten)
{
    private const uint Generic = 1;
    private const uint DomainPassword = 2;
    private const int NotFound = 1168;

    internal string Kind => Type == DomainPassword ? "Windows資格情報" : "汎用資格情報";

    internal static string TargetFor(Profile profile) =>
        $"TERMSRV/{(profile.Port == 3389 ? profile.Host : profile.Address)}";

    internal static WindowsRdpCredential? Find(Profile profile)
    {
        string target = TargetFor(profile);
        return Read(target, DomainPassword) ?? Read(target, Generic);
    }

    internal bool DeleteFor(Profile profile)
    {
        if (!Target.Equals(TargetFor(profile), StringComparison.OrdinalIgnoreCase) || Read(Target, Type) != this)
            return false;
        if (RdpPasswordStore.CredDelete(Target, Type, 0))
            return true;
        int error = Marshal.GetLastWin32Error();
        if (error == NotFound)
            return false;
        throw new Win32Exception(error);
    }

    private static WindowsRdpCredential? Read(string target, uint type)
    {
        if (!RdpPasswordStore.CredRead(target, type, 0, out nint pointer))
        {
            int error = Marshal.GetLastWin32Error();
            if (error == NotFound)
                return null;
            throw new Win32Exception(error);
        }

        try
        {
            // Use only the metadata. The Windows-managed password stays in the native buffer.
            var entry = Marshal.PtrToStructure<RdpPasswordStore.Credential>(pointer);
            if (!target.Equals(entry.Target, StringComparison.OrdinalIgnoreCase) || type != entry.Type)
                return null;
            long written = (long)entry.LastWritten.dwHighDateTime << 32 | (uint)entry.LastWritten.dwLowDateTime;
            return new(target, type, entry.UserName ?? "", written);
        }
        finally { RdpPasswordStore.CredFree(pointer); }
    }
}
