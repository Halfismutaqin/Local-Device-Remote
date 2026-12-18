# Konfigurasi Jaringan LAN, Firewall, dan Port — LDR (Local Device Remote)

**LDR (Local Device Remote)** dirancang 100% untuk jaringan lokal perusahaan (LAN / intranet) dan **tidak memerlukan koneksi internet, relay cloud, maupun port forwarding publik**.

---

## 1. Daftar Port Default

Seluruh port berikut dapat disesuaikan melalui menu **Settings** di aplikasi (tersimpan di SQLite lokal `%LOCALAPPDATA%\LDR\ldr.db`):

| Fungsi | Protokol | Port Default | Arah | Keterangan |
|---|---|---|---|---|
| **Device Discovery** | UDP | `49152` | Inbound & Outbound (LAN Broadcast + Unicast) | Mendeteksi komputer online di subnet lokal secara otomatis, heartbeat RTT, dan sinyal Goodbye |
| **Remote Session & File Transfer** | TCP (TLS 1.3) | `49153` | Inbound (Host) & Outbound (Viewer) | Koneksi tunggal terenkripsi TLS 1.3 yang membawa autentikasi, streaming video H.264, input mouse/keyboard, sinkronisasi clipboard, dan transfer file (termasuk Drag-Drop & Ctrl+V) |

> **Catatan Arsitektur Keamanan**: Transfer file dimultipleks langsung di atas sesi **TCP TLS 1.3 (Port 49153)** yang telah terautentikasi dan diverifikasi sertifikat TOFU-nya. Dengan demikian administrator hanya perlu membuka **1 port TCP (`49153`)** dan **1 port UDP (`49152`)** di Windows Firewall, sehingga memperkecil permukaan serangan jaringan internal.

---

## 2. Konfigurasi Windows Defender Firewall (PowerShell Administrator)

Jika Anda memasang LDR menggunakan installer EXE dengan opsi **Konfigurasi Windows Defender Firewall**, aturan di bawah ini dibuat secara otomatis. Untuk penerapan manual atau melalui GPO, jalankan perintah berikut dengan hak **Administrator** (hanya pada profil **Domain** dan **Private** — **jangan pernah** membuka di profil **Public**):

```powershell
$ldrExe = "$env:ProgramFiles\LDR\LDR.exe"

# 1. Izinkan UDP Device Discovery (Port 49152) hanya pada jaringan Domain & Private
New-NetFirewallRule `
    -DisplayName "LDR (Local Device Remote) - UDP Discovery" `
    -Direction Inbound `
    -Program $ldrExe `
    -Protocol UDP `
    -LocalPort 49152 `
    -Profile Domain,Private `
    -Action Allow

# 2. Izinkan TCP Remote Control, Video H.264, Clipboard & File Transfer (Port 49153)
New-NetFirewallRule `
    -DisplayName "LDR (Local Device Remote) - TCP Remote Control" `
    -Direction Inbound `
    -Program $ldrExe `
    -Protocol TCP `
    -LocalPort 49153 `
    -Profile Domain,Private `
    -Action Allow
```

Atau gunakan skrip otomatis yang sudah tersedia:
```powershell
powershell -ExecutionPolicy Bypass -File .\installer\Deploy-EnterpriseGpo.ps1 -Action ConfigureFirewallOnly
```

### Menghapus Aturan Firewall
```powershell
Remove-NetFirewallRule -DisplayName "LDR (Local Device Remote) - *"
```

---

## 3. Topologi Jaringan LAN & Lintas VLAN

### A. Satu Subnet / VLAN yang Sama (Misal `192.168.1.0/24`)
- Contoh: `PC A (192.168.1.10)`, `PC B (192.168.1.11)`, `PC C (192.168.1.12)`.
- **UDP Broadcast Discovery (`49152`)** berjalan otomatis — setiap PC langsung muncul di Dashboard dan menu **Devices** dengan status hijau (**Online**) beserta latensi RTT.
- Pastikan switch/access point tidak mengaktifkan *Client Isolation / AP Isolation*.

### B. Antar VLAN yang Di-Routing Internal (Misal `10.10.1.0/24` ↔ `10.10.2.0/24`)
- Router perusahaan secara default tidak meneruskan paket broadcast UDP antar VLAN.
- Solusi di LDR:
  1. Izinkan trafik **TCP `49153`** (dan opsional **UDP `49152`** unicast untuk cek status online) antar VLAN internal pada router/firewall internal perusahaan.
  2. Tambahkan IP komputer di VLAN lain melalui tombol **Tambah Perangkat Manual** di menu **Devices** atau langsung ketik IP lokal tujuan di **Dashboard**.
  3. LDR secara otomatis mengirim *unicast discovery probe* ke daftar perangkat manual yang tersimpan agar status online tetap terpantau lintas VLAN.

### C. Pemblokiran IP Publik Bawaan
Sebagai perlindungan *LAN-only*, validator alamat IP LDR (`IpAddressValidator`) hanya mengizinkan alamat jaringan privat RFC 1918 (`10.0.0.0/8`, `172.16.0.0/12`, `192.168.0.0/16`), Link-Local (`169.254.0.0/16`), dan Loopback (`127.0.0.0/8`) serta memblokir alamat IP publik internet.

---

## 4. Uji Konektivitas & Troubleshooting Jaringan

1. **Pastikan Profil Jaringan Windows bukan Public**:
   ```powershell
   Get-NetConnectionProfile | Select-Object Name, InterfaceAlias, NetworkCategory
   ```
   Jika `NetworkCategory` bernilai `Public` pada LAN kantor, ubah ke `Private` (atau pastikan mesin tergabung ke Active Directory Domain):
   ```powershell
   Set-NetConnectionProfile -InterfaceAlias "Ethernet" -NetworkCategory Private
   ```
2. **Uji Port TCP Host dari Komputer Viewer**:
   ```powershell
   Test-NetConnection -ComputerName 192.168.1.11 -Port 49153
   ```
   Pastikan `TcpTestSucceeded : True`.
3. **Cek apakah Host LDR sedang mendengarkan port**:
   ```powershell
   Get-NetTCPConnection -LocalPort 49153 -State Listen
   Get-NetUDPEndpoint -LocalPort 49152
   ```
4. **Rekomendasi Keamanan Perusahaan**:
   - Jangan pernah melakukan NAT / Port Forwarding port `49152–49153` ke internet publik.
   - Pertahankan opsi **Wajibkan persetujuan pengguna Host** aktif pada workstation karyawan.
   - Batasi fitur **Unattended Access** hanya untuk komputer server/kios yang disetujui administrator IT.
