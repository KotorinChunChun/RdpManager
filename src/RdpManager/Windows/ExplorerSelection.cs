using System.Diagnostics;
using System.Runtime.InteropServices;
using RdpManager.Core;

namespace RdpManager.Windows;

internal static class ExplorerSelection
{
    internal static void OpenRecordingFolder(LastRecordingStore? store, Guid profile)
    {
        string[] files = store?.ExistingFiles(profile) ?? [];
        if (files.Length != 0)
            Open(files);
        else if (store?.ExistingFolder(profile) is string folder)
            OpenPath(folder);
    }

    internal static void OpenPath(string path)
    {
        if (!CapturePathSafety.IsSaveLocation(path))
            throw new InvalidDataException("開く対象のパスを確認してください。");
        if (File.Exists(path))
        {
            if (!CapturePathSafety.IsAllowedCaptureFile(path))
                throw new InvalidDataException("撮影ファイル以外の形式は開けません。");
        }
        else if (!Directory.Exists(path))
        {
            throw new FileNotFoundException("開く対象が見つかりません。", path);
        }
        Process.Start(new ProcessStartInfo(path) { UseShellExecute = true })?.Dispose();
    }

    internal static void Open(string[] files)
    {
        if (files.Length == 0) return;
        foreach (string file in files)
        {
            if (!CapturePathSafety.IsAllowedCaptureFile(file))
                throw new InvalidDataException("録画ファイル以外の形式は選択できません。");
        }
        nint folder = 0;
        var ids = new nint[files.Length];
        var children = new nint[files.Length];
        try
        {
            Marshal.ThrowExceptionForHR(SHParseDisplayName(Path.GetDirectoryName(files[0])!, 0, out folder, 0, out _));
            for (int index = 0; index < files.Length; index++)
            {
                Marshal.ThrowExceptionForHR(SHParseDisplayName(files[index], 0, out ids[index], 0, out _));
                children[index] = ILFindLastID(ids[index]);
            }
            Marshal.ThrowExceptionForHR(SHOpenFolderAndSelectItems(folder, (uint)children.Length, children, 0));
        }
        finally
        {
            foreach (nint id in ids) Marshal.FreeCoTaskMem(id);
            Marshal.FreeCoTaskMem(folder);
        }
    }

    [DllImport("shell32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern int SHParseDisplayName(string name, nint binding, out nint id, uint attributes, out uint returned);

    [DllImport("shell32.dll", ExactSpelling = true)]
    private static extern nint ILFindLastID(nint id);

    [DllImport("shell32.dll", ExactSpelling = true)]
    private static extern int SHOpenFolderAndSelectItems(nint folder, uint count, [In] nint[] items, uint flags);
}
