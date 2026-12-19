# Referensi Teknis IC 74191 & Spesifikasi Rangkaian Tugas A-D

## 1. Pemetaan 16 Pin IC 74191 (4-Bit Synchronous Up/Down Counter)
- **Pin 16 (VCC):** +5V DC
- **Pin 8 (GND):** 0V Ground
- **Pin 14 (CP):** Clock input (aktif transisi naik / rising edge)
- **Pin 4 (CE / Count Enable):** Active-LOW (`0` = hitung aktif, `1` = berhenti / hold)
- **Pin 5 (D/U / Down-Up):** Arah hitung (`0` = Count UP, `1` = Count DOWN)
- **Pin 11 (PL / Parallel Load):** Active-LOW (`0` = muat data D0..D3 secara asinkron, `1` = mode hitung normal)
- **Pin 15, 1, 10, 9 (D0, D1, D2, D3):** Input data paralel (LSB ke MSB)
- **Pin 3, 2, 6, 7 (Q0, Q1, Q2, Q3):** Output pencacah biner (LSB bobot 1 ke MSB bobot 8)
- **Pin 12 (TC / Terminal Count):** Active-HIGH (`1` saat 1111 pada mode UP atau 0000 pada mode DOWN)
- **Pin 13 (RC / Ripple Clock):** Active-LOW carry/borrow untuk cascade ke pin 14 (CP) IC berikutnya

## 2. Arsitektur Cascade 5-Bit (IC1 & IC2)
- **IC1 (4-bit bawah):** Q0(pin 3), Q1(pin 2), Q2(pin 6), Q3(pin 7) -> bobot 1, 2, 4, 8.
- **IC2 (MSB bit ke-5):** Q0(pin 3) bertindak sebagai **Q4** (bobot 16).
- **Clock & Cascade:** `CLOCK` -> Pin 14 IC1; Pin 13 (`RC`) IC1 -> Pin 14 (`CP`) IC2.
- **Kontrol Bersama:** Pin 5 (`D/U`) IC1 & IC2 digabung; Pin 11 (`PL`) IC1 & IC2 digabung; Pin 4 (`CE`) IC2 ke `GROUND` (atau digabung dengan CE IC1).

## 3. Spesifikasi Mode Rangkaian
- **Mode A (Counter Mod-18: 0..17 balik ke 0):**
  - `D/U` = 0 (`GROUND`), `CE` = 0 (`GROUND`), semua `D0..D3` = 0 (`GROUND`).
  - Deteksi angka transien 18 (`10010` -> `Q4` pin 3 IC2 dan `Q1` pin 2 IC1) masuk ke `74LS00` (NAND), output ke pin 11 (`PL`) IC1 & IC2.
- **Mode B (Timer Up: 0..18 lalu STOP):**
  - `D/U` = 0 (`GROUND`), semua `D0..D3` = 0 (`GROUND`), pin 11 (`PL`) diberi `LOGICSTATE` (set `1` untuk jalan, `0`->`1` untuk reset).
  - Deteksi angka 18 (`Q4` pin 3 IC2 dan `Q1` pin 2 IC1) masuk ke `74LS08` (AND), output ke pin 4 (`CE`) IC1 & IC2.
- **Mode C (Count Down Berulang: 18..0 balik ke 18):**
  - `D/U` = 1 (`POWER`), `CE` = 0 (`GROUND`).
  - Preset 18 (`10010`): `D0` (pin 15) IC2 = `POWER` (1), `D1` (pin 1) IC1 = `POWER` (1), pin data lain = `GROUND` (0).
  - Deteksi underflow `11111` (`Q4, Q3, Q2, Q1, Q0` semua 1) memakai AND 5-input (`74LS08`) + NOT (`74LS04`) ke pin 11 (`PL`) IC1 & IC2.
- **Mode D (Timer Down: 18..0 lalu STOP di 0):**
  - `D/U` = 1 (`POWER`), preset data sama dengan Mode C (`10010`), pin 11 (`PL`) memakai `LOGICSTATE` (klik `0` lalu `1` untuk memuat 18 dan mulai).
  - Gabungkan `Q4, Q3, Q2, Q1, Q0` ke OR 5-input (`74LS32`) lalu NOT (`74LS04`), output ke pin 4 (`CE`) IC1 & IC2.
