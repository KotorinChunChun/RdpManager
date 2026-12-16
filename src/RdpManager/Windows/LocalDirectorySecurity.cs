using System.Security.AccessControl;
using System.Security.Principal;
using RdpManager.Core;

namespace RdpManager.Windows;

internal static class LocalDirectorySecurity
{
    internal static string EnsureUserDirectory(string path)
    {
        if (!CapturePathSafety.IsLocalDrivePath(path))
            throw new IOException("ローカルドライブ上のデータ保存先を確認できません。");
        string full = Path.GetFullPath(path);
        CapturePathSafety.EnsureNoReparsePoint(full);
        DirectoryInfo info = Directory.CreateDirectory(full);
        CapturePathSafety.EnsureNoReparsePoint(full);
        ApplyCurrentUserAcl(info);
        return full;
    }

    internal static DirectorySecurity CreateUserDirectorySecurity(SecurityIdentifier userSid)
    {
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        const InheritanceFlags inheritance = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
        security.AddAccessRule(new FileSystemAccessRule(
            userSid, FileSystemRights.FullControl, inheritance, PropagationFlags.None, AccessControlType.Allow));
        security.AddAccessRule(new FileSystemAccessRule(
            new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            FileSystemRights.FullControl, inheritance, PropagationFlags.None, AccessControlType.Allow));
        security.AddAccessRule(new FileSystemAccessRule(
            new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
            FileSystemRights.FullControl, inheritance, PropagationFlags.None, AccessControlType.Allow));
        return security;
    }

    private static void ApplyCurrentUserAcl(DirectoryInfo directory)
    {
        if (WindowsIdentity.GetCurrent().User is not SecurityIdentifier userSid)
            return;
        DirectorySecurity security = CreateUserDirectorySecurity(userSid);
        try
        {
            directory.SetAccessControl(security);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or PrivilegeNotHeldException or InvalidOperationException)
        {
            // Keep operating when a restricted token cannot replace inherited ACLs on an existing directory.
        }
    }
}
