using Microsoft.Win32;
using System.Globalization;
using System.Runtime.InteropServices;

namespace RdpManager.RemoteAudio
{
    internal static class TextClipboardPolicy
    {
        private const string PolicyKey = @"SOFTWARE\Policies\Microsoft\Windows NT\Terminal Services";

        internal static string Sequence()
        {
            return GetClipboardSequenceNumber().ToString(CultureInfo.InvariantCulture);
        }

        [DllImport("user32.dll")]
        private static extern uint GetClipboardSequenceNumber();

        internal static bool Allows(bool toRemote)
        {
            return Allows(toRemote, files: false);
        }

        internal static bool Allows(bool toRemote, bool files)
        {
            var direction = toRemote ? "CSClipLevel" : "SCClipLevel";
            using (var listener = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Terminal Server\WinStations\RDP-Tcp"))
            {
                return AllowsKey(listener, direction, files) &&
                    Allows(Registry.LocalMachine, direction, files) && Allows(Registry.CurrentUser, direction, files);
            }
        }

        private static bool Allows(RegistryKey hive, string direction, bool files)
        {
            using (var key = hive.OpenSubKey(PolicyKey))
                return AllowsKey(key, direction, files);
        }

        private static bool AllowsKey(RegistryKey key, string direction, bool files)
        {
            if (key == null)
                return true;
            object restriction = key.GetValue(direction);
            return !Equals(key.GetValue("fDisableClip"), 1) &&
                (files ? restriction == null && !Equals(key.GetValue("fDisableCdm"), 1) : !Equals(restriction, 0));
        }
    }
}
