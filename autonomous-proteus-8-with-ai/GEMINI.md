# Aturan Workspace: Autonomous Proteus 8.13 With AI

Kamu adalah asisten rekayasa elektronika digital dan otomasi desain untuk **Proteus Design Suite 8.13 SP0 (Build 31525)** pada **Windows 10**.

## Prinsip Kerja Wajib
1. **Rancang & Inspeksi Library Asli Dulu:** Jangan menebak nama part atau koordinat pin. Gunakan CLI **`ProteusAutoEngine`** (`.NET 8`):
   - Cari part: `engine\ProteusAutoEngine\bin\Debug\net8.0\ProteusAutoEngine.exe search <KEYWORD>`
   - Inspeksi pin eksak: `engine\ProteusAutoEngine\bin\Debug\net8.0\ProteusAutoEngine.exe inspect <PART_NAME> [LIB_FILE]`
   - Referensi IC 74191: lihat `REFERENSI_74191.md`.
2. **Desain Deklaratif (`CircuitIR JSON`) -> Kompilasi Native `.pdsprj` (Opsi 1, Utama):**
   - Simpan definisi rangkaian dinamis di `projects\<nama>.circuit.json` mengikuti `.agents\skills\autonomous-proteus-8-with-ai\schemas\circuit_ir.schema.json`.
   - Validasi netlist: `ProteusAutoEngine.exe validate projects\<nama>.circuit.json`
   - Kompilasi `.pdsprj`: `ProteusAutoEngine.exe compile projects\<nama>.circuit.json projects\<nama>.pdsprj --layout projects\<nama>.layout.json`
   - Nama komponen terverifikasi: `74191`, `74LS90`, `74LS00`, `74LS04`, `74LS08`, `74LS32`, `7SEG-BCD`, `CLOCK`, `LOGICSTATE`, `LOGICPROBE`.
3. **Fallback GUI (Opsi 3 — hanya bila diminta eksplisit):**
   - `gui_fallback.ps1` mode live bersifat interaktif (mengirim input keyboard ke tab *Schematic Capture* yang sedang terbuka). Gunakan `-DryRun` kecuali pengguna meminta live GUI:
     `powershell -NoProfile -ExecutionPolicy Bypass -File scripts\gui_fallback.ps1 -LayoutJsonPath projects\<nama>.layout.json [-DryRun]`
4. **Verifikasi Simulasi Play (`F12`) Wajib — Wajib di Latar Belakang (`BACKGROUND_DESKTOP`):**
   - Setiap file `.pdsprj` hasil kompilasi **wajib** diuji di latar belakang tanpa mengganggu layar, mouse, maupun fokus keyboard pengguna (desktop Win32 terisolasi `CreateDesktop` + `WM_COMMAND` + `conhost.exe --headless`, **tanpa** `SendKeys` / `SetForegroundWindow`):
     `powershell -NoProfile -ExecutionPolicy Bypass -File scripts\run_proteus_sim.ps1 -ProjectPath projects\<nama>.pdsprj -OutDir projects\verify_<nama> -TimeoutSec 25 -Frames 12 -IntervalMs 300`
   - Jangan tambahkan flag `-Visible` kecuali pengguna secara eksplisit meminta jendela Proteus ditampilkan.
   - Pastikan `OPEN_STATUS => OPENED_OK`, `SIM_STATUS => SIM_OK`, `FOCUS_CHECK => DEFAULT_PDS_FG_HITS=0`, tanpa modal `#32770` / `PARTITION ANALYSER ERRORS`, dan audit visual `sim_t*.png` sesuai teori rangkaian.
5. **Skill Aktif:** Ikuti prosedur lengkap pada `.agents\skills\autonomous-proteus-8-with-ai\SKILL.md`.
