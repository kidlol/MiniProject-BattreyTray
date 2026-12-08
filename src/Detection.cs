using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace BatteryTray
{
    /// <summary>A physical USB device (dongle) assembled from its HID collections.</summary>
    public class DetectedDevice
    {
        public int Key; public ushort Vid, Pid;
        public string Product, Brand, Type;   // Type: mouse | keyboard | headset | perangkat
        public bool LooksWireless, InDatabase;
        public override string ToString()
        {
            return string.Format("{0:X4}:{1:X4}  {2} · {3} · {4}{5}", Vid, Pid, Brand ?? "?", Type, Product ?? "?",
                LooksWireless ? " · wireless" : "");
        }
    }

    public static class Detection
    {
        static readonly Guid MediaClass = new Guid("4d36e96c-e325-11ce-bfc1-08002be10318");
        static readonly Regex WirelessWords = new Regex(@"2\.4|wireless|receiver|dongle|nano|lightspeed|hyperspeed|unifying|slipstream|quantum|tri-?mode|\bRF\b", RegexOptions.IgnoreCase);
        static readonly Regex MiRegex = new Regex(@"&mi_([0-9a-f]{2})", RegexOptions.IgnoreCase);
        static readonly Regex ColRegex = new Regex(@"&col([0-9a-f]{2})", RegexOptions.IgnoreCase);

        public static List<DetectedDevice> Identify(List<Native.HidInfo> hid, DeviceDb db)
        {
            var audio = AudioVidPids();
            var map = new Dictionary<int, List<Native.HidInfo>>();
            foreach (var c in hid)
            {
                if (c.Vid == 0) continue;   // I2C / ACPI built-ins (touchpad etc.)
                int key = (c.Vid << 16) | c.Pid;
                List<Native.HidInfo> l;
                if (!map.TryGetValue(key, out l)) map[key] = l = new List<Native.HidInfo>();
                l.Add(c);
            }

            var result = new List<DetectedDevice>();
            foreach (var kv in map)
            {
                var cols = kv.Value;
                var d = new DetectedDevice { Key = kv.Key, Vid = cols[0].Vid, Pid = cols[0].Pid };
                foreach (var c in cols) if (!string.IsNullOrEmpty(c.Product)) { d.Product = c.Product.Trim(); break; }

                // An entry counts only if the device also exposes the entry's collection: some VID:PIDs
                // (e.g. Apple's 05AC:024F) are reused by unrelated keyboards from several makers.
                DeviceDef def = null;
                foreach (var x in db.Devices)
                {
                    if (x.Vid != d.Vid || x.Pid != d.Pid) continue;
                    foreach (var c in cols) if (c.Caps.UsagePage == x.UsagePage && c.Caps.Usage == x.Usage) { def = x; break; }
                    if (def != null) break;
                }
                d.InDatabase = def != null;
                d.Brand = def != null && def.Brand != null ? def.Brand : GuessBrand(d, db);
                d.Type = def != null && !string.IsNullOrEmpty(def.Type) ? def.Type : GuessType(d, cols, audio.Contains(kv.Key));
                d.LooksWireless = d.InDatabase || (d.Product != null && WirelessWords.IsMatch(d.Product));
                result.Add(d);
            }
            return result;
        }

        // VIDs commonly borrowed by other makers' receivers: trust the product string over the VID owner.
        static readonly HashSet<ushort> BorrowedVids = new HashSet<ushort> { 0x05AC, 0x0C45, 0x258A, 0x248A, 0x25A7, 0x1D57, 0x3554, 0x373B };

        static string GuessBrand(DetectedDevice d, DeviceDb db)
        {
            string vendor; db.Vendors.TryGetValue(d.Vid, out vendor);
            string first = null;
            if (!string.IsNullOrEmpty(d.Product))
            {
                var m = Regex.Match(d.Product, @"^[A-Za-z][A-Za-z0-9]+");
                if (m.Success && !Regex.IsMatch(m.Value, "^(USB|HID|Wireless|Gaming|Mouse|Keyboard|Receiver|Device|Generic|HIDI2C)$", RegexOptions.IgnoreCase)) first = m.Value;
            }
            if (vendor != null && d.Product != null && d.Product.IndexOf(vendor.Split(' ', '/')[0], StringComparison.OrdinalIgnoreCase) >= 0) return vendor;
            if (BorrowedVids.Contains(d.Vid) || vendor == null) return first ?? vendor;
            return vendor;
        }

        static string GuessType(DetectedDevice d, List<Native.HidInfo> cols, bool hasAudio)
        {
            string p = (d.Product ?? "").ToLowerInvariant();
            if (hasAudio || Regex.IsMatch(p, "headset|headphone|earbud|earphone|buds|audio")) return "headset";
            if (Regex.IsMatch(p, "mouse|mice")) return "mouse";
            if (Regex.IsMatch(p, "keyboard|kbd|keeb")) return "keyboard";

            // otherwise: primary usage of the first interface / first collection
            Native.HidInfo first = null; int best = int.MaxValue;
            foreach (var c in cols)
            {
                if (c.Caps.UsagePage != 0x01 || (c.Caps.Usage != 0x02 && c.Caps.Usage != 0x06)) continue;
                var mi = MiRegex.Match(c.Path); var col = ColRegex.Match(c.Path);
                int rank = (mi.Success ? Convert.ToInt32(mi.Groups[1].Value, 16) : 0) * 256 + (col.Success ? Convert.ToInt32(col.Groups[1].Value, 16) : 0);
                if (rank < best) { best = rank; first = c; }
            }
            if (first == null) return "perangkat";
            return first.Caps.Usage == 0x02 ? "mouse" : "keyboard";
        }

        /// <summary>VID:PID of present USB devices that also expose an audio (MEDIA class) function.</summary>
        static HashSet<int> AudioVidPids()
        {
            var set = new HashSet<int>();
            IntPtr h = Native.SetupDiGetClassDevs(IntPtr.Zero, "USB", IntPtr.Zero, Native.DIGCF_ALLCLASSES | Native.DIGCF_PRESENT);
            if (h == IntPtr.Zero || h == new IntPtr(-1)) return set;
            try
            {
                var rx = new Regex(@"VID_([0-9A-F]{4})&PID_([0-9A-F]{4})", RegexOptions.IgnoreCase);
                for (int i = 0; ; i++)
                {
                    var d = new Native.SP_DEVINFO_DATA(); d.cbSize = Marshal.SizeOf(d);
                    if (!Native.SetupDiEnumDeviceInfo(h, i, ref d)) break;
                    if (d.ClassGuid != MediaClass) continue;
                    var sb = new StringBuilder(512); int req;
                    if (!Native.SetupDiGetDeviceInstanceId(h, ref d, sb, sb.Capacity, out req)) continue;
                    var m = rx.Match(sb.ToString());
                    if (m.Success) set.Add((Convert.ToInt32(m.Groups[1].Value, 16) << 16) | Convert.ToInt32(m.Groups[2].Value, 16));
                }
            }
            finally { Native.SetupDiDestroyDeviceInfoList(h); }
            return set;
        }

        public static string TypeLabel(string t)
        {
            switch (t) { case "mouse": return "Mouse"; case "keyboard": return "Keyboard"; case "headset": return "Headset"; default: return "Perangkat"; }
        }
    }
}
