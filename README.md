# FlexDecoder

A Windows desktop app that receives HF signals from a **FlexRadio** (or an Airspy HF+,
SDRplay RSP, OpenHPSDR radio, RTL-SDR, HackRF, bladeRF, KiwiSDR, SpyServer, any SoapySDR radio or a sound card), identifies them and
decodes them. One receiver feeds many decoders at once: HFDL, ALE, RTTY, NAVTEX, DSC and
WEFAX run side by side on every channel a panadapter covers. A signal identifier names
unknown signals and confirms its guess by trying the matching decoder.  This app has a long way to go to be complete.
Count this as a prerelease.

The app only receives. It never transmits and sends the radio no transmit, tuner or ATU
commands.

## What it decodes

| Mode | What you get |
|---|---|
| **HFDL** | Aircraft messages (ACARS, ADS-C, CPDLC, MIAM), aircraft on a map, ground stations |
| **ALE 2G** | Calls, soundings and link-quality reports |
| **SELCAL** | Aviation selective calls on HF voice channels: the four-tone code of every call ("AB-CD", 16-tone and SELCAL 32), with pulse timing, tuning offset and SNR; a repeated call within 30 s is marked. The SELCAL page lists every call and the voice channels to watch (published USB dial frequencies, e.g. 8831 kHz), decoded whenever a stream covers them |
| **RTTY** | Text; speed (45.45–100 Bd), shift and polarity found automatically |
| **NAVTEX** | Maritime safety messages on 490, 518 and 4209.5 kHz, with repeats hidden |
| **SITOR-B** | Coast-station, weather and press broadcasts as text; 170/200/400 Hz shift and polarity found automatically, each transmission saved as text |
| **PACTOR-I** | Listen mode on ARQ links (both stations, told apart by their place in the 1.25 s cycle) and FEC broadcasts: 100 and 200 Bd, Huffman or ASCII text as lines per station, calls (callsign of the station called), end-of-contact packets, control signals CS1–CS4 and repeats; memory ARQ sums a repeated packet with its earlier copy when neither passes its CRC alone. Add a channel on the frequency between the tones. PACTOR-II and -IV are proprietary and unpublished: the identifier names them, nothing decodes them |
| **PACTOR-III (monitor)** | Link monitor, not a decoder: the speed level (1–6, from the tones in use and DBPSK/DQPSK), repeat requests and short or long cycle from the published packet headers, the other station's control signals, packet count and frequency offset, summed up per link. The data itself cannot be read (its code, interleaver and compression are unpublished). Add a channel on the signal's centre (1500 Hz audio) |
| **DSC** | GMDSS calls on the six HF/MF DSC channels, and VHF DSC on channel 70 (156.525 MHz, 1200 Bd FSK on FM, with ATIS identities from inland waterways); distress positions on the map, optional alert sound |
| **WEFAX** | Weather charts, shown as they arrive and saved as PNG; start/stop tones, phasing and slant handled automatically |
| **STANAG 4285** | NATO serial-tone modem (75–3600 bps): data rate and interleaver found automatically, messages between start and end of message shown as text when they are text, otherwise as their size (most traffic is encrypted) |
| **MIL-STD-188-110A** | US serial-tone modem (75–4800 bps): rate and interleaver read from each preamble and shown at once, then the message up to its end of message, as text or as its size |
| **3G ALE (STANAG 4538)** | Third-generation ALE: link set-up (every call, handshake, scanning call and broadcast with its station addresses, call type and channel), traffic management (link request, confirm and terminate with traffic type), HDL acknowledgements, and LDL data packets (64-byte) with their acknowledgements |
| **ACARS (VHF)** | Plain-old ACARS on 131.550 MHz and the regional channels (2400 bit/s MSK on AM): every block whose check passes, with multi-block messages joined, ARINC 622 (ADS-C, CPDLC) and MIAM contents decoded as for HFDL and VDL2, and aircraft on the map (filed with the same aircraft heard on HFDL or VDL2 when the registration matches). Switched in Settings |
| **POCSAG (pagers)** | Pagers (ITU-R M.584): 512, 1200 and 2400 bit/s, either frequency sense, found automatically. Every page with its capcode, function (A–D) and numeric, alphanumeric or tone-only text, up to two bit errors per codeword corrected, and repeats within 10 minutes hidden. Channels from the frequency list (DAPNET on 439.9875 MHz everywhere, and public paging networks in Europe and Australia in their region). Off by default in Settings: pages are often personal, and some countries forbid listening to them |
| **DMR (land mobile)** | DMR, ETSI TS 102 361 (4FSK at 4800 symbols/s on 12.5 kHz FM channels, two TDMA slots): repeater (BS) and radio (MS) bursts and both direct mode slots; one line per call with slot, colour code, source and destination ID, group or private, emergency, priority, broadcast and privacy (encrypted) flags, duration, talker alias and GPS position from the embedded LC; short data text (defined data in ISO 8859, UTF-8/16/32), UDT text and IP text messages (UDP 5016) with their CRCs checked; CSBKs and MBCs by name; the system identity from the CACH short LC. **Tier III trunking**: C_ALOHA, C_BCAST and grants are read from a control channel, and with "Follow traffic channels" on, each granted traffic channel the stream covers is decoded for the call's duration and the call filed under its system and talkgroup on the **Trunking** page (systems, talkgroups, recent calls, all DMR activity). A traffic channel's frequency comes from an absolute grant or a channel announcement when the system sends them, otherwise from the channel plan in Settings. Voice is never decoded (AMBE+2 is proprietary and not included) and nothing encrypted is ever decrypted. Motorola Capacity Plus and Connect Plus are left out: their channel signalling is not published. Tested only on generated signals so far. Channels are the DMR bookmarks in the frequency list; off by default in Settings, results stay on this computer |
| **NOAA Weather Radio SAME** | Alert headers on the seven NOAA Weather Radio channels, 162.400–162.550 MHz (47 CFR 11.31, 520.83 bit/s AFSK on FM): every warning, watch, statement and test with its event in words, originator, areas (state and county), when it was issued and until when it is valid, voted over its three copies; and the end of message. On by default in Settings |
| **D-STAR** | Amateur digital voice (JARL D-STAR, 4800 bit/s GMSK on 2 m and 70 cm): each transmission with its callsign and suffix, who it calls, its route (direct, through a repeater, or through a gateway), urgent and other flags, the 20-character text message and GPS or D-PRS position, and how long it lasted. A transmission joined after its start still gets its callsign from the header repeated in slow data. No voice: AMBE is proprietary. Repeaters differ from town to town, so none are listed: bookmark a repeater or simplex frequency with the mode `dstar` and it is decoded whenever a stream covers it (switch in Settings) |
| **AIS (ships)** | The maritime Automatic Identification System on 161.975 and 162.025 MHz (9600 bit/s GMSK, ITU-R M.1371): every message whose checksum passes, read out for all 27 message types: class A and B positions with speed, course, heading and navigational status, names, call signs, IMO numbers, ship types, sizes, destinations and ETAs, base stations with their UTC time, aids to navigation, SAR aircraft, safety texts, and AIS-SART, MOB and EPIRB-AIS alerts; binary messages are named by their application (DAC/FI). Each message also comes as the NMEA `!AIVDM` sentence other AIS software reads. Ships, base stations and aids to navigation are drawn on the map (ships pointing along their heading, with their track; alerts in red). Both channels are decoded whenever a VHF stream covers them, switched in Settings |
| **406 MHz beacons** | Cospas-Sarsat distress beacons, first generation (C/S T.001, 400 bit/s): EPIRBs on ships, ELTs in aircraft (including distress tracking) and personal locator beacons, on any frequency from 406.015 to 406.079 MHz. Each burst with the beacon's 15-digit hex ID, country, MMSI, call sign, aircraft address or serial number, position, and whether it is a distress alert, a self-test, a test or a cancellation. Positions on the map; a sound when an alert is first heard (Settings). Second-generation beacons (C/S T.018) are not decoded. Tested on generated signals and on published messages, not yet on signals off the air |
| **RS41 radiosondes** | Weather balloons' Vaisala RS41 radiosondes, 400 to 406 MHz (4800 bit/s GFSK): every one in the band a stream covers is found and followed, whatever its frequency. Position, altitude, vertical speed, drift and battery from each frame, temperature, humidity and (RS41-SGP) pressure once its calibration has come in (up to 51 s), the balloon's burst, and data of attached instruments. Position and track on the map; a line in the message list every 10 s. Of the military RS41-SGM only the serial number, since the rest is encrypted; other makes are not decoded. Its format is known from the amateur radiosonde community's work. Tested on generated signals and on two published frames received off the air, not yet on a real signal; humidity and pressure have not been checked against a real sonde. Needs 240 kHz or more to search; the mode "RS41 radiosonde (one frequency)" takes a narrower stream or recording |
| **APRS / AX.25 (VHF)** | Packet radio on 2 m FM (1200 bit/s Bell 202 AFSK), e.g. 144.390 MHz in North America: every AX.25 frame whose checksum passes, shown as from, to and digipeater path, with the APRS content read out: positions (plain, compressed and Mic-E, with course, speed, altitude and symbol), weather, objects and items, messages, acks and bulletins, status and telemetry. The APRS page lists every station, object and item heard and the messages and bulletins (repeats counted, acks and rejects shown on the message they answer); those with a position are drawn on the map, with the tracks of those that move. Every APRS frequency in the frequency list (144.390 MHz in North America, 144.800 MHz in Europe and the others) is decoded whenever a stream covers it, switched in Settings; the stream must be a VHF one (an Airspy HF+ on its VHF range, an SDRplay, RTL-SDR, HackRF, bladeRF or SoapySDR radio, or a recording) |
| **FT8 and FT4** | Amateur weak-signal modes: every signal in the 3 kHz above a USB dial frequency, in 15 s and 7.5 s UTC slots |
| **WSPR** | Amateur propagation beacons: callsign, locator and power, every even UTC minute |
| **PSK31/63/125** | Amateur keyboard modes, BPSK and QPSK: every trace in the 3 kHz above a USB dial frequency, decoded at once |
| **CW (Morse)** | Every Morse signal within 2 kHz of a channel, read at once, each at its own speed (8 to 50 words per minute, by keyer or by hand), with frequency, speed, SNR and the sender's callsign after DE. The amateur QRP calling and NCDXF/IARU beacon frequencies are decoded whenever a stream covers them (switch in Settings); bookmark others with the mode `cw`. Tested only on generated signals so far |
| **VDL Mode 2** | VHF aviation data link (136.700–136.975 MHz, D8PSK): AVLC frames, with ACARS messages decoded |
| **ATSC 3.0 (NextGen TV)** | All four stages work on synthetic signals, for services delivered by ROUTE and by MMTP. **Stage 1, bootstrap (ATSC A/321):** on each 6 MHz TV channel bookmarked as ATSC 3.0, every frame's bootstrap is found and read: bootstrap version (0.0 is ATSC 3.0; 0.0–0.7 and 1.0–1.7 are told apart), the emergency alert Wake-up Field (A/331 Annex G.2; a change is reported at once), the window the next frame starts in, system bandwidth, post-bootstrap sample rate and the preamble structure from A/322 Table H.1.1 (FFT size, guard interval, preamble pilot spacing and L1-Basic FEC mode with its constellation and cells), with frequency offset, SNR and measured frame period; an unchanged bootstrap is listed once a minute. Reads every bootstrap down to about −7 dB SNR in the channel on synthetic signals. **Stage 2, preamble and L1 signalling (A/322 §6.5, §7.2.5, §7.3, §8.1, §9.2, §9.3):** after each ATSC 3.0 bootstrap the preamble symbols are demodulated (8K, 16K and 32K, every Table H.1.1 structure, carrier reduction, preamble and continual pilots, frequency de-interleaving, channel estimate from the pilots) and L1-Basic and L1-Detail are decoded (all seven FEC modes each: QPSK and the 16/64/256 non-uniform constellations, LDPC 16K rates 3/15 and 6/15 with shortening, repetition and puncturing, BCH, CRC-32, L1-Detail segmentation and its block interleaver). Reported: preamble symbols, frame length, number of subframes, LLS flag, PAPR, time resolution, L1-Detail size and mode, broadcast stream ID, the bootstrap's TAI transmit time, channel bonding, and for each subframe (FFT, guard interval, pilot pattern and boost, symbols, carrier reduction, frequency interleaver, MISO/MIMO) and PLP (modulation, code rate, FEC type, layer and LDM level, cell range, time interleaver, subslicing, LLS); an unchanged L1 is listed once a minute. Measured through the whole channel decoder at 6.912 MS/s (SNR across the sampled band, 30 frames per step): L1-Basic mode 1 is read from −8 dB, mode 3 from 0 dB, mode 4 from 6 dB, mode 5 from 10 dB; L1-Detail mode 1 from −6 dB, mode 2 from 2 dB, mode 4 from 10–12 dB, mode 5 from 14–16 dB. Not done in stage 2: tone reservation in preamble symbols after the first (reported as not supported), L1-Detail additional parity (ignored; not needed to decode), MIMO preambles. **Stage 3, PLPs carrying LLS (A/322 §5–§8, A/330, A/331 §6):** after each L1-Detail that marks a PLP as carrying LLS, the frame's subframes are demodulated as they arrive (8K, 16K and 32K, all guard intervals and the 16 scattered pilot patterns with their boosts, continual and edge pilots, subframe boundary symbols with their null cells, carrier reduction, frequency de-interleaving; channel estimate interpolated in time and frequency from the scattered and continual pilots, common phase error and noise tracked from the continual pilots), the PLP's cells are gathered (non-dispersed and dispersed/subsliced PLPs, several subframes, cells continuing from the preamble's last symbol) and decoded: convolutional time de-interleaving (all depths, across frames when they follow on), hybrid time de-interleaving within a subframe (cell de-interleaver, twisted block de-interleaver, several TI blocks), the no-TI case, max-log demapping of QPSK and all the non-uniform constellations (16 to 4096, every rate), bit de-interleaving (parity, group-wise, Type A and B blocks), LDPC 16K and 64K at all 12 rates (layered normalised min-sum), BCH, CRC-32 or no outer code, and Baseband Packet descrambling. Then: Baseband Packet headers (A/322 §5.2), ALP packets (A/330: single, segmented and concatenated, sub-stream IDs, signalling and TS packets with null and header deletion undone), IPv4/UDP with checksums, and the LLS tables on 224.0.23.60:4937 (A/331 §6): the SLT (broadcast stream IDs; each service's channel number, short name, category, hidden and protected flags and where its service signalling is sent), the SystemTime fragment and AEAT emergency alerts (issuer, type, priority, category, wake-up, times, event code and description, locations, text, live media), inside a SignedMultiTable too (its signature is not checked). Each LLS table found is reported as a message (an unchanged one once a minute) and raised as `LlsDecoded`. To keep up in real time only the first 16 FEC Blocks of each LLS PLP in each subframe are decoded (LLS tables repeat and sit near the start), and a subframe is passed over after three failed blocks in a row. Measured on a flat channel (8K SP4_2, SNR across the sampled band, every FEC Block of two frames clean): QPSK 4/15 and 7/15 from 4 dB (set by L1-Detail), 16QAM 8/15 from 8 dB, 64QAM 10/15 from 14 dB, 256QAM 11/15 from 20 dB, about 2–3 dB short of the A/322 AWGN figures; also tested through multipath (three paths over 90 samples) and a residual frequency offset. Not done in stage 3: tone reservation subframes, MIMO, channel bonding, the enhanced LDM layer, hybrid time interleaving across subframes, and reserved values (each reported as not decoded), ROHC-U compressed IP, the RRT and on-screen message tables. **Stage 4, service layer signalling (A/331 §7.1, §7.2, Annex A, Annex C; A/330 §7.1.1; ARIB STD-B60 for MMTP):** the Link Mapping Table in each LLS PLP says which PLP carries each Service's SLS session; that PLP is demodulated and decoded too (under the same decoding limits), its UDP datagrams to the SLS session read as ROUTE packets (LCT header, EXT_TOL and EXT_FTI transfer lengths, start offsets) on TSI 0, delivery objects put back together, and each SLS package opened: the TOI says what it holds and its version, gzip is undone, the multipart/related container (also inside multipart/signed, whose signature is not checked) is split and its MBMS metadata envelope read. Reported per Service, once a minute unless its package version changes, and raised as `SlsDecoded`: the USBD (names by language, active or not, broadcast and broadband delivery patterns), the S-TSID (ROUTE sessions and LCT channels: TSI, component type, representation, language, real time or files, bandwidth, repair flow), the MPD (each component: video, audio or captions, codec, resolution, frame rate, sampling rate, bit rate, language, role) and the HELD (broadcaster applications and their entry pages and packages); APD and DWD are noted. For Services delivered by MMTP, signalling messages (MMTP packets of type 0x02, version 0 header) to the Service's SLS session are put back together from their fragments and read: MPT messages, alone or in PA messages, give the MMT package and its assets (type, asset id, packet_id and where they are sent), and mmt_atsc3_message()s carry the USBD (names, MMT package, components with their type, role and protected flag), MPD, HELD and the rest; signed_mmt_message()s are opened and their signature not checked. These are reported per Service the same way when anything changes, and raised as `MmtSlsDecoded`; MPU (media) packets are never opened. MMTP's layouts are in ISO/IEC 23008-1, which is not freely available; they were taken from ARIB STD-B60, which restates them, and cross-checked with A/331. A component the MPD marks with ContentProtection or the MMTP USBD marks protected, a Service whose MMTP signalling sends a security properties descriptor, or a Service the SLT marks protected, is reported as protected (A3SA/DRM) and never decrypted; no media are read at all. Measured with the SLS of a ROUTE and an MMTP Service in their own PLP: all of both from 8 dB with that PLP at 16QAM 8/15, from 14 dB at 64QAM 10/15. Not done in stage 4: MMTP headers other than version 0 (reported as not read), MP tables whose assets set asset_clock_relation_flag (B60 does not give the fields that follow), MPI, HRBM and AL-FEC messages, the binary descriptors of mmt_atsc3_message() (video and audio stream properties, caption asset, staggercast: noted only), the RSAT, the content of DWD and APD, ROUTE repair flows and AL-FEC, file repair, and any media. Protected (A3SA/DRM) services are listed as protected and never decrypted. Needs a stream of at least 6.912 MS/s covering the channel (HackRF, bladeRF, SDRplay, SoapySDR or a recording; not an RTL-SDR), and about half a CPU core per channel for stages 1 and 2; demodulating the subframes of frames with LLS adds about half a core more, and decoding the FEC Blocks of the LLS and SLS PLPs is held, between them, to 40% of the subframes' time on air. Built from the standards and tested against its own encoder only: **not yet tried on a real transmission** |

The **Signal Identifier** also names these types, without decoding them: SITOR-A, PACTOR-II/IV,
MIL-STD-188-110B (its new modes), DRM and SSB voice.

More amateur digital modes (SSTV, Olivia and others) and 3G ALE's HDL data bursts (BW2) are
planned: see [docs/ROADMAP.md](docs/ROADMAP.md).

## Requirements

- Windows 10 or 11.
- The [.NET 10 SDK](https://dotnet.microsoft.com/download) to build it.
- A FlexRadio 6000 or 8000 series radio with **SmartSDR** running, or a recording
  (SigMF or `.cf32`) to play instead. Developed on a FLEX-8400.
- Or an SDR on USB, started from the Receiver page:
  - **Airspy HF+** (Discovery, Dual Port, Ranger): put `airspyhf.dll` and `libusb-1.0.dll`
    (from the airspyhf releases on GitHub, or the SDR# folder) next to `FlexDecoder.exe` or on
    the PATH. Tunes up to 31 MHz (HF) and 60–260 MHz (VHF): give a VHF centre frequency for
    APRS, AIS, VHF DSC, VHF ACARS, VDL2 or NOAA Weather Radio (not POCSAG,
    406 MHz beacons or radiosondes, which are above 260 MHz).
  - **SDRplay RSP** (RSP1, RSP1A, RSP1B, RSP2, RSPduo, RSPdx): install the SDRplay API,
    version 3, from sdrplay.com.
  - **RTL-SDR** dongles: `rtlsdr.dll` and `libusb-1.0.dll` (the RTL-SDR Blog's release for
    a V3 or V4, osmocom's, or the SDR# folder) next to `FlexDecoder.exe` or on the PATH, and
    the WinUSB driver installed for the dongle with Zadig. HF mode "auto" uses direct sampling
    below 24 MHz on a V3; a V4 tunes HF itself with the RTL-SDR Blog library. Crystal
    correction (ppm) and bias-T on the Receiver page.
  - **HackRF One** and **HackRF Pro**: `hackrf.dll` with `libusb-1.0.dll` (PothosSDR and
    radioconda include them, and FlexDecoder looks in their folders), or next to
    `FlexDecoder.exe` or on the PATH. 2 to 10 MS/s, 8-bit samples. A One
    tunes 1 MHz to 6 GHz; its DC spike is filtered out, but keep wanted signals off the exact
    centre. A Pro tunes 100 kHz to 7.1 GHz (specified to 6 GHz), has no DC spike and sets its
    own baseband filter. Great Scott Gadgets require libhackrf and firmware 2026.01.1 or later
    for a Pro (PothosSDR's copy is older). It runs in its HackRF One-compatible mode, so
    its 16-bit and 4-bit sample modes are not used. Both look alike on USB, so look for devices
    on the Receiver page to tell which is which. LNA, VGA and RF amp gain on the Receiver page
    (a Pro's LNA has three steps: 0, 16 and 32 dB). Support for the Pro has been built from
    Great Scott Gadgets' documentation and libhackrf source, and not yet tried on a real Pro.
  - **bladeRF** (2.0 micro, or x40/x115): install Nuand's bladeRF package (`bladeRF.dll`,
    `libusb-1.0.dll`, `pthreadVC2.dll` and the FPGA image), or use PothosSDR or radioconda.
    A bladeRF 2.0 tunes from 47 MHz and a bladeRF 1 from 300 MHz, so they suit VHF modes such
    as APRS; a bladeRF 1 with the XB-200 transverter tunes HF (tick XB-200).
  - None of these drivers ships with FlexDecoder.
- Or an **OpenHPSDR** radio on the network (Hermes-Lite 2, Hermes, ANAN, or a Red Pitaya
  running HPSDR firmware), with Protocol 1 or Protocol 2 firmware (found from the radio's
  reply): nothing to install. Look for radios (or type the address), give up to four
  frequencies, and each becomes its own receiver and stream: 48–384 kHz on Protocol 1, up to
  1536 kHz on Protocol 2 (current ANAN firmware). Gain is the LNA on a Hermes-Lite 2 and the
  attenuator on the others.
- Or a **KiwiSDR** on the network (your own or a public one): nothing to install. One
  channel of about 12 kHz, so one or two decoders per connection.
- Or a **SpyServer** on the network (an Airspy HF+, Airspy R2/Mini or RTL-SDR shared by its
  owner; public ones are listed at airspy.com/directory): nothing to install. Type host:port or
  paste an sdr:// link. Up to the device's full rate as the owner allows (384 kHz on a public
  HF+ is common), so many decoders run from one connection. The first client controls the
  receiver; later ones tune within its span.
- Or any radio with a **SoapySDR** module (LimeSDR, PlutoSDR, Airspy R2 …): install
  SoapySDR and the module, for example with PothosSDR or radioconda. For HF on an RTL-SDR V3,
  give the setting `direct_samp=2`.
- Or a **sound card**: any receiver's audio output (in USB) or the I/Q of a sound-card SDR
  such as a SoftRock. Nothing to install. The sample rate is the one set in Windows' Sound
  settings (96 or 192 kHz for I/Q, if the card offers it). To let the app tune the radio and
  follow its dial, run Hamlib's `rigctld` for it (e.g. `rigctld -m 3073 -r COM5`; the model
  number comes from `rigctl -l`) and give its address (`localhost:4532`) as CAT. A radio using
  Kenwood commands (Kenwood, Elecraft, FlexRadio CAT ports, QRP Labs …) needs no rigctld:
  pick "Kenwood serial", its COM port and the speed set in its menu. An Icom radio needs no
  rigctld either: pick "Icom CI-V", its COM port, the speed and its CI-V address. Without CAT,
  tune by hand and press Set with the new frequency.
- An **Icom IC-9700** works as a sound-card receiver with "Icom CI-V" CAT. Not yet tried with a
  real radio: this is built from Icom's CI-V reference guide and manual and tested against a
  stand-in radio. What works and what does not:
  - It has **no I/Q output** (unlike the IC-7610 and IC-705), so it is not an SDR source here.
    Its USB audio codec carries the demodulated receive audio. Pick it as the recording device,
    with "Audio, left" (try "Audio, both" if the left channel is silent). The sample rate is whatever Windows reports. Icom's documents do not
    give the rate, or which channel carries the SUB band's audio.
  - The decoders that work from USB audio run from it with the radio in USB (or USB-D), for
    example FT8, WSPR, PSK and RTTY on 2 m, 70 cm and 23 cm.
  - FM modes do not decode from it. The radio's FM audio is already demodulated, but APRS/AX.25
    (and the FM decoders on the VHF branch: AIS, VHF DSC, VHF ACARS, POCSAG, SAME) demodulate
    FM from I/Q themselves. Use an SDR for those.
  - The menu's USB AF/IF Output > Output Select = IF (a 12 kHz IF) is not supported: leave it
    on AF, the default.
  - CAT is on the first of the radio's two USB COM ports (USB (A)). CI-V Address defaults to
    A2h. CI-V USB Baud Rate defaults to Auto, so any speed in the list should work. That item
    and CI-V USB Echo Back apply only with CI-V USB Port at "Unlink from [REMOTE]" (the default).
  - The app reads and sets the frequency and reads the mode (USB, PKTUSB, FM …) of the band
    selected on the radio, and follows dial changes. Select MAIN to decode the main receiver.
    CI-V has no command that reads the SUB band without selecting it, so the SUB receiver is
    not followed. The app never switches bands for you.
  - It is receive-only. The client can send only five CI-V commands: frequency read (03),
    mode read (04), frequency set (05), ID read (19 00) and data-mode read (1A 06). Transmit
    (1C 00), CW (17), voice TX (28) and every setting command are refused before reaching
    the port. RTS and DTR are held low, because USB SEND and keying can be assigned to them.
  - CI-V Transceive (on by default) and CI-V USB Echo Back are handled either way.
  - Untested: satellite mode, and setting a frequency on the band the SUB receiver is using.
    The radio may refuse either, and the app then says so.

## Build and run

```powershell
dotnet build FlexDecoder.slnx -c Release
```

```powershell
dotnet run --project src/FlexDecoder -c Release
```

```powershell
dotnet test FlexDecoder.slnx -c Release
```

A full test run takes several minutes, mostly in the identifier and WEFAX tests. To run only
the sensitivity sweeps, which print the tables in the roadmap:

```powershell
dotnet test FlexDecoder.slnx -c Release --filter Category=Sweep
```

## Getting started with a FlexRadio

FlexDecoder works beside SmartSDR, the way FlexRadio's DAX program does: SmartSDR opens the
panadapters, and FlexDecoder takes their I/Q.

1. In SmartSDR, open a panadapter and assign it a **DAX IQ** channel (1–4).
2. Start FlexDecoder. On the **Receiver** page, pick the radio, connect, and start that
   DAX IQ channel (24, 48, 96 or 192 kHz).
3. Every decoder that is switched on adds its known channels inside the panadapter, shown as
   "(auto)" on the **Channels** page. Move the panadapter and the channels follow it.
4. Decoded messages appear on the **Messages** page and on each mode's own page.

To decode a single slice instead of a whole panadapter, start a **DAX audio** channel
(1–8, 24 kHz).

**Windows Firewall:** the radio's streams arrive over UDP, and Windows drops them for any
program without an inbound rule. Allow FlexDecoder.exe when Windows asks, or add the rule
yourself.

Only SmartSDR can create a panadapter. FlexDecoder can retune one that is already open,
which the scanner and the WEFAX schedule use, but only when you ask it to.

## Pages

| Page | Use |
|---|---|
| Receiver | Find and connect to the radio, start DAX IQ / DAX audio streams, record and play I/Q |
| Spectrum | Spectrum and waterfall for each stream, with channel and frequency markers; drag a band or click a signal and press **Identify** |
| Spectrum Analyzer | Calibrated dBFS traces of a stream (live, average, max and min hold) on a graticule with reference level and dB/div, a chosen FFT size (RBW); markers with peak and next-peak search and a delta marker; noise floor (dBFS/bin and dBFS/Hz); drag a band for its power and 99% occupied bandwidth |
| Channels | Every decoder channel: mode, frequency, SNR, decodes; add your own |
| Messages | Every decoded message in one list, filtered by mode, frequency or text, with full detail |
| Map | Aircraft, ships, APRS stations, DSC distress positions, 406 MHz beacons, radiosondes with their tracks, and ground stations |
| HFDL stations | Ground stations and their current frequencies |
| NAVTEX, SITOR-B, DSC, WEFAX, ALE | Each mode's own view (SITOR-B: live text and finished transmissions; WEFAX: live chart, gallery and schedule) |
| Signal Identifier | Ranked guesses with the reasons for each; trial decodes; automatic decoding of confirmed signals; scanner and timed watch; activity by hour |
| Master Log | Every signal heard, decoded or identified, with first and last time heard |
| Frequencies | The frequency database: listed, learned and bookmarked frequencies and what was heard on them |
| Signal Simulator | A band of synthetic signals through simulated HF fading, played as a stream, for trying the decoders and the identifier without a radio |
| Settings | Theme, receiver location, region (Americas, Europe/Africa/Middle East, Asia-Pacific or all; automatic from the Windows country), automatic channels on/off for each mode, message retention, data and log folders |

## Command line

| Option | Effect |
|---|---|
| `--play <file.sigmf-meta>` | Play a recording (SigMF, or an older `.cf32`) as a stream (repeatable) |
| `--daxiq <1-4>` | Start this DAX IQ channel on the last radio used (repeatable) |
| `--daxaudio <1-8>` | Start this DAX audio channel on the last radio used (repeatable) |
| `--page <name>` | Open this page first: `receiver`, `spectrum`, `analyzer`, `channels`, `messages`, `map`, `stations`, `navtex`, `sitorb`, `dsc`, `wefax`, `ale`, `selcal`, `identifier`, `log`, `frequencies`, `simulator` or `settings` |

```powershell
dotnet run --project src/FlexDecoder -c Release -- --daxiq 1 --page messages
```

## Where files are kept

Everything is in `%APPDATA%\FlexDecoder`:

| File | Contents |
|---|---|
| `settings.json` | Settings, including the WEFAX schedule (it ships empty: enter the station's current broadcast times) |
| `messages.db` | Decoded messages (SQLite), kept for 30 days by default; export to CSV or JSON from the Messages page |
| `masterlog.db` | The master log and learned frequencies |
| `activity.jsonl` | The identifier's activity log |
| `SitorB\` | SITOR-B transmissions as text, one file each |
| `Images\` | WEFAX charts as PNG, with station, frequency and time inside |
| `logs\` | Application logs |

## Recordings (SigMF)

I/Q recordings are written as [SigMF](https://github.com/sigmf/SigMF), the open standard
for them: `<name>.sigmf-data` holds the samples (raw little-endian float32 I/Q) and
`<name>.sigmf-meta` says what they are (rate, frequency, start time, receiver). They open
in SigDigger, inspectrum, Universal Radio Hacker, GNU Radio and SDRangel. Recordings go to
`%APPDATA%\FlexDecoder\recordings` unless the Receiver page names another folder.

- **Playing:** the Receiver page and `--play` take either file of a SigMF recording, from
  FlexDecoder or another program, in `cf32_le`, `ci16_le`, `ci8` or `cu8`. A recording
  that retunes partway through plays up to its first retune. Older FlexDecoder recordings
  (`.cf32` with a `.json` beside it) still play.
- **Identifier captures:** **Save capture** on the Signal Identifier page keeps the selected
  signal's capture as SigMF, with an annotation for every signal found on it. Each
  annotation holds the band the signal takes and its type as the label (shown on the
  waterfall in SigDigger and inspectrum). FlexDecoder's own fields add the confidence, the
  trial decode, the top candidates and the measured features. **Save every capture** does
  this for each search, which builds a labelled corpus. **Identify a recording…** runs the
  identifier over the first minute of a recording.

If HFDL Client is installed, the Master Log page can bring in its decode history. HFDL
Client's files are only read, never changed.

## Tools

`tools/FdScan` runs the decoders over a recording, the same way the app does:

```powershell
dotnet run --project tools/FdScan -c Release -- <recording.sigmf-meta> 518 --mode navtex
```

FdScan reads cf32 recordings: FlexDecoder's own, or another program's SigMF in `cf32_le`. Modes: `hfdl`, `ale`, `navtex`, `sitorb`, `dsc`, `rtty`, `pactor`, `pactor3`, `selcal`, `wefax`, `aprs`, `beacon406`, `rs41`, `rs41-channel`, `atsc3`, `carrier`. Channels are given in kHz,
separated by commas (for `atsc3`, the TV channel's centre, e.g. `557000`, in a recording of at least 6.912 MS/s). `fdscan sensitivity` measures the HFDL decoder over simulated HF
channels; run `fdscan --help` for every option.

## Project layout

| Folder | Contents |
|---|---|
| `src/FlexDecoder` | The WPF app (WPF UI Fluent theme, CommunityToolkit.Mvvm, Mapsui) |
| `src/FlexDecoder.Signal` | FlexRadio discovery and API, DAX IQ (VITA-49) and DAX audio, Airspy HF+, SDRplay RSP, RTL-SDR, HackRF and bladeRF over their own drivers, OpenHPSDR radios over Protocol 1 and 2 (UDP), KiwiSDR over its WebSocket protocol, SpyServer over its TCP protocol, SoapySDR radios over its C API, sound cards over WASAPI (NAudio) with CAT control through Hamlib rigctld, or Kenwood commands or Icom CI-V on a serial port, I/Q files and recorder |
| `src/FlexDecoder.Dsp` | Filters, FFT, channel extraction, FSK and FM demodulators, HF channel simulator |
| `src/FlexDecoder.Engine` | Channel host: runs each channel's decoder on its own queue |
| `src/FlexDecoder.Identify` | Signal detector, feature measurements, signature database, classifier, trial decodes |
| `src/FlexDecoder.Modes.*` | One project per mode family: Hfdl, Acars, Ale, Fsk (RTTY, NAVTEX, DSC, SAME), Pactor (PACTOR-I, PACTOR-III monitor), Wefax, Aprs (AX.25 packet and APRS), Tones (SELCAL, carrier test), Paging (POCSAG), Beacon406 (406 MHz distress beacons), Radiosonde (Vaisala RS41), DStar (D-STAR), Dmr (DMR and Tier III trunking), Atsc3 (ATSC 3.0 bootstrap, preamble and L1 signalling, PLP demodulation and FEC, ALP and LLS, ROUTE and MMTP service layer signalling) |
| `src/FlexDecoder.Simulation` | Synthetic signals for the simulator and tests |
| `src/FlexDecoder.Storage` | SQLite message store, master log, frequency directory |
| `src/FlexDecoder.Core` | Message model, mode plug-in interface, frequency database, settings, trunked-system tracker (`Trunking/`, shared by every protocol that follows control channels) |
| `tests/` | One test project per source project, with recorded test signals |

Every mode is a plug-in (`IDecoderMode`): adding a mode means writing its decoder, not
touching the receiver. See [docs/ROADMAP.md](docs/ROADMAP.md) for the design and the plan.

## Status

Version 0.2.0, in active development. Most decoders have been verified against synthetic
signals through simulated HF fading. HFDL and DSC have also decoded on the air. The on-air
comparisons against reference decoders, and a labelled set of real recordings for the
identifier, are still to do.

The frequency lists bundled with the app were compiled by hand and should be checked
against current published lists.

## A note on the law

Receiving utility signals is legal in most countries, but some restrict passing on the
content of messages that are not broadcast to the public. Check the rules where you live
before you share what you decode.

## License

MIT: see [LICENSE](LICENSE). Code from GPL projects (fldigi, WSJT-X, dumphfdl, dumpvdl2) is not
copied into FlexDecoder. They are used to compare results, and as references for some protocol
facts: the RS-ID mode codes (fldigi), the VDL2 header code's parity checks (dumpvdl2), and the HFDL
system table's layout and stations (dumphfdl).

## Acknowledgements

The HFDL, ACARS and ALE code started in the HFDL Client project. ADS-C, CPDLC and MIAM decoding
follows [libacars](https://github.com/szpajder/libacars) (MIT), and the FT8/FT4 tables come from
[ft8_lib](https://github.com/kgoba/ft8_lib) (MIT); see
[THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).
