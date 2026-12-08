using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace BatteryTray
{
    /// <summary>
    /// Generic engine for vendor (proprietary 2.4GHz dongle) protocols described in devices.json.
    /// Requests go only to collections whose VID:PID *and* usage page/usage match a database entry,
    /// so unknown devices are never sent anything.
    /// </summary>
    public class DbProvider : IBatteryProvider
    {
        readonly Func<DeviceDb> db;
        readonly Func<bool> useUnverified;
        public DbProvider(Func<DeviceDb> db, Func<bool> useUnverified) { this.db = db; this.useUnverified = useUnverified; }

        public void Read(List<Native.HidInfo> hid, List<DeviceBattery> output)
        {
            var database = db();
            bool allowUnverified = useUnverified();
            var done = new HashSet<int>();
            foreach (var def in database.Devices)
            {
                int key = (def.Vid << 16) | def.Pid;
                if (done.Contains(key)) continue;
                foreach (var c in hid)
                {
                    if (c.Vid != def.Vid || c.Pid != def.Pid || c.Caps.UsagePage != def.UsagePage || c.Caps.Usage != def.Usage) continue;
                    var dev = new DeviceBattery
                    {
                        Name = !string.IsNullOrEmpty(c.Product) ? c.Product.Trim() : def.Model, Brand = def.Brand, Type = def.Type, Key = key,
                        Source = "2.4G", BatteryMah = def.BatteryMah,
                    };
                    int pct; bool charging;
                    if (def.Unverified && !allowUnverified) dev.Note = "entri belum terverifikasi (nonaktif)";
                    else if (Query(c, def, out pct, out charging)) { dev.Percent = pct; dev.Charging = charging; }
                    else dev.Note = "tidur / tidak terhubung";
                    output.Add(dev);
                    done.Add(key);
                    break;
                }
            }
        }

        static bool Query(Native.HidInfo c, DeviceDef def, out int pct, out bool charging)
        {
            pct = -1; charging = false;
            uint flags = def.ReadVia == "input" ? Native.FILE_FLAG_OVERLAPPED : 0;
            using (var h = Native.CreateFile(c.Path, Native.GENERIC_READ | Native.GENERIC_WRITE, Native.FILE_SHARE_RW, IntPtr.Zero, Native.OPEN_EXISTING, flags, IntPtr.Zero))
            {
                if (h.IsInvalid) return false;
                FileStream fs = def.ReadVia == "input" ? new FileStream(h, FileAccess.ReadWrite, 64, true) : null;
                try
                {
                    for (int attempt = 1; attempt <= def.Retries; attempt++)
                    {
                        if (fs != null) Native.HidD_FlushQueue(h);
                        foreach (var st in def.Steps)
                            if (!Send(h, fs, c, st)) return false;

                        byte[] r = null;
                        if (def.ReadVia == "feature")
                        {
                            Thread.Sleep(def.SettleMs * attempt);
                            int len = c.Caps.FeatureReportByteLength;
                            if (len <= 0) return false;
                            r = new byte[len]; r[0] = def.ReportId;
                            if (!Native.HidD_GetFeature(h, r, len)) r = null;
                            if (r != null && !Matches(r, def)) r = null;
                        }
                        else r = ReadMatching(fs, c.Caps.InputReportByteLength, def, 150 + def.SettleMs * attempt);

                        if (r != null && Parse(r, def, out pct, out charging)) return true;
                    }
                    return false;
                }
                finally { if (fs != null) fs.Dispose(); }
            }
        }

        static bool Send(SafeFileHandle h, FileStream fs, Native.HidInfo c, ProtoStep st)
        {
            int len = st.Send == "feature" ? c.Caps.FeatureReportByteLength : c.Caps.OutputReportByteLength;
            if (len <= 0 || st.Data.Length > len) return false;
            var buf = new byte[len];
            Array.Copy(st.Data, buf, st.Data.Length);
            if (st.Send == "feature") return Native.HidD_SetFeature(h, buf, len);
            if (fs != null) { try { fs.Write(buf, 0, len); return true; } catch { } }
            return Native.HidD_SetOutputReport(h, buf, len);
        }

        /// <summary>Read input reports until one matches <c>expect</c> or the timeout passes.</summary>
        static byte[] ReadMatching(FileStream fs, int len, DeviceDef def, int timeoutMs)
        {
            if (fs == null || len <= 0) return null;
            var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
            while (true)
            {
                int left = (int)(deadline - DateTime.UtcNow).TotalMilliseconds;
                if (left <= 0) return null;
                var buf = new byte[len];
                var ar = fs.BeginRead(buf, 0, len, null, null);
                if (!ar.AsyncWaitHandle.WaitOne(left))
                {
                    Native.CancelIoEx(fs.SafeFileHandle, IntPtr.Zero);
                    try { fs.EndRead(ar); } catch { }
                    return null;
                }
                int n;
                try { n = fs.EndRead(ar); } catch { return null; }
                if (n > 0 && (def.ReportId == 0 || buf[0] == def.ReportId) && Matches(buf, def)) return buf;
            }
        }

        static bool Matches(byte[] r, DeviceDef def)
        {
            foreach (var kv in def.Expect)
                if (kv.Key >= r.Length || r[kv.Key] != kv.Value) return false;
            return true;
        }

        static bool Parse(byte[] r, DeviceDef def, out int pct, out bool charging)
        {
            pct = -1; charging = false;
            if (def.Level < 0 || def.Level >= r.Length) return false;
            int raw = r[def.Level];
            if (raw == 0 && def.ZeroMeansUnknown) return false;
            pct = Math.Max(0, Math.Min(100, raw * 100 / Math.Max(1, def.LevelScale)));
            if (def.ChargingByte >= 0 && def.ChargingByte < r.Length) charging = def.ChargingValues.Contains(r[def.ChargingByte]);
            return true;
        }
    }
}
