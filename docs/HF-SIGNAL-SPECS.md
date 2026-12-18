# HF Data Signal Specifications

Reference for the data signals found on HF (3–30 MHz, plus the MF maritime bands). For each
signal it gives the parameters that matter to the identifier and to a decoder: modulation,
symbol rate, tone layout, bandwidth, framing and where on the dial it shows up.

The **FD** column shows what FlexDecoder has for that signal today:
**D** = decoder mode, **S** = identifier signature only, **–** = nothing.

Audio frequencies assume USB with the dial set to the assigned frequency minus the usual
offset (1.9 kHz for WEFAX, 1.7 kHz for DSC/NAVTEX-style FSK) unless a row says otherwise.
Items marked **(?)** come from secondary sources or memory and haven't been checked
against the primary standard. Check them before you hard-code them.

---

## 1. Summary table

| Signal | FD | Modulation | Symbol rate | Bandwidth | Key fingerprint |
|---|---|---|---|---|---|
| CW | S | OOK | 5–40 WPM | < 100 Hz | Single keyed carrier |
| RTTY (amateur) | D | 2-FSK, ITA2 | 45.45 Bd | 170 Hz shift | 1.5 stop bits, 22 ms bit |
| RTTY (weather/press) | D | 2-FSK, ITA2 | 50 / 75 Bd | 425 / 450 / 850 Hz shift | DWD: 50 Bd / 450 Hz |
| SITOR-A / AMTOR ARQ | S | 2-FSK, CCIR 476 | 100 Bd | 170 Hz | 3-char blocks, 450 ms cycle |
| SITOR-B / NAVTEX | D | 2-FSK, CCIR 476 | 100 Bd | 170 Hz | Continuous, DX/RX time diversity |
| DSC (HF/MF) | D | 2-FSK, ITU-R M.493 | 100 Bd | 170 Hz (1615/1785 Hz) | Dot pattern + phasing, 10-bit symbols |
| HF packet / APRS | D | AFSK, AX.25 | 300 Bd | 200 Hz shift | HDLC flags 0x7E, NRZI |
| PACTOR-I | D | 2-FSK | 100 / 200 Bd | 200 Hz shift | 1.25 s ARQ cycle |
| PACTOR-II | S | 2 × DPSK tones | 100 Bd per tone | ~500 Hz | Two carriers 200 Hz apart, 1.25 s cycle |
| PACTOR-III | D | Up to 18 × DPSK tones | 100 Bd per tone | ~2.4 kHz | 120 Hz tone spacing |
| PACTOR-4 | S | Single-carrier PSK/QAM | 1800 Bd | ~2.4 kHz | Equalised serial tone, 10 speed levels |
| G-TOR | – | 2-FSK | 100/200/300 Bd | 200 Hz shift | 2.4 s ARQ cycle (?) |
| Clover-II | – | 4 tones, PSK/ASK | 31.25 Bd per tone | 500 Hz | 125 Hz tone spacing |
| Clover-2000 | – | 8 tones, PSK/ASK | 62.5 Bd per tone | 2 kHz | 250 Hz tone spacing |
| VARA HF | – | OFDM QAM | (?) | 2300 / 500 Hz | Up to 52 carriers (?) |
| ARDOP | – | 4FSK / PSK / QAM / OFDM | various | 200/500/1000/2000 Hz | Negotiated bandwidth |
| PSK31/63/125 | D | BPSK (raised cosine) | 31.25/62.5/125 Bd | ≈ Bd | Varicode, idle = phase reversals |
| QPSK31 | – | QPSK + K=5 conv. | 31.25 Bd | ~60 Hz | |
| MFSK16 | – | 16-FSK | 15.625 Bd | 250 Hz (316 at −20 dB) | 15.625 Hz spacing |
| Olivia N/BW | – | N-FSK (4–64), Walsh | BW/N | 125–2000 Hz | e.g. 8/250 = 31.25 Bd |
| Contestia | – | N-FSK | BW/N | 125–2000 Hz | Olivia with 32-symbol alphabet |
| DominoEX / THOR | – | 18-tone IFK+ | 2–100 Bd | 36–1800 Hz | Incremental frequency keying |
| MT63 | – | 64-tone DBPSK | 5/10/20 Bd | 500/1000/2000 Hz | Flat 64-carrier block |
| Feld Hell | – | OOK raster | 122.5 px/s | ~350 Hz | Fax-like text |
| FT8 | D | 8-GFSK | 6.25 Bd | 50 Hz | 15 s slots, 3 × 7×7 Costas |
| FT4 | D | 4-GFSK | 20.83 Bd | 90 Hz | 7.5 s slots |
| JS8 | – | 8-GFSK (FT8-derived) | 6.25 Bd (normal) | 50 Hz | Not aligned to FT8 frequencies |
| WSPR | D | 4-FSK | 1.465 Bd | 6 Hz | 2 min, 162 symbols, starts at :01 |
| JT65 / JT9 | – | 65-FSK / 9-FSK | 2.69 / 1.736 Bd | 178 / 16 Hz | 60 s slots |
| WEFAX | D | FM subcarrier | 120 LPM typical | ±400 Hz around 1900 Hz | 1500 Hz black, 2300 Hz white |
| SSTV | – | FM subcarrier | per mode | 1200–2300 Hz | 1200 Hz sync, VIS header |
| ALE 2G | D | 8-FSK | 125 Bd | 750–2500 Hz | 250 Hz tone spacing, 24-bit words |
| ALE 3G (STANAG 4538) | D | 8-PSK burst | 2400 sym/s | ~3 kHz | 1800 Hz carrier, burst waveforms BW0–BW6 |
| MIL-STD-188-110A serial | D | 8-PSK | 2400 sym/s | ~3 kHz | 1800 Hz carrier, 75–4800 bps |
| MIL-STD-188-110A 39-tone | – | 39 × DQPSK + pilot | 44.44 Bd | ~2.4 kHz | 56.25 Hz spacing, 393.75 Hz pilot |
| STANAG 4285 | D | 8-PSK | 2400 sym/s | ~3 kHz | 256-symbol frame, 80-symbol sync |
| STANAG 4529 | – | 8-PSK | 1200 sym/s | 1240 Hz | Narrow 4285 |
| STANAG 4539 / 110B App C | – | PSK → 64QAM | 2400 sym/s | 3 kHz | 3200–12800 bps |
| MIL-STD-188-110C/D App D (WBHF) | – | PSK → 256QAM | 2400 × N sym/s | 3–24 (C) / 48 (D) kHz | Up to 120 / 240 kbps |
| Link-11 CLEW | S | 16-tone π/4-DQPSK | 75 / 45.45 Bd | ~3 kHz | 605 Hz Doppler tone |
| Link-11 SLEW | S | 8-PSK serial | 2400 sym/s | ~3 kHz | 1800 Hz carrier |
| HFDL | D | 8/4/2-PSK | 1800 sym/s | ~2.4 kHz | 1440 Hz carrier, 32 s TDMA frame |
| DRM | S | OFDM QAM | per robustness mode | 4.5–20 kHz | Pilot cells, 400 ms frame |
| Chirp sounder / ionosonde | – | Linear FM sweep | – | Sweeps whole band | ~100 kHz/s, crosses passband in ms |

---

## 2. Teleprinter and maritime FSK

### RTTY (ITA2 / Baudot)
- 5-bit ITA2 with 1 start bit, 5 data bits and 1, 1.5 or 2 stop bits. LTRS/FIGS shift characters.
- Amateur: 45.45 Bd (22 ms bit), 170 Hz shift, mark 2125 Hz and space 2295 Hz in AFSK. Mark is the upper RF frequency.
- Utility: 50 Bd with 425, 450 or 850 Hz shift; 75 Bd at 850 Hz. Deutscher Wetterdienst uses 50 Bd / 450 Hz on 4583, 7646, 10100.8 and 14467.3 kHz.
- The signal can be inverted (normal or reverse), and the identifier should try both.

### SITOR / AMTOR (ITU-R M.476, M.625)
- 100 Bd 2-FSK, 170 Hz shift. 7-bit CCIR 476 code: every valid character has exactly 4 marks (B) and 3 spaces (Y), so a 4:3 count check catches errors.
- **Mode A (ARQ):** blocks of 3 characters (210 ms), then the receiver sends a 70 ms acknowledgement. The cycle is 450 ms, so you hear a chirping 2.2 Hz rhythm.
- **Mode B (FEC):** continuous. Each character is sent twice, 5 characters (350 ms) apart: DX (phasing 1) and RX (phasing 2) streams.
- **NAVTEX:** SITOR-B on 518 kHz (international), 490 kHz (national) and 4209.5 kHz. HF MSI broadcasts use 4210, 6314, 8416.5, 12579, 16806.5, 19680.5, 22376 and 26100.5 kHz. Message header `ZCZC B1B2B3B4`, end `NNNN`.

### DSC (ITU-R M.493 / M.541)
- MF/HF: 100 Bd FSK, 170 Hz shift, ±85 Hz around the assigned frequency. In USB with the dial 1.7 kHz low, the tones are B (1) = 1615 Hz and Y (0) = 1785 Hz.
- 10-bit symbols: 7 information bits (LSB first) plus a 3-bit count of the B bits (MSB first). Symbols 0–127.
- Time diversity: each symbol is sent as DX and as RX, 4 symbols (400 ms) apart.
- Dot pattern (200 bits on HF or 20 bits, alternating) → phasing → format specifier ×2 → address → category → self-ID → … → EOS (117/122/127) → ECC.
- Distress and safety frequencies: 2187.5, 4207.5, 6312, 8414.5, 12577 and 16804.5 kHz.
- VHF DSC (channel 70) is 1200 Bd AFSK 1300/2100 Hz and isn't on HF.

---

## 3. ARQ / e-mail modems (Winlink, SailMail, marine)

### PACTOR family (SCS)
| Mode | Waveform | Gross / max net | Notes |
|---|---|---|---|
| P1 | 2-FSK, 200 Hz shift, 100/200 Bd | 200 bps | 1.25 s cycle: 0.96 s data packet + 0.12 s CS (acknowledgement) + gap |
| P2 | 2 DPSK carriers ±100 Hz around centre, 100 Bd each | DBPSK → 16-DPSK, ~700 bps net (?) | ~500 Hz wide, conv. code K=9 |
| P3 | 2–18 DPSK carriers, 120 Hz spacing, 100 Bd | ~2.7–3.6 kbps net | Speed levels 1–6 change the carrier count; ~2.4 kHz |
| P4 | Single carrier, 1800 Bd, 1500 Hz audio, ~2.4 kHz | Up to 10.5 kbps net | Level 1 two DBPSK carriers (Wavecom) or a two-tone chirp (sigidwiki); levels 2–4 DSSS DBPSK/DQPSK; 5–10 BPSK, QPSK, 8PSK, 16QAM, 32QAM with an equaliser. The ARQ cycle and CS are not published; FlexDecoder's simulator assumes PACTOR-III's 1.25 / 3.75 s cycles |

All modes start on the P1 FSK link establishment, so a P1 connect header always comes before P2–P4 traffic.

### VARA HF (EA5HVK, closed source)
- Full version is ~2300 Hz wide, with a 500 Hz narrow variant and a "Tactical" 2750 Hz variant (?).
- OFDM with up to 52 QAM subcarriers (≈ 44 Hz spacing if spread across 2300 Hz, which is my own arithmetic), with throughput over 7 kbps. Per-carrier symbol rate and constellation sizes aren't published. (?)
- There's no public spec. You'd identify it by its fingerprint only: a flat comb of OFDM carriers, ARQ turnarounds, and frequencies on the Winlink RMS list.

### ARDOP (Rick Muething, KN6KB, open spec)
- Bandwidths 200, 500, 1000 and 2000 Hz, measured at −26 dB. The session bandwidth can be forced by either end or negotiated.
- Robust modes use 4FSK. Faster modes use multi-carrier PSK/QAM, and ARDOP-OFDM adds OFDM modes. Slowest to fastest mode is more than 55:1 in net throughput.
- Primary source: *ARDOP Specification* rev 0.7 (2015) and *ARDOP Overview*. There are copies in the `wl2k-go` docs.

### Clover (HAL Communications)
- Clover-II: 4 tones at 125 Hz spacing, 31.25 Bd per tone, pulse-shaped. Modulation adapts from BPSK through 16PSK plus ASK. 500 Hz wide.
- Clover-2000: 8 tones at 250 Hz spacing, 62.5 Bd, 2 kHz wide, up to ~3 kbps. Rarely heard now.

### G-TOR
- FSK 300/200/100 Bd, 200 Hz shift, Golay FEC. Rarely heard now. (?)

---

## 4. Amateur keyboard and weak-signal modes

### PSK31 family
- BPSK with raised-cosine amplitude shaping. A phase reversal means 0 and no reversal means 1. Varicode characters are separated by `00`.
- PSK31 = 31.25 Bd, PSK63 = 62.5 Bd, PSK125 = 125 Bd. Occupied bandwidth ≈ symbol rate. The idle signal is a two-tone (continuous reversals).
- QPSK variants add a K=5 rate-½ convolutional code.
- fldigi (`psk/psk.cxx`, 8000 Hz sample rate, baud = 8000 / symbollen) also implements:
  - **PSK250/500/1000** and **QPSK31–500**.
  - **PSKxxxR**: robust BPSK with K=7 FEC and interleave, 125–1000 Bd.
  - **Multi-carrier PSK63R/125R/250R/500R**: 4 to 32 carriers, spaced 1.4 × baud.
  - **8PSK125/250/500/1000**, uncoded or with FEC (F and FL variants), and **8PSK1200F**.
  - **OFDM-500F**: 4 carriers at 62.5 Bd.
  - **OFDM-750F**: 3 carriers of 8PSK at 125 Bd.
  - **OFDM-3500**: 7 carriers of 8PSK at 250 Bd.
  - Carriers in the OFDM modes are spaced 2 × baud.
- The multi-carrier PSK-R modes show up on HF as evenly spaced PSK combs, and NBEMS uses them. Don't confuse them with military parallel-tone modems.

### MFSK / Olivia / Contestia / DominoEX / THOR
Values below are computed from the fldigi 4.2.13 source.
Baud = samplerate / symlen, tone spacing = baud × doublespaced, and BW = tones × spacing,
which is the `bandwidth` fldigi sets. Occupied bandwidth is about one tone spacing wider.
The figures often quoted elsewhere (316 Hz for MFSK16, 262 Hz for DEX11) are occupied
bandwidths at −20 dB.

**MFSK** (`mfsk/mfsk.cxx`; convolutional code K=7 r=½, diagonal interleaver of depth `depth`):
| Mode | SR | symlen | Tones | Baud = spacing | BW | Interleave depth |
|---|---|---|---|---|---|---|
| MFSK4 | 8000 | 2048 | 32 | 3.906 | 125 Hz | 5 |
| MFSK8 | 8000 | 1024 | 32 | 7.8125 | 250 Hz | 5 |
| MFSK11 | 11025 | 1024 | 16 | 10.77 | 172 Hz | 10 |
| MFSK16 | 8000 | 512 | 16 | 15.625 | 250 Hz | 10 |
| MFSK22 | 11025 | 512 | 16 | 21.53 | 345 Hz | 10 |
| MFSK31 | 8000 | 256 | 8 | 31.25 | 250 Hz | 10 |
| MFSK32 | 8000 | 256 | 16 | 31.25 | 500 Hz | 10 |
| MFSK64 / 64L | 8000 | 128 | 16 | 62.5 | 1000 Hz | 10 / 400 |
| MFSK128 / 128L | 8000 | 64 | 16 | 125 | 2000 Hz | 20 / 800 |

**DominoEX** (`dominoex/dominoex.cxx`, 18 tones, IFK+; base frequency 1000 Hz) and
**THOR** (`thor/thor.cxx`, the same 18-tone IFK+ plus K=7 FEC and interleaving):
| Mode | SR | symlen | Baud | Spacing (× doublespaced) | BW (18 × spacing) |
|---|---|---|---|---|---|
| DEX4 / THOR4 | 8000 | 2048 | 3.906 | 7.81 (×2) | 141 Hz |
| DEX5 / THOR5 | 11025 | 2048 | 5.383 | 10.77 (×2) | 194 Hz |
| DEX8 / THOR8 | 8000 | 1024 | 7.8125 | 15.625 (×2) | 281 Hz |
| DEX11 / THOR11 | 11025 | 1024 | 10.77 | 10.77 | 194 Hz |
| DEX16 / THOR16 | 8000 | 512 | 15.625 | 15.625 | 281 Hz |
| DEX22 / THOR22 | 11025 | 512 | 21.53 | 21.53 | 388 Hz |
| THOR25x4 | 8000 | 320 | 25 | 100 (×4) | 1800 Hz |
| THOR32 | 8000 | 256 | 31.25 | 31.25 | 563 Hz |
| DEX44 | 11025 | 256 | 43.07 | 86.13 (×2) | 1550 Hz |
| THOR44 | 11025 | 256 | 43.07 | 43.07 | 775 Hz |
| THOR50x1 / x2 | 8000 | 160 | 50 | 50 / 100 | 900 / 1800 Hz |
| DEX88 | 11025 | 128 | 86.13 | 86.13 | 1550 Hz |
| THOR100 | 8000 | 80 | 100 | 100 | 1800 Hz |
| DEX/THOR Micro | 8000 | 4000 | 2.0 | 2.0 | 36 Hz |

**Olivia / Contestia** (`olivia/`, `contestia/`): tones = 2^n (2–256) and BW is user-set
(125/250/500/1000/2000 Hz). Baud = BW/tones and tone spacing = baud. A block of 64 symbols
carries 64-ary Walsh–Hadamard codewords (Olivia: 7-bit characters; Contestia: 6-bit,
which makes it about twice as fast for the same tones and BW). Examples: 8/250 = 31.25 Bd,
16/500 = 31.25 Bd, 32/1000 = 31.25 Bd.

**Throb / ThrobX** (`throb/throb.cxx`): two tones are sent at once. Throb has 9 tone
positions at ±8 Hz steps (64 Hz span), or ±16 Hz (128 Hz span) for Throb4. ThrobX has
11 positions at 7.8125 Hz steps (78 Hz span), or 15.625 Hz (156 Hz) for ThrobX4. The
Throb1/2/4 modes run at 1/2/4 baud.

**FSQ** (`fsq/fsq.cxx`): 33 tones with IFK, sample rate 12000, symlen 4096, tone spacing
3 FFT bins = 8.79 Hz, so BW = 33 × 8.79 ≈ 290 Hz. Speeds 1.5 / 2 / 3 / 4.5 / 6 baud.
It's used for HF NVIS chat and beacons. **IFKP** is the same 33-tone IFK structure with
a different sample rate (`ifkp/ifkp.cxx`).

- Olivia: baud = BW/N, Walsh–Hadamard FEC on 64-symbol blocks, scrambled. Contestia uses the same layout with a 32-character alphabet. An Olivia signal shows as a flat block with a hard edge at both sides.
- DominoEX/THOR use incremental frequency keying (IFK+). The symbol is the tone *difference* + 2, so they tolerate drift.

### MT63
- 64 carriers DBPSK, block widths 500/1000/2000 Hz (spacing 7.8125/15.625/31.25 Hz), symbol rates 5/10/20 Bd. Walsh(64) FEC with long interleave. Looks like a flat noise block.

### WSJT-X family
| Mode | Modulation | Tone spacing | Baud | BW | Cycle | Symbols | FEC |
|---|---|---|---|---|---|---|---|
| FT8 | 8-GFSK | 6.25 Hz | 6.25 | 50 Hz | 15 s (12.64 s TX) | 79 (58 data + 3 × 7 Costas) | LDPC(174,91) + CRC-14 |
| FT4 | 4-GFSK | 20.833 Hz | 20.833 | 90 Hz | 7.5 s (4.48 s TX) | 105 (4 × 4-symbol Costas) | LDPC(174,91) |
| WSPR | 4-FSK | 1.4648 Hz | 1.4648 | 6 Hz | 120 s (110.6 s TX) | 162 | K=32 r=½ conv. + sync vector |
| JT65 | 65-FSK | 2.69 Hz | 2.69 | 178 Hz | 60 s | 126 | Reed–Solomon(63,12) |
| JT9 | 9-FSK | 1.736 Hz | 1.736 | 15.6 Hz | 60 s | 85 | K=32 conv. |
| JS8 | 8-GFSK | 6.25 Hz (normal) | 6.25 | 50 Hz | 15 s normal; 10/6/30 s fast/turbo/slow | 79 | FT8-derived, different Costas |
| Q65 / FST4 / FST4W | 65-FSK / 4-GFSK | various | various | various | 15–1800 s | – | LDPC / QRA |

Dial frequencies: FT8 1.840, 3.573, 5.357, 7.074, 10.136, 14.074, 18.100, 21.074, 24.915, 28.074 MHz.
FT4 is +3–7 kHz from FT8 (7.0475, 14.080 MHz, …). WSPR: 1.8366, 3.5686, 5.2872, 7.0386, 10.1387, 14.0956 MHz,
with signals in 1400–1600 Hz audio.

---

## 5. Images

### WEFAX (WMO-No. 386 Manual on the GTS)
- FM subcarrier: 1900 Hz centre ±400 Hz, with 1500 Hz = black and 2300 Hz = white. On air this is F3C: ±400 Hz around the assigned frequency, so the dial should be 1.9 kHz below it in USB.
- 120 LPM is standard (60/90/240 also exist). IOC 576 (start tone 300 Hz) or IOC 288 (start tone 675 Hz) for 5 s. Phasing lines 30 s. Stop tone 450 Hz for 5 s.
- Main stations: DWD Hamburg/Pinneberg 3855, 7880, 13882.5 kHz; NOAA/USCG Boston, New Orleans, Pt Reyes, Kodiak, Honolulu; JMH Tokyo; Wellington ZKLF 3247.4, 5807, 9459, 13550.5, 16340.1 kHz.

### SSTV
- 1200 Hz sync, 1500 Hz black to 2300 Hz white. The VIS header is a 1900 Hz leader with 1200 Hz break, then 8 bits at 30 ms (1100 = 1, 1300 = 0).
- Common modes: Scottie 1/2, Martin 1/2, Robot 36/72, PD 90/120/180. Heard on 14.230, 21.340 and 28.680 MHz.

---

## 6. Military and government (NATO / MIL-STD)

### MIL-STD-188-141 2G ALE (also FED-STD-1045)
- 8-FSK, tones 750, 1000, …, 2500 Hz (250 Hz spacing), 125 Bd (8 ms) → 375 bps raw.
- 24-bit words (3-bit preamble + 3 × 7-bit ASCII-64). Each 12-bit half is Golay(24,12) coded, interleaved to 49 bits and sent three times (majority vote). Word time = 392 ms.
- Word types: TO, TIS, TWAS, THIS, THRU, DATA, REP, CMD. A scanning call repeats TO words for the scan period.

### MIL-STD-188-141B App C / STANAG 4538 (3G ALE)
- 8-PSK at 2400 sym/s on an 1800 Hz carrier, the same modem core as 110A.
- Burst waveforms BW0–BW6 for scanning calls, traffic management, HDL/LDL data. Walsh-coded for robustness. Synchronous scanning dwell groups.

### MIL-STD-188-110A/B serial tone
- 8-PSK, 2400 sym/s, 1800 Hz carrier. Data symbols are scrambled with a 160-symbol (12-bit LFSR) sequence.
- Preamble: 0.6 s (short interleave and zero) or 4.8 s (long interleave). Its D1/D2 symbols encode the data rate and interleave.
- Frame: 2400/1200 bps = 32 unknown + 16 known; 600/300/150 bps = 20 unknown + 20 known; 75 bps = Walsh-coded with no probe.
- Rates: 75, 150, 300, 600, 1200, 2400 bps coded, 4800 bps uncoded. Interleave: zero / short 0.6 s / long 4.8 s.

### MIL-STD-188-110A App B 39-tone (parallel)
- 39 DQPSK data tones from 675 to 2812.5 Hz at 56.25 Hz spacing, plus a 393.75 Hz Doppler pilot.
- 44.44 Bd (22.5 ms symbol including a 4.4 ms guard). Rates 75–2400 bps.
- The ANDVT (STANAG 4197, KY-99A) voice modem sends 39 QPSK tones after a 16-tone header. Unlike App B, it has no 393.75 Hz pilot. It carries 2400 bps encrypted voice and is ~2.3 kHz wide.

### MIL-STD-188-110 App A 16-tone (sigidwiki)
- 16 tones at 75 Bd each, ~2.1 kHz wide, with a 605 Hz Doppler pilot. The preamble uses 605 + 1705 Hz.
- BPSK for 75–600 bps, DQPSK for 1200/2400 bps. It's close to Link-11 CLEW and was dropped from 110C.

### STANAG 4415
- Robust non-hopping 75 bps data, the same as the 110A 75 bps Walsh mode. ~2.75 kHz wide.
- sigidwiki ACF: header 200 ms, body 66.66 ms.

### 4G ALE / WALE (MIL-STD-188-141D)
- 8-PSK bursts at 2400 Bd on 1800 Hz, 96-bit PDUs. The preamble is 240 ms (Deep WALE, ~1.28 s per PDU) or 120 ms (Fast WALE).
- It negotiates a wideband traffic channel of up to 48 kHz. sigidwiki ACF: capture probe 40 ms, TLC 13.33 ms.

### STANAG 4285
- 8-PSK, 2400 sym/s, 1800 Hz carrier. Frame = 256 symbols (106.67 ms): 80 sync (2-PSK, period 31 from a 5-bit LFSR) + 4 × (32 data + 16 probe), minus the final probe.
- Rates: 75–2400 bps coded (long/short interleave), 1200/2400/3600 bps uncoded.
- STANAG 4481 carries it at sea. STANAG 5066 is the usual link layer above it.

### STANAG 4529
- The 4285 frame structure at 1200 sym/s, ~1240 Hz wide, for narrow 2 kHz channels. Rates 75–1800 bps. (?)

### STANAG 4539 / MIL-STD-188-110B App C
- 2400 sym/s serial, 1800 Hz carrier. Rates 3200/4800/6400/8000/9600 bps coded (12800 bps uncoded).
- Modulation steps through QPSK, 8PSK, 16QAM, 32QAM and 64QAM. Frames are 256 data symbols + 31 known.
- Six interleaver lengths, 0.12 s to 8.64 s. It also includes the 110A low rates. STANAG 4415 is the robust 75 bps companion.

### MIL-STD-188-110C/D App D (Wideband HF) / STANAG 5069
- Bandwidths from 3 to 24 kHz in 3 kHz steps (110C), extended to 48 kHz in 110D.
- Symbol rate scales with bandwidth: 2400 sym/s per 3 kHz. Rates go up to ~120 kbps (110C) or ~240 kbps (110D), with modulation up to 256QAM.
- STANAG 5069 is reported to be the same waveform. (?)

### Link-11 (MIL-STD-188-203-1A / STANAG 5511)
- **CLEW (CLassic EW):** 16 tones. 605 Hz is an unmodulated Doppler tone, and data tones run from 935 to 2915 Hz at 110 Hz spacing, with π/4-DQPSK, 2 bits per tone.
  Fast rate 75 Bd (13.33 ms) = 2250 bps, slow rate 45.45 Bd (22 ms) = 1364 bps. Preamble: 605 + 2915 Hz two-tone.
- **SLEW (Single-tone Link-11):** 8-PSK serial at 2400 sym/s on 1800 Hz (110A-style).
- **Link-22** (STANAG 5522) replaces it, using 4539-class waveforms. (?)

---

## 7. Aeronautical

### HFDL (ARINC 635, ICAO Doc 9741)
- PSK at 1800 sym/s on a 1440 Hz audio carrier (dial set to assigned minus 1.44 kHz in USB). ~2.4 kHz wide.
- Data rates: 300 and 600 bps use BPSK with spreading (rate-½ coding × repetition), 1200 bps uses QPSK and 1800 bps uses 8PSK, all with rate-½ K=7 convolutional coding.
- Bursts: 300-symbol preamble (prekey + 1.8 s or 4.2 s interleave indicator), then repeating 30 data + 15 known probe symbols.
- TDMA: 32 s frames of 13 slots (~2.46 s). The ground station sends a squitter in slot 0 listing its frequencies.
- Ground stations: Shannon, Reykjavik, Santa Cruz, Riverhead NY, Molokai, San Francisco, Barrow, Auckland, Hat Yai, Johannesburg, Bahrain, Agana and others. FlexDecoder already tracks these.

### ACARS on HF
- HF ACARS is carried over HFDL. Classic VHF ACARS (2400 bps MSK) isn't on HF.

### Selcal (ICAO Annex 10)
- Two sequential tone pairs from 16 audio tones (A–S), each pair 1 s ± 0.25 s, 0.2 s gap. Voice-band; it's useful for identifying aero HF voice channels.

---

## 8. Broadcast

### DRM (ETSI ES 201 980)
| Robustness mode | Carrier spacing | Symbol (useful + guard) | Use |
|---|---|---|---|
| A | 41.67 Hz | 26.67 ms (24 + 2.67) | Ground wave / MW |
| B | 46.875 Hz | 26.67 ms (21.33 + 5.33) | **Standard HF skywave** |
| C | 68.18 Hz | 20 ms (14.67 + 5.33) | Severe multipath |
| D | 107.14 Hz | 16.67 ms (9.33 + 7.33) | Extreme Doppler/delay |

- Spectrum occupancy 0–5 = 4.5, 5, 9, 10, 18 and 20 kHz. MSC is 16QAM or 64QAM, SDC is 4QAM or 16QAM, FAC is 4QAM.
- 400 ms transmission frames, with 3 frames per superframe in modes A–C.
- The three frequency-reference pilots (Mode B at 750, 2250 and 3000 Hz from the DC carrier) are the easiest fingerprint.

---

## 9. Non-data emitters worth recognising (to reject them)
- **Chirp sounders / ionosondes:** linear sweep at ~100 kHz/s (CODAR-type and Australian JORN-type). On a 3 kHz receiver they show as a short swept whistle that repeats on a schedule.
- **OTH radar:** wide pulsed FMCW (e.g. Russian *Kontayner*), 10–20 kHz wide, 40–50 Hz PRF. Sounds like buzzing.
- **Digital voice:** CODAN/Barrett encrypted voice, FreeDV (1600 mode = 16 DQPSK carriers at 75 Hz spacing, 50 Bd; 700D = OFDM), MIL MELPe over 110A.
- **Time signals:** WWV/WWVH (100 Hz subcarrier BCD), CHU (Bell 103 FSK 300 Bd during seconds 31–39), RWM.

---

## 10. Additions from the sigidwiki HF category

Source: [sigidwiki Category:HF](https://www.sigidwiki.com/wiki/Category:HF), about 300 entries.
Values below come from each page's infobox or text as read on 2026-12-11. sigidwiki is
community-edited, so treat its values as field observations, not standards. **ACF** is the
autocorrelation period sigidwiki lists, which is a strong identifier feature.

### Commercial, diplomatic and police FSK ARQ/TDM
| Signal | Modulation | Baud | Shift | BW | Notes |
|---|---|---|---|---|---|
| ARQ-E / ARQ-E3 (ARQ-1000D) | FSK | 30–650 Bd, mostly 96–233 | 85–850 Hz (often 400) | 85–850 Hz | Synchronous full-duplex ARQ. ARQ-E uses 7-bit ITA2-P; E3 uses 7-bit ITA3. Users include European police and military |
| ARQ-M2-242 (TDM-2, ARQ-28) | FSK | 87 / 96 / 200 Bd (128.5 rare) | 430 Hz | 600 Hz | 2-channel TDM telex (CCIR 242), ITA3. French military |
| ARQ-M4-342 | FSK | 192 Bd typical (?) | 400 Hz (?) | ~600 Hz (?) | 4-channel TDM (CCIR 342). Page not read (rate-limited) |
| ALIS (R&S) | FSK | 228.66 Bd (30–650) | 170 Hz | 270 Hz | ALE plus ARQ (ITU report 551-2). ALIS-2 is the improved version |
| CIS-36-50 (BEE-36) | FSK | 36/50/75/100/150 Bd | 85/125/250/500 Hz | 300–550 Hz | Russian Navy |
| Piccolo Mk6 / Mk12 | MFSK | – | 6 tones / 12 tones | 180 / 300 Hz | UK FCO, now out of use. Mk6 uses ITA2, Mk12 uses ITA5 |

### Russian (CIS) PSK / OFDM modems
| Signal | Modulation | Rate | Tones | BW | Notes |
|---|---|---|---|---|---|
| CIS-12 (AT-3004D/AT-3104D) | DPSK | 120 Bd per tone | 12 at 200 Hz spacing | 3.1 kHz | Unmodulated pilot at 3300 Hz. Up to 4800 bps |
| CIS-112 | DQPSK OFDM | 22.22 Bd | 112 data tones | 3 kHz | 7-tone, then 56-tone preamble. 3300 Hz pilot |
| CIS-128 | OFDM QPSK/16QAM | ~21 Bd | 128 (2 × 64, centre channel off) | 3.1 / 6.1 kHz | The 6 kHz mode doubles the baud. Often follows CIS-3000 |
| CIS-1200 (T-230-1A "Mahovik") | SDPSK / BPSK | 1200 Bd | single carrier | 2.5 kHz | ACF 426.66 ms (512 bits) |

### Western military additions
| Signal | Modulation | Notes |
|---|---|---|
| Thales Système 3000 (TRC-3600, TRC-1752) | 8-MFSK (250 Hz spacing) / 2-4-8 PSK | MFSK at 375 bps uncoded (100 bps user). PSK up to 5400 bps. ALE burst at the end of each transmission. 2 or 3 kHz wide |
| STANAG 4197, 4415, 110 App A, 4G WALE | | See section 6 |

### Radars, sounders and jammers (identify, then reject)
| Signal | Modulation | Rate | BW | Notes |
|---|---|---|---|---|
| Ionosonde / chirpsounder | FMCW sweep 1–40 MHz | – | narrow on a 3 kHz receiver | Shows as a slanted line on a waterfall |
| Digisonde ("The Grinder") | Pulsed | ACF 5 / 10 ms | 30 kHz | 0.5–30 MHz |
| CODAR | ILFM (interrupted FMCW, 50% duty) | – | 50 kHz | 4.4–42.5 MHz. Coastal current-mapping radar |
| SuperDARN | Multi-pulse (PPM) | – | 6 kHz main lobe | 8–22 MHz, sounds "crunchy". 36 sites |
| 29B6 Kontayner (Russia) | Pulsed FMOP | 40 pps (formerly 50) | ~14 kHz (3.5–28) | ACF 25 ms. 10 Hz sounder pulses |
| JORN (Australia) | FMCW | sounder < 10 Hz | ~10 kHz (3–60) | Each burst starts with an intro tone. Sounds in 64 or 128-sweep sets |
| ROTHR (US Navy) | FMCW | 25 / 32 / 42 Hz sweeps | 4–100 kHz | Usually no intro tone. Bursts often in pairs |
| Chinese "Firedrake" jammer | AM music | – | 10 kHz | 6–18 MHz. Sits on VOA, RFA and BBC frequencies |
| Lightning sferics | impulsive | – | wideband | Natural noise. Clicks in both USB and AM |
| HFGCS (USAF) | USB voice | – | 2.95 kHz | 4.724–15.016 MHz. Emergency action messages |

### Listed on sigidwiki but not yet profiled here
These pages either weren't read or were cut off by sigidwiki rate limiting. Fetch them
one at a time when needed.
- **Commercial/maritime:** ARQ-N, ARQ6-90/98, AUTOSPEC, SPREAD, SI-ARQ/SI-FEC, SWED-ARQ, POL-ARQ, RAC-ARQ, HC-ARQ, HNG-FEC, DUP-ARQ, FEC-A, TWINPLEX, Globe Wireless, Robust PACKET, Q15X25, Codan data modem, CCIR 493-4 Selcall, WLO.
- **Amateur:** ROS, FSQ, PAX, JT4, PI4, THROB, RDFT, EasyPal/WinDRM digital SSTV, FreeDV COHPSK, FDMDV.
- **CIS/Russian:** CIS-11/14/16/20/3000/8181, CIS FTM-4, CIS MFSK-11/16/20/21/68, CIS OFDM HDR, CIS 3×100 / 3×144 VFT, AKKORD-SS-PD, Serdolik, VEZHA-S, F01/F06 intelligence FSK, Russian diplomatic VFT.
- **Other military:** ALE-400, 3G ALE ARCS, ALIS-2, Link-11 variants, STANAG 4481, STANAG 5069, Thales Salamandre, Saab Grintek MHF-50, Panther-H, Marconi 25-tone, Yugoslav 16/20-tone, Chinese 4+4 / 30-tone / 64-MFSK, MSM-1250, Q-MAC, Israeli VFTs.
- **Other emitters:** Ghadir and PLUTO II OTH radars, Podsolnukh, SKiYMET/CMOR meteor radars, HAARP, Datawell/driftnet buoys, ULL trading links, Iranian/Cuban/North Korean jammers, AMSS, BPM/CHU/RWM time signals.

---

## 11. Gaps in FlexDecoder

These signals are common on air but FlexDecoder has neither a decoder nor a signature for them:

1. **VARA HF** and **ARDOP**: these make up most Winlink traffic now. A signature only, since VARA is closed.
2. **Olivia / Contestia / MFSK16 / DominoEX / THOR / MT63**: amateur keyboard modes. The current `MfskBuzz` work may overlap. A station that sends an RS-ID tag before transmitting is now named by `RsId` (`src/FlexDecoder.Identify/RsId.cs`), which knows all of MULTIPSK's and fldigi's mode codes; tagless transmissions still need signatures.
3. **MIL-STD-188-110A 39-tone** and **STANAG 4539 / 110B App C**: easy to tell apart from 4285 and 110A serial by spectrum and probe structure.
4. **JS8 / JT65 / JT9 / Q65 / FST4**: the FTx decoder core could probably cover JS8 with a different Costas set and timing.
5. **SSTV** and **Selcal**: cheap to add because they reuse the WEFAX FM demodulator and the tone detector.
6. **Chirp sounders and OTH radar**: worth adding as *reject* signatures so the identifier stops flagging them as unknown. Section 10 has the sweep rates, bandwidths and ACFs.
7. **ARQ-E / ARQ-M2 / CIS-36-50 FSK**: the FSK decoder already covers the physical layer. The work is baud and shift detection plus the ITA2-P/ITA3 framing.
8. **ACF-based signatures**: the ACF is already measured (`SignalFeatures.Repeat`, 4–700 ms, from the complex signal and its instantaneous frequency) and matched against a signature's `repeatMs`, allowing for multiples. Adding signatures for CIS-1200 (426.66 ms), Kontayner (25 ms) and Digisonde (5/10 ms) only needs entries in `signatures.json`. For two-period signals such as STANAG 4415 (200/66.66 ms) and WALE (40/13.33 ms), `SignalFeatures.Repeats` lists up to four distinct periods. A signature can require the second one with `alsoRepeatMs`, which must match directly, not as a multiple.

---

## Sources
- [sigidwiki Category:HF](https://www.sigidwiki.com/wiki/Category:HF) and the per-signal pages linked from it (section 10).
- [fldigi source](https://sourceforge.net/p/fldigi/fldigi/ci/master/tree/), v4.2.13 (2026-07-28). It's the reference implementation for amateur MFSK, DominoEX, THOR, Olivia, Contestia, MT63, Throb, FSQ, IFKP, PSK/8PSK/OFDM, RTTY, NAVTEX, WEFAX, Hell, CW and RSID (`src/<mode>/`).
- ITU-R M.476, M.625 (SITOR), M.493 / M.541 (DSC), M.540 (NAVTEX), F.763 (HF modem data transmission), F.1487 (HF modem testing).
- [ITU-R F.763-5](https://www.itu.int/dms_pubrec/itu-r/rec/f/R-REC-F.763-5-200501-P!!PDF-E.pdf): annex on 3.2–12.8 kbps serial waveforms (STANAG 4539 family).
- [sigidwiki: STANAG 4539](https://sigidwiki.com/wiki/STANAG_4539), [STANAG 5069](https://sigidwiki.com/wiki/STANAG_5069).
- [IET: on-air testing of MIL-STD-188-110C App D](https://digital-library.theiet.org/content/conferences/10.1049/cp.2012.0386) (3–24 kHz, 120 kbps).
- [Isode: STANAG 5066 parameters for HF and WBHF](https://www.isode.com/whitepaper/optimising-stanag-5066-parameter-settings-for-hf-and-wbhf/).
- [SCS PACTOR-4](https://scs-ptc.com/pactor-4.html), [Wavecom PACTOR-IV help](https://www.wavecom.ch/content/ext/DecoderOnlineHelp/worddocuments/pactor4.htm), [Wikipedia: PACTOR](https://en.wikipedia.org/wiki/PACTOR).
- [ARDOP Specification (wl2k-go docs)](https://sources.debian.org/src/golang-github-la5nta-wl2k-go/0.11.9-1/docs/ardop/_ARDOP%20Specification.pdf), [Winlink: ARDOP overview](https://winlink.org/node/332).
- [hamradio.my on VARA](https://hamradio.my/?p=9127), [digirig: software modems in ham radio](https://digirig.net/software-modems-in-ham-radio-part-1-two-kinds-of-burst/) (VARA, secondary).
- MIL-STD-188-110A/B/C/D, MIL-STD-188-141A/B, STANAG 4285, 4529, 4538, 4539, 5066, 5511; ARINC 635; ICAO Doc 9741; ETSI ES 201 980 (DRM).
- WSJT-X User Guide and the *FT4 and FT8 Communication Protocols* paper (Franke, Somerville, Taylor, QEX 2020).
- Local DSP reference: SigDigger / suscan / sigutils.
