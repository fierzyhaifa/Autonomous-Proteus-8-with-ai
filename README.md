[README.md](https://github.com/user-attachments/files/36594491/README.md)[Uploading# Autonomous Proteus 8 With AI

Skill untuk **AI Agent** (seperti Google Antigravity / Gemini) yang memungkinkan AI **merancang, mengompilasi, dan memverifikasi simulasi rangkaian digital secara otonom** di **Proteus 8.13 SP0 (Windows 10/11)** — lengkap dengan **kabel ortogonal nyata (`SteinerGridRouter`)**, **mode net label (`$TERDEFAULT`)**, dan **verifikasi simulasi di latar belakang tanpa mengganggu layar pengguna**.

---

## Apa itu "AI Agent Skill"? (Untuk Pemula)

**AI Agent** adalah asisten AI yang tidak hanya membalas teks, tetapi bisa membaca file, menjalankan perintah terminal, dan membuat file proyek langsung di komputer Anda.

**Skill** adalah paket instruksi + alat bantu (`SKILL.md`, skema JSON, *compiler*, dan *script* verifikasi) yang membuat AI Agent tahu **cara kerja spesifik** suatu software — dalam hal ini **Proteus 8.13 SP0**.

Artinya, Anda cukup mengetik perintah bahasa sehari-hari seperti:
> *"Buatkan rangkaian counter Mod-10 pakai 74191 dan tampilkan di 7-segment BCD, lalu uji simulasinya."*

AI Agent akan otomatis:
1. Mencari & membaca pinout asli komponen dari library Proteus (`DATA\LIBRARY\*.LIB`).
2. Merancang rangkaian dalam format deklaratif **CircuitIR JSON**.
3. Mengompilasi file proyek asli Proteus **`.pdsprj`** lengkap dengan jalur kabel ortogonal 90°.
4. Membuka & menjalankan simulasi **Play (`F12`) di latar belakang** (desktop terisolasi, tidak mencuri fokus mouse/keyboard) untuk memastikan rangkaian bebas error.

---

## Struktur Folder

```text
autonomous-proteus-8-with-ai/
├── .agents/
│   └── skills/
│       └── autonomous-proteus-8-with-ai/
│           ├── SKILL.md                           # Instruksi utama untuk AI Agent
│           ├── schemas/
│           │   └── circuit_ir.schema.json         # Skema format rangkaian deklaratif
│           └── references/
│               └── proteus_813_binary_spec.md     # Dokumentasi format biner Proteus 8.13
├── engine/
│   └── ProteusAutoEngine/                         # Compiler & Library Inspector (.NET 8)
│       ├── Compiler/                              # Penyusun ROOT.DSN, ROOT.CDB, & ZIP .pdsprj
│       ├── Library/                               # Pembaca file biner *.LIB asli Proteus
│       ├── Model/                                 # Model data CircuitIR
│       ├── Planner/                               # Validator, GridPlacer, OrthogonalRouter, SteinerGridRouter
│       ├── templates/                             # Template kosong Proteus 8.13 (standar & A3)
│       ├── Program.cs                             # Entrypoint CLI (search, inspect, validate, compile)
│       └── ProteusAutoEngine.csproj
├── scripts/
│   ├── run_proteus_sim.ps1                        # Verifier simulasi F12 di latar belakang (BACKGROUND_DESKTOP)
│   └── gui_fallback.ps1                           # Opsi fallback interaktif (-DryRun / live)
├── GEMINI.md                                      # Aturan workspace default untuk Antigravity / Gemini
├── REFERENSI_74191.md                             # Referensi cepat pinout IC 74191
├── .gitignore
└── README.md
```

---

## Prasyarat

1. **Windows 10 / 11**
2. **Proteus 8 Professional 8.13 SP0 (`Build 31525`)** terinstal di:
   `C:\Program Files (x86)\Labcenter Electronics\Proteus 8 Professional\`
3. **.NET 8 SDK** (untuk membangun `ProteusAutoEngine`)
4. **PowerShell 5.1+** (bawaan Windows)
5. **AI Agent** yang mendukung skill berbasis `.agents/skills/` (mis. Google Antigravity / Gemini).

---

## Cara Instalasi & Build Pertama Kali

1. **Clone atau download repository ini** ke folder kerja Anda, misalnya `C:\Projects\Otomatisasi-Proteus`.
2. **Build `ProteusAutoEngine` (.NET 8):**
   ```powershell
   dotnet build engine\ProteusAutoEngine\ProteusAutoEngine.csproj
   ```
   Pastikan muncul `Build succeeded` dengan `0 Error(s)`.
3. **Buka folder tersebut di AI Agent** Anda (pastikan file `GEMINI.md` dan folder `.agents/skills/autonomous-proteus-8-with-ai/` berada di root workspace).

---

## Cara Pemakaian

### A. Menggunakan AI Agent (Paling Mudah)
Cukup tulis permintaan rangkaian digital Anda di chat AI Agent. Contoh prompt:
- *"Buatkan counter Mod-6 menggunakan 74LS90 dan tampilkan hasilnya di 7SEG-BCD."*
- *"Buatkan counter sinkron bilangan prima < 8 (2-3-5-7) menggunakan JK Flip-Flop 74LS76."*
- *"Buatkan rangkaian jam digital 25 jam 49 menit dengan 74LS76, gunakan net label (`useLabels: true`) agar mudah ditelusuri."*

AI Agent akan mengikuti prosedur di `SKILL.md` dan menyimpan hasil `.pdsprj` serta bukti screenshot simulasi di folder `projects/`.

---

### B. Pemakaian Manual lewat Terminal (CLI)

1. **Cari & inspeksi pinout asli di library Proteus:**
   ```powershell
   $exe = "engine\ProteusAutoEngine\bin\Debug\net8.0\ProteusAutoEngine.exe"
   & $exe search 74LS 15
   & $exe inspect 74LS76 74LS.LIB
   ```

2. **Buat file `projects\contoh.circuit.json`:**
   ```json
   {
     "projectName": "Tes Gerbang AND dan NOT",
     "components": [
       { "ref": "IN_A", "libraryPart": "LOGICSTATE", "libFile": "ACTIVE.LIB", "properties": { "STATE": "1" } },
       { "ref": "IN_B", "libraryPart": "LOGICSTATE", "libFile": "ACTIVE.LIB", "properties": { "STATE": "1" } },
       { "ref": "U1:A", "libraryPart": "74LS08", "libFile": "74LS.LIB", "value": "74LS08" },
       { "ref": "U2:A", "libraryPart": "74LS04", "libFile": "74LS.LIB", "value": "74LS04" },
       { "ref": "OUT_AND", "libraryPart": "LOGICPROBE", "libFile": "ACTIVE.LIB" },
       { "ref": "OUT_NAND", "libraryPart": "LOGICPROBE", "libFile": "ACTIVE.LIB" }
     ],
     "nets": [
       { "name": "A", "pins": [{ "ref": "IN_A", "pin": "Q0" }, { "ref": "U1:A", "pin": "A" }] },
       { "name": "B", "pins": [{ "ref": "IN_B", "pin": "Q0" }, { "ref": "U1:A", "pin": "B" }] },
       { "name": "AND_Y", "pins": [{ "ref": "U1:A", "pin": "Y" }, { "ref": "U2:A", "pin": "A" }, { "ref": "OUT_AND", "pin": "D0" }] },
       { "name": "NAND_Y", "pins": [{ "ref": "U2:A", "pin": "Y" }, { "ref": "OUT_NAND", "pin": "D0" }] }
     ]
   }
   ```

3. **Validasi & kompilasi menjadi `.pdsprj`:**
   ```powershell
   & $exe validate projects\contoh.circuit.json
   & $exe compile projects\contoh.circuit.json projects\contoh.pdsprj --layout projects\contoh.layout.json
   ```

4. **Verifikasi simulasi Play (`F12`) di latar belakang:**
   ```powershell
   powershell -NoProfile -ExecutionPolicy Bypass -File scripts\run_proteus_sim.ps1 `
     -ProjectPath projects\contoh.pdsprj `
     -OutDir projects\verify_contoh `
     -TimeoutSec 25 -Frames 8 -IntervalMs 300
   ```
   Cek `projects\verify_contoh\sim_verify.log`:
   - `OPEN_STATUS => OPENED_OK`
   - `SIM_STATUS => SIM_OK`
   - `FOCUS_CHECK => DEFAULT_PDS_FG_HITS=0` (tidak mengganggu fokus layar Anda)
   - Hasil tangkapan layar simulasi tersimpan di `sim_t1.png .. sim_t8.png`.

> **Catatan:** Tambahkan `-Visible` pada `run_proteus_sim.ps1` hanya jika Anda ingin melihat jendela Proteus terbuka di layar.

---

## Pilihan Routing di `CircuitIR`

- **Kabel nyata (default):** Untuk rangkaian kecil (`<= 10` komponen) digunakan `OrthogonalRouter`, sedangkan rangkaian multi-IC / high-fanout (`> 10` komponen atau net `>= 8` pin) otomatis menggunakan **`SteinerGridRouter`** (kabel hijau ortogonal 90° nyata + *T-junction*, bebas overlap kolinear & bebas diagonal).
- **Net Label (`$TERDEFAULT`):** Tambahkan `"useLabels": true` pada objek net di `*.circuit.json` jika ingin koneksi ditandai dengan label net alih-alih kabel panjang.

---

## Catatan Penting & Batasan

- Fokus saat ini adalah **rangkaian digital** (`74STD`, `74LS`, `ACTIVE`, `DISPLAY`).
- Pada IC digital `74xx`/`74LSxx`, field `"value"` **harus** sama persis dengan nama modelnya (mis. `"74LS76"`, `"74LS08"`), bukan catatan tambahan seperti `"74LS76 (Q0)"`.
- `scripts\gui_fallback.ps1` mode live bersifat interaktif (mengirim input keyboard ke jendela *Schematic Capture* yang sedang terbuka). Gunakan `-DryRun` kecuali memang ingin memuat komponen secara langsung ke GUI.
 README.md…]()
