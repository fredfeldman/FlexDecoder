# FlexDecoder: protocols from LF to 6 GHz

A plan for which decoders to build next, from VLF (about 10 kHz) up to 6 GHz, in what
order, and what each one needs. [ROADMAP.md](ROADMAP.md) stays the record of the HF work
(phases 0–9); this file plans what comes after it in every band and points back to the
roadmap for HF items it already lists. The same rules hold everywhere: a mode is done only
with an encoder, tests, a sensitivity sweep and an on-air check against a reference decoder
or a known transmitter. GPL decoders (multimon-ng, acarsdec, dump1090, rtl_433, dsd,
gr-iridium, SatDump, fldigi, WSJT-X …) may be used for comparison only, never copied: the
project is MIT.

Bands, as used below: **LF/MF** below 3 MHz (VLF included), **HF** 3–30 MHz, **VHF/UHF**
30–1000 MHz, **L/S/C band** 1–6 GHz. Phases are lettered by band (L, H, V, S) so the
existing VHF/UHF phases V1–V6 keep their names.

## What TransportScope covers, and so is left out

TransportScope (the user's MPEG transport stream analysis library) already reads
everything carried in a transport stream, DVB-S2/S2X/T2 baseband frames, GSE and T2-MI,
and IP captures. None of that is planned here:

- **Digital TV and its contents**: DVB-T/T2, DVB-S/S2/S2X (including the QO-100 wideband
  transponder and its DVB-S2 beacon), ATSC 1.0 and 3.0, ISDB-T, DVB-NIP. Their PSI/SI, EPG,
  ATSC PSIP, ISDB tables, teletext, DVB subtitles, SCTE 35, MPE and data carousels are
  TransportScope's.
- **BBFrames, GSE, T2-MI and IP flows** from any source.

One exception: FlexDecoder reads ATSC 3.0's *signalling* off the air (what a channel is and
which services it carries; see V6). Its media, and any wider analysis of its IP flows, stay
TransportScope's.

Apart from that, FlexDecoder only *identifies* these signals (bandwidth, OFDM or
single-carrier, symbol rate). Demodulating one to a transport stream or BBFrames is a
separate project whose output would go to TransportScope; it is not a FlexDecoder decoder.
DAB/DAB+ is not a transport stream and stays in this plan (V6). Where another mode below
carries IP (Wi-Fi, LTE), FlexDecoder stops at the link layer and decodes no IP payloads.

## Where we are

| Band | Decoded today | Project |
|---|---|---|
| LF/MF | NAVTEX 490/518 kHz, MF DSC 2187.5 kHz, RTTY (DWD 147.3 kHz), WSPR and FT8 on 160 m | `Modes.Fsk`, `Modes.Wspr`, `Modes.Ft8` |
| HF | HFDL (ACARS, ADS-C, CPDLC, MIAM), ALE 2G, 3G ALE (STANAG 4538), RTTY, NAVTEX, SITOR-B, DSC, WEFAX, STANAG 4285, MIL-STD-188-110A, PACTOR-I, PACTOR-III monitor, SELCAL, FT8, FT4, WSPR, PSK31/63/125 and QPSK, CW | see [ROADMAP.md](ROADMAP.md) |
| VHF/UHF | APRS/AX.25 1200, VDL Mode 2, AIS, VHF DSC (with ATIS), VHF ACARS | `Modes.Aprs`, `Modes.Vdl2`, `Modes.Ais`, `Modes.Fsk`, `Modes.AcarsVhf` |
| 1–6 GHz | nothing yet | |

Receivers by band:

- **VLF/LF** (10–300 kHz): SDRplay (from 1 kHz), Airspy HF+ (from 9 kHz), KiwiSDR (from
  10 kHz), Hermes-Lite 2 and other OpenHPSDR radios, a FLEX-6000/8000 from 30 kHz, and a
  sound card at 96 or 192 kHz with an active antenna straight into the line input, which
  already works as a source.
- **MF/HF**: every receiver the app supports.
- **VHF/UHF**: RTL-SDR (24–1766 MHz), HackRF, bladeRF, SDRplay, Airspy R2/Mini via
  SoapySDR or SpyServer, Airspy HF+ (60–260 MHz only), and recordings. The FLEX-8000 series
  stops at 54 MHz; a FLEX-6700 also receives 135–165 MHz.
- **1–6 GHz**: RTL-SDR to 1.766 GHz (enough for ADS-B, Inmarsat, Iridium and GOES with
  an LNA), SDRplay to 2 GHz, Airspy R2 to 1.8 GHz, HackRF and bladeRF 2.0 to 6 GHz,
  PlutoSDR (325–3800 MHz stock), LimeSDR and USRP through SoapySDR. L-band satellites need a
  patch antenna and LNA; HRIT needs a dish of about 1 m.

## How the order was chosen

1. **Activity**: something to hear almost anywhere, most hours (ADS-B and ACARS near
   airports, AIS near water, pagers in cities, time signals everywhere in Europe) beats a
   rare signal.
2. **Reuse**: the FSK, PSK and FM demodulators, AFSK, HDLC/AX.25, ACARS parsers, DSC
   receiver and parser, aircraft tracker, map and image gallery already exist. Modes that
   reuse them come first.
3. **Open specification**: an ITU, ETSI, ICAO, national-lab or other published spec we can
   implement under MIT. Reverse-engineered or paid specs (UAT, FLEX paging, MDC-1200, LoRa,
   Inmarsat, Iridium) carry more risk.
4. **Bandwidth**: a channel under ~50 kHz fits any stream. Modes needing 200 kHz–10 MHz
   (RDS, UAT, ADS-B, Iridium, HRIT, BLE) need the wideband infrastructure in V3 first.
5. **Readable payload**: clear text or open data first; encrypted or vocoded traffic is
   metadata-only or identify-only.
6. **Not TransportScope's**: see above.

## Shared infrastructure

Built once, in the phase that first needs it.

| Piece | Needed by | Phase |
|---|---|---|
| CW (Morse) decoder with adaptive threshold and speed tracking (ROADMAP phase 8) | NDB idents, CW beacons, DME and VOR idents | H1 |
| Weather-report parser (SYNOP FM 12, SHIP FM 13, METAR, TAF) on decoded text | RTTY (DWD), NAVTEX, SITOR-B, ACARS | H1 |
| Time-code layer: a decoded UTC time compared with the PC clock and the stream's timestamps | LF time signals, CHU, WWV, GPS, FT8 clock check | L1 |
| Long-integration narrowband tools (sub-hertz FFT, phase tracking over minutes) | VLF, time-code phase modulation, FST4W | L1 |
| NBFM front end shared out of `Aprs` into `FlexDecoder.Dsp` (discriminator, de-emphasis, audio filters) | every FM-audio mode | V1 |
| GMSK/MSK demodulator with soft bits and clock recovery | AIS, VHF ACARS, MDC-1200, FleetSync, 9600 packet, cubesats | V1 |
| Auto-channel groups by **region** (Americas / Europe / Asia-Pacific) in the frequency database and Settings | POCSAG, SAME, ACARS, APRS, LoRa | V1 |
| Vessel layer on the map (AIS, VHF DSC) and beacon layer (406 MHz) | AIS, DSC, EPIRB | V1, V3 |
| 2/4-FSK and C4FM symbol slicer with deviation tracking | FLEX paging, P25, DMR, NXDN, YSF, dPMR, wM-Bus | V2 |
| **Polyphase filter bank** (deferred in Phase 1; now required) and halfband/CIC decimation for 2–10 MS/s streams | wideband streams with many channels: ACARS spread over 129–137 MHz, pagers, ISM | V3 |
| Wideband FM (stereo pilot, 57 kHz RDS subcarrier) | RDS | V3 |
| Orbit prediction (SGP4, TLE download, user's position) and Doppler correction on a channel | Meteor LRPT, cubesats, Orbcomm | V4 |
| CCSDS chain: Viterbi r½ K=7, RS(255,223) with dual basis, derandomiser, CADU/VCDU | Meteor LRPT, many cubesats | V4 |
| OOK/FSK pulse analyser (pulse widths, gaps, bit-coding guess) for ISM | weather sensors, TPMS, meters | V5 |
| Chirp spread spectrum demodulator | LoRa, LoRa APRS, Meshtastic | V5 |
| Identifier at VHF/UHF: FM-ness, channel spacing, burst timing, symbol rate on captures wider than 24 kHz | all; the HF identifier works on 24 kHz captures only | V3 onwards |
| PPM burst detector at 2+ MS/s (1 µs pulses, preamble correlation) | ADS-B/Mode S, DME | S1 |
| L-band satellite front end: burst and continuous BPSK/QPSK with Doppler and frequency search over ±10 kHz | Inmarsat-C, Inmarsat Aero, Iridium, GOES DCS | S2 |
| Bluetooth LE advertising receiver (GFSK 1 Mbit/s, whitening, CRC-24; LE Coded later) | Drone Remote ID, BLE beacons | S4 |

## LF and MF (below 3 MHz)

| # | Protocol | Frequency | Signal | Reuse | Spec | Phase |
|---|---|---|---|---|---|---|
| 1 | **Time-code stations**: DCF77, MSF, WWVB, JJY, BPC, ALS162 | 77.5, 60, 60, 40/60, 68.5, 162 kHz | AM pulse codes; DCF77 also 512-chip pseudo-random phase code; WWVB BPSK time code (2012); ALS162 phase modulation | time-code layer | PTB, NPL, NIST, NICT, NTSC and ANFR/Orange descriptions (free) | L1 |
| 2 | **NDB** idents and **DGPS** beacons (RTCM SC-104 v2: station ID, health, correction types) | 190–535 kHz, 1.6–1.75 MHz; DGPS 283.5–325 kHz | carrier with 400/1020 Hz Morse tone; DGPS 100/200 bit/s MSK | CW decoder, MSK | ICAO Annex 10; ITU-R M.823 (free) | L1 (NDB after H1's CW) |
| 3 | **FST4 / FST4W** and WSPR on 2200 m and 630 m | 136–137.8 kHz, 474.2 kHz | 4-GFSK, 15 s–30 min periods, LDPC(240,101) | WSPR and FT8 code | WSJT-X protocol paper (QEX 2021, to confirm) | L1 |
| 4 | **VLF** MSK/FSK broadcasts (DHO38 23.4, NAA 24.0, NWC 19.8 kHz …): station, mode, baud, keyed or idle; **amplitude logging** for sudden ionospheric disturbances (solar flares) | 15–30 kHz | 50–200 Bd MSK/FSK, encrypted | MSK, long integration | none needed (identify and measure only) | L2 |
| 5 | **NAVDAT** (successor to NAVTEX) | 500 kHz (and HF) | OFDM in 10 kHz, files | — | ITU-R M.2010 (free) | L2 (only once stations are on the air) |
| 6 | **DRM** on LW/MW | 153–279, 531–1611 kHz | OFDM | see HF #3 | ETSI ES 201 980 | H2 |

### L1: time, beacons and the low bands

- [ ] Time-code decoders for DCF77 (AM and, for precision, the phase code), MSF, WWVB (AM
      and phase), JJY, BPC and ALS162: UTC date and time, summer time and leap-second
      flags, the received second edge against the PC clock and the stream timestamp, a
      "clock" status next to FT8's DT check. DCF77's encrypted Meteotime bits (1–14) are
      shown as present, not decoded.
- [ ] NDB ident decoder on the CW decoder: Morse ident against the frequency database
      (an NDB list from a published source, with positions), carrier offset, keying
      interval; NDBs on the map. Built after H1's CW decoder.
- [ ] DGPS: MSK demodulator with clock recovery, RTCM SC-104 30-bit words with parity,
      message types 1/3/7/9/16 (station, health, almanac, text); many national networks
      have closed, so check current activity before starting.
- [ ] FST4/FST4W on the WSPR and FT8 code; 2200 m and 630 m auto channels.

**Done when:** a 192 kHz sound card or SDRplay stream shows DCF77 or MSF time to a
millisecond against the PC clock, the local NDBs by ident, and 630 m WSPR/FST4W spots.

### L2: VLF and NAVDAT

- [ ] VLF station table; MSK/FSK speed and shift; per-station amplitude and phase logged
      every second, with a day plot (solar flare events show as steps).
- [ ] NAVDAT OFDM receiver and file assembly, once its trial transmitters are reachable.

## HF (3–30 MHz)

Already planned in [ROADMAP.md](ROADMAP.md), not repeated here: JS8, Olivia, Contestia,
MFSK16, SSTV, HF packet/APRS, SITOR-A, soft-decision ALE 2G, Link-11 CLEW framing, the
amateur page and optional spot reporting, and the open FT8/FT4/WSPR items (phases 6–9).
New here:

| # | Protocol | Frequency | Signal | Reuse | Spec | Phase |
|---|---|---|---|---|---|---|
| 1 | **CCIR 493-4 selective calling** (Codan, Barrett, Icom HF networks: NGOs, outback, RFDS, UN) | network channels, 2–20 MHz | 100 Bd FSK (about 1700/1870 Hz, to confirm), 10-bit symbols | `DscReceiver` phasing and ECC | ITU-R M.493 basis; vendor manuals | H1 |
| 2 | **HF time codes**: CHU, WWV/WWVH | 3330, 7850, 14670 kHz; 2.5–25 MHz | CHU 300 Bd Bell 103 FSK; WWV 100 Hz BCD subcarrier | FSK, time-code layer | NRC; NIST SP 432 (free) | H1 |
| 3 | **DRM** metadata: station label, language, programme type, time, text messages, Journaline, MOT slideshow; no audio (xHE-AAC is licensed) | LW, MW, SW broadcast | OFDM, 4.5–10 kHz, modes A–D | image gallery | ETSI ES 201 980, TS 102 979, EN 301 234 (free) | H2 |
| 4 | **Serial-tone modems** after 110A: MIL-STD-188-110B App. C / STANAG 4539 (up to 9600 bps), STANAG 4529, STANAG 4415; rate and interleaver shown, payload usually encrypted | utility channels | 2400 Bd PSK/QAM | `Stanag4285`/`MilStd110A` front end | MIL-STD-188-110B (public release); STANAGs from public copies | H2 |
| 5 | **ARDOP** monitor (Winlink): frame types, connect requests with callsigns, session state | Winlink ARDOP channels | 4FSK/PSK/QAM frames 200–2000 Hz wide | PSK and FSK front ends | ARDOP specification (KN6KB, published) | H2 |
| 6 | **FreeDV** metadata: mode, SNR, callsign from the text channel; voice only if Codec 2 (LGPL) is used as a separate library | 3625, 7177, 14236 kHz … | OFDM (700D/700E/1600) | — | FreeDV and Codec 2 documentation | H3 |
| 7 | **Feld Hell** and other Hellschreiber modes, shown as their pixel image | amateur segments | OOK/FSK 122.5 Bd | image view | public descriptions | H3 |
| 8 | **Weather reports in text**: SYNOP, SHIP, METAR, TAF read out of RTTY, NAVTEX, SITOR-B and ACARS | — | — | existing decoders | WMO-No. 306 (free) | H1 |

### H1: quick wins on existing pieces

- [x] CW decoder (ROADMAP phase 8). *Done*, not checked on the air yet.
- [ ] NDB and DME/VOR idents on the CW decoder.
- [ ] CCIR 493-4 selcall on the DSC receiver: called and calling ID, call type (routine,
      emergency, beacon, phone, GPS position request and reply); positions on the map.
- [ ] CHU and WWV/WWVH time codes into the time-code layer.
- [ ] Weather-report parser on decoded text, with station names from the WMO list.

**Done when:** a pan on 40 m shows CW callsigns, CHU time and any HF selcall in the
channel list, each checked against a recording.

### H2: broadcast and military modems

- [ ] DRM: OFDM sync (all robustness modes), FAC and SDC, MSC demultiplex, text messages,
      Journaline pages and MOT slideshow images into the gallery; a DRM page with the
      station list.
- [ ] 110B App. C, STANAG 4539, 4529 and 4415 on the shared serial-tone front end: rate,
      interleaver and message boundaries.
- [ ] ARDOP frame decoder.

### H3: smaller amateur modes

- [ ] FreeDV metadata; Feld Hell display.

## VHF and UHF (30–1000 MHz)

| # | Protocol | Frequency | Signal | Reuse | Spec | Phase |
|---|---|---|---|---|---|---|
| 1 | **AIS** (classes A/B, base stations, AtoN, SART) | 161.975 / 162.025 MHz (ch 87B/88B); long range 156.775/156.825 | 9600 bit/s GMSK, HDLC, NRZI, 25 kHz | HDLC from Aprs, map | ITU-R M.1371-5 (free) | V1 |
| 2 | **VHF DSC** (and inland ATIS ident) | 156.525 MHz (ch 70) | 1200 Bd FSK 1300/2100 Hz on FM | DSC parser from `Modes.Fsk/Dsc` | ITU-R M.493, M.541 | V1 |
| 3 | **VHF ACARS** | 131.550, 131.525, 131.725, 131.825, 130.025, 129.125 MHz … | 2400 bit/s MSK on AM | `Modes.Acars` (ARINC 622, MIAM, ADS-C, CPDLC), aircraft tracker | ARINC 618 (paid); public descriptions | V1 |
| 4 | **POCSAG** | 152–159, 450–470, 929–932 MHz; 466.075 (DE), 439.9875 (DAPNET) | 512/1200/2400 bit/s 2-FSK ±4.5 kHz | FSK front end | ITU-R M.584-2 (free) | V1 |
| 5 | **NOAA Weather Radio SAME / EAS** | 162.400–162.550 MHz (7 ch) | 520.83 bit/s AFSK 2083.3/1562.5 Hz on FM | AFSK | 47 CFR 11.31, NWSI 10-1712 | V1 |
| 6 | **Tone signalling**: CTCSS, DCS, DTMF, 2-tone, 5-tone (ZVEI/CCIR/EEA) | any FM channel | sub-audible and in-band tones | `Modes.Tones` | EIA/TIA-603, ZVEI tables | V2 |
| 7 | **MDC-1200, FleetSync I/II** (PTT IDs, emergency, status) | land mobile FM | 1200/2400 bit/s MSK | GMSK/MSK demod | unpublished; documented by reverse engineering | V2 |
| 8 | **FLEX paging** (mode id `flex-paging`, to avoid confusion with FlexRadio) | 929–932 MHz (US), 931 MHz (JP) | 1600/3200/6400 bit/s 2/4-FSK | 4-FSK slicer | Motorola, not public; patents and reverse engineering | V2 |
| 9 | **APRS 9600 (G3RUH)** and AX.25 on 70 cm | 430–440 MHz | 9600 bit/s scrambled FSK | AX.25/APRS layers | G3RUH paper (free) | V2 |
| 10 | **RDS / RBDS** | 87.5–108 MHz | 1187.5 bit/s BPSK on 57 kHz subcarrier of WFM | — (new WFM) | IEC 62106 / EN 50067 | V3 |
| 11 | **406 MHz distress beacons** (EPIRB, PLB, ELT; first and second generation) | 406.0–406.1 MHz | 400 bit/s biphase-L PM (FGB); DSSS-OQPSK (SGB) | burst detector | C/S T.001, T.018 (free) | V3 |
| 11a | **Radiosondes** (weather balloons): Vaisala RS41, then DFM, M10/M20, iMet | 400–406 MHz | RS41: 4800 bit/s GFSK, RS(255,231) | GFSK, map | unpublished; documented by reverse engineering | V3 |
| 12 | **UAT** (ADS-B, TIS-B, FIS-B weather) | 978 MHz (US) | 1.041 Mbit/s CPFSK, RS | aircraft tracker, map | RTCA DO-282 (paid); FAA public docs | V3 |
| 13 | **Meteor-M LRPT** (images) | 137.100 / 137.900 MHz | 72 ksym/s QPSK/OQPSK, CCSDS, JPEG-like | image gallery from WEFAX | CCSDS + Roscosmos description | V4 |
| 14 | **Amateur satellites / cubesats**: AX.25 1k2/9k6, BPSK 1200 (FUNcube), GMSK telemetry | 145.8–146.0, 435–438 MHz | various | AX.25, GMSK, CCSDS | per satellite (SatNOGS DB lists modes) | V4 |
| 15 | **Orbcomm** (subscriber and gateway downlink) | 137–138 MHz | 4800 bit/s SDPSK | orbit tracking | reverse engineered | V4 |
| 16 | **Wireless M-Bus** (utility meters; headers, clear payloads) | 868.95 MHz (EU), 169 MHz | 2-FSK, 100 kbit/s T-mode, 32.768 kchip/s S-mode, C-mode | FSK slicer | EN 13757-4 | V5 |
| 17 | **ISM sensors**: weather stations, TPMS, thermometers (curated set, not a zoo) | 315, 433.92, 868, 915 MHz | OOK/FSK, PWM/PPM/Manchester | pulse analyser | vendor protocols, reverse engineered | V5 |
| 18 | **LoRa** PHY, then **LoRa APRS** and **Meshtastic** default public channel | 433.775 (LoRa APRS), 868/869, 902–928 MHz | chirp spread spectrum SF7–12 | AX.25-like APRS text parser | no official PHY spec; published papers | V5 |
| 19 | **DMR, P25 Phase 1, NXDN, YSF, dPMR** metadata: IDs, talkgroups, GPS, SMS, trunking control channels; no voice | 136–174, 400–520, 800–900 MHz | 4-FSK / C4FM / GMSK | 4-FSK slicer | ETSI TS 102 361, TS 102 658; NXDN TS; TIA-102 (paid) | V6 |
| 20 | **TETRA** cell broadcast and SDS in clear, **MPT1327** control channel | 380–470 MHz; 165–200 MHz (MPT) | π/4-DQPSK 18 ksym/s; 1200 Bd FFSK | — | ETSI EN 300 392-2; MPT1327 (free) | V6 |
| 21 | **DAB / DAB+** ensemble metadata: services, DLS text, slideshow images (no audio) | 174–240 MHz | OFDM, 1.536 MHz | image gallery | ETSI EN 300 401 (free) | V6 |
| 22 | **EOT / HOT** railway telemetry | 457.9375 / 452.9375 MHz (US) | 1200 bit/s FFSK | AFSK | AAR S-9152 (paid); public descriptions | V6 |
| 23 | **VOR** radial and Morse ident; ILS localiser ident | 108–118 MHz | AM, 30 Hz AM/FM, 1020 Hz Morse | CW decoder (HF Phase 8) | ICAO Annex 10 | V6 |
| 25 | **M17** (callsign, packet data, GPS; Codec 2 voice through a separate LGPL library only) | 144–148, 430–440 MHz | 4-FSK 4800 Bd | 4-FSK slicer | M17 specification (open) | V2 |
| 26 | **MSK144, Q65** (meteor scatter and weak-signal amateur modes) | 50.260, 144.150 MHz … | MSK 2 kbit/s; 65-FSK | FT8 LDPC and message code | WSJT-X protocol papers | V2 |
| 27 | **D-STAR** DV (header callsigns and route, slow-data text, GPS/DPRS; no voice) | repeater and simplex channels in 144–148 and 420–450 MHz | 4800 bit/s GMSK, 6.25 kHz | GMSK demodulator (AIS), APRS parser for DPRS | JARL D-STAR system specification (published, English translation) | V2 |

### V1: VHF quick wins on existing pieces

AIS, VHF DSC, VHF ACARS, POCSAG, NOAA SAME. All under 25 kHz wide, all on open or well
described specs, all reusing code that is already here.

- [ ] Move the NBFM front end out of `Aprs` into `FlexDecoder.Dsp`; add the
      GMSK/MSK demodulator with an encoder for tests.
- [x] **AIS** (mode `ais`, project `FlexDecoder.Modes.Ais`, December 2026): both channels
      (and the long-range channels 75/76) as auto channels from the frequency database, behind
      "AIS (ships)" in Settings; ±10 kHz at 48 kHz each. *Modem:* channel low-pass (±8.5 kHz),
      FM discriminator, 6 kHz low-pass, one slicer per sample phase of the bit with its own NRZI
      decoder and HDLC deframer (a fixed clock holds for a 27 ms GNSS-timed burst). The DC a
      tuning error leaves is measured only while a burst stands 4 dB over the noise floor (the
      median of the noise power): over the first 20 bits as the mean of the last 4 (one period
      of the training sequence's NRZI levels), slowly after that, held between bursts. A
      noise-triggered "burst" just before a real one restarts when the power jumps. *Link:*
      ITU-R M.1371-5 Annex 2: training, flags, bit stuffing, HDLC FCS over the bits as sent,
      each octet sent least-significant bit first, so the message's bits are reversed in each
      octet on the air (*assumption, to confirm on air*; consistent with the HDLC rules).
      Whole-octet packets of 72–1008 bits only. *Messages:* all 27 types named; 1–5, 9, 11,
      12, 14, 18, 19, 21 (with name extension), 24 A/B and 27 read out in full, the others'
      addresses and identifiers; binary messages by DAC/FI. Layouts from M.1371-5 Annex 8,
      checked against the two worked examples in gpsd's "AIVDM/AIVDO protocol decoding" (a
      class A position and a two-part static and voyage report: every field matches). Each
      message's raw data is its NMEA `!AIVDM` sentence(s), split at 60 characters. MMSI kind and
      flag from the DSC decoder's MID table. *Map:* ships (triangles along heading or course,
      dots when still), base stations and aids to navigation (hollow squares), alerts in red,
      tracks, click for details; kept one hour, at most 5000. *Sensitivity* (AWGN, C/N in
      14 kHz, 500 Hz tuning error, 100 bursts of 168–424 bits): 8 dB 6 %, 10 dB 49 %, 12 dB
      92 %, 14 dB 100 %; ±1 kHz and +2 kHz error at 14–15 dB ≥ 99 %; nothing from 60 s of noise.
      Through `fdscan --mode ais` on a generated 192 kHz recording centred on 162 MHz: 40 of
      40 bursts on both channels. *Open:* not yet heard on the air; no AIS page (the map and
      Messages page show everything); soft-decision bit-flip retry against the FCS would gain
      a dB or two; SART alert sound; optional feed to an aggregator (off by default).
- [x] **VHF DSC** (mode `dsc-vhf`, `Modes.Fsk/Dsc/VhfDscReceiver.cs`, December 2026):
      channel 70 (156.525 MHz) as an auto channel from the frequency database's `dsc-vhf`
      group, behind "VHF DSC" in Settings; ±8 kHz at 24 kHz. Calls go to the DSC page with
      the MF/HF ones (distress positions on the map, alert sound). *Modem:* ±6 kHz channel
      filter, FM discriminator, 3 ms DC removal, 750 µs de-emphasis, 3.2 kHz audio low-pass,
      1300/2100 Hz tone energies over one bit (B = 2100 Hz, the higher tone). Calls are bursts
      of about half a second with a 20-bit dot pattern, so instead of a bit clock eight
      slicers sample at fixed phases of the bit, each with its own copy of the HF
      `DscReceiver` (phasing, DX/RX combining, ECC recovery); the best copy of each call is
      kept. *ATIS:* format specifier 121 is recognised and its first five symbols read as the
      ten-digit identity (*assumption*: only the format specifier was confirmed from public
      descriptions; EN 300 698 not checked). *Sensitivity* (AWGN, C/N in 12.5 kHz, ±3 kHz
      deviation, 500 Hz tuning error, 40 calls): 4 dB 2 %, 6 dB 97 %, 8 dB 100 %. ±2.5 kHz
      tuning error, ±1.5 and ±4.5 kHz deviation, and no pre-emphasis at the transmitter
      all decode. Nothing from 30 s of noise. Through `fdscan --mode dsc-vhf` on a generated
      192 kHz recording: 10 of 10 calls, SNR read as generated (20 dB). *Open:* not yet heard
      on the air; M.821 expansion sequences (enhanced position) are not read; DSC positions
      could also feed the vessel layer.
- [x] **VHF ACARS** (mode `acars-vhf`, project `FlexDecoder.Modes.AcarsVhf`, December 2026):
      the frequency database's `acars-vhf` group (131.550 worldwide; 131.725, 131.525,
      131.825 Europe; the US list outside the VDL2 band) as auto channels behind "ACARS (VHF)"
      in Settings, by region (the European and North American channels only in their region);
      ±8 kHz at 24 kHz. *Modem:* ±6.5 kHz channel filter, envelope detector, carrier removed, MSK audio
      mixed down from 1800 Hz and low-passed to ±1.6 kHz. Eight slicers at fixed phases of
      the bit. Under the differential codings the bit is read from the phase at the bit's end
      once a quarter turn per bit is taken out (BPSK-like, against a reference that follows the
      decisions), so one wrong decision costs one bit; reading bits as tone changes instead
      inverted the rest of the block after every error and lost 2–3 dB. *Air interface*
      (ARINC 618 is not public; public descriptions disagree): the tone-to-bit mapping is
      found from the sync, trying "2400 Hz = same bit as before" (Stanford EE179 lab notes),
      its inverse, and "2400 Hz = 1", each in both polarities. Sync "+*" (≤3 bit errors) SYN
      SYN SOH (exact) while a carrier is up; 7-bit characters with odd parity, LSB first; BCS
      CRC-16/KERMIT then DEL. A block whose BCS fails is put right if one bit flipped in each
      of up to two characters with bad parity makes it check. *Messages:* the HFDL ACARS
      parser, reassembler (shared across channels), ARINC 622 and MIAM decoders. *Tracker:*
      no ICAO address on VHF ACARS, so an aircraft goes under the entry already holding its
      registration (from HFDL or VDL2) or the registration itself; ADS-C and CPDLC positions
      go on the map. *Sensitivity* (AWGN, C/N in 12.5 kHz, 60 % AM, 500 Hz tuning error, 40
      blocks of 16–108 octets): 4 dB 15 %, 6 dB 50 %, 8 dB 100 %. ±2 kHz tuning error, 30–95 %
      modulation and ±100 ppm bit clock on blocks of about 200 characters all decode. Nothing from 30 s
      of noise. Through `fdscan --mode acars-vhf` on a generated 192 kHz recording at 131.6 MHz:
      20 of 20 blocks on 131.550 and 131.525, SNR read as generated. *Open:* not yet heard
      on the air (which coding is real, and the parity sense, to confirm).
- [x] **POCSAG** (mode `pocsag`, project `FlexDecoder.Modes.Paging`, December 2026): the
      frequency database's `pocsag` group (DAPNET 439.9875 MHz; public networks in Switzerland,
      Sweden, Australia, France and Germany from Wikipedia's POCSAG article and teltarif.de;
      emergency-service and hospital channels left out) as auto channels behind "POCSAG
      (pagers)" in Settings, **off by default** (pages are personal, and listening is illegal in
      some countries); ±8 kHz at 24 kHz. *Modem:* ±7 kHz channel filter, FM discriminator,
      3 kHz audio low-pass, then per rate (512, 1200, 2400 bit/s, all at once) a one-bit moving
      average (the NRZ matched filter), a threshold midway between two trackers of the high and
      low frequency levels (a tuning error moves both), and a Gardner timing loop. A loop pulled
      by zero crossings was tried first: in noise it could rest sampling on the transitions,
      where its pushes cancel, and lose the first batch of a transmission. *Link* (ITU-R
      M.584-2 Annex 1, read from the ITU text): sync word with ≤2 bit errors in either sense
      (waiting 4 bits for a closer match, and still searching while the batch has no clean
      codeword); BCH(31,21) correction of up to two errors, with the parity bit refusing three;
      address in its frame (capcode = 18 address bits × 8 + frame), function bits, message to
      the next address or idle codeword or two unreadable ones (M.584 §2.5.1). A transmission
      counts once one batch has three codewords that check unchanged (a random word does so
      about once in 2000). *Formats:* numeric (4-bit, bit 1 first, table 3; the last two rows,
      read as ")" and "(", did not survive in the copy read) and 7-bit alphanumeric (bit 1
      first, across codewords); function 00 numeric and 11 alphanumeric by the Recommendation,
      the other reading taken when it is plainly better (networks use the functions freely).
      Binary 1 is the lower frequency (Wikipedia; both senses are tried anyway). Repeats (same
      capcode, function and payload within 10 minutes, on any channel) are hidden.
      *Sensitivity* (AWGN, C/N in 12.5 kHz, ±4.5 kHz deviation, 500 Hz tuning error, 30 pages
      a rate, without an unreadable codeword): 512 bit/s −2 dB 70 %, 0 dB 100 %; 1200 bit/s
      0 dB 43 %, 2 dB 100 %; 2400 bit/s 2 dB 20 %, 4 dB 96 %, 6 dB 100 %. ±3 kHz tuning error,
      ±2.5 kHz deviation, ±100 ppm bit clock on a five-batch page all decode; nothing from 60 s
      of noise. Through `fdscan --mode pocsag` on a generated 192 kHz recording at 466.1 MHz:
      25 of 25 pages on three channels (512 inverted, 1200, 2400; numeric, alphanumeric, tone
      only), SNR read as generated. *Open:* not yet heard on the air; national 7-bit variants
      (German pagers show ÄÖÜ for [\]) not mapped; a pager page with a capcode filter.
- [x] **SAME** (mode `same`, project `FlexDecoder.Modes.Fsk`, `Same/`, December 2026): the
      frequency database's `same` group (the seven NWR channels 162.400–162.550 MHz, from
      Wikipedia's SAME article) as auto channels behind "NOAA Weather Radio SAME" in Settings,
      on by default; ±12 kHz at 48 kHz. *Modem* (47 CFR 11.31(a), read from the eCFR text on
      Cornell LII): ±7 kHz channel filter, FM discriminator, DC removal, 2.8 kHz audio
      low-pass, mark (2083.3 Hz) and space (1562.5 Hz) energy over one bit, then a Gardner bit
      clock at 520.83 bit/s. Mark is binary 1 and characters go least significant bit first
      (Wikipedia; the CFR says neither). *Link* (11.31(c)): a burst starts at "ZCZC" or "NNNN"
      with ≤2 bit errors and is read to the third '-' after '+'; up to 31 locations. The three
      copies (a second apart) are voted character by character; a copy that parses alone is
      used when the vote does not. *Text:* originator (EAS, CIV, WXR, PEP) and the 57 event
      codes of 11.31(e) as amended to January 2026, with SQW (Snow Squall Warning) from the
      NWS list; unlisted codes named by their last letter; P (county part), state by FIPS
      code, county number, 000 = whole state; purge time up to 99 h 30 min (NWS since 2023);
      issue time from the Julian day. NWR keeps its carrier up between messages, so the SNR is
      read from the noise in two empty bands beside the channel (±9.5–11.5 kHz).
      *Sensitivity* (AWGN, C/N in 12.5 kHz, ±3 kHz deviation, 500 Hz tuning error, 20
      headers): three copies 4 dB 15 %, 6 dB 100 %; one copy 6 dB 95 %, 8 dB 100 %. ±2.5 kHz
      tuning error, ±1.5 to ±5 kHz deviation, ±300 ppm bit clock all decode; 60 s of voice
      and 1050 Hz tone, or of noise, give nothing. Through `fdscan --mode same` on a generated
      192 kHz recording at 162.45 MHz with continuous carriers: a tornado warning and a weekly
      test with their ends of message on two channels, SNR read as generated (15 and 8 dB).
      *Open:* not yet heard on the air; county names (only state names are shown); EAS
      attention signal (853 + 960 Hz) and the 1050 Hz tone not reported; a filter by county
      (an alert only for your area); Canada's former Weatheradio (EC/GC/CA) not tested.
- [x] **Region setting** (December 2026): `RadioRegion` (All, Americas, EuropeAfrica,
      AsiaPacific: ITU Regions 2, 1 and 3) in `FlexDecoder.Core.Frequencies`, and
      `AppSettings.Region`, null for "Automatic": the country set in Windows mapped to its
      ITU region (Iran eastwards and Oceania in Region 3, the Americas and Greenland in
      Region 2, the rest, Russia and Mongolia included, in Region 1; no country gives All).
      The frequency database takes an optional `regions` list on a group or an entry (the
      entry's wins); an entry without one is used everywhere. Tagged: APRS by the countries
      each frequency names (144.390 for the Americas and Asia-Pacific, 144.800 for Region 1,
      145.825 satellites everywhere), the North American and European ACARS channels (131.550
      everywhere), the European and Australian pager networks (DAPNET everywhere) and NOAA
      Weather Radio (Americas). AIS, VHF DSC, VDL2 and every HF group are
      worldwide and untagged. Every auto-channel mode now takes its channels through one
      helper, `AutoChannels(modeId, region)`, so a new tag needs no code; the waterfall,
      scanner and frequency list still show every entry, and bookmarks are used everywhere.
      Settings has a Region list (Automatic, with the region it found; All regions; the
      three regions); a change reloads every mode's channels (`ReloadChannels` is now part of
      `IAutoChannelMode`). Tests: country mapping, the saved value, inheritance from the
      group, each tagged group in each region, worldwide groups in every region. *Open:*
      ITU regions are coarse (144.390 MHz APRS is used only in parts of Asia; Region 1
      spans Europe, Africa and Russia): a finer country setting if a group needs it.

**Done when:** at a coastal or airport location an RTL-SDR at 2.4 MS/s shows ships, ACARS
aircraft and pages live, each matching a reference decoder on the same recording.

### V2: land-mobile signalling, paging and fast packet

- [ ] CTCSS (50 tones), DCS (104 codes, both polarities), DTMF, 2-tone and 5-tone
      selective calls, added to `Modes.Tones` as properties of an FM channel.
- [ ] MDC-1200 and FleetSync PTT IDs, emergency and status messages.
- [ ] FLEX paging with the 4-FSK slicer, 1600/3200/6400 and its frame and block structure.
      Higher risk: no public spec; build only against several on-air recordings.
- [ ] APRS 9600 (G3RUH descrambler, no AFSK) on the existing AX.25/APRS layers; HF 300 Bd
      packet is already listed in the roadmap and shares the same layers.
- [x] **D-STAR** DV (mode `dstar`, project `FlexDecoder.Modes.DStar`, December 2026), from
      JARL's "D-STAR System" specification (English technical requirements, and the Japanese
      edition 6.0a for the interleaver table and CRC bit order, both read from jarl.com).
      Channels: every database frequency with the mode `dstar` (bookmarks; repeaters are local,
      so none are bundled), behind "D-STAR" in Settings, on by default; ±8 kHz at 24 kHz.
      *Modem:* ±5 kHz channel filter, FM discriminator, 3 kHz low-pass, a threshold between
      trackers of the high and low levels (recentred on the bit sync while hunting, so ±1.5
      kHz of tuning error is taken out), Gardner bit clock sampling between input samples.
      GMSK BT 0.5 and ±1200 Hz are assumed (the specification's drawing of them did not survive
      in the copy read), and both frequency senses are framed. *Link:* bit sync and the 15-bit
      frame sync (≤2 errors over 31 bits); radio header descrambled (x⁷ + x⁴ + 1 from all
      ones), de-interleaved (24 × 28 matrix, rows 0–11 of 28 bits and 12–23 of 27) and
      soft-decision Viterbi-decoded (K = 3, G1 = 1 + D + D², G2 = 1 + D²); CRC-CCITT LSB first
      (0x8408) from 0xFFFF, inverted (start value and inversion assumed). Then 96-bit frames
      (72 AMBE bits skipped, 24 data bits); the data sync every 21 frames (≤4 errors), a clean
      sync where none was expected realigns, and a transmission joined late starts at a data
      sync. It ends at the 48-bit end pattern, two missing syncs, or 0.2 s without carrier.
      *Slow data* (XOR 0x70 0x4F 0x93, which is the scrambler's first 24 bits): 6-byte blocks,
      0x4n message (voted character by character over repeats), 0x3n GPS text (NMEA RMC/GGA/GLL
      with checksum; D-PRS "$$CRC" lines read through the APRS parser), 0x5n the header again
      (used when the radio header was missed), 0x66 filler; the block types are those in common
      use, since the specification's table did not survive in the copy read. *Sensitivity*
      (AWGN, C/N in 6.25 kHz, 500 Hz tuning error, 20 transmissions): radio header 6 dB 10 %,
      8 dB 90 %, 10 dB 100 %; repeated message 6 dB 35 %, 8 dB 100 %. ±1.5 kHz tuning,
      ±200 ppm bit clock, inverted sense, a late start and a lost signal all decode; nothing
      from 60 s of noise. Through `fdscan --mode dstar` on a generated 192 kHz recording at
      145.6 MHz: both transmissions (one through a gateway with message and D-PRS position, one
      simplex and inverted at 10 dB) with all their fields. *Open:* not yet heard on the air
      (so the assumed GMSK, CRC and slow-data details are unconfirmed); positions are not yet
      put on the map; D-PRS CRC coverage not confirmed; fast data and DD mode (128 kbit/s at
      1.2 GHz) left out; a region-tagged list of simplex calling frequencies.

**Done when:** a scanner-style capture of a land-mobile band labels every transmission with
its tone or PTT ID, and FLEX pages decode on 929–932 MHz.

### V3: wideband infrastructure, broadcast and distress

- [ ] Polyphase filter bank and decimation chain; CPU measured with 40+ channels on a
      10 MS/s HackRF stream; a decoder that falls behind still drops its own blocks only.
- [ ] Identifier for VHF/UHF captures (channel raster, FM vs AM vs linear, burst timing,
      symbol rate), with the existing captures and SigMF corpus extended to VHF.
- [ ] **RDS**: WFM demodulator, 57 kHz subcarrier, block sync and error correction; PI, PS,
      RT, PTY, CT, AF, RT+; TMC named but not decoded (TMC location tables are licensed).
      A band-scan view: every FM station with its PI and name.
- [ ] **406 MHz beacons** (mode `beacon406`, project `FlexDecoder.Modes.Beacon406`):
      - [x] First generation (December 2026), from C/S T.001 Issue 4 Rev. 7. Two channels of
            32 kHz (406.031 and 406.063 MHz) cover 406.015–406.079 MHz, and every beacon in them
            is read at its own frequency. A carrier that comes on is noticed in a running
            spectrum; half a second later its end and the 24 synchronisation bits are matched in
            phase, and the bits are read against the carrier at the best bit rate within ±1 %.
            BCH codes with soft-decision (Chase) correction. All protocols: user, user-location,
            standard, national, RLS and ELT(DT) location, with cancellation. Positions on the
            map (alerts red, tests grey), a sound at the first alert.
            A false alert is worse than a missed burst, so a message is refused when its carrier
            did not come on 160 ms before it and go off after it, when more bits were wrong than
            the code guarantees, when another message fits nearly as well, or when a corrected
            message makes no sense.
            Measured on generated bursts (random frequency, bit rate ±1 %): 46 % read at
            30 dB·Hz, 87 % at 31, 98 % at 32, all from 33 (carrier to noise density; 33 dB·Hz is
            −2 dB in 3 kHz). A long message's second part (the fine position): 73 % at 31, 96 % at
            33, 98 % at 34. No wrong message in 2400 bursts at each level from 31 dB·Hz. Nothing
            decoded in 4 hours of noise and 8 hours of noise with keyed and modulated carriers.
            About 1.5–3.5 % of a CPU core per channel.
            Three messages published by the dec406 project, two of them received off the air,
            read correctly. *Open:* no signal off the air has been through the demodulator;
            406.079–406.1 MHz has no channel (none assigned there).
      - [ ] Second generation (SGB): DSSS-OQPSK, C/S T.018.
- [ ] **Radiosondes** (weather balloons, 400–406 MHz; added to the plan in December 2026):
      - [x] Vaisala RS41 (December 2026; modes `rs41` and `rs41-channel`, project
            `FlexDecoder.Modes.Radiosonde`), the most common type. Vaisala has not published the
            format: it is taken from the descriptions of the rs1729/RS and bazjo/RS41_Decoding
            projects (facts only, no code). Thirty channels of 200 kHz cover the band; in each,
            the averaged spectrum is searched once a second and every signal gets a tracker. The
            known header gives frequency, timing and deviation, and each bit is decided on the
            I/Q from the best of 32 waveforms five bits long. RS(255,231) with the least certain
            bytes as erasures; a frame counts only if the checksums of all its blocks pass.
            Position, velocity, time, battery, temperature, humidity, pressure, burst, XDATA.
            Two frames received off the air, published by rs1729/RS, read correctly: checksums,
            Reed-Solomon (two bytes put right), and a position and time that fit another frame
            of the same flight.
            Measured on generated signals (AWGN, any frequency, bit rate ±100 ppm), SNR in
            3 kHz, by modulation index: 0.6: 81 % of frames at 8 dB, all at 9; 0.8: 47 % at
            7 dB, 99 % at 8; 1.0: 41 % at 9 dB, 96 % at 10. No wrong frame, and none in
            40 minutes of noise or 20 of carriers and other FSK.
            *Open:* no real signal has been through the demodulator, so the deviation (taken as
            any index from 0.55 to 1.05) is unconfirmed; humidity and pressure follow the
            published formulas but have not been checked against a real sonde; the newer
            firmware's position block (0x82) is known from one source only.
      - [ ] Other types: Graw DFM-09/17, Meteomodem M10/M20, Intermet iMet-4, Lockheed LMS6.
- [ ] **UAT 978**: 2.083 MS/s minimum; ADS-B messages into the aircraft tracker; FIS-B
      products (METAR, TAF, NEXRAD) listed; NEXRAD as a map layer later.

**Done when:** one 10 MS/s stream runs RDS for every FM station in view, or UAT plus ACARS
plus AIS on separate streams, without dropped blocks on the development machine.

### V4: satellites

- [ ] Orbit prediction (SGP4 with TLEs from CelesTrak, cached; user position in Settings),
      a pass list, and per-channel Doppler correction that follows the predicted pass.
- [ ] Scheduler: record or decode a channel during a pass (shares the WEFAX schedule's
      machinery).
- [ ] **Meteor-M LRPT**: QPSK/OQPSK with Costas loop, CCSDS chain, MSU-MR channels assembled
      into images (RGB composites), into the gallery.
- [ ] **Cubesats**: modes from the SatNOGS database for a curated list; AX.25 1k2/9k6 frames
      and FUNcube telemetry first; raw frames shown, known telemetry formats decoded.
      Optional: upload frames to SatNOGS (opt-in).
- [ ] **Orbcomm**: SDPSK downlink, packet framing, satellite ephemeris messages.

**Done when:** a Meteor pass captured with a V-dipole gives a full-colour image, and a
cubesat beacon decodes with Doppler followed automatically.

### V5: ISM telemetry

- [ ] Pulse analyser: shows widths, gaps and a guessed coding for any OOK/FSK burst, so an
      unknown sensor can be studied (and its recording added to the corpus).
- [ ] Curated sensor set: a handful of the most common weather-station and thermometer
      families (Fine Offset/Ecowitt, LaCrosse, Acurite, Oregon Scientific v2/v3) and the
      common TPMS families. Each from its published or reverse-engineered description and
      on-air recordings, not from rtl_433's code.
- [ ] **Wireless M-Bus**: T1, C1 and S1 modes, 3-of-6 and Manchester coding, link layer,
      manufacturer and meter ID, clear application payloads (OMS); encrypted ones as headers.
- [ ] **LoRa**: CSS demodulator (SF7–12, BW 125/250/500 kHz), header, Hamming and
      whitening, CRC; then LoRa APRS (433.775 MHz) through the APRS parser and onto the APRS
      page, and Meshtastic's default public channel (its key is published).

**Done when:** at home, the weather station, the car's tyres, the water meter and the local
LoRa APRS digipeater all show up, labelled.

### V6: digital voice metadata, trunking, DAB and the rest

- [x] **DMR** (mode `dmr`, project `FlexDecoder.Modes.Dmr`, December 2026), from ETSI
      TS 102 361-1 V2.7.1, -2 V2.5.1, -3 V1.3.1 and -4 V1.12.1 (free from etsi.org, read from
      the texts). The frequency database's `dmr` entries (none bundled: users bookmark their
      repeaters and control channels) as auto channels behind "DMR (land mobile radio)" in
      Settings, **off by default** (radio IDs, aliases, positions and messages are personal
      data; results stay local); ±7 kHz at 24 kHz. *Modem:* ±6.5 kHz channel filter, FM
      discriminator, root raised cosine matched filter (roll-off 0.2, fractional samples per
      symbol), normalised correlation against the BS, MS, TS1 and TS2 SYNCs (a data SYNC is the
      voice SYNC negated), threshold 0.86 to acquire and 0.7 near the slot clock; a SYNC is
      only used once its 48 bits read with ≤6 errors at the levels it gives (least squares
      gain and offset from its ±3 symbols, which also takes out a tuning error), so a false
      one neither starts nor moves the clock. Bursts are then taken every 30 ms with the
      12-symbol CACH before them. *Layer 2:* slot from the CACH TC bit (Hamming 7,4) or the
      direct mode SYNC; slot type Golay (20,8); BPTC (196,96); voice LC header and terminator
      with Reed-Solomon (12,9) and their masks; EMB QR (16,7,6); embedded LC over bursts B–E
      (Hamming 16,11,4, column parity, 5-bit checksum); CACH short LC (Hamming 17,12,3, CRC-8);
      CSBKs, MBCs (header and last-block CRCs), data headers, rate ½, ¾ (8-state trellis,
      Viterbi on soft symbols) and 1 blocks, confirmed blocks' CRC-9, the message CRC-32, UDT
      appended blocks with their CRC-CCITT, USBD. *Per call:* slot, colour code, source,
      destination, group/private, emergency, priority, broadcast, OVCM, privacy (from service
      options, a PI header or the EMB PI bit), duration, how it ended, late entry, talker alias
      (7-bit, ISO 8859-1, UTF-8, UTF-16BE) and GPS LC. *Data:* defined short data in every DD
      format of table 9.50, UDT text formats (BCD, ISO 7- and 8-bit, NMEA, UTF-16BE), IPv4/UDP
      with text messages on UDP 5016 read as UTF-16, status/precoded values. Voice bursts are
      never decoded (AMBE+2 is proprietary and not included) and nothing encrypted is attacked.
      *Tier III trunking* (TS 102 361-4): `FlexDecoder.Core.Trunking.TrunkTracker` keeps
      systems, talkgroups, recent calls and the traffic channels in use for any protocol
      (`ITrunkingMode`; P25 and NXDN can feed it later); the DMR interpreter feeds it the
      system from C_ALOHA, C_BCAST and C_SYS_Parms (model, network, site), grants PV, TV, BTV,
      PD, TD and the duplex ones (LPCN, slot, emergency, target, source), absolute grants
      (LPCN 4095 with a CG_AP block) and C_BCAST channel frequency announcements (BC_AP), and
      P_CLEAR from a traffic channel. With "Follow DMR Tier III traffic channels" (on when DMR
      is on), the dmr mode adds each granted traffic channel whose frequency is known to its
      auto channels until P_CLEAR or 3 s without a grant or traffic, and calls heard there are
      filed under the grant's system and talkgroup. LCN to frequency is configured in radios,
      not broadcast, so Settings has a channel plan ("LPCN = MHz") for systems that send
      neither absolute grants nor announcements. The **Trunking** page lists systems,
      talkgroups, recent calls and all DMR calls and data. *Sensitivity* (AWGN, C/N in
      12.5 kHz, 300 Hz tuning error, 10 trials of a six-superframe group call and a short text
      on the other slot): 4 dB call found, IDs right 20 %, text 0 %; 6 dB IDs 100 %, text 40 %;
      8 dB text 90 %; 10 dB and up 100 %. A call at 11 dB C/N 1.2 kHz off tune decodes. Through
      `fdscan --mode dmr` on a generated 7.6 s, 192 kHz recording at 453.125 MHz: a repeater
      on 453.075 (group call 7.4 s with priority, alias "Base 12", and a short text on the
      other slot), a control channel on 453.100 (Aloha, system Small network 12 site 2 from
      both Aloha and short LC, an absolute grant of LPCN 5 = 453.175 MHz) and the traffic
      channel 453.175 (the granted call, 3.8 s, alias "Unit 4", attributed to Small-12, then
      P_CLEAR), all as generated. *Tested only on generated signals*, made by this project's
      own encoder from the same reading of the standard: nothing has been heard on the air,
      so a misreading shared by encoder and decoder would not show. Following a traffic channel is tested as far as the mode offering it to the engine as an auto channel (unit tests) and fdscan decoding it beside the control channel; the app opening and closing it on a live stream has not been watched. *Not confirmed from the
      ETSI texts* (decided from the text where it is ambiguous, to check on real signals):
      the CRC-32's octet order (octets taken in swapped pairs, CRC sent least significant
      octet first); the MBC last-block CRC (taken over every block after the header, no
      mask) and the UDT appended-data CRC (no mask); the order of the 17 short LC bits in each
      CACH; the 7-bit defined-data format (read as one character per octet); the SITE field
      (shown as coded, not +1); the TMS header before a UDP 5016 text (skipped by finding where
      UTF-16 text starts); CSBK opcode 56 (BS_Dwn_Act in part 2, TD_GRANT_MI in part 4: told
      apart by its octets 2–3). *Left out:* voice (AMBE+2), decryption of anything, the
      multi-item grants (55, 56), C_MOVE, Ahoy/ack contents beyond addresses, manufacturer
      feature sets (FID ≠ 0: Motorola, Hytera and others are named only), and **Motorola
      Capacity Plus, Linked Capacity Plus and Connect Plus**, and Hytera XPT, whose channel
      signalling is proprietary and unpublished. *Open:* hear it on the air (a local repeater
      and a Tier III control channel); register frequencies only once a control channel is
      confirmed; a probe-based "is this DMR" for the signal identifier.
- [ ] **ATSC 3.0 (NextGen TV) signalling** (mode `atsc3`, project `FlexDecoder.Modes.Atsc3`,
      December 2026), from ATSC A/321, A/322, A/330 and A/331 (2026 editions), with MMTP's
      layouts from ARIB STD-B60. 6 MHz TV channels bookmarked as ATSC 3.0, in a stream of at
      least 6.912 MS/s (HackRF, bladeRF, SDRplay, SoapySDR or a recording). Built, on synthetic
      signals only: *stage 1*, the bootstrap (version, emergency Wake-up Field, bandwidth,
      preamble structure); *stage 2*, the preamble, L1-Basic and L1-Detail (subframes and
      PLPs); *stage 3*, the PLPs that carry signalling, down to Baseband Packets, ALP, IPv4/UDP
      and the LLS tables (SLT channel list, SystemTime, AEAT alerts); *stage 4*, service
      signalling over ROUTE and MMTP (USBD, S-TSID, MPD, HELD, MMT package tables). Protected
      (A3SA/DRM) services are reported as protected and never decrypted; no media are read.
      *Measured* (whole channel decoder, SNR across the sampled band): bootstrap from about
      −7 dB, L1-Basic from −8 dB (mode 1) to 10 dB (mode 5), all of both Services' signalling
      from 8 dB in a 16QAM 8/15 PLP and 14 dB in a 64QAM 10/15 one. Tested against its own
      encoder only, so a misreading shared by encoder and decoder would not show: **not yet
      tried on a real transmission**. *Not done:* MIMO, channel bonding, the enhanced LDM
      layer, tone reservation subframes, hybrid time interleaving across subframes, ROHC-U,
      the RRT and on-screen message tables, MMTP headers other than version 0; the README has
      the full list. *Open:* hear it on the air, or from a recording of a real channel.
- [ ] 4-FSK/C4FM framing for P25 Phase 1 (NAC, TGID, unit IDs, trunking control channel,
      through the same `TrunkTracker`), NXDN (likewise), YSF (header, callsigns, GPS) and
      dPMR (D-STAR is in V2). No voice is decoded; encrypted calls are flagged.
- [ ] TETRA: MCCH/BSCH/BNCH broadcast (MCC, MNC, cell, neighbour list) and SDS in clear;
      MPT1327 control-channel messages.
- [ ] DAB/DAB+: OFDM sync, FIC (ensemble and service list), DLS text and MOT slideshow
      into the gallery. The user's Rust DAB/ETI repositories are a reference for the
      structures.
- [ ] EOT/HOT railway telemetry, VOR radial and ident.

**Done when:** each mode matches a reference decoder on recordings; nothing here is needed
for the app to be useful, so this phase follows demand.

## 1–6 GHz (L, S and C band)

| # | Protocol | Frequency | Signal | Reuse | Spec | Phase |
|---|---|---|---|---|---|---|
| 1 | **ADS-B and Mode S** (DF17/18 extended squitter, DF4/5/20/21 surveillance and Comm-B, DF11 all-call; Mode A/C) | 1090 MHz | 1 Mbit/s PPM, 2 MS/s minimum | aircraft tracker (ICAO address joins HFDL, VDL2 and VHF ACARS), map | ICAO Annex 10 Vol. IV; "The 1090 Megahertz Riddle" (J. Sun, open access); DO-260B paid | S1 |
| 3 | **DME / TACAN** ground-station idents (and pulse-pair rate) | 962–1213 MHz | Gaussian pulse pairs; ident as 1350 Hz Morse every ~30 s | CW decoder, PPM detector | ICAO Annex 10 Vol. I | S1 |
| 4 | **Inmarsat Aero** (classic, P and R channels: ACARS, ADS-C, CPDLC) | 1545–1555 MHz | 600/1200 bit/s A-BPSK, 10.5 kbit/s A-QPSK | ACARS parsers, aircraft tracker | ARINC 741 (paid); public descriptions; the user's DecAero as a structural reference | S2 |
| 5 | **Inmarsat-C EGC**: SafetyNET (maritime safety information, like NAVTEX worldwide) and FleetNET in clear | 1537–1545 MHz (NCS common channels) | 1200 sym/s BPSK, convolutional code, interleaving | NAVTEX page model | public descriptions; IMO SafetyNET manual (free) | S2 |
| 6 | **Iridium**: ring alert (satellite and beam positions), broadcast, pager, and ACARS over Iridium; no voice | 1616–1626.5 MHz | 25 ksym/s DE-QPSK bursts, 10 MHz wide band | ACARS parsers, polyphase filter bank (V3) | reverse engineered (public conference papers) | S2 |
| 7 | **GOES HRIT / EMWIN** (full-disk images, text products) and **GOES DCS** (data collection platforms) | 1694.1 MHz; around 1680 MHz | 927 ksym/s BPSK, CCSDS, LRIT files; DCS 300/1200 bit/s | CCSDS chain (V4), image gallery | NOAA HRIT/EMWIN and DCS specifications (free) | S3 |
| 8 | **GK-2A LRIT** | 1692.14 MHz | 128 kbit/s BPSK, CCSDS | as #7 | KMA LRIT specification; encrypted files skipped (to check) | S3 |
| 9 | **AHRPT/HRPT** from Metop, FY-3, Meteor-M (with a tracking dish) | 1700–1707 MHz | 2.33–3.5 Mbit/s, CCSDS | orbit prediction (V4) | EUMETSAT AHRPT spec (free) | S3 |
| 10 | **Drone Remote ID** over Bluetooth LE (legacy and long range) and Wi-Fi beacon | 2402–2480 MHz | BLE GFSK 1 Mbit/s; 802.11b 1 Mbit/s DSSS beacon | map | ASTM F3411 (paid), EN 4709-002; Open Drone ID documentation (Apache-2.0) | S4 |
| 11 | **GNSS signal monitor**: GPS L1 C/A and Galileo E1 satellites in view, C/N0, navigation message (time, UTC offset, almanac), position, and a jamming/spoofing indicator | 1575.42 MHz | DSSS BPSK / BOC, 2+ MS/s | time-code layer | IS-GPS-200, Galileo OS SIS ICD (free) | S5 |
| 12 | **LTE cell information and public warnings** (PCI, MCC/MNC from MIB/SIB1; ETWS/CMAS/EU-Alert texts from SIB10–12); no user traffic | 700–2700 MHz bands | OFDM 1.4–20 MHz | — | 3GPP TS 36.211/36.331 (free) | S5 |

### S1: aircraft at 1090 MHz and the rest of L-band aviation

- [ ] PPM burst detector and Mode S decoder: CRC-24 with one- and two-bit correction,
      address/parity for DF0/4/5/16/20/21 against known addresses, CPR position (global and
      local), velocity, identification, emergency/squawk, Comm-B (BDS 1,0 / 2,0 / 4,0 / 5,0 /
      6,0 inferred, as Sun's book describes). Into the aircraft tracker by ICAO address, so
      one aircraft heard on HFDL, VDL2, ACARS and ADS-B is one entry.
- [ ] NIC/NACp per aircraft collected into a GNSS-interference layer on the map.
- [ ] DME/TACAN ident on the PPM detector and CW decoder; DME stations in the frequency
      database with positions.

**Done when:** an RTL-SDR at 2.4 MS/s on 1090 MHz matches a reference decoder's aircraft
count and positions on the same recording, and runs beside an ACARS stream.

### S2: L-band satellites

- [ ] L-band front end: carrier search over ±10 kHz, burst and continuous BPSK/QPSK,
      Doppler tracking for LEO (Iridium).
- [ ] Inmarsat Aero P-channel (600/1200) then R and T channels and 10.5k; ACARS through the
      existing parser and reassembler; aircraft by ICAO address.
- [ ] Inmarsat-C EGC: frame sync, descrambler, Viterbi, packet assembly; SafetyNET
      messages on a page alongside NAVTEX (same message model).
- [ ] Iridium: burst detection over 10 MHz on the filter bank, ring alert and broadcast
      frames (satellite positions on the map), pager and ACARS messages.

**Done when:** a patch antenna and LNA show Inmarsat SafetyNET and Aero ACARS, and Iridium
ring alerts, each matching a reference decoder on a recording.

### S3: weather satellites at 1.7 GHz

- [ ] HRIT/EMWIN and GK-2A LRIT: BPSK with Costas loop at ~1 MS/s, the V4 CCSDS chain,
      LRIT file assembly, images and text products into the gallery.
- [ ] GOES DCS: platform messages (address, time, data in hex and known formats).
- [ ] AHRPT/HRPT once orbit prediction and a tracking-dish workflow exist (V4).

### S4: 2.4 GHz broadcasts with a public purpose

- [ ] BLE advertising receiver on one channel at a time (37/38/39 in turn); Remote ID
      messages (basic ID, location, operator location, system) on the map with tracks.
      Other BLE advertisers are counted, not listed (privacy).
- [ ] Wi-Fi Remote ID beacons on an 802.11b DSSS receiver; other Wi-Fi frames are not
      shown.

### S5: later, on demand

- [ ] GNSS signal monitor (acquisition, tracking, navigation message, fix).
- [ ] LTE cell information and public-warning texts.

## Identify only, not decoded

In every band, FlexDecoder shows what these are but does not decode them:

- **TransportScope's**: DVB-T/T2, DVB-S/S2/S2X, ATSC 1.0, ISDB-T, DVB-NIP (see above), and
  ATSC 3.0 beyond its signalling (V6).
- **Proprietary or unpublished**: PACTOR-II/IV, VARA, CLOVER, Codan Chirp, 4G ALE,
  CIS-12 and other Russian military modems, DJI OcuSync/DroneID, Starlink, Thuraya,
  Globalstar.
- **Encrypted or private**: encrypted P25/DMR/TETRA payloads, military VLF, Link-11 data,
  Link 16 (969–1206 MHz, frequency-hopping and encrypted), GSM/UMTS user traffic, DECT
  voice, Wi-Fi and Bluetooth traffic other than the public broadcasts above.
- **Voice codecs that are licensed**: AMBE, IMBE, xHE-AAC audio (DRM, DAB+).
- **Signals with nothing to read**: radars (weather at 5.6 GHz, air surveillance, ocean
  CODAR, ionosonde chirps: shown with PRF, sweep rate and repetition), Loran-C/Chayka,
  SSR interrogations (1030 MHz), analogue TV and FPV video, wireless microphones.
- **Never decoded**: key fobs, garage doors, rolling-code and other remote-control signals.

## Out of range (above 6 GHz)

QO-100 direct (10.489 GHz; through an LNB its narrowband transponder lands near 739 MHz,
where the HF amateur decoders and a 400 Bd BPSK beacon decoder apply, and its wideband
DVB-S2 transponder is TransportScope's), Ku/Ka-band satellite TV and data, X-band weather
satellites, 24 GHz and up radar.

## Overall order

Across bands, the next steps in order of value for effort:

1. **S1** ADS-B: the most active signal there is, an RTL-SDR receives it, and it completes
   the aircraft tracker.
2. **H1** (CW, CCIR 493 selcall, HF time codes, weather reports) and **L1** (time codes,
   NDB, FST4W): small, open-spec, mostly reuse.
3. **V2**, then **V3** (the filter bank unlocks RDS, UAT, Iridium and multi-channel
   ACARS).
4. **S2** L-band satellites and **H2** (DRM, serial-tone modems, ARDOP).
5. **V4** satellites with **S3** weather satellites (shared CCSDS and orbit code).
6. **V5**, **S4**, **L2**, **H3**, **V6**, **S5** as demand shows.

## Risks

- **CPU.** C# DSP at 2–10 MS/s with dozens of channels is the main risk. Do the filter
  bank in V3 before any decoder that assumes it, and use `System.Numerics.Vector`/SIMD in
  the hot loops; measure on the development machine each phase.
- **Specs that are not public** (ARINC 618, RTCA DO-282, TIA-102, FLEX, MDC-1200, LoRa,
  ISM sensors): build from public descriptions and recordings, write down every assumption
  as the PACTOR work does, and keep GPL decoders to comparison only.
- **Legality and privacy.** Pages, land-mobile metadata, TETRA SDS and meter data can be
  personal, and some countries forbid passing on what was received. Everything stays local
  by default; every feed to an outside service is opt-in, and none is offered for pages,
  trunking or meter data. Nothing encrypted is ever attacked.
- **Region.** Many frequencies differ by region (ACARS, NWR, pagers, 433 vs 915 MHz ISM,
  UAT is US only): tag each new regional channel with its regions in the frequency
  database (the region setting is in place since V1).
- **Test data.** Record each mode at VHF/UHF as soon as its phase starts; keep small golden
  SigMF clips in the test projects.
- **Above 1 GHz**: L-band satellites need an antenna and LNA most users do not have, and
  some (HRIT, AHRPT) a dish; design every S-phase mode to be tested from recordings and
  ship recordings with the tests.
- **Below 300 kHz**: man-made noise dominates; decoders must work at low SNR with long
  integration, and the receivers' low-frequency performance varies a lot (an RTL-SDR in
  direct sampling is poor there).
- **Boundary with TransportScope**: when a new mode turns out to carry an MPEG transport
  stream, BBFrames or GSE, it moves to the identify-only list rather than growing a second
  stream analyser here. ATSC 3.0 stops at its signalling for the same reason.
