# LDR (Local Device Remote)

Aplikasi **Remote Desktop Peer-to-Peer (P2P)** khusus jaringan lokal perusahaan (LAN) tanpa ketergantungan server cloud maupun koneksi internet.

Setiap komputer yang memasang aplikasi ini secara otomatis berfungsi sebagai **Host** (menerima koneksi remote) dan **Viewer** (melakukan koneksi remote ke komputer LAN lain) menggunakan **satu installer yang sama**.

---

## Status Pengembangan (Lengkap — v1.0.0)

| Tahap | Cakupan | Status |
|---|---|---|
| **Tahap 1** | Solution, struktur 6 modul + unit test, konfigurasi .NET, SQLite, Serilog, dan UI Dashboard WPF Dark Navy | **Selesai** |
| **Tahap 2** | UDP Broadcast Device Discovery di jaringan LAN (online/offline otomatis, latency RTT, Goodbye, unicast VLAN) | **Selesai** |
| **Tahap 3** | Koneksi langsung TCP antar IP lokal (binary framing, handshake Host ↔ Viewer, heartbeat RTT, disconnect & history) | **Selesai** |
| **Tahap 4** | Screen Capture (Windows Graphics Capture) & Video Streaming H.264 (Media Foundation MFT, kualitas, fullscreen, pilih monitor) | **Selesai** |
| **Tahap 5** | Remote Mouse & Keyboard (`SendInput` Win32 API, pemetaan multi-monitor presisi, toggle View-Only, anti-stuck key release) | **Selesai** |
| **Tahap 6** | Autentikasi, Enkripsi TLS 1.3 (Sertifikat offline + TOFU pinning), Password Unattended PBKDF2-SHA256, dan Dialog Persetujuan Host | **Selesai** |
| **Tahap 7** | File Transfer terenkripsi (Upload/Download, Drag-Drop & `Ctrl+V` context-aware Desktop/Explorer + replace, progress bar, Cancel, persetujuan, SHA-256) | **Selesai** |
| **Tahap 8** | Clipboard Sync dua arah (berbasis izin ganda Host & Viewer, anti-echo) & Multi-Monitor (hot-plug refresh & shortcut `Ctrl+Alt+Panah`) | **Selesai** |
| **Tahap 9** | Connection History & Audit Logging Lengkap (KPI durasi, filter, `ActivityLogs` SQLite, ekspor CSV aman, akses log Serilog) | **Selesai** |
| **Tahap 10** | Windows Installer EXE (GUI Wizard + `/silent` GPO), Paket MSIX, Release Self-Contained `win-x64`, & Dokumentasi Lengkap | **Selesai** |

---

## Dokumentasi Lengkap

- **[Panduan Instalasi & Distribusi Perusahaan (EXE / GPO / MSIX)](docs/INSTALLATION_GUIDE.md)**
- **[Panduan Konfigurasi Jaringan LAN & Firewall](docs/FIREWALL_AND_PORTS.md)**
- **[Panduan Penggunaan Viewer & Host](docs/USER_GUIDE.md)**

---

## Arsitektur Proyek

```text
RemoteDeskLan.sln
├── Directory.Build.props             # Versi 1.0.0 & TFM terpusat (net8.0 -> siap upgrade ke net10.0)
├── Directory.Packages.props          # Central Package Management (CPM)
├── src/
│   ├── RemoteDesk.Core               # Model domain, validasi IP LAN, CSV exporter, konfigurasi, abstraksi
│   ├── RemoteDesk.Data               # Penyimpanan lokal SQLite (WAL): Devices, History, ActivityLogs, Settings
│   ├── RemoteDesk.Network            # UDP Discovery, TCP FrameStream, TLS 1.3 + TOFU, PBKDF2, File & Clipboard protocol
│   ├── RemoteDesk.Host               # Host TLS listener, WGC + H.264 encoder, SendInput, Active Explorer/Desktop resolver
│   ├── RemoteDesk.Viewer             # Viewer session manager, H.264 decoder, file transfer & clipboard client
│   └── RemoteDesk.App                # Aplikasi Desktop WPF (LDR.exe — MVVM + DI + Serilog + UI Dark Navy)
├── installer/
│   ├── RemoteDesk.Installer          # Native Windows Setup Installer EXE (LDR-Setup.exe — GUI Wizard & Silent GPO)
│   ├── msix/                         # AppxManifest.xml & aset visual MSIX
│   ├── Build-Release.ps1             # Skrip otomatis build Self-Contained, Setup EXE, MSIX, & SHA256SUMS
│   ├── Deploy-EnterpriseGpo.ps1      # Skrip rollout silent GPO/SCCM/Intune & Firewall LAN
│   ├── Generate-BrandAssets.ps1      # Generator ikon multi-resolusi (.ico) & aset MSIX (.png)
│   └── LDR-Setup.iss                 # Skrip alternatif Inno Setup 6 (opsional)
├── tests/
│   └── RemoteDesk.Tests              # Suite unit & integration test (xUnit)
└── docs/
    ├── INSTALLATION_GUIDE.md         # Panduan instalasi & distribusi perusahaan
    ├── FIREWALL_AND_PORTS.md         # Panduan port LAN dan konfigurasi Windows Firewall
    └── USER_GUIDE.md                 # Panduan penggunaan Viewer & Host
```

### Keputusan Teknis Utama
- **Target Framework**: Menggunakan `.NET 8 LTS` (`net8.0` / `net8.0-windows10.0.19041.0`) sesuai SDK yang terpasang; seluruh paket Release dipublikasikan *self-contained* sehingga PC target tidak memerlukan instalasi runtime .NET terpisah. Upgrade ke `.NET 10 LTS` cukup mengubah 2 properti di `Directory.Build.props`.
- **Video Encoding / Decoding**: Menggunakan **Windows Media Foundation H.264 MFT** (akselerasi hardware + fallback software bawaan Windows) terhubung dengan **Windows Graphics Capture (WGC)** melalui binding **Vortice** berlisensi **MIT** — bebas kewajiban lisensi GPL/LGPL untuk distribusi internal perusahaan.
- **Penyimpanan & Logging 100% Offline**:
  - Database SQLite: `%LOCALAPPDATA%\LDR\ldr.db`
  - Sertifikat X.509 lokal: `%LOCALAPPDATA%\LDR\certs\node-identity.pfx`
  - Log Serilog (rolling harian, retensi 14 hari): `%LOCALAPPDATA%\LDR\logs\ldr-YYYYMMDD.log`

---

## Cara Build, Uji, dan Membuat Installer

### 1. Build & Jalankan Unit Test
```powershell
dotnet restore RemoteDeskLan.sln
dotnet build RemoteDeskLan.sln
dotnet test RemoteDeskLan.sln
```

### 2. Membuat Installer Windows (EXE + MSIX + Portable ZIP)
```powershell
dotnet restore RemoteDeskLan.sln -r win-x64
powershell -ExecutionPolicy Bypass -File .\installer\Build-Release.ps1
```
Output Release akan dihasilkan di folder `dist\`:
- `dist\LDR-Setup-1.0.0-win-x64.exe`
- `dist\LDR-1.0.0-win-x64.msix`
- `dist\LDR-1.0.0-win-x64-portable.zip`
- `dist\SHA256SUMS.txt`

### 3. Membuka di Visual Studio
Buka `RemoteDeskLan.sln` di Visual Studio 2022+, tetapkan `RemoteDesk.App` sebagai Startup Project, lalu tekan `F5`.
