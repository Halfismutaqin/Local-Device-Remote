# Panduan Instalasi & Distribusi Perusahaan — LDR (Local Device Remote)

**LDR (Local Device Remote)** menggunakan arsitektur **Peer-to-Peer (P2P)** dengan **satu installer yang sama** untuk seluruh komputer di jaringan lokal perusahaan (LAN). Setiap PC yang terpasang otomatis dapat bertindak sebagai **Host** maupun **Viewer** tanpa server cloud atau internet.

---

## 1. Persyaratan Sistem

| Komponen | Persyaratan Minimum |
|---|---|
| **Sistem Operasi** | Windows 10 (versi 2004 / Build 19041+) atau Windows 11 (64-bit / x64) |
| **Runtime .NET** | **Tidak perlu diinstal terpisah** — paket Release bersifat *self-contained* |
| **Jaringan** | Jaringan lokal (LAN / Wi-Fi intranet) berprofil **Domain** atau **Private** |
| **Ruang Disk** | ± 80 MB (1 file tunggal `LDR.exe` terkompresi) |
| **Hak Akses** | Pengguna standar (*Per-User*) atau Administrator (*All Users* & Firewall otomatis) |

---

## 2. Membangun Paket Release & Installer (Dari Source Code)

Jalankan perintah berikut dari root repository pada mesin build Windows (memerlukan .NET 8 SDK dan Windows 10/11 SDK untuk MSIX):

```powershell
# Restore dependensi untuk win-x64 (hanya perlu sekali saat mesin build online)
dotnet restore RemoteDeskLan.sln -r win-x64

# Bangun seluruh paket distribusi Release (Self-Contained, Portable ZIP, Installer EXE, MSIX, SHA256SUMS)
powershell -ExecutionPolicy Bypass -File .\installer\Build-Release.ps1
```

Hasil paket akan tersimpan di folder `dist\`:
- `dist\LDR-Setup-1.0.0-win-x64.exe` — **Windows Setup Installer EXE** (Wizard GUI + mode Silent GPO)
- `dist\LDR-1.0.0-win-x64.msix` — **Paket MSIX** (untuk Intune / Enterprise Sideloading)
- `dist\LDR-1.0.0-win-x64-portable.zip` — **Arsip Portable** (ekstrak & jalankan tanpa instalasi)
- `dist\LDR-1.0.0-win-x64\` — Folder publikasi aplikasi siap pakai (`LDR.exe`)
- `dist\SHA256SUMS.txt` — Daftar checksum SHA-256 untuk verifikasi integritas distribusi IT

> **Alternatif Inno Setup 6 (Opsional)**: Jika tim IT menggunakan Inno Setup, tersedia juga script [LDR-Setup.iss](../installer/LDR-Setup.iss). Setelah menjalankan `Build-Release.ps1 -SkipInstallerExe -SkipMsix`, kompilasi dengan `iscc.exe installer\LDR-Setup.iss`.

---

## 3. Metode Instalasi pada Komputer Pengguna

### A. Instalasi Interaktif (EXE Wizard — Direkomendasikan untuk PC Individual)
1. Salin `LDR-Setup-1.0.0-win-x64.exe` ke komputer tujuan melalui file share lokal / USB.
2. Verifikasi checksum opsional:
   ```powershell
   Get-FileHash .\LDR-Setup-1.0.0-win-x64.exe -Algorithm SHA256
   ```
3. Jalankan `LDR-Setup-1.0.0-win-x64.exe`.
4. Pilih cakupan instalasi:
   - **Pengguna saat ini saja** (`%LOCALAPPDATA%\Programs\LDR`) — tidak memerlukan hak Administrator.
   - **Semua Pengguna** (`C:\Program Files\LDR`) — klik **Jalankan sebagai Admin** untuk mengaktifkan instalasi *machine-wide* dan konfigurasi otomatis Windows Defender Firewall (`Domain` & `Private` saja).
5. Centang opsi tambahan yang diinginkan (Desktop shortcut, Start Menu, Auto-start saat login Windows, Konfigurasi Firewall LAN).
6. Klik **Pasang LDR**, lalu klik **Buka LDR Sekarang** setelah selesai.

### B. Instalasi Massal / Silent Deployment (GPO, SCCM, Intune, PDQ Deploy)
Jalankan dari PowerShell Administrator atau skrip startup komputer:

```powershell
# Cara 1: Memanggil Setup EXE langsung secara silent
.\LDR-Setup-1.0.0-win-x64.exe /silent /allusers /firewall /autostart

# Cara 2: Menggunakan skrip Enterprise GPO yang sudah disediakan
powershell -ExecutionPolicy Bypass -File .\installer\Deploy-EnterpriseGpo.ps1 `
    -Action Install `
    -InstallerPath "\\fileserver\software\LDR-Setup-1.0.0-win-x64.exe" `
    -AutoStart
```

#### Daftar Parameter CLI Installer
| Parameter | Fungsi |
|---|---|
| `/silent` | Mode instalasi/uninstall tanpa antarmuka grafis (exit code `0` = berhasil) |
| `/allusers` | Pasang untuk seluruh pengguna di `C:\Program Files\LDR` (wajib Administrator) |
| `/peruser` | Pasang hanya untuk pengguna aktif di `%LOCALAPPDATA%\Programs\LDR` |
| `/dir="C:\Path"` | Menentukan folder tujuan instalasi kustom |
| `/firewall` | Menambahkan aturan Windows Defender Firewall (**hanya profil Domain & Private**) |
| `/nofirewall` | Tidak memodifikasi aturan Firewall |
| `/autostart` | Mendaftarkan LDR agar otomatis berjalan saat user login |
| `/nodesktop` | Tidak membuat shortcut di Desktop |
| `/uninstall` | Menghapus instalasi LDR dari komputer |
| `/remove-data` | (Khusus uninstall) Menghapus juga `%LOCALAPPDATA%\LDR` (database, sertifikat, log) |

### C. Instalasi Paket MSIX (Internal Enterprise PKI / Intune)
Windows mewajibkan paket `.msix` ditandatangani secara digital dengan sertifikat yang dipercaya oleh organisasi (Active Directory Certificate Services / internal CA).

1. **Tandatangani paket MSIX** dengan sertifikat *Code Signing* perusahaan:
   ```powershell
   & "C:\Program Files (x86)\Windows Kits\10\bin\10.0.26100.0\x64\signtool.exe" sign `
       /fd SHA256 `
       /f "C:\Certs\CompanyCodeSigning.pfx" `
       /p "<PasswordPFX>" `
       .\dist\LDR-1.0.0-win-x64.msix
   ```
   *(Pastikan nilai `Publisher` di `installer\msix\AppxManifest.xml` sama persis dengan Subject sertifikat Code Signing perusahaan sebelum menjalankan `Build-Release.ps1`.)*
2. Pastikan Root CA internal sudah didistribusikan ke *Trusted Root Certification Authorities* di seluruh PC klien melalui GPO.
3. Pasang MSIX di komputer target:
   ```powershell
   Add-AppxPackage -Path .\dist\LDR-1.0.0-win-x64.msix
   ```

---

## 4. Upgrade & Uninstall

### Upgrade ke Versi Baru
Cukup jalankan installer versi terbaru (`LDR-Setup-x.y.z-win-x64.exe`) pada folder instalasi yang sama. Installer akan:
- Menghentikan proses `LDR.exe` lama secara aman.
- Mengganti biner aplikasi tanpa menghapus database perangkat favorit, riwayat koneksi, sertifikat TLS, maupun pengaturan di `%LOCALAPPDATA%\LDR`.

### Uninstall
- **Melalui Windows Settings**: Buka **Settings → Apps → Installed apps**, cari **LDR (Local Device Remote)**, klik **Uninstall**.
- **Melalui CLI Silent**:
  ```powershell
  & "$env:ProgramFiles\LDR\LDR.exe" /uninstall /silent /allusers /dir="$env:ProgramFiles\LDR"
  ```
- Secara default, data lokal di `%LOCALAPPDATA%\LDR` (`ldr.db`, `certs\`, `logs\`) dipertahankan agar riwayat audit tidak hilang secara tidak sengaja. Tambahkan `/remove-data` atau centang opsi hapus data lokal di wizard uninstall jika ingin pembersihan total.
