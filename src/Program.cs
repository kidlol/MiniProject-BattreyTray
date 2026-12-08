using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Text;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

[assembly: System.Reflection.AssemblyTitle("BatteryTray")]
[assembly: System.Reflection.AssemblyVersion("1.1.0.0")]

namespace BatteryTray
{
    static class Program
    {
        [System.Runtime.InteropServices.DllImport("kernel32.dll")] static extern bool AttachConsole(int pid);

        [STAThread]
        static void Main(string[] args)
        {
            if (args.Length > 0 && args[0] == "--list")
            {   // console diagnostic: BatteryTray.exe --list
                AttachConsole(-1);
                var w = new System.IO.StreamWriter(Console.OpenStandardOutput()) { AutoFlush = true };
                Console.SetOut(w); Console.WriteLine();
                var snap = TrayApp.ReadAll(true);
                Console.WriteLine("Database: " + TrayApp.Db.Devices.Count + " perangkat, versi " + TrayApp.Db.Version + " (" + (TrayApp.Db.LoadedFrom ?? "tidak ada") + ")");
                Console.WriteLine("\n== Baterai ==");
                foreach (var d in snap.Batteries) Console.WriteLine(d.Source + "\t" + (d.Brand != null ? d.Brand + " " : "") + d.Name + "\t" + (d.Percent < 0 ? "?" : d.Percent + "%") + (d.Charging ? "\tcharging" : "") + (d.Note != null ? "\t" + d.Note : ""));
                Console.WriteLine("\n== Perangkat USB/HID terdeteksi ==");
                foreach (var d in snap.Detected) Console.WriteLine((d.InDatabase ? "[didukung] " : "[-]        ") + d);
                return;
            }
            bool created;
            using (new Mutex(true, "BatteryTray.SingleInstance", out created))
            {
                if (!created) return;
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                Application.Run(new TrayApp());
            }
        }
    }

    class TrayApp : ApplicationContext
    {
        const string RegKey = @"Software\BatteryTray";
        const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        const int LowThreshold = 20;

        public static volatile DeviceDb Db = DeviceDb.Load();

        static readonly IBatteryProvider[] Providers =
        {
            new BluetoothProvider(),
            new HidStandardProvider(),
            new DbProvider(() => Db, () => UseUnverified),
        };

        public class Snapshot { public List<DeviceBattery> Batteries; public List<DetectedDevice> Detected; }

        readonly NotifyIcon tray = new NotifyIcon();
        HashSet<int> knownKeys;              // VID:PID seen so far; null until the first scan
        DeviceWatcher watcher;
        bool announceNext;
        readonly System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer();
        readonly HashSet<string> warned = new HashSet<string>();
        List<DeviceBattery> last = new List<DeviceBattery>();
        PopupForm popup;
        ToolStripMenuItem startupItem;
        IntPtr currentIcon = IntPtr.Zero;
        int busy;

        public TrayApp()
        {
            var menu = new ContextMenuStrip();
            menu.Items.Add("Perbarui sekarang", null, (s, e) => RefreshAsync());
            var interval = new ToolStripMenuItem("Interval cek");
            foreach (int m in new[] { 1, 5, 15, 30 })
            {
                int mm = m;
                var it = new ToolStripMenuItem(m + " menit", null, (s, e) => SetInterval(mm));
                it.Tag = m; interval.DropDownItems.Add(it);
            }
            menu.Items.Add(interval);
            startupItem = new ToolStripMenuItem("Jalan saat Windows start", null, (s, e) => ToggleStartup());
            menu.Items.Add(startupItem);
            var startMenuItem = new ToolStripMenuItem("Tampilkan di Start Menu", null, (s, e) => ToggleStartMenu());
            menu.Items.Add(startMenuItem);
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("Perangkat terdeteksi…", null, (s, e) => ShowDetected());
            var showUnsup = new ToolStripMenuItem("Tampilkan perangkat tanpa data baterai", null, (s, e) => { ShowUnsupported = !ShowUnsupported; RefreshAsync(); });
            menu.Items.Add(showUnsup);
            var unverItem = new ToolStripMenuItem("Pakai entri belum terverifikasi", null, (s, e) => ToggleUnverified());
            menu.Items.Add(unverItem);
            menu.Items.Add("Sinkronkan database perangkat…", null, (s, e) => SyncDb());
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("Keluar", null, (s, e) => ExitThread());
            menu.Opening += (s, e) =>
            {
                startupItem.Checked = IsStartup();
                startMenuItem.Checked = System.IO.File.Exists(ShortcutPath);
                showUnsup.Checked = ShowUnsupported;
                unverItem.Checked = UseUnverified;
                foreach (ToolStripMenuItem it in interval.DropDownItems) it.Checked = (int)it.Tag == IntervalMinutes;
            };

            tray.ContextMenuStrip = menu;
            tray.Text = "Battery Tray";
            tray.MouseClick += (s, e) => { if (e.Button == MouseButtons.Left) TogglePopup(); };
            SetIcon(-1);
            tray.Visible = true;

            HealPaths();
            timer.Interval = IntervalMinutes * 60000;
            timer.Tick += (s, e) => RefreshAsync();
            timer.Start();

            // hot-plug: a dongle plugged in/out triggers a scan ~1.5 s later (driver needs a moment)
            var debounce = new System.Windows.Forms.Timer { Interval = 1500 };
            debounce.Tick += (s, e) => { debounce.Stop(); RefreshAsync(); };
            watcher = new DeviceWatcher(arrival => { if (arrival) announceNext = true; debounce.Stop(); debounce.Start(); });

            RefreshAsync();
        }

        // ---------- data ----------
        public static Snapshot ReadAll(bool showUnsupported)
        {
            var result = new List<DeviceBattery>();
            List<Native.HidInfo> hid;
            try { hid = Native.EnumerateHid(); } catch { hid = new List<Native.HidInfo>(); }
            foreach (var p in Providers)
            {
                try { p.Read(hid, result); } catch { /* one bad provider must not kill the others */ }
            }
            List<DetectedDevice> detected;
            try { detected = Detection.Identify(hid, Db); } catch { detected = new List<DetectedDevice>(); }

            if (showUnsupported)
                foreach (var d in detected)
                    if (d.LooksWireless && !d.InDatabase)
                        result.Add(new DeviceBattery { Name = d.Product ?? "Perangkat 2.4G", Brand = d.Brand, Type = d.Type, Key = d.Key, Source = "2.4G", Supported = false, Note = "baterai belum didukung" });
            return new Snapshot { Batteries = result, Detected = detected };
        }

        void RefreshAsync()
        {
            if (Interlocked.Exchange(ref busy, 1) == 1) return;
            var ctx = SynchronizationContext.Current;
            bool unsup = ShowUnsupported;
            ThreadPool.QueueUserWorkItem(_ =>
            {
                var snap = ReadAll(unsup);
                ctx.Post(__ => { Apply(snap); busy = 0; TrimMemory(); }, null);
            });
        }

        void Apply(Snapshot snap)
        {
            AnnounceNew(snap);
            var data = snap.Batteries;
            last = data;
            int lowest = -1;
            var tip = new System.Text.StringBuilder();
            foreach (var d in data)
            {
                if (d.Percent >= 0 && (lowest < 0 || d.Percent < lowest)) lowest = d.Percent;
                string line = Short(d.Name, 18) + " " + (d.Percent < 0 ? "?" : d.Percent + "%");
                if (tip.Length + line.Length + 1 <= 63) { if (tip.Length > 0) tip.Append('\n'); tip.Append(line); }

                if (d.Percent >= 0 && d.Percent <= LowThreshold && !d.Charging)
                {
                    if (warned.Add(d.Name))
                        tray.ShowBalloonTip(5000, "Baterai lemah", d.Name + " tinggal " + d.Percent + "%", ToolTipIcon.Warning);
                }
                else if (d.Percent > LowThreshold + 5) warned.Remove(d.Name);
            }
            tray.Text = tip.Length > 0 ? tip.ToString() : "Battery Tray – tidak ada perangkat";
            SetIcon(lowest);
            if (popup != null && popup.Visible) popup.SetData(last);
        }

        static string Short(string s, int n) { return s.Length <= n ? s : s.Substring(0, n - 1) + "…"; }

        // ---------- icon: lowest % drawn as number ----------
        void SetIcon(int pct)
        {
            using (var bmp = new Bitmap(32, 32))
            using (var g = Graphics.FromImage(bmp))
            {
                g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                Color c = pct < 0 ? Color.Gray : pct <= LowThreshold ? Color.FromArgb(230, 60, 50) : pct <= 50 ? Color.FromArgb(240, 170, 30) : Color.FromArgb(60, 190, 90);
                using (var b = new SolidBrush(c)) g.FillRectangle(b, 0, 26, pct < 0 ? 32 : Math.Max(3, 32 * pct / 100), 6);
                string txt = pct < 0 ? "–" : pct >= 100 ? "F" : pct.ToString();
                using (var f = new Font("Segoe UI", txt.Length > 1 ? 17f : 20f, FontStyle.Bold, GraphicsUnit.Pixel))
                using (var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
                    g.DrawString(txt, f, Brushes.White, new RectangleF(-2, -2, 36, 30), sf);
                IntPtr h = bmp.GetHicon();
                var old = tray.Icon;
                tray.Icon = Icon.FromHandle(h);
                if (currentIcon != IntPtr.Zero) Native.DestroyIcon(currentIcon);
                if (old != null) old.Dispose();
                currentIcon = h;
            }
        }

        // ---------- popup ----------
        void TogglePopup()
        {
            if (popup != null && popup.Visible) { popup.Hide(); return; }
            if (popup == null) popup = new PopupForm(() => RefreshAsync());
            popup.SetData(last);
            popup.ShowNearTray();
        }

        // ---------- settings ----------
        static int IntervalMinutes
        {
            get { using (var k = Registry.CurrentUser.OpenSubKey(RegKey)) { var v = k == null ? null : k.GetValue("IntervalMinutes"); return v is int ? (int)v : 5; } }
            set { using (var k = Registry.CurrentUser.CreateSubKey(RegKey)) k.SetValue("IntervalMinutes", value, RegistryValueKind.DWord); }
        }

        void SetInterval(int m) { IntervalMinutes = m; timer.Interval = m * 60000; }

        static bool IsStartup()
        {
            using (var k = Registry.CurrentUser.OpenSubKey(RunKey)) return k != null && k.GetValue("BatteryTray") != null;
        }

        static void ToggleStartup()
        {
            using (var k = Registry.CurrentUser.CreateSubKey(RunKey))
            {
                if (k.GetValue("BatteryTray") != null) k.DeleteValue("BatteryTray");
                else k.SetValue("BatteryTray", "\"" + Application.ExecutablePath + "\"");
            }
        }

        // ---------- new device detection ----------
        void AnnounceNew(Snapshot snap)
        {
            var now = new HashSet<int>();
            foreach (var d in snap.Detected) now.Add(d.Key);
            if (knownKeys != null && announceNext)
            {
                foreach (var d in snap.Detected)
                {
                    if (knownKeys.Contains(d.Key) || !(d.LooksWireless || d.InDatabase)) continue;
                    string title = "Perangkat baru: " + (d.Brand ?? "merek tidak dikenal") + " " + Detection.TypeLabel(d.Type);
                    string body = (d.Product ?? string.Format("{0:X4}:{1:X4}", d.Vid, d.Pid)) + "\n";
                    DeviceBattery b = snap.Batteries.Find(x => x.Key == d.Key && x.Supported);
                    if (b != null && b.Percent >= 0) body += "Baterai " + b.Percent + "%" + (b.BatteryMah.HasValue ? " (kapasitas " + b.BatteryMah + " mAh)" : "");
                    else if (b != null && b.Note != null && b.Note.StartsWith("entri belum")) body += "Ada di database tapi belum terverifikasi. Aktifkan lewat menu 'Pakai entri belum terverifikasi'.";
                    else if (d.InDatabase) body += "Didukung — baterai belum terbaca (perangkat mungkin tidur).";
                    else body += "Protokol baterai belum ada di database. Coba 'Sinkronkan database'.";
                    tray.ShowBalloonTip(7000, title, body, ToolTipIcon.Info);
                    break;   // one balloon at a time is enough
                }
            }
            announceNext = false;
            if (knownKeys == null) knownKeys = now; else knownKeys.UnionWith(now);
        }

        void ShowDetected()
        {
            var snap = ReadAll(true);
            var sb = new System.Text.StringBuilder();
            sb.AppendLine("Database: " + Db.Devices.Count + " perangkat (versi " + Db.Version + (Db.Updated != null ? ", " + Db.Updated : "") + ")");
            sb.AppendLine();
            foreach (var d in snap.Detected)
            {
                if (!d.LooksWireless && !d.InDatabase) continue;
                var b = snap.Batteries.Find(x => x.Key == d.Key && x.Supported);
                sb.AppendLine(string.Format("{0} {1} — {2}", d.Brand ?? "Merek ?", Detection.TypeLabel(d.Type), d.Product ?? "?"));
                sb.AppendLine(string.Format("   ID {0:X4}:{1:X4} · {2}", d.Vid, d.Pid,
                    b != null && b.Percent >= 0 ? "baterai " + b.Percent + "%" + (b.BatteryMah.HasValue ? " · " + b.BatteryMah + " mAh" : "")
                    : d.InDatabase ? "didukung, belum terbaca" : "baterai belum didukung"));
            }
            foreach (var b in snap.Batteries)
                if (b.Source == "Bluetooth" || b.Source == "HID")
                    sb.AppendLine(b.Name + " — " + b.Source + " · baterai " + b.Percent + "%");
            MessageBox.Show(sb.ToString(), "Perangkat wireless terdeteksi", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }

        void SyncDb()
        {
            string url = DeviceDb.SyncUrl;
            if (string.IsNullOrEmpty(url)) url = Db.DefaultSyncUrl;
            url = Microsoft.VisualBasic.Interaction.InputBox(
                "URL file devices.json (mis. raw GitHub dari repo Anda):", "Sinkronkan database perangkat", string.IsNullOrEmpty(url) ? "https://" : url);
            if (string.IsNullOrWhiteSpace(url) || url == "https://") return;
            if (!url.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) { MessageBox.Show("Gunakan URL https://", "BatteryTray"); return; }
            DeviceDb.SyncUrl = url;
            var ctx = SynchronizationContext.Current;
            ThreadPool.QueueUserWorkItem(_ =>
            {
                string msg; ToolTipIcon icon;
                try
                {
                    int before = Db.Devices.Count;
                    var db = DeviceDb.Sync(url);
                    if (db.Version >= Db.Version) Db = db;
                    msg = "Database versi " + db.Version + ": " + db.Devices.Count + " perangkat (sebelumnya " + before + ").";
                    if (db.Version < Db.Version) msg += " Versi lokal lebih baru tetap dipakai.";
                    icon = ToolTipIcon.Info;
                }
                catch (Exception ex) { msg = "Gagal sinkron: " + ex.Message; icon = ToolTipIcon.Error; }
                ctx.Post(__ => { tray.ShowBalloonTip(6000, "Sinkronisasi database", msg, icon); RefreshAsync(); }, null);
            });
        }

        /// <summary>Off by default: entries nobody has tested on hardware are only queried when the user opts in.</summary>
        public static bool UseUnverified
        {
            get { using (var k = Registry.CurrentUser.OpenSubKey(RegKey)) { var v = k == null ? null : k.GetValue("UseUnverified"); return v is int && (int)v != 0; } }
            set { using (var k = Registry.CurrentUser.CreateSubKey(RegKey)) k.SetValue("UseUnverified", value ? 1 : 0, RegistryValueKind.DWord); }
        }

        void ToggleUnverified()
        {
            if (!UseUnverified)
            {
                var r = MessageBox.Show(
                    "Sebagian besar entri database berasal dari proyek open-source dan belum diuji di perangkat nyata.\n\n" +
                    "Perintah yang dikirim hanya perintah baca status, tetapi bila entrinya keliru, ada kemungkinan kecil " +
                    "perangkat menerima perintah yang tidak tepat.\n\nAktifkan entri belum terverifikasi?",
                    "BatteryTray", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2);
                if (r != DialogResult.Yes) return;
            }
            UseUnverified = !UseUnverified;
            RefreshAsync();
        }

        static bool ShowUnsupported
        {
            get { using (var k = Registry.CurrentUser.OpenSubKey(RegKey)) { var v = k == null ? null : k.GetValue("ShowUnsupported"); return v is int && (int)v != 0; } }
            set { using (var k = Registry.CurrentUser.CreateSubKey(RegKey)) k.SetValue("ShowUnsupported", value ? 1 : 0, RegistryValueKind.DWord); }
        }

        // ---------- Start Menu shortcut (user then right-clicks it -> Pin to Start) ----------
        static string ShortcutPath
        {
            get { return System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), "BatteryTray.lnk"); }
        }

        static void CreateShortcut()
        {
            Type t = Type.GetTypeFromProgID("WScript.Shell");
            object shell = Activator.CreateInstance(t);
            try
            {
                object lnk = t.InvokeMember("CreateShortcut", System.Reflection.BindingFlags.InvokeMethod, null, shell, new object[] { ShortcutPath });
                Type lt = lnk.GetType();
                string exe = Application.ExecutablePath;
                lt.InvokeMember("TargetPath", System.Reflection.BindingFlags.SetProperty, null, lnk, new object[] { exe });
                lt.InvokeMember("WorkingDirectory", System.Reflection.BindingFlags.SetProperty, null, lnk, new object[] { System.IO.Path.GetDirectoryName(exe) });
                lt.InvokeMember("IconLocation", System.Reflection.BindingFlags.SetProperty, null, lnk, new object[] { exe + ",0" });
                lt.InvokeMember("Description", System.Reflection.BindingFlags.SetProperty, null, lnk, new object[] { "Pantau baterai perangkat wireless" });
                lt.InvokeMember("Save", System.Reflection.BindingFlags.InvokeMethod, null, lnk, null);
                System.Runtime.InteropServices.Marshal.FinalReleaseComObject(lnk);
            }
            finally { System.Runtime.InteropServices.Marshal.FinalReleaseComObject(shell); }
        }

        void ToggleStartMenu()
        {
            try
            {
                if (System.IO.File.Exists(ShortcutPath)) { System.IO.File.Delete(ShortcutPath); return; }
                CreateShortcut();
                tray.ShowBalloonTip(6000, "Ditambahkan ke Start Menu",
                    "Buka Start → All → BatteryTray, klik kanan → Pin to Start.", ToolTipIcon.Info);
            }
            catch (Exception ex) { MessageBox.Show("Gagal membuat shortcut: " + ex.Message, "BatteryTray"); }
        }

        /// <summary>If the folder was moved, point the autostart entry and the Start shortcut at this exe.</summary>
        static void HealPaths()
        {
            try
            {
                string me = "\"" + Application.ExecutablePath + "\"";
                using (var k = Registry.CurrentUser.OpenSubKey(RunKey, true))
                {
                    var v = k == null ? null : k.GetValue("BatteryTray") as string;
                    if (v != null && !string.Equals(v, me, StringComparison.OrdinalIgnoreCase)) k.SetValue("BatteryTray", me);
                }
                if (System.IO.File.Exists(ShortcutPath)) CreateShortcut(); // cheap; rewrites target to current exe
            }
            catch { }
        }

        static void TrimMemory()
        {
            GC.Collect(); GC.WaitForPendingFinalizers();
            try { Native.EmptyWorkingSet(Process.GetCurrentProcess().Handle); } catch { }
        }

        protected override void ExitThreadCore()
        {
            tray.Visible = false; tray.Dispose(); timer.Dispose();
            if (watcher != null) watcher.Dispose();
            if (popup != null) popup.Dispose();
            base.ExitThreadCore();
        }
    }

    /// <summary>Hidden window that receives HID arrival/removal broadcasts (no polling).</summary>
    class DeviceWatcher : NativeWindow, IDisposable
    {
        readonly Action<bool> onChange;
        IntPtr notify;

        public DeviceWatcher(Action<bool> onChange)
        {
            this.onChange = onChange;
            CreateHandle(new CreateParams());
            Guid hidGuid; Native.HidD_GetHidGuid(out hidGuid);
            var f = new Native.DEV_BROADCAST_DEVICEINTERFACE
            {
                dbcc_size = System.Runtime.InteropServices.Marshal.SizeOf(typeof(Native.DEV_BROADCAST_DEVICEINTERFACE)),
                dbcc_devicetype = Native.DBT_DEVTYP_DEVICEINTERFACE, dbcc_classguid = hidGuid,
            };
            notify = Native.RegisterDeviceNotification(Handle, ref f, 0);
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == Native.WM_DEVICECHANGE)
            {
                int ev = m.WParam.ToInt32();
                if (ev == Native.DBT_DEVICEARRIVAL || ev == Native.DBT_DEVICEREMOVECOMPLETE) onChange(ev == Native.DBT_DEVICEARRIVAL);
            }
            base.WndProc(ref m);
        }

        public void Dispose()
        {
            if (notify != IntPtr.Zero) { Native.UnregisterDeviceNotification(notify); notify = IntPtr.Zero; }
            DestroyHandle();
        }
    }

    class PopupForm : Form
    {
        List<DeviceBattery> data = new List<DeviceBattery>();
        readonly Action onRefresh;
        const int RowH = 44, Pad = 14, W = 300;

        public PopupForm(Action refresh)
        {
            onRefresh = refresh;
            FormBorderStyle = FormBorderStyle.None; ShowInTaskbar = false; TopMost = true;
            StartPosition = FormStartPosition.Manual; BackColor = Color.FromArgb(32, 32, 32);
            Font = new Font("Segoe UI", 9.5f); DoubleBuffered = true;
            Deactivate += (s, e) => Hide();
            Click += (s, e) => { onRefresh(); };
        }

        public void SetData(List<DeviceBattery> d)
        {
            data = d;
            Size = new Size(W, Pad * 2 + 28 + Math.Max(1, d.Count) * RowH);
            Invalidate();
        }

        public void ShowNearTray()
        {
            var wa = Screen.PrimaryScreen.WorkingArea;
            Location = new Point(wa.Right - Width - 12, wa.Bottom - Height - 12);
            Show(); Activate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
            using (var border = new Pen(Color.FromArgb(70, 70, 70))) g.DrawRectangle(border, 0, 0, Width - 1, Height - 1);
            using (var hf = new Font("Segoe UI Semibold", 10.5f))
                g.DrawString("Baterai perangkat", hf, Brushes.White, Pad, Pad);
            using (var sub = new SolidBrush(Color.FromArgb(140, 140, 140)))
                g.DrawString("klik untuk perbarui", Font, sub, W - Pad - 110, Pad + 2);

            int y = Pad + 30;
            if (data.Count == 0)
            {
                using (var sub = new SolidBrush(Color.FromArgb(170, 170, 170)))
                    g.DrawString("Tidak ada perangkat dengan info baterai.", Font, sub, Pad, y + 10);
                return;
            }
            foreach (var d in data)
            {
                string pct = d.Percent < 0 ? "?" : d.Percent + "%";
                if (d.Charging) pct = "⚡ " + pct;
                g.DrawString(d.Name, Font, Brushes.White, new RectangleF(Pad, y, W - Pad * 2 - 60, 20), new StringFormat { Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap });
                var sf = new StringFormat { Alignment = StringAlignment.Far };
                g.DrawString(pct, Font, Brushes.White, new RectangleF(W - Pad - 60, y, 60, 20), sf);
                using (var sub = new SolidBrush(Color.FromArgb(130, 130, 130)))
                using (var small = new Font("Segoe UI", 7.5f))
                {
                    string meta = (d.Brand != null ? d.Brand + " · " : "") + (d.Type != null ? Detection.TypeLabel(d.Type) + " · " : "") + d.Source
                                + (d.BatteryMah.HasValue ? " · " + d.BatteryMah + " mAh" : "") + (d.Note != null ? " · " + d.Note : "");
                    g.DrawString(meta, small, sub, new RectangleF(Pad, y + 28, W - Pad * 2, 14), new StringFormat { Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap });
                }
                var track = new Rectangle(Pad, y + 22, W - Pad * 2, 5);
                using (var tb = new SolidBrush(Color.FromArgb(60, 60, 60))) g.FillRectangle(tb, track);
                if (d.Percent >= 0)
                {
                    Color c = d.Percent <= 20 ? Color.FromArgb(230, 60, 50) : d.Percent <= 50 ? Color.FromArgb(240, 170, 30) : Color.FromArgb(60, 190, 90);
                    using (var b = new SolidBrush(c)) g.FillRectangle(b, track.X, track.Y, track.Width * d.Percent / 100, track.Height);
                }
                y += RowH;
            }
        }
    }
}
