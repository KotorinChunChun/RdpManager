using System.Runtime.InteropServices;
using RdpManager.Core;

namespace RdpManager.RemoteDesktop;

public static class AudioDevices
{
    private const uint ActiveDevice = 1;
    private const uint ReadOnly = 0;
    private const ushort WideString = 31;
    private static readonly PropertyKey FriendlyName = new()
    {
        Format = new Guid("A45C254E-DF1C-4EFD-8020-67D146A850E0"),
        PropertyId = 14,
    };

    public static IReadOnlyList<AudioChoice> List(bool capture)
    {
        var enumerator = (IMMDeviceEnumerator)new MMDeviceEnumerator();
        try
        {
            enumerator.EnumAudioEndpoints(capture ? DataFlow.Capture : DataFlow.Render, ActiveDevice, out var endpoints);
            try
            {
                endpoints.GetCount(out uint count);
                var choices = new List<AudioChoice>();
                for (uint index = 0; index < count; index++)
                {
                    endpoints.Item(index, out var endpoint);
                    try
                    {
                        choices.Add(ReadChoice(endpoint));
                    }
                    finally
                    {
                        Marshal.ReleaseComObject(endpoint);
                    }
                }

                return choices.OrderBy(choice => choice.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
            }
            finally
            {
                Marshal.ReleaseComObject(endpoints);
            }
        }
        finally
        {
            Marshal.ReleaseComObject(enumerator);
        }
    }

    private static AudioChoice ReadChoice(IMMDevice endpoint)
    {
        endpoint.GetId(out string id);
        endpoint.OpenPropertyStore(ReadOnly, out var properties);
        try
        {
            var key = FriendlyName;
            properties.GetValue(ref key, out var value);
            try
            {
                string? name = value.Type == WideString ? Marshal.PtrToStringUni(value.Data) : null;
                return new AudioChoice(id, string.IsNullOrWhiteSpace(name) ? id : name);
            }
            finally
            {
                PropVariantClear(ref value);
            }
        }
        finally
        {
            Marshal.ReleaseComObject(properties);
        }
    }

    [DllImport("ole32.dll", ExactSpelling = true)]
    private static extern int PropVariantClear(ref PropertyVariant value);

    private enum DataFlow
    {
        Render = 0,
        Capture = 1,
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PropertyKey
    {
        public Guid Format;
        public uint PropertyId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PropertyVariant
    {
        public ushort Type;
        private ushort _reserved1;
        private ushort _reserved2;
        private ushort _reserved3;
        public nint Data;
        private nint _additionalData;
    }

    [ComImport]
    [Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
    private class MMDeviceEnumerator;

    [ComImport]
    [Guid("A95664D2-9614-4F35-A746-DE8DB63617E6")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        void EnumAudioEndpoints(DataFlow dataFlow, uint states, out IMMDeviceCollection endpoints);
    }

    [ComImport]
    [Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceCollection
    {
        void GetCount(out uint count);
        void Item(uint index, out IMMDevice endpoint);
    }

    [ComImport]
    [Guid("D666063F-1587-4E43-81F1-B948E807363F")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice
    {
        void Activate(ref Guid iid, uint context, nint parameters, out nint instance);
        void OpenPropertyStore(uint access, out IPropertyStore properties);
        void GetId([MarshalAs(UnmanagedType.LPWStr)] out string id);
    }

    [ComImport]
    [Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPropertyStore
    {
        void GetCount(out uint count);
        void GetAt(uint index, out PropertyKey key);
        void GetValue(ref PropertyKey key, out PropertyVariant value);
    }
}
