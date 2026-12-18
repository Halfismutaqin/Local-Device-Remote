# Panduan Penggunaan Viewer & Host — LDR (Local Device Remote)

Setiap komputer yang memasang **LDR (Local Device Remote)** otomatis memiliki dua peran sekaligus:
- **Host**: siap menerima koneksi remote dari rekan kerja/IT di jaringan LAN yang sama.
- **Viewer**: melakukan koneksi remote ke komputer lain melalui IP lokal atau daftar perangkat LAN.

---

## 1. Mengenal Antarmuka Utama

Sidebar navigasi di sisi kiri memiliki 6 menu utama:
1. **Dashboard** — Ringkasan jumlah komputer online, jumlah sesi aktif, status Host lokal, kotak koneksi cepat via IP, dan daftar perangkat LAN terbaru.
2. **Devices** — Daftar lengkap komputer yang terdeteksi otomatis via UDP LAN, pencarian, penandaan **Favorit**, dan form **Tambah Perangkat Manual** (termasuk lintas VLAN).
3. **Remote Sessions** — Pemantauan real-time seluruh sesi remote **Keluar (Viewer)** dan **Masuk (Host)** beserta latensi RTT dan tombol putuskan sesi.
4. **File Transfer** — Browser folder jarak jauh, upload/download file dengan progress bar dan tombol cancel.
5. **Connection History** — Statistik durasi sesi, filter riwayat koneksi, ekspor laporan CSV, tombol buka folder log Serilog, dan tabel **Audit & Security Activity Logs**.
6. **Settings** — Konfigurasi port LAN, identitas & fingerprint sertifikat TLS 1.3, kebijakan persetujuan Host, izin Clipboard, dan pengaturan opsional **Unattended Access**.

---

## 2. Panduan Sebagai HOST (Menerima Koneksi Remote)

### A. Status Host & Kontrol Ketersediaan
- Saat aplikasi dibuka, layanan Host otomatis aktif (**Siap Menerima Koneksi**) dan menampilkan IP LAN komputer Anda di Dashboard.
- Anda dapat menekan tombol **Pause Host** kapan saja jika tidak ingin diganggu; semua permintaan masuk akan ditolak secara halus hingga Anda mengaktifkannya kembali.

### B. Persetujuan Koneksi Masuk
- Secara default, setiap permintaan remote masuk menampilkan jendela pop-up **Permintaan Akses Remote** (*Topmost*, hitung mundur 30 detik) yang memperlihatkan nama komputer, alamat IP, dan username peminta.
- Klik **Izinkan** untuk memulai sesi atau **Tolak** untuk membatalkan. Jika tidak direspons hingga waktu habis, koneksi otomatis ditolak.
- **Memutus Sesi Kapan Saja**: Pengguna Host selalu memiliki kendali penuh — buka menu **Remote Sessions** dan klik **Putuskan** pada sesi masuk mana pun (atau klik **Putuskan Semua**).

### C. Pengaturan Unattended Access (Opsional — Khusus Administrator)
Untuk komputer server, PC ruang rapat, atau kios tanpa operator di depan layar:
1. Buka menu **Settings** → bagian **Unattended Access**.
2. Aktifkan opsi Unattended Access, masukkan password kuat (minimal 8 karakter), lalu klik **Simpan Password**.
3. Password disimpan dalam bentuk hash **PBKDF2-HMAC-SHA256** (100.000 iterasi + salt acak) di SQLite lokal — tidak pernah disimpan dalam bentuk plaintext.
4. Untuk menonaktifkan kembali, klik **Hapus Password Unattended**.

### D. Batasan Keamanan Windows (UAC & Secure Desktop)
LDR berjalan dengan hak akses standar (`asInvoker`) dan **tidak membypass keamanan Windows** (UIPI / UAC / Lock Screen). Apabila pada komputer Host muncul dialog UAC Administrator atau layar terkunci (*Ctrl+Alt+Del*), kontrol input dari Viewer akan dibatasi oleh Windows sesuai kebijakan keamanan sistem operasi.

---

## 3. Panduan Sebagai VIEWER (Meremote Komputer Lain)

### A. Menghubungkan ke Komputer Tujuan
1. **Melalui Daftar Perangkat (Dashboard / Devices)**: Klik tombol **Remote** pada komputer berstatus **Online** (indikator hijau).
2. **Melalui IP Lokal Langsung**: Ketik alamat IP tujuan pada kolom *Koneksi Cepat* (contoh: `192.168.1.11` atau `192.168.1.11:49153`), lalu klik **Hubungkan**.
3. **Jika Target Menggunakan Unattended Access**: Masukkan password Unattended pada kolom opsional sebelum klik **Hubungkan** (jika benar, sesi terhubung langsung tanpa menunggu klik persetujuan di layar Host).

### B. Verifikasi Keamanan TLS 1.3 & TOFU Pinning
- Semua sesi dienkripsi menggunakan **TLS 1.3** dengan sertifikat X.509 offline per komputer.
- Saat pertama kali terhubung ke suatu PC, fingerprint SHA-256 sertifikat Host disimpan otomatis (*Trust-On-First-Use*).
- Jika di kemudian hari sertifikat pada IP yang sama berubah secara mencurigakan, LDR otomatis **memblokir koneksi** dan mencatat peringatan keamanan di **Activity Logs**. Jika perubahan terjadi secara sah (misalnya PC diinstal ulang), verifikasi fingerprint pada menu **Settings** komputer Host terlebih dahulu.

### C. Kontrol di Jendela Remote Desktop (`RemoteSessionWindow`)
Toolbar di bagian atas jendela remote menyediakan:
- **Kualitas Video**: Pilih `Rendah`, `Seimbang` (default), `Tinggi`, atau `Ultra` sesuai kapasitas bandwidth LAN.
- **Pilih Monitor & Refresh Monitor**: Pilih monitor tujuan pada PC Host multi-monitor, klik tombol **Refresh Monitor** jika monitor baru dicolokkan (*hot-plug*), atau gunakan shortcut cepat **`Ctrl + Alt + Panah Kiri / Kanan`** untuk berpindah monitor.
- **Mode Kontrol**: Klik **`Kontrol: Aktif`** untuk beralih ke **`Hanya Lihat`** (View-Only) jika hanya ingin memantau layar tanpa mengirim klik mouse atau ketikan keyboard.
- **Clipboard Sync**: Klik **`Clipboard: Mati / Aktif`** untuk menyalakan atau mematikan sinkronisasi teks clipboard. Sinkronisasi hanya berjalan apabila **Host mengizinkan di Settings DAN Viewer mengaktifkannya di toolbar** (izin ganda).
- **Fullscreen**: Klik tombol Fullscreen atau tekan **`F11`** (tekan `F11` lagi untuk keluar).
- **Akhiri Sesi**: Klik **Putuskan** atau tutup jendela sesi — seluruh tombol keyboard/mouse yang mungkin tertahan otomatis dilepaskan di Host.

---

## 4. Transfer File (Drag & Drop, Ctrl+V, dan Browser File)

### A. Cara Cepat: Drag & Drop atau Copy–Paste (`Ctrl+C` → `Ctrl+V`) Langsung ke Layar Remote
Fitur ini mengikuti kondisi folder yang sedang terbuka di komputer Host:
1. **Drag & Drop**: Seret satu atau beberapa file dari komputer lokal Anda, lalu lepaskan langsung di atas layar jendela remote.
2. **Copy & Paste File**: Di komputer lokal, pilih file lalu tekan **`Ctrl+C`**, klik jendela remote, lalu tekan **`Ctrl+V`**.
3. **Penempatan Otomatis Sesuai Konteks Host**:
   - Jika komputer Host sedang membuka **File Explorer** (termasuk tab aktif di Windows 11), file otomatis ditempatkan ke **folder yang sedang dibuka di File Explorer tersebut**.
   - Jika komputer Host sedang berada di **Desktop** (atau aplikasi lain), file otomatis ditempatkan ke **Desktop** Host.
   - Jika file dengan nama yang sama sudah ada di lokasi tujuan, file akan **langsung di-replace (ditimpa)** secara atomik setelah checksum **SHA-256** diverifikasi utuh.

### B. Cara Terstruktur: Menu File Transfer
Untuk menjelajahi folder di komputer remote atau mengunduh file dari Host ke Viewer:
1. Pastikan sesi remote aktif, lalu buka menu **File Transfer** pada jendela utama.
2. Jelajahi folder pada PC tujuan (Drive / Desktop / Documents / Downloads).
3. Gunakan tombol **Upload File** atau **Download File**.
4. Transfer memerlukan persetujuan penerima (kecuali untuk mode drop/paste langsung pada sesi yang sudah disetujui) serta dilengkapi **progress bar**, **tombol Batalkan (Cancel)**, dan validasi integritas **SHA-256**.

---

## 5. Riwayat Koneksi, Ekspor CSV, dan Audit Log

1. Buka menu **Connection History** untuk melihat ringkasan KPI (Total Sesi, Koneksi Berhasil, Ditolak/Gagal, dan Total Durasi).
2. Gunakan kotak pencarian serta filter **Arah (`Keluar` / `Masuk`)** dan **Status** untuk menelusuri sesi tertentu.
3. Klik **Ekspor CSV** untuk menyimpan laporan riwayat koneksi (aman untuk Microsoft Excel dengan proteksi *CSV formula injection*).
4. Klik **Buka Folder Log** untuk mengakses log teknis harian Serilog (`%LOCALAPPDATA%\LDR\logs\ldr-YYYYMMDD.log`, retensi otomatis 14 hari).
5. Gulir ke bagian **Audit & Security Activity Logs** untuk meninjau pencatatan peristiwa sesi, penolakan autentikasi, peringatan sertifikat TOFU, dan perubahan pengaturan keamanan.
