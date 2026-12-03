using System;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace RdpManager.RemoteAudio
{
    internal sealed class LocalCompressionPolicy : IDisposable
    {
        internal const string KeyPath = @"SOFTWARE\Policies\Microsoft\Windows NT\Terminal Services";
        internal const string ValueName = "MaxCompressionLevel";
        private IGroupPolicyObject policy;
        private RegistryKey root;

        internal LocalCompressionPolicy(bool useGroupPolicy)
        {
            if (!useGroupPolicy)
            {
                root = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine,
                    Environment.Is64BitOperatingSystem ? RegistryView.Registry64 : RegistryView.Default);
                return;
            }

            try
            {
                policy = (IGroupPolicyObject)Activator.CreateInstance(
                    Type.GetTypeFromCLSID(new Guid("EA502722-A23D-11D1-A7D3-0000F87571E3"), true));
                policy.OpenLocalMachineGpo(1); // GPO_OPEN_LOAD_REGISTRY
                IntPtr handle;
                policy.GetRegistryKey(2, out handle); // GPO_SECTION_MACHINE
                root = RegistryKey.FromHandle(new SafeRegistryHandle(handle, true));
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        internal int? Read()
        {
            using (RegistryKey key = root.OpenSubKey(KeyPath))
            {
                object value = key == null ? null : key.GetValue(ValueName);
                if (value == null)
                    return null;
                if (key.GetValueKind(ValueName) != RegistryValueKind.DWord)
                    throw new InvalidOperationException(ValueName + " が REG_DWORD ではありません。");
                return (int)value;
            }
        }

        internal void Write(int? value)
        {
            if (value.HasValue)
            {
                using (RegistryKey key = root.CreateSubKey(KeyPath))
                    key.SetValue(ValueName, value.Value, RegistryValueKind.DWord);
            }
            else
            {
                using (RegistryKey key = root.OpenSubKey(KeyPath, true))
                    if (key != null)
                        key.DeleteValue(ValueName, false);
            }

            if (policy != null)
            {
                Guid extension = new Guid("35378EAC-683F-11D2-A89A-00C04FBBCFA2");
                Guid editor = new Guid("0F6B957D-509E-11D1-A7CC-0000F87571E3");
                policy.Save(true, true, ref extension, ref editor);
            }
        }

        public void Dispose()
        {
            if (root != null)
                root.Dispose();
            if (policy != null)
                Marshal.FinalReleaseComObject(policy);
        }

        // Vtable order from Windows SDK gpedit.h. HRESULT failures are marshaled as exceptions.
        [ComImport, Guid("EA502723-A23D-11D1-A7D3-0000F87571E3"),
         InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IGroupPolicyObject
        {
            void New([MarshalAs(UnmanagedType.LPWStr)] string domain, [MarshalAs(UnmanagedType.LPWStr)] string displayName, uint flags);
            void OpenDsGpo([MarshalAs(UnmanagedType.LPWStr)] string path, uint flags);
            void OpenLocalMachineGpo(uint flags);
            void OpenRemoteMachineGpo([MarshalAs(UnmanagedType.LPWStr)] string computer, uint flags);
            void Save([MarshalAs(UnmanagedType.Bool)] bool machine, [MarshalAs(UnmanagedType.Bool)] bool add, ref Guid extension, ref Guid snapIn);
            void Delete();
            void GetName([MarshalAs(UnmanagedType.LPWStr)] StringBuilder name, int capacity);
            void GetDisplayName([MarshalAs(UnmanagedType.LPWStr)] StringBuilder name, int capacity);
            void SetDisplayName([MarshalAs(UnmanagedType.LPWStr)] string name);
            void GetPath([MarshalAs(UnmanagedType.LPWStr)] StringBuilder path, int capacity);
            void GetDsPath(uint section, [MarshalAs(UnmanagedType.LPWStr)] StringBuilder path, int capacity);
            void GetFileSysPath(uint section, [MarshalAs(UnmanagedType.LPWStr)] StringBuilder path, int capacity);
            void GetRegistryKey(uint section, out IntPtr key);
        }
    }
}
