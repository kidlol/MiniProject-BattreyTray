# BatteryTray

Aplikasi tray Windows yang ringan untuk memantau baterai periferal wireless: mouse, keyboard, dan headset lewat dongle 2.4GHz maupun Bluetooth.

## Instalasi (untuk pengguna)
1. Buka halaman [**Releases**](https://github.com/kidlol/MiniProject-BattreyTray/releases), lalu unduh `BatteryTray.zip` versi terbaru.
2. Ekstrak ke folder yang tetap, misalnya `D:\Apps\BatteryTray\`. Jangan jalankan langsung dari dalam zip.
3. Klik dua kali `BatteryTray.exe`. Ikonnya muncul di system tray, dekat jam.
   - Kalau muncul **"Windows protected your PC"**, klik **More info → Run anyway**. Peringatan ini muncul karena exe belum bertanda tangan digital.
   - Kalau ikon tidak terlihat, klik panah **^** di taskbar, lalu seret ikonnya ke taskbar.
4. Opsional: klik kanan ikon → **Jalan saat Windows start** dan/atau **Tampilkan di Start Menu**.

Kebutuhan: Windows 10/11. Tidak perlu instalasi tambahan.

**Perangkat Anda tidak terbaca?** Coba klik kanan → *Sinkronkan database perangkat…*. Kalau masih belum terbaca, buat Issue memakai template **Laporan perangkat**. Laporan "berhasil terbaca" juga sangat membantu, karena entri yang terkonfirmasi akan ditandai terverifikasi untuk semua pengguna.

## Fitur

- **Ukuran:** satu file exe kecil, tanpa instalasi. Memakai .NET Framework 4.x yang sudah ada di Windows.
- **Memori:** sekitar 2 MB working set saat idle. Memori dirapikan setelah setiap pengecekan.
- **Ikon tray:** angka persen baterai terendah dengan bar warna (hijau / kuning / merah).
- **Klik kiri:** popup daftar perangkat beserta merek, jenis, dan kapasitas (mAh) bila diketahui. Klik popup untuk memperbarui.
- **Klik kanan:** Perbarui, Interval cek, Jalan saat Windows start, Tampilkan di Start Menu, Perangkat terdeteksi…, Tampilkan perangkat tanpa data baterai, Sinkronkan database perangkat…, Keluar.
- **Hot-plug:** begitu dongle dicolok, aplikasi langsung memindai, tanpa polling. Notifikasinya berisi merek, jenis, dan baterai perangkat baru.
- **Pin ke Start:** klik kanan ikon tray → *Tampilkan di Start Menu*. Lalu buka Start → All → BatteryTray, klik kanan → *Pin to Start*. Windows tidak mengizinkan aplikasi mem-pin dirinya sendiri.
- **Folder dipindah?** Jalankan exe dari lokasi baru. Entri autostart dan shortcut Start otomatis diarahkan ke lokasi itu.
- **Notifikasi:** muncul saat baterai ≤ 20%.

## Sumber data baterai
| Sumber | Cara baca |
|---|---|
| Bluetooth & BLE | Properti baterai dari Windows, sama dengan yang tampil di Settings |
| USB/2.4G yang patuh spesifikasi HID baterai | Report HID standar |
| Dongle 2.4G proprietary | Protokol vendor dari `devices.json` |

## devices.json: database perangkat
Protokol disimpan sebagai **data**, jadi menambah perangkat tidak perlu compile ulang. Struktur satu entri:

```json
{
  "vid": "3151", "pid": "5007", "brand": "AJAZZ", "model": "...", "type": "mouse",
  "batteryMah": null,
  "collection": { "usagePage": "FFFF", "usage": "0002" },
  "steps": [ { "send": "feature", "data": "00 F7" } ],
  "read": { "via": "feature", "reportId": "05", "expect": { "1": "00", "2": "00" }, "level": 3, "zeroMeansUnknown": true },
  "retries": 5, "settleMs": 30, "source": "https://..."
}
```

- `steps[].send`: `feature` atau `output`. `data` berisi byte request lengkap, termasuk report ID di byte 0.
- `read.via`: `feature` (GetFeature dengan `reportId`) atau `input` (tunggu input report yang cocok dengan `expect`).
- Field opsional: `levelScale`, `chargingByte` + `chargingValues`, `unverified`.
- **Keamanan:** perintah hanya dikirim ke perangkat yang VID:PID **dan** usage page/usage-nya cocok dengan entri. Perangkat yang tidak dikenal tidak pernah dikirimi apa pun.

### Sinkronisasi
Menu *Sinkronkan database perangkat…* mengunduh `devices.json` dari URL https. Default-nya adalah field `"syncUrl"` di `devices.json`, yaitu URL raw file di repo ini. File divalidasi dulu, lalu disimpan di `%APPDATA%\BatteryTray\devices.json`. Aplikasi memakai versi tertinggi antara file sinkron dan file di samping exe, berdasarkan field `"version"`.

**Untuk maintainer:** setiap kali `devices.json` diubah, naikkan `"version"` supaya pengguna mendapat versi baru saat sinkron.

### Entri belum terverifikasi
Sebagian besar entri ditandai `"unverified": true`, artinya belum diuji di perangkat nyata. Secara default entri ini **tidak dipakai**: perangkatnya tetap terdeteksi, tapi tidak dikirimi perintah. Untuk mencobanya, aktifkan lewat menu *Pakai entri belum terverifikasi*. Setelah sebuah entri dikonfirmasi lewat laporan perangkat, hapus field `unverified`-nya.

## Rilis versi baru
GitHub Actions (`.github/workflows/build.yml`) mem-build setiap push. Untuk merilis:
```powershell
git tag v1.1.0
git push origin v1.1.0
```
Workflow akan membuat Release berisi `BatteryTray.zip` (exe + devices.json + README + LICENSE).

Headset Polaris-2.4ghz (4C4A:4455) tidak didukung. Protokol baterainya tidak dipublikasikan, dan menebak perintah ke firmware chip audionya berisiko.

## Build & jalankan
```powershell
.\build.ps1                  # tambah -Icon untuk membuat ulang assets\app.ico
.\BatteryTray.exe            # mode tray
.\BatteryTray.exe --list     # cek di konsol: baterai + semua perangkat terdeteksi
```

## Lisensi & kredit
Proyek ini berlisensi **GPL-3.0** (lihat `LICENSE`).

Data protokol di `devices.json` disusun dari proyek open-source berikut. Sumber setiap entri tercantum di field `source`.
- [ferloom/Wireless-Device-Battery-Monitor](https://github.com/ferloom/Wireless-Device-Battery-Monitor) (GPL-3.0)
- [HeyOkay/HaloBattery](https://github.com/HeyOkay/HaloBattery) (MIT)
- Protokol AJAZZ juga terdokumentasi di [iSentinel/AJAZZ-Battery-Tray](https://github.com/iSentinel/AJAZZ-Battery-Tray) (MIT)
