# FlexDecoder: Plan

A Windows desktop app (WPF, .NET 10, Fluent theme) that receives HF signals from a
**FlexRadio**, **identifies** them, and **decodes** them: HFDL, ALE, WEFAX, NAVTEX, DSC,
RTTY, SITOR-B, STANAG 4285/4538, the amateur digital modes (FT8, PSK31 …), SELCAL and more. One receiver feeds many decoders at once, and an identifier
suggests what an unknown signal is and hands it to the right decoder.

Reference: the HFDL Client project, FlexDecoder's predecessor. It already contains most of the hard
groundwork: FlexRadio discovery, the SmartSDR API, DAX IQ over VITA-49, I/Q recording and
playback, channel extraction, an HF channel simulator, a native HFDL decoder (with ACARS,
ADS-C, CPDLC and MIAM) and a 2G ALE decoder. FlexDecoder **starts from that code** and
widens it from "one HFDL app" into "a decoder platform with many modes".

## Strategy

1. **Reuse, then generalise.** Import the receiver, DSP, HFDL and ALE code from HFDL
   Client. Replace its HFDL-specific wiring with a **mode plug-in** interface, and prove
   the interface by porting HFDL and ALE onto it with no loss of decodes.
2. **One receive chain, many decoders.** A DAX IQ stream (up to 192 kHz wide) is split
   into channels, and each channel runs one decoder. Adding a mode means writing a
   decoder, not touching the receiver.
3. **Build modes in families.** Most utility modes share a demodulator: FSK (RTTY,
   NAVTEX, DSC, SITOR), FM sub-carrier (WEFAX, SSTV), M-FSK (ALE 2G, FT8, Olivia, WSPR),
   PSK (HFDL, PSK31, STANAG 4285, STANAG 4538).
   Build each shared demodulator once.
4. **Every decoder ships with an encoder** for tests, as HFDL Client did with
   `HfdlBurstEncoder` + `HfChannelSimulator`. The same encoders later generate training
   and test data for the signal identifier.
5. **The identifier comes after a few decoders exist**, because the decoders confirm
   its guesses: a successful decode is the strongest evidence for an identification.

## What is reused from HFDL Client

| HFDL Client project | Becomes | Changes |
|---|---|---|
| `HfdlClient.Signal` (ISignalSource, SampleFanOut, Flex API, DAX IQ, VITA-49, recorder, file source) | `FlexDecoder.Signal` | Rename only. Add several DAX IQ streams, DAX audio, pan / slice control. |
| `HfdlClient.Dsp` (NCO, FIR decimator, ChannelExtractor, RationalResampler, BurstDetector, HfChannelSimulator) | `FlexDecoder.Dsp` | Make `ChannelExtractor` mode-neutral (offset, bandwidth, rate from the mode). Add FFT, filter bank, AGC, FSK / FM demodulators. |
| `HfdlClient.Hfdl` + `HfdlClient.Acars` | `FlexDecoder.Modes.Hfdl` (+ `.Acars`) | Wrap in the mode interface. Keep the tests and `.cf32` fixtures. |
| `HfdlClient.Ale` | `FlexDecoder.Modes.Ale` | Wrap in the mode interface. |
| `HfdlClient.Core` (tracker, ground stations, settings) | `FlexDecoder.Core` | Aircraft tracking moves into the HFDL mode; Core keeps settings and the shared message model. |
| WPF shell, Receiver page, Map page | `FlexDecoder` (app) | Same shell; new pages below. |
| `tools/HfdlScan` | `tools/FdScan` | Runs any mode or the identifier over a recording. |

**HFDL Client history**: the HFDL Client keeps no message database; its decodes are in its
log files (`%APPDATA%\HFDL Client\logs`, one line per burst with time, frequency, PDU type,
rate and SNR). The Master Log page imports them (read-only, each decode once). Its I/Q
recordings (`recordings\*.cf32`) play back in FlexDecoder with `--play` for full decodes.

Import method: copy the projects at a named commit of HFDL Client, rename namespaces, and
record the source commit in the first commit message. **Commit the work in progress in
HFDL Client first**: it has uncommitted changes in the HFDL decoder, the channel simulator
and the sensitivity tools. Carry `THIRD-PARTY-NOTICES.md` (libacars, MIT) over with the
ACARS code.

## Target architecture

```
FlexDecoder.sln
├─ src/
│  ├─ FlexDecoder.Core          Message model, mode registry, frequency database, settings
│  ├─ FlexDecoder.Signal        ISignalSource; FlexRadio (discovery, API, DAX IQ, DAX audio,
│  │                            pan/slice control); Airspy HF+; SDRplay; OpenHPSDR; RTL-SDR; HackRF; bladeRF; KiwiSDR; SpyServer; SoapySDR; sound card; I/Q files; recorder
│  ├─ FlexDecoder.Dsp           NCO, FIR, filter bank, FFT/spectrum, AGC, resampler,
│  │                            FSK / M-FSK / FM / PSK demodulators, channel simulator
│  ├─ FlexDecoder.Engine        Channel host: channelises each stream, runs decoders on
│  │                            worker threads, collects DecodeEvents; scanner; scheduler
│  ├─ FlexDecoder.Identify      Feature extraction, signature database, classifier, decode probes
│  ├─ FlexDecoder.Storage       SQLite: messages, images, activity log
│  ├─ FlexDecoder.Modes.Hfdl    HFDL (+ Acars: ACARS, ADS-C, CPDLC, MIAM)
│  ├─ FlexDecoder.Modes.Ale     2G ALE (later 3G)
│  ├─ FlexDecoder.Modes.Fsk     RTTY, NAVTEX (SITOR-B), DSC, SITOR-A
│  ├─ FlexDecoder.Modes.Pactor  PACTOR-I listen mode: ARQ links and FEC, 100/200 Bd; PACTOR-III monitor
│  ├─ FlexDecoder.Modes.Wefax   HF weather fax
│  ├─ FlexDecoder.Modes.Amateur FT8/FT4, WSPR, PSK31/63, Olivia/Contestia, MFSK, JS8, SSTV,
│  │                            HF packet (AX.25/APRS)
│  ├─ FlexDecoder.Modes.Aprs    AX.25 packet and APRS: 1200 bit/s AFSK on VHF FM (HF 300 Bd later)
│  ├─ FlexDecoder.Modes.Stanag  Serial-tone PSK modem (STANAG 4285) and STANAG 4538 (3G ALE,
│  │                            HDL/LDL link layers)
│  ├─ FlexDecoder.Modes.Tones   SELCAL, CW (done)
│  └─ FlexDecoder (WPF)         MVVM (CommunityToolkit.Mvvm), WPF UI Fluent, Mapsui
├─ tests/                       One test project per src project; golden recordings in Data/
└─ tools/
   ├─ FdScan                    Run modes / identifier over a recording; sensitivity sweeps
   └─ SigGen                    Write synthetic signals of any mode, with channel impairments
```

### Mode plug-in interface

```
IDecoderMode                      one per mode, registered in DI
  Id, DisplayName, Category       e.g. "navtex", "NAVTEX", Maritime
  Channel                         bandwidth, baseband rate, signal offset from dial frequency,
                                  sideband (USB/LSB/IQ)
  Signatures                      entries for the identifier (see below)
  CreateDecoder(ChannelContext) → IChannelDecoder
  CreateProbe(ChannelContext)   → IDecodeProbe?     quick "is this my mode?" test (optional)
  CreateEncoder()               → IModeEncoder?     synthetic signals for tests (optional)

IChannelDecoder
  Process(ReadOnlySpan<Complex> baseband, SampleTime t)
  Events: IObservable<DecodeEvent>
  Stats: SNR, sync state, frames found / decoded / failed ("near misses")

DecodeEvent
  Message   mode, time, dial frequency, SNR, source, summary line,
            structured fields (JSON), raw bits/bytes
  Image     progressive lines, then a finished image (WEFAX)
  Status    sync gained / lost, carrier offset, baud measured
```

Downstream code (UI, storage, map, alerts) depends only on `DecodeEvent`, never on a mode.
Each mode may also add its own page or view (the HFDL aircraft map, the WEFAX gallery).

### Channel host

- One `SampleFanOut` per stream (as in HFDL Client). Subscribers: recorder, spectrum,
  channel host, identifier.
- For a few channels, an NCO + FIR decimator per channel (the existing
  `ChannelExtractor`). For many (HFDL ground-station lists, ALE scan lists, NAVTEX + DSC
  together), a **polyphase FFT filter bank** shared by all channels in the stream.
- Decoders run on the thread pool with a bounded queue each. A slow decoder drops its own
  blocks and counts them; it never stalls the stream.
- Channels follow the pan: when the user retunes, channels that leave the band pause, and
  channels that enter it start.

## Modes

Ordered by phase. "Identify only" means the identifier recognises the signal but there is
no decoder (usually encrypted or proprietary payloads).

| Mode | Category | Signal | Where | Phase |
|---|---|---|---|---|
| **HFDL** | Aviation | 300–1800 bps PSK, 1800 Bd, 32 s / 13-slot frames | ~70 ground-station frequencies, 2.9–22 MHz | 2 (port) |
| **ALE 2G** | Military / amateur / gov | 8-FSK, 125 Bd, 750–2500 Hz, Golay | Channel lists; amateur 3596, 7102, 14109 kHz… | 2 (port) |
| **RTTY / FSK (all variants)** | Weather / amateur / press / utility | 2-FSK, 45.45–200 Bd (45.45, 50, 75, 100, 110, 150, 200), 85–1000 Hz shift, ITA2 (Baudot) or ASCII 7/8-bit, normal or inverted, all found automatically | DWD 10100.8, 11039, 14467.3 kHz; amateur bands; utility stations | 3 (variants 5) |
| **NAVTEX** | Maritime | SITOR-B: 100 Bd, 170 Hz FSK, CCIR 476 7-bit code, time diversity | 518 kHz (intl), 490 kHz (national), 4209.5 kHz (HF) | 3 |
| **DSC** | Maritime (GMDSS) | ITU-R M.493: 100 Bd, 170 Hz FSK, 10-bit symbols, DX/RX diversity | 2187.5, 4207.5, 6312, 8414.5, 12577, 16804.5 kHz | 3 |
| **WEFAX** | Weather | FM sub-carrier 1500 (black)–2300 (white) Hz; 120 lpm, IOC 576 (also 60/90/240 lpm, IOC 288); start 300 Hz, stop 450 Hz | DWD Pinneberg, Northwood, NOAA (Boston, New Orleans, Pt Reyes, Kodiak, Honolulu), JMH… | 4 |
| **FT8 / FT4** | Amateur | 8-FSK 6.25 Bd (FT8, 15 s slots) / 4-GFSK 20.8 Bd (FT4, 7.5 s); LDPC(174,91) + CRC-14; needs UTC within ~1 s | 1840, 3573, 7074, 10136, 14074, 18100, 21074, 24915, 28074 kHz (FT4 7047.5, 14080 …) | 6 |
| **WSPR** | Amateur (beacons) | 4-FSK 1.46 Bd, 110.6 s in even minutes, K=32 convolutional code | 7038.6, 10138.7, 14095.6 kHz … (dial) | 6 |
| **PSK31 / 63 / 125** | Amateur | BPSK (and QPSK) 31.25/62.5/125 Bd, Varicode | 3580, 7070, 14070 kHz … | 6 |
| **Olivia / Contestia / MFSK16 / JS8** | Amateur | M-FSK with FEC and interleave; JS8 is FT8-based free text | Band-plan digital segments | 6 |
| **SSTV** | Amateur | FM sub-carrier 1500–2300 Hz, VIS header; Scottie, Martin, Robot, PD | 3845, 7171, 14230 kHz … | 6 |
| **HF packet / APRS** | Amateur | AX.25 300 Bd AFSK 1600/1800 Hz | 10147.3 kHz (HF APRS) … | 6 |
| **VHF packet / APRS** | Amateur | AX.25 1200 bit/s Bell 202 AFSK (1200/2200 Hz) on narrowband FM | 144.390 MHz (North America), 144.800 MHz (Europe) … | 6 (done) |
| **SITOR-B (broadcast)** | Maritime / press / gov | Same signal as NAVTEX, without the ZCZC message frame: continuous text | Coast stations, weather and press broadcasts | 7 |
| **STANAG 4285** | Military / gov | Serial-tone 8-PSK 2400 Bd on 1800 Hz; 256-symbol frames (80 sync, 4 × (32 data + 16 probe)); 75–3600 bps, K=7 r½ code, short/long interleave | NATO and naval broadcasts, many utility frequencies | 7 (decode modem; payload often encrypted) |
| **STANAG 4538** | Military / gov | 3G ALE and link layer: burst 8-PSK 2400 Bd waveforms BW0–BW6 (≈ MIL-STD-188-141B App. C); FLSU/TLC link set-up, HDL/LDL data | Military channel lists | 7 (link set-up; payload often encrypted) |
| **SELCAL** | Aviation | Two tone pairs from 32 tones (312.6–1557.8 Hz; 16 until 2022), 1.0 ± 0.25 s each, 0.2 ± 0.1 s apart | HF aviation voice channels (often next to HFDL) | 8 (done) |
| **SITOR-A** | Maritime | ARQ, 100 Bd 170 Hz, 3-character blocks | Coast stations | 8 |
| **CW** | Maritime / amateur / beacons | OOK Morse, adaptive speed | Anywhere | 8 |
| **PACTOR-I / II / III / IV** | Utility / maritime / amateur | I: 2-FSK 100/200 Bd, 200 Hz; II: 2 DPSK tones 200 Hz apart, 100 Bd; III: up to 18 DPSK tones 120 Hz apart; IV: single carrier 1800 Bd; ARQ, 1.25 s cycle (I, II) | Maritime e-mail, Winlink, amateur | Identify 5; PACTOR-I decoded (8, done); III monitored (speed level, headers; data unpublished); II, IV identify only (proprietary, unpublished) |
| **Link-11 (CLEW / SLEW)** | Military | CLEW: 16 tones on a 110 Hz grid (605–2915 Hz), DQPSK 75 or 45.45 frames/s; SLEW: single-tone 8-PSK 2400 Bd | NATO naval nets | Identify 5; framing 8 (encrypted) |
| MIL-STD-188-110A/B, CLOVER, VARA, ARDOP, DRM, Codan Selcall | Various | | | Identify only (5–9) |

The FLEX-8000 series stops at 54 MHz, but the other receivers (RTL-SDR, HackRF, bladeRF,
SDRplay, SoapySDR) reach VHF, UHF and, with HackRF or bladeRF, up to 6 GHz: APRS, VDL2,
AIS, VHF DSC, VHF ACARS, 406 MHz beacons and RS41 radiosondes are already decoded there. The plan for every band
from VLF to 6 GHz (time signals and NDBs, the HF modes not listed here, pagers, RDS,
ADS-B, Inmarsat, Iridium, weather satellites, ISM telemetry …) is in
[LF-HF-VHF-UHF-PLAN.md](LF-HF-VHF-UHF-PLAN.md). It leaves out what TransportScope covers
(digital TV, transport streams, BBFrames, GSE and IP captures).

**Link 16** (JTIDS/MIDS, TADIL-J) is not planned either, and no radio change helps. It
runs at 969–1206 MHz, hops over 51 frequencies on every pulse (tens of thousands of hops a
second, about 3 MHz wide each), and is encrypted at both the transmission and the message
layer. Seeing even its pulses would need a wideband L-band SDR, and nothing past "Link 16
activity" could ever be shown. It has no HF form. The HF tactical links are Link 11 (CLEW/SLEW
16-tone modem) and Link 22. Both are encrypted: Link-11 CLEW and SLEW are **identify-only**
signatures (Phase 5), with the CLEW waveform and framing planned in Phase 8.

## Phase 0: Foundations

- [x] Create the solution (`FlexDecoder.slnx`), `Directory.Build.props` (nullable, implicit
      usings, latest C#), `src/` + `tests/` + `tools/`, `.gitignore`, `git init`.
- [x] Import Signal, Dsp, Hfdl, Acars, Ale, Core, Storage, their tests, `hfdlscan` (now
      `tools/FdScan`, `fdscan`) and `tools/FansAsnExtract` from HFDL Client **commit 9c4abc1**
      (`git archive`), with namespaces renamed `HfdlClient.*` → `FlexDecoder.*` /
      `FlexDecoder.Modes.*`. All 265 imported tests pass under the new names.
      The Sources project (dumphfdl JSON input) was left out: it is empty and not in this plan.
- [ ] Bring over HFDL Client's work that was uncommitted at import time (HFDL burst decoder,
      channel simulator, sensitivity tool and their tests) once it is committed there.
- [x] App shell: `FluentWindow` + `NavigationView` (Receiver · Spectrum · Messages · Signal
      Identifier · Settings, the first four empty for now), DI (Microsoft.Extensions.Hosting),
      Serilog to `%APPDATA%\FlexDecoder\logs`, settings in `%APPDATA%\FlexDecoder\settings.json`,
      theme and window position saved.
- [x] GitHub Actions CI: build + test on `windows-latest` (`.github/workflows/ci.yml`).
      Not run yet: the repository has no GitHub remote.

**Done when:** the shell runs, imported tests are green in CI.

## Phase 1: Receiver, spectrum and channel host

- [x] **Receiver page** (from HFDL Client): discovery, connect, DAX IQ channel, rate,
      level, packet counts, record, play recording.
- [x] **Several DAX IQ streams** at once (one per pan; the FLEX-8400 has 2 pans, the 8600
      has 4), so e.g. 13 MHz HFDL and 8 MHz DSC/WEFAX run together. *On the FLEX-8400 (2026-12-08):
      DAX IQ 1 ran live at 192 kHz with no lost packets, beside DAX audio 1, and a second DAX IQ
      channel with no pan of its own reports why. Two live pans still to try: SmartSDR has to
      open the second pan.*
- [x] **Spectrum + waterfall** per stream (FFT in `FlexDecoder.Dsp`, drawn with a
      `WriteableBitmap`): frequency scale, markers for active channels and for known
      frequencies from the database, drag to select a region.
- [x] **Spectrum Analyzer** page: calibrated dBFS traces (live, power average, max and
      min hold, `SpectrumTraces`) on a 10×10 graticule with reference level and dB/div; FFT
      size sets the RBW (window noise bandwidth × bin); enough FFTs averaged per frame to cover
      every sample, so max hold misses no burst. Markers M1/M2 with peak and next-peak search
      and delta readout; noise floor as the median bin (dBFS/bin and dBFS/Hz); a dragged band
      gives its power (corrected for the window's noise bandwidth) and 99% occupied bandwidth
      (`SpectrumMeasure`). Wheel zooms, right-drag pans.
- [x] **Channel host** (`FlexDecoder.Engine`) with the mode registry and plug-in interface
      above; channel list (mode, frequency, enabled, SNR, decodes). Each channel gets its
      own NCO + FIR extractor and bounded queue; a channel is owned by the first stream that
      covers it. A shared polyphase filter bank is deferred until channel counts need it.
- [x] **Unified Messages page**: one virtualised grid of every `DecodeEvent` (time, mode,
      frequency, summary), filter by mode/frequency/text, detail pane with fields and raw data.
- [x] **Storage**: SQLite for messages; retention (Settings, default 30 days); CSV / JSON
      export. Image storage comes with WEFAX (Phase 3).
- [x] **Frequency database** (`FlexDecoder.Core`): bundled JSON of known stations and
      channels (HFDL system table, NAVTEX and DSC channels, WEFAX stations, amateur ALE,
      time signals), plus user bookmarks. Used by the waterfall and channel list. *The
      bundled list was compiled from memory: check it against current published lists.*
- [x] **Pan / slice control**, verified on the FLEX-8400: retune a pan's centre from the app
      (needed by the scanner and scheduler). See open decision 2. *`display pan set 0x… center=`
      works. The radio sends the new centre to other clients as status, but to the client that
      asked only in the reply ("OK 13.3"), so the source takes it from there. Slice tuning
      (DAX audio) is not yet tried.*
- [x] **DAX audio** source (one slice, 24 kHz) as an alternative to DAX IQ for single-channel
      use, e.g. when all DAX IQ channels are taken. *Verified on the FLEX-8400: float32 stereo
      (class 0x03E3), 24 kHz, dial frequency from the slice.*
- [x] **Test decoder**: `FlexDecoder.Modes.Tones` carrier detector (on/off events with SNR).
- [x] **Command line**: `--play <file>`, `--daxiq <1-4>`, `--daxaudio <1-8>` (each repeatable)
      start streams at launch; `--page <name>` opens a page.

Note: Windows drops the radio's UDP to any program without an inbound firewall rule, so test
radio streams through FlexDecoder.exe (which has one), not through a separate test program.

**Done when:** two pans stream at once with live waterfalls, and a test decoder (a tone
detector) runs on channels picked from the waterfall.

## Phase 2: HFDL and ALE on the plug-in interface

- [x] Wrap the HFDL decoder as `IDecoderMode`; channels from the ground-station table in
      the frequency database. HFDL-specific views: aircraft list and map (Mapsui), ground stations.
      Modes can bring their own channels (`IAutoChannelMode`): HFDL adds every ground-station
      frequency, ALE its scan list, shown as "(auto)" on the Channels page. The engine times
      blocks by sample count and flushes decoders on a stream break, after 2 s idle, on retune
      and on stop.
- [x] Wrap the 2G ALE decoder; ALE page with calls, soundings and LQA. Verified on synthetic
      signals only: no ALE recording yet.
- [x] **Parity check**: on HFDL Client's reference recordings, FlexDecoder decodes exactly
      the same frames. Keep HFDL Client's sensitivity numbers as the baseline.
      December 2026, `fdscan --mode hfdl --hex` against `hfdlscan --hex` on all 11 HFDL
      channels of the three recordings (13290, 13288, 13276 kHz): the same prekeys (9, 27, 9),
      the same frames byte for byte (3, 6, 3), and the same burst times to the millisecond.
- [x] `FdScan`: run any mode over a `.cf32` recording, list decodes, sensitivity sweeps
      (from `hfdlscan`). `--mode <hfdl|ale|carrier>` runs the app's plug-in the way the
      engine does.
- [x] Live check, HFDL: DAX IQ 1 on the FLEX-8400, 9 December 2026 01:33–01:38 UTC. The
      channel set followed the pan as it was moved (10 at 10.06 MHz, 12 at 8.94 MHz), and
      aircraft reports were decoded on 8936 and 13324 kHz.
- [ ] Live check, ALE: no ALE call heard yet; leave a pan on 7 or 14 MHz for a while.
- [x] HFDL on/off in Settings (ALE has its own switch on the ALE page). *Done in Phase 3.*
- [ ] Carry over the open HFDL Client roadmap items that still matter (slot-timing sync,
      chase combining, system-table reassembly, ALE on-air verification) as later work, not
      blockers.
- [x] **Ground-station frequencies kept current from HFDL itself** (`HfdlFrequencyWatcher`,
      `FrequencyLearningService`): squitters mark the station heard on that frequency and,
      through their frequency mask, which of its system-table frequencies are in use; uplinks
      mark it heard; HFNPDU frequency data marks frequencies aircraft hear. A frequency a
      station is heard on that is not in its table is learned (shown as "not in system table
      v52") and joins the HFDL channels. The squitter's system-table version is compared with
      the bundled v52: masks are only applied when they match, and a newer announced version
      is shown on the HFDL stations page.
- [x] **HF voice frequencies in messages** (`VoiceFrequencyFinder`): numbers in the
      aeronautical HF bands next to FREQ / KHZ / PRI / SEC / CONTACT / MONITOR / SELCAL etc. in
      ACARS free text are learned as "hfvoice" frequencies with the message as their note.
- [x] **System tables from the air** (`HfdlSystemTableAssembler`): System Table HFNPDU parts
      (from any frequency, any order) are reassembled and decoded: per station its ID, UTC
      sync, position and frequencies (BCD, 100 Hz) with master-frame slots. A newer version
      (12-bit, wrapping) replaces the station list (names kept by ID), clears learned
      frequencies it now lists, re-points squitter masks at it, and is saved to `systable.json`
      for the next start. Layout taken from dumphfdl's `systable.c` (GPL-3.0; format only, no
      code copied). Tested on tables encoded from v52; no broadcast recorded yet.

**Done when:** HFDL and ALE decode live through the plug-in interface with no loss
against HFDL Client.

## Phase 3: FSK family (RTTY, NAVTEX, DSC)

- [x] **Shared FSK demodulator** (`FlexDecoder.Dsp/Fsk.cs`): sliding matched filters on mark
      and space with soft output (Em−Es)/(Em+Es), zero-crossing DPLL symbol timing (fast
      pull-in, then slow), Welch tone estimator for centre and shift (refined per tone, since
      CCIR 476 sends four marks to three spaces), modulator for tests. Tested 45.45–300 Bd,
      85–850 Hz shift, ±500 ppm clock.
- [x] **RTTY** (`FlexDecoder.Modes.Fsk/Rtty`): ITA2 with shifts and unshift-on-space; one
      framer per speed (45.45, 50, 75, 100 Bd) and polarity, scored by framing and sample
      confidence; shift and centre from the estimator. Mode `rtty` (user channels, ±900 Hz)
      emits one message per line with speed, shift and polarity. *The roadmap's "presets" are
      covered by auto-detection: DWD 50 Bd/450 Hz and amateur 45.45 Bd/170 Hz are both found.*
      *Extended in Phase 5 to every common FSK variant: 45.45–200 Bd (adds 110, 150, 200),
      11 shifts from 85 to 1000 Hz, ITA2 and ASCII 7/8-bit framers; the message carries
      speed, shift, polarity and code.*
- [x] **NAVTEX / SITOR-B** (`Sitor/`, `Navtex/`): CCIR 476 table (from fldigi), phasing and
      DX/RX alignment found by validity scoring, DX/RX combining with a maximum-likelihood
      guess when both copies fail, '*' for errors. Assembler: ZCZC B1B2B3B4 … NNNN with one
      lost character tolerated, a broken header kept as `??00`, incomplete messages closed
      after 60 s of silence; times from the ZCZC. Mode `navtex` on 490, 518 and 4209.5 kHz.
      NAVTEX page: messages with subject, error rate and state, station list, repeats hidden
      by B1B2B3B4 on each frequency (serial 00 never a repeat), message text.
- [x] **DSC** (`Dsc/`): 10-bit symbols, phasing (DX 125 and RX 111–104, any five in place, at
      least two of them RX), DX/RX combining, ECC.
      Formats, categories, nature, telecommands, MMSI kinds (coast, group, SAR, AIS-SART/MOB/EPIRB,
      craft-associated), MID → country, positions and times. Mode `dsc` on 2187.5, 4207.5,
      6312, 8414.5, 12577 and 16804.5 kHz. DSC page (distress and urgency in red, full detail
      and symbols), distress positions on the map, alert sound option.
      Symbols lost in both copies get a soft maximum-likelihood guess over both copies; one
      remaining doubtful symbol is recovered from the ECC (only when the ECC itself was read).
      *Written without the M.493 text to hand: bit order and polarity are detected (all eight
      combinations tried), but symbol meanings and the MID table are from memory and must be
      checked against M.493 and the ITU MID list. First live calls (8414.5 kHz, 2026-12-09):
      safety test calls between ship 636025927 (Liberia) and Olympia Radio 002371000, and to
      USCG 003669995; layout and ECC rule confirmed by the ECC on the received symbols.*
- [x] Settings: HFDL, NAVTEX and DSC on/off (automatic channels). `FdScan --mode
      navtex|dsc|rtty`.
- [x] Encoders for all three; sensitivity sweeps on AWGN and Watterson fading
      (`FskSensitivityTests`, `dotnet test --filter Category=Sweep`). SNR in 3 kHz, 4 NAVTEX
      messages / 10 DSC calls per point:

      | Channel  | NAVTEX CER < 5 % from | DSC ≥ 90 % from |
      |----------|-----------------------|-----------------|
      | AWGN     | −6 dB (0 % at −3 dB)  | −3 dB           |
      | Good     | 6 dB                  | 10 dB           |
      | Moderate | 3 dB (1–3 % above)    | 6 dB            |
      | Poor     | 3 dB                  | 6 dB            |
      | Flutter  | 10 dB                 | 6 dB            |

      AWGN is about 1–2 dB from non-coherent FSK theory. DSC has only the DX/RX diversity,
      so a deep fade over the phasing still loses about one call in ten under Moderate fading.
- [ ] Verify on air against an existing decoder (fldigi for RTTY; YaND or similar for
      NAVTEX/DSC) on the same recordings. *Checked so far only on a synthetic 48 kHz
      recording played through the app (DSC and NAVTEX on 4207.5/4209.5 kHz), and live DSC on
      8414.5 kHz without a reference decoder. A recording at 8.414 MHz put the live DSC tones at
      8414.415/8414.585 kHz, so the app's frequency frame matches the radio (SmartSDR's
      8413.5 kHz is the USB dial for a 1 kHz tone). The radio has one pan, so NAVTEX on 518 kHz needs
      a second pan opened in SmartSDR (the app cannot create pans).*

**Done when:** live NAVTEX on 518 kHz and DSC on 8414.5 kHz decode for a night with no
messages that the reference decoder gets and FlexDecoder misses.

## Phase 4: WEFAX

- [x] FM discriminator on the sub-carrier (1500–2300 Hz with dial 1.9 kHz below the
      assigned frequency), low-pass, resample to pixels. *Done on complex baseband centred on
      the assigned frequency (black −400 Hz, white +400 Hz): ±1 kHz FIR, atan2 discriminator,
      AFC from the start tone.*
- [x] Start tone (300 Hz for IOC 576, 675 Hz for IOC 288) and stop tone (450 Hz) detection;
      phasing-line detection for line start; LPM 60/90/120/240. *Goertzel tone detector
      (2 s needed); phasing folded over all four LPMs. A chart whose start tone is lost in a
      fade, or never sent, starts on strong phasing lines alone.*
- [x] **Slant correction**: measure the line period against the source's sample clock
      (FlexRadio DAX timestamps make this easy), with manual fine adjust in ppm. *A fold
      finds the period, then a regression of each phasing pulse's centre (with outliers
      dropped) gives it to about ±10 ppm; `Wefax.SlantPpm` adds a manual trim.*
- [x] Image builder: progressive display, finished PNG saved with station, frequency and time;
      manual start/stop for transmissions without tones. *8-bit greyscale PNG with tEXt
      metadata in `%APPDATA%\FlexDecoder\Images`. A chart ends on the stop tone, a new start
      tone, loss of signal, 3000 lines or Stop.*
- [x] **WEFAX page**: live image, gallery, and the **schedule** (from the frequency database:
      station broadcast times), with an option to tune the pan to the next chart. *The
      schedule comes from `Wefax.Schedule` in settings.json (station, kHz, UTC time, title)
      and ships empty: broadcast times change and need to be entered from the station's
      current list. "Tune" retunes the DAX IQ pan; the automatic option (off by default)
      tunes two minutes before each chart.*
- [x] Encoder (image → WEFAX audio) for tests.
- [ ] On-air check: phasing-pulse position (assumed white 5 % centred on the line start), a
      live DWD or NOAA chart, and the schedule tune.

Sweep (`Category=Sweep`; 120-line chart, 150 ppm slant, three seeds; SNR in 3 kHz; error is
mean pixel difference 0–255, where under 25 reads well):

| Channel | Found and phased from | Error at 15 dB | Error at 25 dB |
|---|---|---|---|
| AWGN | 5 dB | 12 | 4 |
| Moderate | 10 dB | 23 | 10 |
| Poor | 5 dB | 22 | 11 |
| Flutter | 10 dB, 2 of 3 | 57 | 49 |

Flutter (fast Doppler spread) breaks FM pictures on air too; one seed in three loses the
start tone and the phasing.

**Done when:** a full DWD or NOAA chart decodes live, straight and aligned, with the start
and stop tones handled automatically.

## Phase 5: Signal Identifier (v1)

Purpose: point at a signal (or let the scanner find one) and get a ranked list of what it
probably is, with reasons, and one click to decode it. Lives in `FlexDecoder.Identify`
(no UI dependencies), with the Signal Identifier page and a Spectrum "Identify" button in the app.

### Input
- [x] A region selected on the waterfall: the Spectrum page's **Identify** button takes the
      dragged band, or the detected signal under a click.
- [x] **Automatic detection** (`SignalDetector`): Welch spectrum, a local noise floor
      (20th percentile over ±2.5 kHz, capped by the span's floor), 4 dB threshold, regions
      ≥ 10 dB SNR; wide low-density regions (OFDM) kept; FSK tone pairs merged.
      *Not a textbook CFAR, but a CFAR in effect: the threshold follows the local floor.*

### Features (measured on a few seconds of baseband)
- [x] Occupied bandwidth (99 %), −20 dB width, centroid, SNR, spectral peaks.
- [x] Envelope: short-term coefficient of variation (noise-corrected), on/off duty cycle,
      burst count, lengths and period (10 ms frames, gaps under 30 ms closed).
- [x] Symbol rate: lines in the spectrum of |x|² and of |Δf|, using samples well inside
      bursts only (burst edges and gating would otherwise give lines of their own); the
      half-frequency line is preferred when present (RTTY's 1.5 stop bits).
- [x] PSK order: lines in x², x⁴, x⁸ ≥ 25 dB.
- [x] Frequency trajectory: power-weighted histogram of the instantaneous frequency ⇒
      levels, spacing, sharpness, spread (FSK vs MFSK vs WEFAX's continuous FM).
- [x] Repetition: autocorrelation of the signal and of its frequency, 4–700 ms
      (STANAG 4285 frames, OFDM cyclic prefix / DRM symbols, WEFAX lines).
- [x] Frequency: the frequency database (a listed frequency of the signature's mode nearby).
- [x] **Interference**: syllabic rate (variation of 50 ms power in talk spurts, less what
      noise explains: speech vs noise and bursty data) and **steady tones** (40 ms STFT lines
      whose power does not move: receiver birdies and spurs vs WEFAX, MFSK and voice pitch).
      New `Noise` modulation and `Interference` category with two signatures, "Steady tones
      (birdies)" and "Noise / interference"; interference is shown but never logged.
      Before: birdies were called WEFAX and band noise SSB voice (`InterferenceTests`:
      carriers at 12/25 dB, wobbling and phase-noisy carriers, birdie pairs and families,
      noise humps, power-line buzz, impulses).
- [x] **Fourth-order cumulant** C42/C21² (`Cumulant42`): median over short blocks (20 symbols'
      worth of bandwidth, 50–400 ms) each normalised by its own power, so fading does not count;
      Gaussian noise adds nothing to C42, so the noise is removed by taking the block's power less
      the noise's. On the synthetic corpus: −1 for FSK, MFSK, FM and CW; −1.5 to −2 for a carrier,
      PSK31 and HFDL; −0.55 to −0.8 for filtered serial-tone PSK; about 0 for DRM, Link-11 and
      PACTOR-II; +0.7 for PACTOR-III; +2.3 to +4 for speech. The classifier scores it against a
      range per modulation ("Envelope (C42)" in the why table); noise has two (Gaussian near 0,
      impulses above 2). Confusion sweep: 282/288 right, from 280 (DRM at 10 dB and RTTY 45 in
      fading now right; nothing lost).
      *Tried and dropped:* a cyclic-spectrum symbol rate (lag products y(t)·y*(t−τ) summed over
      several lags). It matched the |x|² line on PSK and found only data-pattern lines on FSK.
      The cyclic spectrum is still worth having for the ML classifier's input (Phase 9).
- [x] **A listing's named speed** (`Classifier.NamedRateFits`): a listing that names a speed
      ("DWD Pinneberg RTTY 50 Bd") fits only signatures whose main rate is that speed, 0.8 for the
      rest of its mode. RTTY 50 with 1.5 stop bits shows its line at 100 Bd, which FSK 100 also
      lists, and when the RTTY trial decode only locked the credit went to whichever ranked first:
      a clean 20 s DWD capture came out FSK 100. The corpus's FSK 100 moved off the DWD channel
      (11039 kHz, a 50 Bd listing) to an unlisted 11100 kHz. In fading at 10 dB it was right only
      thanks to that listing (its rate line is lost, 27 Hz at 9 dB) and is now taken for WEFAX.
      Sweep: 280/288 (WEFAX at 10 dB is also now taken for a carrier the Carrier mode decodes).
- [x] **FSK clock from tone crossings** (`FeatureExtractor.Crossings`, `Line(fundamental:)`): in
      selective fading (CCIR Moderate: two paths 1 ms apart, a notch every kHz) one tone at a time
      sinks into the noise, and the size of the frequency changes follows the fade and the text:
      the strongest line fell at the character rate (26.7 Hz for FSK 100) or beside the clock
      (200 ± 13.3 Hz for FSK 200, whose own 200 Hz line cancels with 1.5 stop bits). When a first
      pass finds two frequencies, one impulse per crossing between them (hysteresis a quarter of
      the shift) gives the line instead: noise crossings add no line. A crossing train has lines
      at every multiple of its clock, so each frequency is scored with its 2× and 3× lines and
      the lowest within 80 % of the best is taken. Sweep: 282/288, from 280; FSK 100 and FSK 200
      in fading at 15–20 dB and FSK 100 #1 at 10 dB now right. That sweep also ran with another
      session's bandwidth and on/off changes, which may account for DRM #2 at AWGN 10 dB (now
      STANAG 4538).
- [x] **Deeply faded FSK detected as one signal** (`SignalDetector`): at 10 dB in fading the
      averaged spectrum of an 850 Hz-shift signal is two humps (each tone spread ±2 baud by its
      keying) with a dip between, and each tone came out as a signal of its own, so the
      identifier saw one keyed tone. Two regions that nearly touch (gap ≤ 100 Hz), peaks 150–1000 Hz
      apart, within 4 dB, each no wider than the peaks' spacing, are now one. Sweep: 284/288;
      every FSK case right. Left: DRM in fading at 10 dB (not detected), DRM #2 at AWGN 10 dB
      (STANAG 4538), WEFAX at AWGN 10 dB (the Carrier mode decodes its carrier). Not tested: two
      separate signals that close together (every sweep capture holds one).
- [x] **Weak DRM detected whole** (`SignalDetector`, `SignalIdentifier.UnderNoiseGate`): DRM at
      10 dB (in 3 kHz) is a plateau only 4.5–6 dB over the noise across 9.6 kHz. Bin by bin that is
      under the detector's threshold (4 dB over a floor capped at the span's), so it came out as
      fragments at its edges, or not at all in fading. A second pass on the spectrum averaged over
      200 Hz takes plateaus ≥ 2 kHz wide, ≥ 2 dB over the floor (mean ≥ 2.5 dB), that no one
      region covers, and replaces their fragments. A fade can leave such a signal under 3 dB
      in-band, so a band measured ≥ 2 kHz wide now needs 1.5 dB, not 3. Bare noise only measures
      that wide when its excess is spread thin (−19 dB or lower); near 0 dB it measures a few hertz
      wide. Tested: DRM AWGN and Moderate at 10 dB, plus bare noise 4 and 10 kHz wide.
- [x] **A carrier inside WEFAX is not a carrier** (`SignalIdentifier.Probe`): the Carrier
      detector's trial decode found WEFAX's steady white tone, and its decode outranked WEFAX's
      1.00 match. A decode now proves the signal only when the signal is no wider than
      max(3×, +200 Hz) the mode's widest signature. A wider one counts as a lock; crowds on their
      own sub-band (FT8) keep theirs. Sweep: 288/288.
- [x] **Link-11 off air: frame rate and tone row** (`FeatureExtractor.Comb`, `SignalIdentifier`):
      a real net (dial 11016.02 kHz USB, fast) measured 14.45 Bd and 6 tones 330 Hz apart. Its
      band is in parts: the lone 605 Hz tone, the 14 data tones (935–2365 Hz), 400 Hz of bare noise,
      the 2915 Hz tone's lines. The comb was read off the gaps, so it is now measured on the band's
      widest part (gaps near the floor split it; a fade's notch in a strong signal does not). The
      data block shows no frame-rate line (its tones beat, polls come a few a second), so the rate
      the preamble shows (75 or 45.45) stands for it; one station's line pair may sit next to
      another's, so it is not measured finer. Now 75 Bd and 10 tones 110 Hz apart, match 0.75. The
      signature counts the 14 data tones. Test: 20 s of that net (`Data/link11-11016kHz`).
- [x] **All of a row's tones counted** (`FeatureExtractor.Comb`): the same net counted 10 or 11
      of its 14 data tones. The grid stepped by a whole-bin lag from a broad autocorrelation peak
      (two bins off drifts 20 Hz across 14 tones), so it is now a straight line through the
      tones' own peaks. Each tone is taken at its strongest bin within a tenth of the spacing (a
      net's stations sit a few hertz apart) and set against the mean of the two midpoints, not
      the higher. It needs 6 dB over the floor, not 8: a net on a third of the time averages only
      8–10 dB. Now 14 tones, 110 Hz apart, on both the 20 s and the 28 s capture.
- [x] **The row read whole or in part, and only the row** (`FeatureExtractor.Comb`): the synthetic
      Link-11's 605 Hz tone merges with its data block, and that part read as 311 Hz with 2 tones
      (taken for MIL-STD-188-110A); the whole band reads right. Both are measured now and the one
      with more tones stands. The count is the longest run of tones, one missing tone bridged: the
      605 and 2915 Hz tones sit on the same grid but apart from the row, and the strong 2915 Hz
      tone's sideband on the next grid point made 17 (taken for CIS-12).
- [x] **WEFAX in fading keeps its 500 ms line** (`FeatureExtractor.DistinctPeriods`): since the
      repeat search lists several periods, a multiple of a shorter one had to beat it by 25 %.
      WEFAX's 500 ms line is 24 × its 20.8 ms pattern and beat it by 11–18 % in fading, so it
      was dropped and WEFAX at 10 and 15 dB read as RTTY 50. A strictly periodic signal's multiple
      is no more than 0.2 % stronger, so 5 % is now enough.

### Signature database
- [x] `signatures.json` (embedded) — 31 types: HFDL, ALE 2G, RTTY 45.45/50/75 Bd and FSK
      100/150/200/300 Bd, NAVTEX, SITOR-B, DSC, SITOR-A, PACTOR-I/II/III/IV, Link-11 CLEW and
      SLEW, WEFAX, CW, carrier, birdies, noise, PSK31/63, FT8, STANAG 4285, MIL-STD-188-110A, DRM,
      SSB voice.
      Modes add their own through `IDecoderMode.Signatures` (merged by id). No invented
      frequencies: only types with database entries get a frequency prior.
      *CLOVER and Codan still to add.*
- [x] Parallel-tone modems (Link-11 CLEW, PACTOR-II): a spectral **comb** feature (spacing
      from the autocorrelation of the detrended log spectrum, contrast of the tones over the
      gaps, tones counted on the grid) and a `ParallelTone` modulation class. PACTOR-III's
      shaped tones overlap into a flat block and are recognised by width, burstiness and
      envelope instead.

### Classifier
- [x] Weighted geometric mean of per-feature fits (bandwidth, modulation evidence,
      symbol rate, shift, tones, PSK order, timing, burst length, repetition, frequency);
      confidence = normalised Match⁶. Output: ranked candidates and a "why" table.
- [x] **Confirm by probe**: `DecodeProbe` runs the mode's own decoder on the capture
      (`ChannelContext.IsProbe`: no storage, no side effects; HFDL demodulates inline) for the
      top three candidates with a decoder. A decode (and, for free text, a plausibility check)
      makes it near-certain; sync alone helps a little; nothing counts against.
- [x] **Auto-decode** option: a confirmed signal gets a channel of that mode.

### Scanner and activity
- [x] Scanner: steps a DAX IQ pan through a list of centres (dwell set by the user, off by
      default), detecting and identifying on each; *only on user command, it retunes the radio.*
- [x] Watch: searches the selected stream every N minutes.
- [x] Activity log (`activity.jsonl`, last 5000) with an activity table and a by-hour view.
- [x] Identified signals are labelled on the Spectrum page for 30 minutes
      (✓ confirmed, ? best guess with its confidence).
- [x] Feed activity back into the frequency database: see *Frequency database* below.

### Master Log
- [x] **Master Log** (`FlexDecoder.Storage/MasterLog.cs`, `masterlog.db`): every signal of
      every type, kept for good (no retention): each decode (all modes), each identification
      (under its mode when it has a decoder, else its signature) and imported history. Types,
      the frequencies each was heard on (within 100 Hz: first and last heard, count, best SNR,
      decoded / identified / imported, latest text), and the full history per type and
      frequency.
- [x] Master Log page: types list, frequencies, history, text search, CSV export.
- [x] Seeded on first start from the stored message history (each message once).
- [x] **HFDL Client history** imported from its log files (each decode once; its files are
      only read). First import: 1,780 decodes on 10 frequencies, 8–9 Dec 2026.

### Frequency database
- [x] **Frequencies page**: every known frequency (published lists, the HFDL system table,
      learned HFDL and voice frequencies, bookmarks) together with every frequency something
      was decoded or identified on (Master Log, matched within 150 Hz or the listed channel),
      with first and last heard, how long ago, count, last report and source. Filters (heard,
      never heard, found on the air, learned, bookmarks), search, CSV export.
- [x] Learned frequencies kept in `masterlog.db` (`frequencies` table: type, frequency,
      evidence heard / in use / mentioned, first, last, count) and restored at start.

### Signal Simulator
- [x] **Signal Simulator page** (`FlexDecoder.Simulation`): a band of synthetic signals (the
      decoders' own encoders where there are some: HFDL, ALE, RTTY, NAVTEX, DSC, WEFAX; and
      generators for the rest, plus birdies, noise humps and buzz), each through its own HF
      channel (AWGN / Good / Moderate / Poor, ITU-R F.1487) at a set SNR in 3 kHz, over noise
      at −50 dBFS. Runs in real time as the stream "Simulator" (24–192 kHz), so the Spectrum,
      Identifier, channels and decoders all work on it without a radio. Demo band at 4230 kHz.
      Nothing is transmitted; nothing heard on it is stored or learned.
- [x] App check, demo band (10 signals, 96 kHz): noise, birdies (as carriers), WEFAX, CW,
      PSK31, RTTY (locked), NAVTEX (locked) and STANAG 4285 named; SSB under Moderate fading
      was taken for PACTOR-IV (a steady voiced pitch beats into an envelope line) until
      syllables were measured in talk spurts only and outweigh that line.

### Testing
- [x] Synthetic corpus (`tests/FlexDecoder.Identify.Tests`): 21 types made by the real
      encoders where they exist (HFDL, ALE, RTTY, SITOR, DSC, WEFAX) and by generators for the
      rest, through the HF channel simulator.
- [x] CI: every type identified at 20 dB; the fixed-seed corpus ≥ 90 % right at 15 dB
      (AWGN and Moderate fading); HFDL, RTTY and DSC confirmed by their probes.
- [x] Sweep (`Category=Sweep`), 42 signals per cell (21 types × 2 seeds):

      | Channel  | 10 dB | 15 dB | 20 dB |
      |---|---|---|---|
      | AWGN     | 98 %  | 100 % | 100 % |
      | Moderate | 90 %  | 98 %  | 98 %  |

      SNR in 3 kHz. Remaining misses: DRM at 10 dB (only ≈ 5 dB across its 10 kHz); under
      fading, FSK 100 Bd taken for STANAG 4285 and FSK 200 Bd for birdies at 10 dB, and one FSK
      200 Bd seed taken for FSK 100 Bd: its strongest line is a character-rate harmonic at
      186.7 Bd, which both signatures fit equally (widening the FSK rate tolerance fixed it but
      cost RTTY 50 and FSK 100, whose usual line is at twice their rate).
- [x] App check on a synthetic 48 kHz recording (six signals): STANAG 4285, RTTY (confirmed),
      PSK31, CW named; NAVTEX off a NAVTEX frequency called SITOR-B (same modulation); the
      bursty DSC call missed by a 10 s capture.
- [x] **SigMF**: recordings are written as SigMF 1.2 (`.sigmf-data` raw cf32 + `.sigmf-meta`)
      and SigMF from other programs plays (cf32_le, ci16_le, ci8, cu8; up to the first
      retune). The older `.cf32` + `.json` layout still plays. Identifier captures save
      as SigMF with one annotation per signal: its occupied band, its type as `core:label`,
      and a declared `flexdecoder` extension holding signature, modulation, confidence,
      trial decode, top three candidates and the measured features. "Save every capture"
      builds a labelled corpus as the identifier watches or scans. "Identify a recording…"
      runs the identifier over a file. *Not yet checked* against the `sigmf` Python
      validator or opened in SigDigger and inspectrum.
- [ ] Labelled corpus of real recordings (phases 2–4 and on-air sessions): saved captures
      are its raw material; check and correct the labels before training on them.

**Done when:** on the labelled corpus, the right type is first in ≥ 90 % of signals above
10 dB SNR, and every decodable mode is confirmed by its probe. *Met on the synthetic corpus;
the real-recording corpus is still to collect.*

## Phase 6: Amateur radio digital modes

Purpose: decode the amateur digital segments of every band a pan covers, the way the
utility modes are decoded: many signals at once, with callsigns and grid squares on the map.
Implemented from the published protocol descriptions (the FT8/FT4 QEX paper, the PSK31,
Olivia and AX.25 specifications); WSJT-X and fldigi (GPL) are references for comparison, not
copied (open decision 3).

- [ ] **Amateur band plan** in the frequency database: FT8, FT4, WSPR, JS8, PSK, RTTY, Olivia,
      SSTV and APRS watch frequencies for 160–10 m, as auto channels like NAVTEX and DSC, with
      an on/off switch per mode in Settings. Frequencies are dial (USB) frequencies; each
      channel covers the usual 0–3 kHz audio passband above the dial.
      *Done for PSK:* 14 dial frequencies, 1838–50290 kHz, from Wikipedia's PSK31 article (which
      notes there is no authoritative list), plus 7080 kHz, where North American PSK activity
      was found on the air, as the "psk" group, with a Settings switch.
      *Done for FT8:* 11 dial frequencies, 1840–50313 kHz, from Wikipedia's FT8 article, as the
      "ft8" group, with a Settings switch. *Done for FT4:* 9 dial frequencies, 3595–50318 kHz,
      the "initial guidelines" in "The FT4 Protocol for Digital Contesting" (April 2019),
      except 20 m at 14080 kHz (not 14140), where activity was found on the air.
      *Done for WSPR:* 10 dial frequencies, 1836.6–50293 kHz, from Table 1 of "WSPRing Around
      the World" (QST, November 2010), as the "wspr" group, with a Settings switch.
- [ ] **Time**: FT8/FT4/WSPR/JS8 decode in UTC slots. Use the DAX timestamps for sample
      timing and warn when the PC clock is more than 0.5 s off (compare with an NTP query
      only if the user turns it on).
      *Done for FT8:* slots from the block timestamps; the clock check needs no network: the
      median DT of the last decodes is this PC's offset (stations' clocks scatter around UTC).
      On the air it read −0.8 s while Windows measured the clock 0.97 s slow and unsynchronised.
      The warning only shows on the Messages status line for now.
- [ ] **FT8 and FT4** (`FlexDecoder.Modes.Ft8`). *FT8 done:* message packing and unpacking
      (standard, /P and /R, CQ modifiers, non-standard calls with the hash table, free text),
      CRC-14, the LDPC encoder, GFSK waveform; decoder with a half-symbol, half-tone
      spectrogram, Costas candidate search (linear power ratio), max-log soft bits, belief
      propagation, a fine per-candidate demodulator, and three passes of subtract-and-redecode
      (time and frequency refined on all 79 tones first). Measured (AWGN, 2500 Hz): 100 % at
      −18 dB, 55 % at −19 dB, 10 % at −20 dB; 39 of 40 signals in a busy slot in 3.5 s. On the
      air (20 m, 20:03 UTC) 39 decodes in the first slot. Still to do: OSD, telemetry, contest
      and DXpedition messages, a-priori hints. *FT4 done* on the same code, with the
      differences from the QEX paper (FT4 and FT8 Communication Protocols, 2020) in one
      protocol description: 4-GFSK at BT 1, 0.048 s symbols, four 4-symbol Costas arrays,
      ramp symbols, 7.5 s slots and the message scrambling. Measured (AWGN, 2500 Hz): 100 % at
      −13 dB, about 70–80 % at −14 dB, about 25 % at −15 dB, against the paper's −15.3 dB at
      50 % for the same kind of decoder (single-symbol, BP only); 15 of 15 in a busy slot.
      On the air (20 m, 14080 kHz, 22:31 UTC) 337 decodes in 85 slots in the first 11 minutes,
      down to −16 dB. Neither paper says when FT4 starts in its slot; 0.5 s as for FT8 is
      assumed. Live median DT was −1.0 s for FT4 against −0.8 s for FT8 on the same PC clock
      (0.97 s slow), so the assumption holds to about 0.2 s.
      Originally planned: Costas sync search over the 3 kHz passband and ±2.5 s of time; soft
      symbol metrics; LDPC(174,91) belief-propagation decoding with OSD fallback; CRC-14;
      message unpacking (standard, non-standard callsigns with hash table, free text,
      telemetry, contest, DXpedition). Subtract decoded signals and decode again (a-priori
      callsign hints later). Target: tens of decodes per 15 s slot on a busy 20 m band.
- [ ] **WSPR** (`FlexDecoder.Modes.Wspr`): 2-minute slots, 4-FSK sync vector, Fano decoder for
      the K=32 code; callsign, grid, power and SNR/drift. *Done* from G4JNT's "The WSPR Coding
      Process" (2009) for the coding and the QST article for timing (one second into an even
      UTC minute) and frequencies: message packing, the convolutional code, bit-reversal
      interleaver and sync vector; a 375 Hz channel (256 samples a symbol); a search over
      frequency, start and drift (±1.6 Hz/min) scored on the sync vector; per-symbol
      demodulation refined in time, frequency and drift; noncoherent (ln I0) soft bits and a
      Fano sequential decoder written from the textbook algorithm. With no CRC, a decode must
      unpack to a standard message and agree with most received bits. Measured (AWGN, SNR in
      2500 Hz): 100 % at −28 dB, 65 % at −29 dB, 10 % at −30 dB, against the QST article's
      −28 dB; five signals in one segment; no false decodes in 100 noise-only windows; about
      1 s per slot. On the air (20 m, 23:24 UTC) 19 decodes in the first three slots, down to
      −28 dB, from stations whose callsigns, locators and steady frequencies agree slot to slot;
      some started 2.7 s early, so starts are searched from 4 s early to 3 s late. Still to do:
      compound-callsign (type 2/3) messages, subtract-and-redecode. Not in the identifier or simulator: its 1.46 Hz tones need minutes, not
      the identifier's few seconds.
- [x] **PSK31/63/125, BPSK** (`FlexDecoder.Modes.Psk`): Varicode, an encoder for tests and the
      simulator, and a passband browser. Squaring the 3 kHz passband leaves a line at twice each
      carrier, which places the traces; weaker side lines (carrier ± multiples of half the symbol
      rate) and the midpoints between two signals are skipped. Each trace replays the last 2 s
      and runs all three speeds until the envelope rhythm picks one. Then come AFC from the
      squared phase step, symbol timing from the envelope peak, and differential detection.
      A carrier is told apart by having no phase reversals. One message per line, at the
      trace's own RF frequency, with speed, audio offset and SNR in the symbol bandwidth.
      Measured: PSK31 copies 95 % of words at −9 dB in 3 kHz (AWGN) and 95 % at 0 dB with
      Moderate fading. ±300 ppm clock error and 10 Hz/min drift are followed. Five
      signals at mixed speeds in one passband all decode. The identifier confirms PSK31 by trial
      decode. Not checked on the air yet.
- [x] **QPSK31/63/125**: K=5 rate-½ convolutional code with Viterbi decoding, on the same
      browser. *Done* from the PSK31 specification (G3PLX, on the ARRL site): its table of 32
      five-bit runs to phase changes (0, +90°, 180°, −90°) and the 25-bit decoder delay. A
      16-state soft Viterbi decoder runs on each symbol step, once per sideband; the one the code
      explains better gives the text, so a mirrored signal decodes too. The QPSK demodulator
      tracks the fourth power of the step. It locks only where cos 4Δφ is clearly above cos 2Δφ
      and one sideband fits clearly better, which only QPSK text does (BPSK and QPSK idle fit
      both alike). QPSK text leaves no line in the square, so the browser also looks for humps in the
      spectrum and confirms each with a line in its narrowed fourth power. Each trace runs BPSK
      and QPSK at its speed; BPSK characters are held 40 symbols and dropped where QPSK locks.
      The speed is now picked by envelope rhythm alone, locked or not. Measured (AWGN, SNR in
      3 kHz, three seeds): QPSK31 copies 97 % of words at −6 dB, 89 % at −8 dB, 47 % at
      −10 dB, against BPSK31's 100 %, 100 % and 93 %; 90 % at 0 dB with Moderate fading. QPSK
      and BPSK side by side in one passband both decode. QPSK also has to show envelope dips at
      the symbol rate: on the air at 40 m, Olivia-style FSK (tones a quarter of 125 Hz apart, so
      steps of 90°) locked the QPSK125 decoder until that check came in. New traces stay 50 Hz
      inside the passband edges, where junk at 7035.00 kHz came from. Against FSK the browser now
      gives 0–14 junk lines a minute where it gave 2–29 (BPSK); Olivia-style FSK can still give a
      few short junk QPSK31 lines. On the air (40 m, December 2026) BPSK31 stations decoded,
      but no QPSK station was heard.
- [ ] **RTTY on the amateur bands**: reuse the Phase 3 decoder (45.45 Bd/170 Hz) as auto
      channels on the contest and DX segments.
- [ ] **Olivia, Contestia, MFSK16 and JS8**: M-FSK demodulator from ALE 2G generalised;
      Walsh/Hadamard and Viterbi decoders; JS8 shares the FT8 code path.
- [ ] **SSTV**: VIS header detection, Scottie 1/2, Martin 1/2, Robot 36/72, PD 90–180;
      reuses the WEFAX FM detector, slant correction and image gallery.
- [x] **VHF packet / APRS** (mode `aprs`, project `FlexDecoder.Modes.Aprs`): 1200 bit/s Bell
      202 AFSK (mark 1200 Hz, space 2200 Hz) on narrowband FM, as on 144.390 MHz in North
      America. Channel: the FM carrier ±8 kHz at 24 kHz. Chain: FM discriminator, DC removal (a
      tuning error becomes DC) and a 2.8 kHz audio low-pass, mark and space energy over one bit,
      then five slicers side by side with the space tone weighted 0, ±4.4 and ±8.9 dB (pre- and
      de-emphasis tilt the tones), each with its own bit clock, NRZI decoder (a 0 is a change of
      tone) and HDLC deframer (flags, bit unstuffing, aborts, FCS = CRC-16/IBM-SDLC); a frame
      found by several slicers is reported once. A frame must also have a well-formed AX.25
      address field, which keeps noise that passes the FCS out. Sources: AX.25 2.2 (TAPR, July
      1998) for framing, addresses and FCS; "APRS Protocol Reference 1.2" (unofficial
      compilation of APRS 1.0.1 and its corrections, draft C, WB2OSZ, November 2024) for the
      payload; Wikipedia ("Automatic Packet Reporting System", "Bell 202", "Non-return-to-zero")
      for the frequencies, tones and NRZI convention; the reveng CRC catalogue for the FCS.
      APRS read out: positions (uncompressed with ambiguity, compressed, Mic-E with message
      code, ambiguity, altitude and device prefix/suffix), timestamps, CSE/SPD, PHG, RNG,
      DFS and DF bearing, /A= altitude, !DAO!, weather (complete, compressed and positionless),
      objects and items (live and killed), messages, acks, rejects, reply-acks, bulletins and
      announcements, status (with grid locator), telemetry, third-party traffic (unwrapped),
      NMEA and raw weather shown as received; other AX.25 frames (I, S, U) are named.
      Frequency database: the nine VHF APRS frequencies Wikipedia lists, as the "aprs" group.
      *Tests:* the encoder (AX.25 → FCS → HDLC → NRZI → AFSK → FM) against the decoder: every
      frame back exactly; 90 % of frames at 12 dB C/N in 16 kHz with 0 and ±1.5 kHz tuning error
      and at 15 dB with 2.5 kHz (curve with 800 Hz error: 0 % at 6 dB, 23 % at 8 dB, 93 % at
      10 dB, 100 % at 12 dB); ±9 dB tone tilt; 2 and 5 kHz deviation; two minutes of FM noise
      give nothing; the plug-in decodes 144.390 MHz cut from a 96 kHz stream 30 kHz away, timed
      to the opening flag within 5 ms. The parser is checked against the examples and their
      published decodings in APRS 1.2 (positions, compressed, Mic-E, objects, items, weather,
      messages, status, telemetry) and packets heard on the air quoted in "Understanding APRS
      Packets" (WB2OSZ, 2024). The FCS matches the catalogue check value 0x906E.
      *Map:* every station, object and item heard with a position is drawn at its last
      position (green dots, hollow squares for objects and items) with the track of those that
      move; a click shows its symbol, position, who sent or relayed it, when it was last heard and
      its last packet. Kept three hours, at most 2000; a killed object or item is removed.
      *APRS page:* every station, object and item heard (callsign, symbol, position, last
      heard, packets, who relayed or reported it, last packet; filterable; a selection shows
      every field of its last packet), and the messages, bulletins and announcements: a retry of
      the same text and number is counted, not listed again, and an ack or reject is shown on the
      message it answers (matched by stations and number, reply-acks by the number before the
      brace). Telemetry definitions are left out. The Channels page now takes frequencies up to
      6 GHz (it stopped at 100 MHz, so 144.390 MHz could not be added). Checked in the app with a
      recording of 16 encoded packets on 144.390 MHz.
      *Auto channels:* `aprs` brings its own channels, every APRS frequency in the frequency
      database (the nine of the "aprs" group and any bookmark of that mode) a stream covers,
      switched by "APRS" in Settings (on by default, `Aprs.Enabled`). Checked in the app: the
      recording decoded with no channel added, nothing with the switch off, and decoding began
      when it was switched on mid-recording.
      *Open:* 9600 bit/s G3RUH; the signal identifier, which
      works on 24 kHz HF captures, does not know FM packet. Not yet tried on the air.
- [ ] **HF packet / APRS**: AX.25 300 Bd AFSK (1600/1800 Hz) on SSB. The AX.25, HDLC and APRS
      layers of `aprs` serve as they are; the modem needs other tones and rate, an SSB front end
      instead of the FM discriminator, and an AFC, since tens of hertz of tuning error matter
      against a 200 Hz shift.
- [ ] **Amateur page**: a "band activity" list (time, frequency, mode, SNR, message), a
      filter by callsign/mode/band, callsign → country (DXCC prefix table) and grid → map
      layer with great-circle paths from the user's own grid (Settings).
- [ ] **Optional reporting** (off by default, needs the user's callsign and grid): spots to
      PSK Reporter and WSPRnet. The app never transmits; reporting is receive-only spotting.
- [ ] Encoders for every mode (FT8/FT4 and WSPR message packers, PSK31, Olivia, SSTV,
      AX.25), sensitivity sweeps against the published thresholds (FT8 ≈ −21 dB, WSPR ≈
      −28 dB in 2.5 kHz), and an on-air comparison with WSJT-X / fldigi on the same audio.

**Done when:** on a busy 20 m evening, FT8 decodes at least 90 % of what WSJT-X decodes
from the same DAX audio, WSPR and PSK31 decode live, an SSTV picture is received, and the
callsigns appear on the map.

## Phase 7: SITOR-B broadcasts, STANAG 4285 and STANAG 4538

Purpose: the remaining maritime FSK broadcasts, and the NATO serial-tone and 3G-ALE
waveforms that the identifier would otherwise only name.

### SITOR-B broadcasts
- [x] **SITOR-B mode** (`sitorb`, `SitorBDecoderMode`) separate from NAVTEX: the Phase 3
      `SitorBReceiver` (phasing, DX/RX combining, ML guess, polarity from the four-ones rule)
      feeding `SitorBroadcastAssembler` instead of the ZCZC/NNNN assembler. 100 Bd; the AFC
      now also picks the shift (`SyncFskReceiver` takes a list: 170, 200 or 400 Hz). Each line
      goes to the message list as RTTY's do; a transmission runs from the first printed
      character to 30 s without one, and one over 20 000 characters is cut at a line end into
      parts.
- [ ] Station list in the frequency database. *Shipped empty, as the WEFAX schedule is: no
      list was at hand to check against, and the roadmap adds no frequencies from memory.*
      Channels come from bookmarks of mode SITOR-B (Spectrum page), channels added by hand,
      and the identifier's auto-decode (the `sitorb` signature now names the decoder, so its
      trial decode confirms it). Settings switch for the automatic channels. *A NAVTEX station
      mid-message is SITOR-B text too: when the SITOR-B decoder reads it and the NAVTEX decoder
      has only locked on, the better-fitting signature (NAVTEX, on a NAVTEX frequency) takes the
      credit (`SignalIdentifier.HandOver`).*
- [x] **SITOR-B page**: finished transmissions (time, frequency, station from the database,
      length, error rate, NAVTEX messages found inside), a "Receiving now" list with live
      text, and the reading pane. Each transmission is saved as text in
      `%APPDATA%\FlexDecoder\SitorB`. NAVTEX-framed messages inside the text are recognised.
- [x] Encoder reuse and tests (`SitorBTests`): every shift and both polarities, idle
      splitting, parts, NAVTEX inside, saving, the trial decode, 3 dB AWGN and 15 dB Moderate
      fading with under 5 % characters lost. The NAVTEX sweep covers the receiver itself.
- [ ] On-air check against a reference decoder on a live coast-station or weather broadcast.

### STANAG 4285 (serial-tone PSK)
Waveform details from Ö. Gürbüz, *Implementation of STANAG 4285 HF modem software on a
TMS320C5410 DSP* (METU, 2004), ch. 2.3.2 and 4–5: frame, sync (x⁵+x²+1 from 11010), scrambler
(x⁹+x⁴+1 reset each frame, 3 shifts a symbol), Gray mapping, K=7 133/171 code, repetition,
puncturing, the 32-row interleaver (row 9j mod 32, increments 1/2/4, ×12 for long), SOM
03873C3C, EOM 4B65A5B2, flush length, RRC β = 0.2.
- [x] **Modem** (`Stanag4285Receiver`): 1800 Hz carrier, 2400 Bd, RRC matched filter at 4
      samples a symbol. Sync search by piecewise correlation (±150 Hz), confirmed by the next
      frame's sync; carrier refined from the channel's phase between syncs. Channel: 8 symbol
      taps varying quadratically over the frame, least squares on every sample that sees only
      sync or probe symbols; each 32-symbol data block estimated jointly (block MMSE) between
      its known neighbours. Timing follows the channel's energy centre; four bad frames lose lock.
- [x] **Mode detection** (`Stanag4285Decoder`): all twelve coded rate/interleaver pairs run
      side by side; the one whose decisions, re-encoded, agree with the received chips is taken
      (a SOM found settles it; mid-message it must fit closely for three windows of data-like
      bits, with the constellation matching: flush zeros fit wrong rates). Uncoded 1200/2400/3600
      assumed after 120 frames with no coded fit, by constellation.
- [x] **Decoding**: deinterleave (punctured chips erased), repetition summed, streaming
      K=7 Viterbi, SOM/EOM (≤ 3 bit errors). Payload read as 8-bit ASCII (any offset, either
      bit order) or async ASCII/ITA2; text must have spaces and vowels, else "n bytes, no readable
      text (encrypted or binary)". HDLC frames not recognised yet.
- [x] Messages: "Rate found: 600 bps, short interleaver" (with carrier offset and scrambler
      reading), then each message with rate, bits, framing and SNR. Identifier probe confirms
      STANAG 4285 by finding the rate (the synthetic corpus signal now comes from the encoder).
      No page of its own: messages go to the master log.
- [x] Encoder for every rate and interleaver; tests (`FlexDecoder.Modes.Stanag.Tests`, 25):
      clean decode of all six coded rates (short and long), 600 bps at 3 dB AWGN with +70 Hz,
      2400 bps at 18 dB with −55 Hz, 600 bps through ITU Moderate fading at 15 dB (≥ 95 % of
      characters), encrypted data reported by size, uncoded text, joining mid-message
      (1200/300/2400), a 12 kHz channel, noise alone silent.
- [ ] **Open conventions to check on air**: the thesis leaves the scrambler register's layout
      and start ("initialised to 1") and the bit order within a dibit/tribit open; the receiver
      picks whichever of the scrambler readings the probes match, but the sync start and the
      bit order are fixed as read. A live signal (or a reference decoder) settles them.
- [ ] Station list from a published source; HDLC payloads; a page with live rate/SNR.
- [ ] On-air check against a reference decoder.

### MIL-STD-188-110A (US serial tone)
Waveform from MIL-STD-188-110B (27 April 2000, approved for public release), section 5.3.2,
which keeps 110A's fixed-frequency serial-tone waveform: tables VIII–XIX and figures 4–6.
- [x] **Waveform**: 2400 Bd 8-PSK on 1800 Hz. Preamble of 3 (long interleaver: 24) 200 ms
      segments, each 15 channel symbols (0 1 3 0 1 3 1 2 0 D1 D2 C1 C2 C3 0) sent as 32
      tribits and scrambled by the 32-symbol sync sequence; D1/D2 name the rate and interleaver,
      C1–C3 count the segments down. Data frames of 32 unknown + 16 known symbols (2400/4800
      bps) or 20 + 20 (150–1200 bps); 75 bps sends each dibit as one of four 32-symbol
      patterns. Modified-Gray mapping, the 160-symbol data scrambler (its register taps read
      from figure 6's drawing), K=7 rate-½ code with 300/150 bps repeating pairs, the 40-row
      block interleaver (load step 9, fetch row +1 / column −17), D1/D2 in the probes before
      each new block, EOM 4B65A5B2 and a 144-bit flush.
- [x] **Receiver** (`MilStd110AReceiver`), sharing the front end, least-squares solver,
      Viterbi decoder, soft demapper and payload reader with STANAG 4285: preamble search by
      differential correlation of each segment's 288 known symbols (±150 Hz); D1, D2 and the
      count read against a channel fitted to them, which also fixes where the data starts. Per
      frame, a channel of 8 taps varying linearly is fitted to the probes and the symbols
      already decided, the frame's unknowns are estimated jointly (block MMSE) and their
      decisions kept as reference; 75 bps picks the best-fitting pattern per set. Carrier from
      the channel's phase over each frame, timing from its energy centre; six bad frames in a
      row lose the signal.
- [x] **Decoder**: per-block deinterleave, repetition combining, Viterbi, stop at the EOM. The
      short setting's D1/D2 also stand for the zero (bypassed) interleaver, so both are decoded
      and the one that reaches its EOM wins. Messages: "Preamble: 600 bps, short (or no)
      interleaver" as soon as the preamble is read (2400 bps secure voice and reserved values
      are named, not decoded), then the message as text, or its size. The identifier confirms
      110A by reading a preamble.
- [x] Encoder and tests (`MilStd110ATests`, 22): the standard's own interleaver and count
      examples, clean decode of every rate (short, long and zero interleaver, 4800 bps
      uncoded), 600 bps at 5 dB AWGN with +60 Hz, 2400 bps at 15 dB with −45 Hz, 75 bps at 0 dB
      with +30 Hz, 1200 bps long through ITU Moderate fading at 15 dB (≥ 95 % of characters),
      two transmissions in a row, a 12 kHz channel, noise alone silent.
- [ ] **Open**: the data scrambler's taps come from reading figure 6, and the bit order inside
      a tribit from tables XII/XIII; a live signal (or a reference decoder) confirms them.
      Joining mid-transmission (no preamble seen) from the D1/D2 probes; 110B's new
      3200–12800 bps modes; a station list from a published source; on-air check.

### STANAG 4538 (3G ALE and link layer)
Waveform and PDUs from MIL-STD-188-141B (1 March 1999, approved for public release),
appendix C, "Third generation HF link automation", which STANAG 4538 adopts.
- [x] **BW0 burst** (C.5.1.3): 2400 Bd 8-PSK on 1800 Hz; 256 TLC/AGC guard symbols (first PDU
      of a call only), 384 preamble symbols, then a 26-bit PDU tail-biting K=7 rate-½ coded,
      through the 4 × 13 interleaver (C.5.1.2), sent as 13 Walsh sequences of 64 tribits plus a
      256-symbol PN sequence: 613 ms (507 ms without the guard). Tables C-V to C-IX, figure C-6.
- [x] **Receiver** (`Ale3GReceiver`): preamble search in 16-symbol pieces at six trial offsets
      50 Hz apart (±150 Hz), carrier refined from the channel fitted to each half of the
      preamble; each Walsh block is the one of its 16 sequences that best fits an 8-tap channel
      refitted before every block to the symbols already known or decided; max-log soft bits,
      deinterleave, tail-biting Viterbi, CRC. Measured (AWGN, SNR in 3 kHz, bursts back to back):
      28–30 of 30 bursts at −7 dB across ±140 Hz; table C-I asks 95 % of links (two bursts)
      at −7 dB. Five minutes of noise: no detection.
- [x] **3G-ALE PDUs** (C.5.2.2, figure C-17 read from its drawing): LE_Call (called member,
      call type, caller address), LE_Handshake (link ID, command, channel or reason),
      LE_Scanning_Call, LE_Broadcast, LE_Notification, LE_Group_Time_Broadcast, LE_Time_Offset,
      with their 4- or 8-bit CRCs (C.4.12) and 11-bit addresses shown as member and dwell group
      (C.4.5). Each burst is one message ("Call to member 5 from 1201 (member 37, group 17):
      3G ARQ packet data"); mode `stanag4538`. Identifier signature and probe; synthetic signal.
- [x] Encoder and tests (`Ale3GTests`, 16): the standard's link-ID examples, table C-VIII,
      interleaver, every PDU round trip and single-bit error caught, every PDU type decoded,
      call and handshake at 0 dB / +40 Hz and −7 dB / −60 Hz, 17 of 20 scanning calls through
      ITU Moderate fading at 6 dB, a 12 kHz channel, a minute of noise silent.
- [x] **BW1 burst** (C.5.1.4): guard, the 576-symbol preamble (table C-XI), then a 48-bit PDU
      tail-biting K=9 rate-⅓ coded, through the 16 × 9 interleaver, as 36 Walsh blocks of 64
      tribits on the BW0 PN sequence (table C-XIII): 1.31 s. Its PDUs, all from tables:
      **TM** (C.5.3.4, table C-XXXVI: request, confirm or terminate a traffic link, with
      priority, destination and source addresses, traffic type (table C-XXXVII: HDL/LDL size,
      voice, 110A, 4285 …) or termination reason, CRC-12), **HDL_ACK** (C.5.4.4.2: the 24-packet
      acknowledgement mask, CRC-16) and **HDL_EOM** (check pattern A5A…).
- [x] **BW3 burst** (C.5.1.6, LDL data): the 640-symbol preamble (table C-XV), then the
      packet with its CRC-32 and 7 flush bits, K=7 coded, only one of the two coded streams sent
      per forward transmission (forward count mod 2), in Walsh blocks of 16 tribits on the
      32-symbol PN (table C-XVII). One stream alone is rate 1, so the receiver inverts it and
      the CRC picks the stream. **LDL_DATA** (C.5.5.4.1): payload, sequence number (only, first,
      last or packets to follow) and the bytes it carries; shown as text and hex.
- [x] **BW4 burst** (C.5.1.7): guard, then the two bits' 16-tribit pattern (table C-XVIII) 80
      times on the 1280-symbol PN (table C-XIX). **LDL_ACK** (ack bit, datagram complete);
      **LDL_EOM** is 1, 1 and sent the other way, which the air does not show, so 1, 1 is shown
      as either.
- [x] **Receiver** extended: every waveform searched at once (BW4, which has no preamble, by
      the first half of each of its four sequences), the samples read once for all of them;
      BW3 is waited for only behind a preamble at 0 dB or better; BW4 must fit its sequence
      15 % better than any other. The carrier tracker compares each block's channel with the
      previous one turned to the same carrier, and its gain is scaled to the block length
      (BW3's 16-symbol blocks rang otherwise). Measured: five minutes of noise, no message;
      60 s of signal in 6 s (Release).
- [x] Encoders and tests (`Ale3GTrafficTests`, 16): tables, interleavers, every BW1 PDU round
      trip with single-bit errors caught, the K=9 code, stream inversion, the LDL CRC; a whole
      exchange (TM request and confirm, two LDL packets on alternate streams with their
      acknowledgements, an HDL acknowledgement, TM terminate, a scanning call); BW1 and BW4 at
      −3 dB / +50 Hz and −5 dB / −70 Hz, LDL packets at 3 dB, 8 of 10 BW1 and BW4 through
      Moderate fading at 6 dB; an unreadable BW3 reported undecoded.
- [ ] **Open**: the CRC register layout (figure C-4) and figure C-17's field layout are read
      from drawings; a live signal (or a reference decoder) confirms them. **BW2** (HDL data)
      is not decoded: figure C-12's PN generator, drawn with taps at cells 0, 1, 10 and 15, has
      period 21845, not the 65535 its title gives, and the seed's bit order is not stated.
      **BW3 packets over 64 bytes** are reported undecoded: run through C.5.1.2 as written,
      table C-XVI's parameters fill every cell only for 24 × 24 (n = 64); for 32 × 34, 44 × 48
      and 64 × 65 stuffing revisits cells under any reading of the delta rules. Both want a
      later edition of 141B (or STANAG 4538 itself) to settle. A packet's two streams combined
      across retransmissions; the identifier's signature still covers BW0 timing only. Link
      IDs matched to the calls that set them up; callsigns from a station table;
      scanning-dwell timing; on-air check.

**Done when:** a live SITOR-B broadcast prints clean text; a live STANAG 4285 signal is
synchronised with its data rate and interleaver reported (and plain payloads decoded); a
STANAG 4538 link set-up is decoded with both addresses, and its traffic management and LDL
bursts follow.

## Phase 8: More modes

- [x] **SELCAL** (mode `selcal`, `FlexDecoder.Modes.Tones`): from ASRI (the SELCAL registrar),
      "Selective Calling (SELCAL) Users Guide" Rev E (2024), §2.4 and table 2-1: 32 tones
      (A–S less I, N, O; T–Z and 1–9 added 3 November 2022), two pulses of two simultaneous
      tones, 1.0 ± 0.25 s each, 0.2 ± 0.1 s apart; code rules (no repeated character, each pair
      lowest first) from ASRI's "How SELCAL works". Every 25 ms a 0.26 s FFT finds the two
      strongest peaks between 280 and 1600 Hz; a run of frames holding the same two peaks is a
      pulse; two pulses with the standard's lengths and interval are a call when their four
      frequencies fit four different tones with one common offset (up to ±25 Hz, each within
      3 Hz, and clearly better than any other code). The offset is fitted over all four tones
      because the 32-tone table is only 16.6 Hz apart at its low end. Channel = published USB
      dial frequency. Not in the guide: the tones' frequency tolerance and level (15 dB between
      the tones is accepted), and how a letter and a digit order inside a pair (plain character
      order is used). Sensitivity (AWGN, both tones over the noise in 3 kHz): 100 % down to
      −9 dB, 73 % at −12 dB; 27/30 in moderate fading at 6 dB; nothing from 600 s of noise or
      300 s of speech-like audio. **On air** (2026-12-11, 8831 kHz): all three calls in two
      recordings decoded (LM-FS, DF-GR, FM-LQ, the last two also seen on the waterfall), every
      tone 16 Hz high. **SELCAL page**: the voice channels to watch (decoded whenever a stream
      covers them; default 8831 kHz, as no published channel list could be reached to cite) and
      every call with channel, code, 16-tone or SELCAL 32, tones, offset, SNR and how often
      the code was heard; `--page selcal`.
- [ ] SITOR-A (ARQ; decode what is heard from either station).
- [x] **CW** (mode `cw`, `FlexDecoder.Modes.Tones/Cw`): the channel is ±2 kHz around the
      published frequency. A spectrum search finds keyed carriers; each gets its own trace,
      which gives every 4 ms frame a likelihood of key down against key up from the noise and
      the signal's level (followed through fades). The most likely sequence of whole dots,
      dashes and gaps is then read at each speed from 6 to 50 WPM, and the speed that explains
      the signal best wins. A line is shown only when its text and timing look like Morse, which
      keeps out data signals and key clicks. The QRP calling and NCDXF/IARU beacon frequencies
      are watched. The simulator sends real text, and the identifier confirms CW by trial decode.
      Measured (`CwTests.Sweep`, six runs of a 105-character contact, SNR of the key-down carrier
      in 500 Hz), characters wrong at 20 WPM: 3 % at 0 dB and none from 3 dB (AWGN); 4 % at
      10 dB (Good); 11 % at 10 dB and 4 % at 20 dB (Moderate); 13 % and 7 % (Poor). Flutter
      fading is not copied. 72 minutes of 24 kinds of other signal gave no text. Weak points:
      hand keying at 7 WPM (up to a quarter wrong), a weak second signal within about 60 Hz.
      Not checked on the air yet.
- [ ] CW: amateur CW segments wider than ±2 kHz; NDB, DME and VOR idents.
- [ ] Soft-decision 2G ALE.
- [x] **PACTOR-I** (mode `pactor`, project `FlexDecoder.Modes.Pactor`): listen mode as the
      protocol's authors describe it, a CRC match at every sample. Two non-coherent FSK
      demodulators (100 and 200 Bd, 200 Hz shift, AFC) keep 4 s of soft decisions; at each sample
      a packet ending there is tried at both speeds and both polarities (PACTOR toggles the
      shift every cycle) once its header alternates. Status byte (count, format, break-in, QRT),
      Huffman (ARRL table; two slips in it corrected, see `PactorHuffman`) or ASCII text, call
      packets (callsign plus 0F fill, 200 Bd copy checked), QRT packets, CS1–CS4 in the gap
      after each packet (gated 6 dB over the noise), memory ARQ (a failed packet summed with
      the soft decisions one and two cycles back, once the CRC variant is settled). Stations
      told apart by their phase in the 1.25 s cycle; repeats (same count and header) dropped.
      A packet counts only once a second with the same CRC variant follows within 6 s: on
      air (19 min of 20 m, 145 channels) lone packets passed a CRC variant by chance about
      once in 50 minutes per channel, and PACTOR never sends just one.
      The sources give the CRC polynomial only, so all 16 start/inversion/bit-order/byte-order
      combinations are tried until one has matched two packets; on-air bit order (LSB first)
      and ASCII addresses are assumptions. Verified on generated signals only: needs an on-air
      recording to confirm the CRC variant, bit order and CS timing. Sources: Jones and
      Helfert (SCS), "PACTOR – short system description" (ecjones.org/pactor.html); ARRL /
      N5SK "PACTOR" (arrl.org/pactor); ARRL HF Digital Handbook tables 9.1–9.5 (as reproduced
      at cercis.org). Sensitivity (AWGN, packets decoded, 3 kHz SNR): 100 Bd 94 % at −3.9 dB,
      64 % at −5.6 dB; 200 Bd 89 % at −1.7 dB.
- [x] **PACTOR-III monitor** (mode `pactor3`): from SCS, Helfert & Rink, "The PACTOR-III
      Protocol" (2004), which gives the tone grid (18 tones at 480 + 120·n Hz, 100 Bd), the
      tones and modulation of each speed level, the cycle lengths, the 16 variable (tones 5
      and 12) and 16 constant header codes, and the 10 ms phase reference pulse. Bursts are
      found on the band and on the two header tones, the speed level from which tone set
      stands out on the grid and DBPSK/DQPSK, the frequency to a hertz from the header tones'
      phase changes. The document gives the codes but not their bit layout: 28 layouts are
      tried and the one that matches two packets is kept (bit 0 request, bits 1–2 speed level
      mod 4, bit 3 long cycle assumed; the speed level read from the header is checked against
      the tones). A link is shown once two packets are heard. Sensitivity (generated links,
      3 kHz SNR): SL1 packets 100 % at −3 dB, SL3 and SL6 ≥ 95 % at 3 dB; control signals
      ≥ 80 % at −3 dB; nothing from 600 s of noise. Every tone of a set must be present and
      SL1/2 must be DBPSK, so a lone carrier, PACTOR-II or FT8 does not pass for SL1. On air
      (2026-12-11, the Winlink PACTOR gateway channels in recordings of 14.074, 7.074 and
      7.113 MHz): no false links on 310 channel runs.
- [ ] **PACTOR-II / IV, PACTOR-III data**: not decodable from public information. The only published
      descriptions give the outline (2 or up to 18 DPSK tones, K=9 convolutional code with
      punctured rates, full-frame interleaving, Pseudo-Markov compression; IV: 1800 Bd single
      carrier) but no code polynomials, interleaver, scrambler, frame sync or compression
      tables. They stay identify-only; their links start with PACTOR-I call packets, which the
      PACTOR-I decoder does show.
- [ ] **Link-11 CLEW** waveform and framing: 16-tone DQPSK demodulator with Doppler-tone
      correction, preamble and phase-reference frames, start and stop codes, net cycle and
      roll-call timing, picket-unit addresses where sent in clear; message data is encrypted
      and shown only as frame counts. SLEW: preamble and data-rate detection on the shared
      serial-tone modem.
- [ ] Identify-only signatures refined with real recordings: MIL-STD-188-110B's new modes,
      CLOVER, VARA, ARDOP, DRM; PACTOR and Link-11 timing refined with on-air recordings.

## Phase 9: Identifier v2 and polish

- [ ] **ML classifier**: small CNN on spectrogram + cyclostationary features, trained on
      `SigGen` output with channel simulation plus the labelled corpus; run with ONNX Runtime.
      It is combined with the v1 rules and probes, not a replacement for them.
- [ ] Alerts: DSC distress, NAVTEX subjects, watch an aircraft, an ALE callsign, a WEFAX chart,
      an amateur callsign or DXCC entity heard (new-one alerts).
- [ ] Map of everything with a position: HFDL aircraft, DSC distress, NAVTEX and coast
      stations, ALE stations (callsign → grid), amateur spots and APRS positions.
- [x] **Airspy HF+** (Discovery, Dual Port, Ranger) over USB through Airspy's `airspyhf.dll`
      (BSD; the user supplies it and `libusb-1.0.dll`, beside the exe or on the PATH). *Done:*
      `AirspyHfSource`, 192–912 kHz checked against the firmware's rates, 0–31 MHz and
      60–260 MHz, AGC / attenuator / LNA applied live, a watchdog for unplugging, a section on
      the Receiver page. Retuning goes through `ITunableSource`, so the Spectrum, Identifier
      and WEFAX pages tune an Airspy as they tune a FlexRadio. Tested against a stand-in
      receiver; not checked on real hardware yet.
- [x] **SDRplay RSP** (RSP1, RSP1A, RSP1B, RSP2, RSPduo, RSPdx) through SDRplay's API v3
      (`sdrplay_api.dll`, installed by the user with its service; found on the PATH, in the
      folder the installer records in the registry, or in Program Files). *Done:*
      `SdrplaySource`: zero IF at 2 MS/s, decimated by the API to 1000, 500 or 250 kHz with a
      matching IF filter (1536, 600, 300, 200 kHz); AGC or gain reduction and LNA state,
      applied live; antenna A/B/C/Hi-Z per model, and RSPduo tuner 2 as its own stream; ADC
      overload shown and acknowledged; unplugging faults the stream. The struct layouts follow
      the v3 headers (as transcribed by LuaRadio; SDRplay's own specification could not be
      fetched) and a test pins their x64 sizes and offsets; on opening, the API's defaults are
      checked before anything is written, so a different layout refuses to run rather than
      corrupting memory. Tested against a stand-in device; not checked on real hardware yet.
      *Open:* the higher ADC rates (up to 10 MS/s) and low-IF modes; RSPduo dual-tuner mode;
      bias-T and notch filters; LNA states checked against each model's gain table.
- [x] **KiwiSDR** over the network, its WebSocket sound stream in IQ mode, as the reference
      client (kiwiclient, kiwi/client.py v1.11) speaks it: auth (with an optional password, never
      saved), the audio-rate reply, then IQ mode ±5 kHz (±9 kHz on 20 kHz Kiwis), AGC or manual
      gain, no compression, keepalives every 2 s. *Done:* `KiwiSdrSource`: the Kiwi's own reasons
      shown when it refuses or drops the connection (channels busy, password, down, moved, guest
      time limit); retuning resends the mode line, so the Spectrum, Identifier and WEFAX pages
      tune a Kiwi too; RSSI and ADC overflows on the stream card; addresses typed as host,
      host:port or a pasted link. Tested against a scripted connection; not checked against a
      live Kiwi yet. *Open:* a picker for public Kiwis (the kiwisdr.com list), reconnecting after
      a drop, the time-limit password (ipl=), and its GPS timestamps.
- [x] **SoapySDR** (RTL-SDR, HackRF, LimeSDR, PlutoSDR and anything else with a module) over
      its C API (`SoapySDR.dll`, 0.7 or 0.8: `setupStream` changed between them; installed by the
      user, e.g. PothosSDR or radioconda; found on the PATH, under SOAPY_SDR_ROOT or in Program
      Files\PothosSDR). *Done:* `SoapySdrSource`: devices enumerated; driver settings
      (key=value, e.g. `direct_samp=2` for HF on an RTL-SDR V3) written after opening; the rate
      checked against the device's ranges and the antenna against its list, with the choices in
      the message; automatic or fixed gain (clamped to the device's range), applied live; a read
      thread on the CF32 stream, overflows counted, repeated errors or 5 s of silence fault the
      stream; retuning from the other pages. One DLL resolver is now shared by the SDRplay and
      SoapySDR drivers (.NET allows one per assembly; a second threw). Tested against a stand-in
      device; not checked on real hardware yet. *Open:* rates and antennas offered from the
      device instead of a fixed list; bandwidth setting; the RTL-SDR's frequency correction.
- [x] **Sound card** over WASAPI (NAudio, shared mode, at the rate Windows mixes at, set in
      Sound settings). *Done:* `SoundCardSource`: a receiver's audio from the left, right or both
      channels (real samples, USB above the dial frequency, as DAX audio), or a sound-card SDR's
      I/Q from the two channels, swappable; 8/16/24/32-bit PCM and float; ~10 ms blocks; the
      frequency is the user's, since the app cannot tune the radio, and "Retuned" relabels running
      streams after a manual retune; losing the device or 5 s of silence fault the stream. Tested
      against a stand-in capture; not checked on a real card yet. *Open:* LSB audio; asking for a
      rate other than the mix rate (exclusive mode); loopback capture (a web SDR in a browser);
      NAudio 3's `WasapiRecorder` in place of the obsolete `WasapiCapture`.
- [x] **CAT control** for sound-card radios through Hamlib's `rigctld` (its plain TCP protocol:
      hundreds of radios, no DLL; the user runs rigctld). *Done:* `RigctldClient` (`f`, `F`, `m`;
      Hamlib's error codes named; 3 s timeouts; one reconnect if the link drops); a sound-card
      stream with CAT starts at the radio's dial, polls it every second to follow tuning by hand,
      and is retunable from Spectrum, Identifier and WEFAX like an SDR (`ITunableSource.CanRetune`
      is false without CAT); the mode is read and LSB pointed out; a rig that stops answering is
      reported without stopping the audio. Tested against a stand-in rigctld on loopback; not
      checked with a real rigctld and radio yet. *Open:* Icom CI-V and Yaesu without rigctld;
      setting the mode; PTT is out of scope.
- [x] **Kenwood CAT without rigctld**, on a serial or USB virtual COM port (System.IO.Ports;
      8N1, RTS and DTR held low so the port cannot key the transmitter): Kenwood TS-480/590/890/
      990/2000, Elecraft K2/K3/K4/KX, FlexRadio's CAT ports, QRP Labs QDX/QMX and other copies.
      *Done:* `KenwoodCatClient` (`AI0;` on connect so unasked reports stop, `ID;` names the
      model, `FA;` reads and sets VFO A with a read-back to see the set took, `MD;` the mode;
      `?;` retried once; unasked reports skipped; a lost USB port reopened once); `CatOptions`
      picks none, rigctld or Kenwood for a sound-card stream; the Receiver page gains a CAT card
      (type, rigctld address, or COM port and speed). Tested against a stand-in radio; not
      checked on a real radio yet. *Open:* VFO B / split; a TCP link (Flex SmartSDR CAT, K4).
- [x] **HackRF One** over USB through libhackrf (`hackrf.dll`, GPL; the user supplies it with
      `libusb-1.0.dll`; found on the PATH or in PothosSDR's or radioconda's folders). *Done:*
      `HackrfSource`: 2–10 MS/s offered (2–20 accepted), 1 MHz – 6 GHz, the baseband filter set
      to the narrowest width that keeps the span, signed 8-bit samples scaled to ±1, the DC
      spike removed by a slow running mean (a notch a few hertz wide), LNA (0–40 dB in 8 dB
      steps), VGA (0–62 dB in 2 dB steps) and the RF amp applied live; libhackrf no longer
      streaming faults the stream. Tested against a stand-in device; not checked on real
      hardware yet. *Open:* antenna power (bias-T); lost-sample counts (libhackrf's M0 state);
      decimating a wider rate in the app for a cleaner 2 MS/s.
- [x] **bladeRF** (2.0 micro, x40/x115) over USB through libbladeRF (`bladeRF.dll`, LGPL; the
      user installs Nuand's package with its FPGA image; found on the PATH, in Program
      Files\bladeRF\x64 or in PothosSDR's or radioconda's folders). *Done:* `BladerfSource`:
      RX1 in the sync interface as SC16 Q11 on a reader thread; the rate checked against what the
      board actually set; the filter at about 80% of the rate; the board's frequency range
      checked before tuning, with a pointer to the XB-200 for a bladeRF 1 below 300 MHz; the
      XB-200 transverter attached on request (bladeRF 1 only, filters chosen by frequency) for
      HF; AGC or a gain clamped to the board's range, applied live; a failed read faults the
      stream. Opening, gathering, the watchdog, retuning and stopping now live in one base class,
      `UsbSdrSource`, which both sources use. Tested against a stand-in device; not checked on
      real hardware yet. *Open:* RX2 and MIMO on the 2.0; bias-T; overrun counts (metadata
      format); the XB-200's own filter choice.
- [x] **OpenHPSDR Protocol 1** over UDP port 1024 (Hermes-Lite 2, Hermes, ANAN, Red Pitaya
      with HPSDR firmware; nothing to install). *Done:* discovery broadcast on every IPv4 network
      or sent to a typed address (board, firmware, MAC, busy, and the receiver count a
      Hermes-Lite 2 reports); `OpenHpsdrSession` carries up to four receivers at 48, 96, 192 or
      384 kHz over one connection, each its own `OpenHpsdrSource` and stream, the connection
      starting with the first and stopping with the last; 24-bit I/Q unpacked per receiver;
      control registers sent in turn (rate, duplex, receiver count, transmit and receive
      frequencies, gain), paced by the incoming data as the radio's 48 kHz transmit side wants,
      with silent audio and MOX never set; each receiver retunable from Spectrum, Identifier and
      WEFAX; Hermes-Lite 2 LNA gain (−12 to +48 dB) or the Hermes/ANAN step attenuator, applied
      live; sequence gaps counted; ADC overloads shown on the stream card; 3 s of silence faults
      every receiver. Tested against a stand-in radio on loopback; not checked on a real radio
      yet. *Open:* Alex filter and antenna selection; preamp, dither and random on Hermes; the
      Hermes-Lite 2's own filter board (N2ADR) by band; more than four receivers.
- [x] **OpenHPSDR Protocol 2** (current ANAN firmware: Hermes, Angelia, Orion, Orion MkII, as
      Thetis and piHPSDR speak it; receive only). *Done:* discovery asks in both protocols and
      reads the Protocol 2 reply (board, firmware, MAC, in use, DDC count); `OpenHpsdrSession`
      speaks either protocol: the general packet (phase words, hardware timer), the
      receiver-specific packet (each DDC on ADC 0 at 48–1536 kHz, 24-bit), the high-priority
      packet (run bit, each DDC's phase word, the step attenuator; MOX never set), resent every
      100/200/800 ms; Angelia, Orion and Orion MkII receive on DDC 2 onwards, leaving DDC 0–1 for
      PureSignal as Thetis does; each DDC's I/Q read from its own port, 24-bit big-endian;
      sequence gaps counted per receiver; ADC overload from the status packet; the run bit
      cleared on stop. Tested against a stand-in radio on loopback; not checked on a real radio
      yet. *Open:* Alex filters and antennas (the radio's defaults stay); ADC 1 on two-ADC
      radios; the Saturn/G2's board code, unconfirmed; the wideband stream.
- [x] **RTL-SDR** over USB through librtlsdr (`rtlsdr.dll`, GPL; osmocom's or the RTL-SDR
      Blog's; the user supplies it with `libusb-1.0.dll` and installs WinUSB with Zadig; found on
      the PATH or in PothosSDR's or radioconda's folders), without SoapySDR. *Done:*
      `RtlSdrSource`: dongles listed with their USB strings, opened by serial number or, where
      several share one (the usual 00000001), by place in the list; the RTL2832's rate ranges
      checked; HF mode auto (direct sampling on the Q branch below 24 MHz, switched as a retune
      crosses it; not on an R828D tuner, since a V4 converts HF itself), forced Q or I, or off;
      crystal correction in ppm; tuner AGC with the RTL2832's digital AGC, or a fixed gain on the
      tuner's nearest step, applied live; bias-T (RTL-SDR Blog library; refused with a pointer to
      it otherwise), switched off again at stop; unsigned 8-bit samples scaled to ±1;
      `rtlsdr_read_async` on a reader thread, cancelled until it returns, a dongle that stops
      faults the stream. Tested against a stand-in device; not checked on real hardware yet.
      *Open:* offset tuning for E4000 dongles; the tuner's IF bandwidth; a DC/IQ correction for
      dongles in quadrature mode.
- [x] **SpyServer** over its TCP protocol (2.0, as SDR# and the open-source clients speak it; no
      DLL; servers share an Airspy HF+, Airspy R2/Mini or RTL-SDR, public ones listed at
      airspy.com/directory). *Done:* `SpyServerSource`: hello, device info and client sync; the
      I/Q rate picked from the device's rate halved per decimation stage, from the owner's
      minimum, as the widest at or under what the user asked; 16-bit I/Q unless the server
      forces 8-bit, 24-bit or float; IQ-only streaming; retuning, and the gain step when this
      client controls the receiver; a shared client kept within the span the controlling client
      set, with the span in the message; sequence gaps counted; the server closing the
      connection (full, a time limit) or 10 s without samples faults the stream; addresses as
      host, host:port or sdr:// links. Tested against a stand-in server on loopback; not checked
      against a real SpyServer yet. *Open:* a picker for the public directory; the FFT stream
      for a quick overview; reconnecting after a drop.
- [ ] **Remote API** for other programs (REST, WebSocket/SSE events, WSJT-X and dumphfdl-style feeds): see `docs/REMOTE-API.md`.
- [ ] Installer (MSIX or Velopack), auto-update from GitHub Releases, README with setup.

## FlexRadio notes

Carried from HFDL Client (verified on a FLEX-8400, firmware 4.2.20):

- Discovery on UDP 4992; API over TCP 4992; handshake `V…` then `H<handle>`.
- DAX IQ: `stream create type=dax_iq daxiq_channel=N`; VITA-49 packets, float32 on an int16
  scale; 24 / 48 / 96 / 192 kHz.
- **Only a GUI client can create a panadapter.** HFDL Client works like FlexRadio's DAX
  program: the user opens the pan in SmartSDR and assigns its DAX IQ channel.

To verify for FlexDecoder:
- Whether a non-GUI client can retune an existing pan (`display pan set … center=`), and
  create or tune a slice for DAX audio. The scanner and the WEFAX scheduler need this.
- How many DAX IQ streams the FLEX-8400 sustains at 192 kHz together.
- **The app never transmits.** It sends no `xmit`, TX or ATU commands, and any slice it
  creates is set to RX only.

## Open decisions

| # | Decision | Recommended default |
|---|---|---|
| 1 | Reuse: copy HFDL Client's code into FlexDecoder, or share it (one repo, or NuGet packages)? | **Copy** at a named commit; FlexDecoder becomes the main line. HFDL Client stays as it is, or later becomes the HFDL view of FlexDecoder. |
| 2 | Run beside SmartSDR (DAX-style, user opens the pans), or as a GUI client that creates its own pans? | **Beside SmartSDR** first (known to work); test the GUI-client route in phase 1 because the scanner wants it. |
| 3 | License | **Decided (December 2026): MIT** (`LICENSE`). The ACARS code follows libacars (MIT, noticed). dumphfdl, fldigi and WSJT-X (GPL) may be used for comparison only, not copied. The CCIR 476 codes (`Ccir476.cs`) were checked against ITU-R M.476-5, and the ground-station data (`BuiltInGroundStationDirectory.cs`) is credited to the on-air system table. |
| 4 | Which modes beyond the list above | Driven by what the identifier finds on the air. |
| 5 | Identifier: rules only, or rules + ML | **Rules + decode probes** (v1); ML in phase 9 if accuracy falls short. |

## Risks

- **Scope.** Many modes invite many half-done decoders. Each mode is "done" only with an
  encoder, tests, a sensitivity sweep and an on-air check against a reference decoder.
- **CPU.** Many channels across two 192 kHz streams: use the filter bank, measure early,
  and let decoders drop blocks rather than stall.
- **Pan control.** If a non-GUI client cannot retune pans, the scanner and scheduler need
  the GUI-client route or a user-in-the-loop fallback.
- **Identifier accuracy on real signals.** Synthetic training data is cleaner than the
  band. Record and label a real corpus from phase 1 on.
- **Test data.** Record night and day, weak and strong, for every mode; keep small golden
  clips in the test projects as HFDL Client does.
- **Legal.** Receiving utility signals is legal in most places, but some countries
  restrict passing on the content of non-broadcast messages. Mention it in the README;
  any feeding to aggregators is opt-in.
