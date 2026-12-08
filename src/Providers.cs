using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;

namespace BatteryTray
{
    public class DeviceBattery
    {
        public string Name;
        public int Percent = -1;      // -1 = unknown
        public bool Charging;
        public string Source;         // "Bluetooth", "HID", vendor name...
        public string Note;           // e.g. "tertidur / tidak terhubung"
        public string Brand;          // "AJAZZ"
        public string Type;           // mouse | keyboard | headset
        public int Key;               // VID<<16|PID, 0 if unknown
        public int? BatteryMah;       // rated capacity from the database, if known
        public bool Supported = true; // false = detected, but no battery protocol known
    }

    public interface IBatteryProvider
    {
        void Read(List<Native.HidInfo> hid, List<DeviceBattery> output);
    }

    /// <summary>
    /// Bluetooth Classic &amp; BLE devices: Windows stores the level in DEVPKEY_Bluetooth_Battery
    /// (same value the Settings app shows). Costs one SetupAPI enumeration, no radio traffic.
    /// </summary>
    public class BluetoothProvider : IBatteryProvider
    {
        public void Read(List<Native.HidInfo> hid, List<DeviceBattery> output)
        {
            IntPtr set = Native.SetupDiGetClassDevs(IntPtr.Zero, null, IntPtr.Zero, Native.DIGCF_ALLCLASSES | Native.DIGCF_PRESENT);
            if (set == IntPtr.Zero || set == new IntPtr(-1)) return;
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                for (int i = 0; ; i++)
                {
                    var d = new Native.SP_DEVINFO_DATA(); d.cbSize = Marshal.SizeOf(d);
                    if (!Native.SetupDiEnumDeviceInfo(set, i, ref d)) break;
                    var lvl = Native.GetProp(set, ref d, Native.KeyBatteryLevel);
                    if (lvl == null || lvl.Length < 1) continue;
                    string name = Native.GetPropString(set, ref d, Native.KeyFriendlyName)
                               ?? Native.GetPropString(set, ref d, Native.KeyDeviceDesc) ?? "Perangkat Bluetooth";
                    if (!seen.Add(name)) continue; // BT devices expose the value on several child nodes
                    output.Add(new DeviceBattery { Name = name, Percent = Math.Min(100, (int)lvl[0]), Source = "Bluetooth" });
                }
            }
            finally { Native.SetupDiDestroyDeviceInfoList(set); }
        }
    }

    /// <summary>
    /// USB/2.4GHz devices that follow the HID spec and declare a battery usage
    /// (Generic Device Controls 0x06:0x20 "Battery Strength", or Battery System page 0x85).
    /// </summary>
    public class HidStandardProvider : IBatteryProvider
    {
        static bool IsBatteryUsage(ushort page, ushort usage)
        {
            return (page == 0x06 && usage == 0x20) || (page == 0x85 && (usage == 0x65 || usage == 0x66));
        }

        public void Read(List<Native.HidInfo> hid, List<DeviceBattery> output)
        {
            foreach (var info in hid)
            {
                if (info.Caps.NumberInputValueCaps == 0 && info.Caps.NumberFeatureValueCaps == 0) continue;
                using (var h = Native.CreateFile(info.Path, Native.GENERIC_READ | Native.GENERIC_WRITE, Native.FILE_SHARE_RW, IntPtr.Zero, Native.OPEN_EXISTING, 0, IntPtr.Zero))
                {
                    if (h.IsInvalid) continue;
                    IntPtr pp;
                    if (!Native.HidD_GetPreparsedData(h, out pp)) continue;
                    try
                    {
                        foreach (int type in new[] { Native.HidP_Feature, Native.HidP_Input })
                        {
                            ushort n = 128; var vc = new Native.HIDP_VALUE_CAPS[128];
                            if (Native.HidP_GetValueCaps(type, vc, ref n, pp) != Native.HIDP_STATUS_SUCCESS) continue;
                            for (int k = 0; k < n; k++)
                            {
                                if (!IsBatteryUsage(vc[k].UsagePage, vc[k].UsageMin)) continue;
                                int len = type == Native.HidP_Feature ? info.Caps.FeatureReportByteLength : info.Caps.InputReportByteLength;
                                var rep = new byte[len]; rep[0] = vc[k].ReportID;
                                bool ok = type == Native.HidP_Feature ? Native.HidD_GetFeature(h, rep, len) : Native.HidD_GetInputReport(h, rep, len);
                                if (!ok) continue;
                                uint raw;
                                if (Native.HidP_GetUsageValue(type, vc[k].UsagePage, vc[k].LinkCollection, vc[k].UsageMin, out raw, pp, rep, len) != Native.HIDP_STATUS_SUCCESS) continue;
                                int min = vc[k].LogicalMin, max = vc[k].LogicalMax;
                                int pct = max > min ? (int)Math.Round(((int)raw - min) * 100.0 / (max - min)) : (int)raw;
                                output.Add(new DeviceBattery { Name = info.Product ?? "Perangkat HID", Percent = Math.Max(0, Math.Min(100, pct)), Source = "HID" });
                                goto next;
                            }
                        }
                    }
                    finally { Native.HidD_FreePreparsedData(pp); }
                }
            next:;
            }
        }
    }
}
