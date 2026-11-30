using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;

namespace RdpManager.RemoteAudio
{
    internal sealed class AudioDeviceException : Exception
    {
        internal AudioDeviceException(string message) : base(message)
        {
        }
    }

    internal sealed class RenderDevice
    {
        internal string Id;
        internal string Name;
        internal bool IsDefault;
    }

    internal sealed class RenderDevices : IDisposable
    {
        private const uint ActiveDevice = 1;
        private const int NotFound = unchecked((int)0x80070490);
        private const ushort WideString = 31;
        private const uint MaximumDevices = 128;
        private static readonly PropertyKey FriendlyName = new PropertyKey
        {
            Format = new Guid("A45C254E-DF1C-4EFD-8020-67D146A850E0"),
            PropertyId = 14
        };
        private readonly IMMDeviceEnumerator enumerator = (IMMDeviceEnumerator)new MMDeviceEnumerator();

        internal IList<RenderDevice> List()
        {
            string defaultId = GetDefault(Role.Multimedia);
            IMMDeviceCollection collection;
            enumerator.EnumAudioEndpoints(DataFlow.Render, ActiveDevice, out collection);
            try
            {
                uint count;
                collection.GetCount(out count);
                if (count > MaximumDevices)
                    throw new AudioDeviceException("再生デバイスの台数が上限を超えています。");

                var devices = new List<RenderDevice>((int)count);
                for (uint index = 0; index < count; index++)
                {
                    IMMDevice device;
                    collection.Item(index, out device);
                    try
                    {
                        string id;
                        device.GetId(out id);
                        devices.Add(new RenderDevice { Id = id, Name = ReadName(device, id), IsDefault = id == defaultId });
                    }
                    finally
                    {
                        Marshal.ReleaseComObject(device);
                    }
                }

                return devices.OrderBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
            }
            finally
            {
                Marshal.ReleaseComObject(collection);
            }
        }

        internal void Set(string id)
        {
            if (!List().Any(device => device.Id == id))
                throw new AudioDeviceException("指定された再生デバイスは現在利用できません。");

            string oldConsole = GetDefault(Role.Console);
            string oldMultimedia = GetDefault(Role.Multimedia);
            if (oldConsole == id && oldMultimedia == id)
                return;

            var policy = (IPolicyConfig)new PolicyConfigClient();
            try
            {
                if (oldConsole != id)
                    Assign(policy, id, Role.Console);
                if (oldMultimedia != id)
                    Assign(policy, id, Role.Multimedia);
                if (GetDefault(Role.Console) != id || GetDefault(Role.Multimedia) != id)
                    throw new AudioDeviceException("変更した再生デバイスを確認できません。");
            }
            catch (Exception)
            {
                bool consoleRestored = TryRestore(policy, oldConsole, Role.Console);
                bool multimediaRestored = TryRestore(policy, oldMultimedia, Role.Multimedia);
                throw new AudioDeviceException(consoleRestored && multimediaRestored
                    ? "既定の再生デバイスを変更できません。変更前の設定を確認しました。"
                    : "再生デバイスの変更に失敗し、以前の設定への復元を確認できません。");
            }
            finally
            {
                Marshal.ReleaseComObject(policy);
            }
        }

        private string GetDefault(Role role)
        {
            IMMDevice endpoint;
            int result = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, role, out endpoint);
            if (result == NotFound)
                return null;
            Marshal.ThrowExceptionForHR(result);
            try
            {
                string id;
                endpoint.GetId(out id);
                return id;
            }
            finally
            {
                Marshal.ReleaseComObject(endpoint);
            }
        }

        private bool TryRestore(IPolicyConfig policy, string previous, Role role)
        {
            try
            {
                if (GetDefault(role) == previous)
                    return true;
                if (previous == null)
                    return false;
                Assign(policy, previous, role);
                return GetDefault(role) == previous;
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static void Assign(IPolicyConfig policy, string id, Role role)
        {
            Marshal.ThrowExceptionForHR(policy.SetDefaultEndpoint(id, role));
        }

        private static string ReadName(IMMDevice device, string id)
        {
            IPropertyStore store;
            device.OpenPropertyStore(0, out store);
            try
            {
                var key = FriendlyName;
                PropertyVariant value;
                store.GetValue(ref key, out value);
                try
                {
                    string name = value.Type == WideString ? Marshal.PtrToStringUni(value.Data) : null;
                    return string.IsNullOrWhiteSpace(name) ? id : name;
                }
                finally
                {
                    PropVariantClear(ref value);
                }
            }
            finally
            {
                Marshal.ReleaseComObject(store);
            }
        }

        public void Dispose()
        {
            Marshal.ReleaseComObject(enumerator);
        }

        [DllImport("ole32.dll", ExactSpelling = true)]
        private static extern int PropVariantClear(ref PropertyVariant value);

        private enum DataFlow { Render = 0 }
        private enum Role { Console = 0, Multimedia = 1 }

        [StructLayout(LayoutKind.Sequential)]
        private struct PropertyKey
        {
            internal Guid Format;
            internal uint PropertyId;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct PropertyVariant
        {
            internal ushort Type;
            private readonly ushort reserved1;
            private readonly ushort reserved2;
            private readonly ushort reserved3;
            internal IntPtr Data;
            private readonly IntPtr additionalData;
        }

        [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
        private class MMDeviceEnumerator { }

        [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IMMDeviceEnumerator
        {
            void EnumAudioEndpoints(DataFlow flow, uint states, out IMMDeviceCollection endpoints);
            [PreserveSig] int GetDefaultAudioEndpoint(DataFlow flow, Role role, out IMMDevice device);
        }

        [ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IMMDeviceCollection
        {
            void GetCount(out uint count);
            void Item(uint index, out IMMDevice device);
        }

        [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IMMDevice
        {
            void Activate(ref Guid iid, uint context, IntPtr parameters, out IntPtr instance);
            void OpenPropertyStore(uint access, out IPropertyStore store);
            void GetId([MarshalAs(UnmanagedType.LPWStr)] out string id);
        }

        [ComImport, Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IPropertyStore
        {
            void GetCount(out uint count);
            void GetAt(uint index, out PropertyKey key);
            void GetValue(ref PropertyKey key, out PropertyVariant value);
        }

        // Windows implements this interface, but Microsoft does not document or guarantee it.
        [ComImport, Guid("870AF99C-171D-4F9E-AF0D-E63DF40C2BC9")]
        private class PolicyConfigClient { }

        [ComImport, Guid("F8679F50-850A-41CF-9C72-430F290290C8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IPolicyConfig
        {
            // Preserve the native vtable positions. This helper only calls SetDefaultEndpoint.
            [PreserveSig] int GetMixFormat();
            [PreserveSig] int GetDeviceFormat();
            [PreserveSig] int ResetDeviceFormat();
            [PreserveSig] int SetDeviceFormat();
            [PreserveSig] int GetProcessingPeriod();
            [PreserveSig] int SetProcessingPeriod();
            [PreserveSig] int GetShareMode();
            [PreserveSig] int SetShareMode();
            [PreserveSig] int GetPropertyValue();
            [PreserveSig] int SetPropertyValue();
            [PreserveSig] int SetDefaultEndpoint([MarshalAs(UnmanagedType.LPWStr)] string deviceId, Role role);
        }
    }
}
