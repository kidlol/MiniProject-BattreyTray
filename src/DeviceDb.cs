using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Web.Script.Serialization;
using Microsoft.Win32;

namespace BatteryTray
{
    /// <summary>One step of a vendor protocol: a constant request.</summary>
    public class ProtoStep { public string Send; public byte[] Data; }

    public class DeviceDef
    {
        public ushort Vid, Pid;
        public string Brand, Model, Type, Source;
        public int? BatteryMah;
        public bool Unverified;
        public ushort UsagePage, Usage;
        public List<ProtoStep> Steps = new List<ProtoStep>();
        public string ReadVia;            // "feature" | "input"
        public byte ReportId;
        public Dictionary<int, byte> Expect = new Dictionary<int, byte>();
        public int Level = -1, LevelScale = 100, ChargingByte = -1;
        public bool ZeroMeansUnknown;
        public HashSet<byte> ChargingValues = new HashSet<byte>();
        public int Retries = 3, SettleMs = 30;
    }

    /// <summary>
    /// devices.json: protocols as data. Lookup order: synced copy in %APPDATA%\BatteryTray, then the
    /// copy next to the exe - whichever has the higher "version".
    /// </summary>
    public class DeviceDb
    {
        public int Version;
        public string Updated;
        public string DefaultSyncUrl;   // "syncUrl" in devices.json: where the maintained copy lives
        public Dictionary<ushort, string> Vendors = new Dictionary<ushort, string>();
        public List<DeviceDef> Devices = new List<DeviceDef>();
        public string LoadedFrom;

        static readonly string AppDataDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "BatteryTray");
        static string SyncedPath { get { return Path.Combine(AppDataDir, "devices.json"); } }
        static string BundledPath { get { return Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "devices.json"); } }

        public static DeviceDb Load()
        {
            DeviceDb best = null;
            foreach (var p in new[] { SyncedPath, BundledPath })
            {
                try
                {
                    if (!File.Exists(p)) continue;
                    var db = Parse(File.ReadAllText(p));
                    db.LoadedFrom = p;
                    if (best == null || db.Version > best.Version) best = db;
                }
                catch { /* a broken file must not stop the app */ }
            }
            return best ?? new DeviceDb();
        }

        // ---------- sync ----------
        const string RegKey = @"Software\BatteryTray";

        public static string SyncUrl
        {
            get { using (var k = Registry.CurrentUser.OpenSubKey(RegKey)) return k == null ? null : k.GetValue("SyncUrl") as string; }
            set { using (var k = Registry.CurrentUser.CreateSubKey(RegKey)) k.SetValue("SyncUrl", value ?? ""); }
        }

        /// <summary>Downloads devices.json from url, validates it, stores it in AppData. Returns the parsed db.</summary>
        public static DeviceDb Sync(string url)
        {
            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            string json;
            using (var wc = new WebClient())
            {
                wc.Encoding = System.Text.Encoding.UTF8;
                wc.Headers[HttpRequestHeader.UserAgent] = "BatteryTray";
                json = wc.DownloadString(url);
            }
            if (json.Length > 2 * 1024 * 1024) throw new InvalidDataException("File terlalu besar.");
            var db = Parse(json);                       // throws if invalid -> nothing saved
            if (db.Devices.Count == 0) throw new InvalidDataException("Database kosong.");
            Directory.CreateDirectory(AppDataDir);
            File.WriteAllText(SyncedPath + ".tmp", json);
            if (File.Exists(SyncedPath)) File.Delete(SyncedPath);
            File.Move(SyncedPath + ".tmp", SyncedPath);
            db.LoadedFrom = SyncedPath;
            return db;
        }

        // ---------- parsing ----------
        static ushort Hex16(object o) { return ushort.Parse(Convert.ToString(o).Trim(), NumberStyles.HexNumber); }
        static byte Hex8(object o) { return byte.Parse(Convert.ToString(o).Trim(), NumberStyles.HexNumber); }

        static byte[] HexBytes(string s)
        {
            var parts = s.Split(new[] { ' ', ',', '-' }, StringSplitOptions.RemoveEmptyEntries);
            var b = new byte[parts.Length];
            for (int i = 0; i < parts.Length; i++) b[i] = byte.Parse(parts[i], NumberStyles.HexNumber);
            return b;
        }

        static object Get(Dictionary<string, object> d, string k) { object v; return d != null && d.TryGetValue(k, out v) ? v : null; }

        public static DeviceDb Parse(string json)
        {
            var ser = new JavaScriptSerializer { MaxJsonLength = 4 * 1024 * 1024 };
            var root = ser.Deserialize<Dictionary<string, object>>(json);
            var db = new DeviceDb();
            db.Version = Convert.ToInt32(Get(root, "version") ?? 0);
            db.Updated = Get(root, "updated") as string;
            var su = Get(root, "syncUrl") as string;
            if (!string.IsNullOrWhiteSpace(su) && su.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) db.DefaultSyncUrl = su.Trim();

            var vendors = Get(root, "vendors") as Dictionary<string, object>;
            if (vendors != null)
                foreach (var kv in vendors)
                    try { db.Vendors[Hex16(kv.Key)] = Convert.ToString(kv.Value); } catch { }

            var devs = Get(root, "devices") as System.Collections.ArrayList;
            if (devs != null)
                foreach (Dictionary<string, object> d in devs)
                {
                    try { db.Devices.Add(ParseDevice(d)); }
                    catch { /* skip malformed entry, keep the rest */ }
                }
            return db;
        }

        static DeviceDef ParseDevice(Dictionary<string, object> d)
        {
            var x = new DeviceDef
            {
                Vid = Hex16(Get(d, "vid")), Pid = Hex16(Get(d, "pid")),
                Brand = Get(d, "brand") as string, Model = Get(d, "model") as string,
                Type = (Get(d, "type") as string ?? "").ToLowerInvariant(), Source = Get(d, "source") as string,
                Unverified = Get(d, "unverified") is bool && (bool)Get(d, "unverified"),
            };
            var mah = Get(d, "batteryMah"); if (mah != null) x.BatteryMah = Convert.ToInt32(mah);
            var col = (Dictionary<string, object>)Get(d, "collection");
            x.UsagePage = Hex16(Get(col, "usagePage")); x.Usage = Hex16(Get(col, "usage"));

            foreach (Dictionary<string, object> s in (System.Collections.ArrayList)Get(d, "steps"))
            {
                var st = new ProtoStep { Send = ((string)Get(s, "send")).ToLowerInvariant(), Data = HexBytes((string)Get(s, "data")) };
                if ((st.Send != "feature" && st.Send != "output") || st.Data.Length == 0) throw new InvalidDataException("bad step");
                x.Steps.Add(st);
            }
            if (x.Steps.Count == 0) throw new InvalidDataException("no steps");

            var r = (Dictionary<string, object>)Get(d, "read");
            x.ReadVia = ((string)Get(r, "via")).ToLowerInvariant();
            if (x.ReadVia != "feature" && x.ReadVia != "input") throw new InvalidDataException("bad read.via");
            if (Get(r, "reportId") != null) x.ReportId = Hex8(Get(r, "reportId"));
            var exp = Get(r, "expect") as Dictionary<string, object>;
            if (exp != null) foreach (var kv in exp) x.Expect[int.Parse(kv.Key)] = Hex8(kv.Value);
            x.Level = Convert.ToInt32(Get(r, "level"));
            if (Get(r, "levelScale") != null) x.LevelScale = Convert.ToInt32(Get(r, "levelScale"));
            x.ZeroMeansUnknown = Get(r, "zeroMeansUnknown") is bool && (bool)Get(r, "zeroMeansUnknown");
            if (Get(r, "chargingByte") != null) x.ChargingByte = Convert.ToInt32(Get(r, "chargingByte"));
            var cv = Get(r, "chargingValues") as System.Collections.ArrayList;
            if (cv != null) foreach (var v in cv) x.ChargingValues.Add(Hex8(v));

            if (Get(d, "retries") != null) x.Retries = Math.Max(1, Math.Min(10, Convert.ToInt32(Get(d, "retries"))));
            if (Get(d, "settleMs") != null) x.SettleMs = Math.Max(0, Math.Min(500, Convert.ToInt32(Get(d, "settleMs"))));
            return x;
        }
    }
}
