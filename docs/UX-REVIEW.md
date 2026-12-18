# FlexDecoder UX review (2026-12-11)

This review is about how the app behaves for the person using it, not about code style. It was done by reading the code only. Nothing was run, and no source was changed. Line numbers refer to the working tree on 2026-12-11, including other sessions' uncommitted edits to `AppSettings.cs`, `AleViewModel.cs` and `AlePage.xaml`.

Findings are ranked from most to least visible to the user. **H** = High, **M** = Medium, **L** = Low. The findings marked ✔ were checked a second time against the source.

## Summary

The basics are sound:

- Every mode page has an empty state.
- Decoder events reach the UI through the dispatcher.
- Every list has a size cap.
- Settings save atomically on each change.
- The new VDL2 toggle works live: turning it on or off adds or drops the 136.700–136.975 MHz channels on a running stream, with no restart.

The main problems are these:

1. **Failures that look like success, or like nothing at all.**
   - Receiver errors appear off-screen.
   - A channel that failed to start shows "No stream".
   - A stalled DAX IQ stream still shows "Running".
   - Settings that can't be saved fail silently.
2. **Weak signals get no explanation.** The APRS page, the identifier and the waterfall never say "heard but failed CRC" or "7 dB, 10 dB needed".
3. **Lists rebuild on a timer**, so the user loses scroll position, selection and typed edits.
4. **Some work freezes the UI.** Identifier detection, export, the WEFAX gallery at startup, and settings writes while a slider is dragged.
5. **Recordings are locked while they are being written**, which is the FdScan problem.

---

## High

### 1. Receiver page: Start appears to do nothing, because errors and new streams are off-screen ✔
**Fixed** in 4459943: errors show in an InfoBar pinned above the scrolling page, a progress bar shows while a stream starts, the Streams list is at the top, a new stream's card is scrolled into view, and a FlexRadio or playback stream that comes up faulted now reports why.

`src/FlexDecoder/Views/Pages/ReceiverPage.xaml:601-607` (the `Error` text and the Streams list); FlexRadio Start at `:83`.
- **What the user sees:** after Start, the button greys out. There is no spinner, no message and no new stream card in view, because the error and the stream list are at the bottom of a long scrolling page, below about ten device sections.
- **Fix:**
  - Show errors in an InfoBar next to the button that was pressed, or move the error text and the stream list above the device sections.
  - Show a ProgressRing while `IsBusy` is true.

### 2. FdScan, in-app playback and the identifier can't open a recording that is still being written ✔
**Fixed** in 364aa2d.

- **Writer:** `src/FlexDecoder.Signal/Recording/IqRecorder.cs:22` opens the file with `FileAccess.Write, FileShare.Read`.
- **Readers:** they open with `File.OpenRead`, or with `FileShare.Read`. That share mode refuses a file that another handle is writing to, so the open fails with "being used by another process". The readers are:
  - `tools/FdScan/Program.cs:91` and `:194`
  - `tools/FdScan/PlugInScan.cs:96`
  - `src/FlexDecoder.Signal/Recording/IqFileSource.cs:80`
  - `src/FlexDecoder.Identify/CaptureRecording.cs:103`
- **Fix:**
  - Open with `new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete)` in all five readers. The writer can stay as it is, or add `| FileShare.Delete`.
  - The writer has a 1 MiB buffer, so a reader trails the live signal by up to about 0.7 s at 192 kHz. A periodic `Flush()` brings live scanning closer to real time.
  - FdScan should stop at the last whole sample frame, because the file may end partway through one.

### 3. A channel that fails to start is shown as "No stream" ✔
**Fixed** in 690a164: the stream host keeps each channel it could not start and why; the channel shows "Failed: <reason>" with the stream's name (full text on hover), and is tried again on the next retune or channel change.

`src/FlexDecoder.Engine/StreamDecoderHost.cs:276-283` catches the exception from `new ChannelRunner(...)` and only logs it. The exception says, for example, that the channel is outside the stream, that the passband doesn't fit, or that `CreateDecoder` threw. The runner is never added, so `DecoderEngine.GetChannelStatuses` (`DecoderEngine.cs:183-186`) reports `NotCovered`, and `ChannelsViewModel.cs:31` shows that as "No stream".
- **What the user sees:** a stream is clearly running over the frequency, yet the channel says "No stream" and never decodes.
- **Fix:** record the error for each channel ID in the host and show "Failed: <message>".

### 4. A stalled DAX IQ stream keeps showing "Running" and its old rate and level
**Fixed** in 8b94a08: after 3 s without samples the stream card shows "Running, no data", the time of the last block, the likely cause for that kind of source, a measured rate of 0 and no level. It recovers by itself when data returns.

`src/FlexDecoder.Signal/SignalSourceBase.cs:126-133`: the measured rate and level are updated only in `Publish`. `FlexDaxIqSource.WarnIfNoDataAsync` (`FlexDaxIqSource.cs:407-430`) checks only once, 10 s after start.
- **What the user sees:** the stream stops delivering, for example because the pan was closed in SmartSDR or DAX IQ was reassigned. The card still shows "Running · measured 192.0 kHz" with the last dBFS reading, and the decoders go quiet with no explanation.
- **Fix:** add a watchdog. When no block has arrived for 3 s or more, show "No data since hh:mm:ss UTC" and set the measured rate to zero.

### 5. A weak signal is visible but not decoded, and the app never says why ✔
This is the APRS case from today. The pieces that are missing:
- **APRS status** (**fixed** in 67e182b: the page now shows packets heard and decoded for each channel, and a weak-signal hint when most packets fail their checksum). `src/FlexDecoder/ViewModels/AprsViewModel.cs:404-406` shows only the frequency and the station and message counts. The decoder already counts frames that fail CRC (`src/FlexDecoder.Modes.Aprs/AprsDecoderMode.cs:86`, `Found = decoded + BadFrames`), but those numbers appear only on the Channels page.
  - Fix: add "N frames heard, M passed CRC" from `c.Stats`, as ALE does at `AleViewModel.cs:166`. If frames are heard but none pass, add a hint such as "signal too weak or distorted: check the antenna and gain".
- **Identifier.** `src/FlexDecoder.Identify/SignalDetector.cs:21` needs `minSnrDb = 10`, but the waterfall's auto floor (`WaterfallView.cs:141`) makes 5–8 dB bursts look obvious. The status says only "No signals found in 10 s of X" (`IdentifierViewModel.cs:334-336`).
  - Fix: report the best rejected peak, for example "strongest peak 7 dB over the noise, 10 dB needed", and suggest drag-selecting the signal or using a longer capture.
- **Spectrum page.** It has no level or SNR readout. `CursorText` (`SpectrumViewModel.cs:251-253`) shows only the frequency.
  - Fix: show dBFS and "x dB over the floor" at the cursor, and add a hover readout.
- **Other decoders.** The same "heard N, decoded M" line would help NAVTEX, SITOR-B, DSC and VDL2. For VDL2, "bursts detected / RS-failed / FCS-good" is the useful split.

### 6. Identify from the waterfall, and each scanner step, freeze the UI ✔
**Fixed** in b95df22: both Detect calls run on a worker thread, and saving a capture (Save capture, Save every capture) is written off the UI thread too.

`src/FlexDecoder/ViewModels/IdentifierViewModel.cs:461` and `:543` call `_identifier.Detect(capture)` on the UI thread, inside `RunAsync(async ct => …)`. Detect does an FFT average over 10–60 s of wideband I/Q. `SearchAsync` (`:345`) already uses `Task.Run`.
- **Fix:** `await Task.Run(() => _identifier.Detect(capture), ct)` at both places.

### 7. Lowering "Keep messages for" deletes history at once, without asking ✔
`src/FlexDecoder/ViewModels/SettingsViewModel.cs:195-205` calls `_messages.ApplyRetention()` from the setter, on the UI thread (`MessageService.cs:68-78`).
- **What the user sees:** changing 30 days to 1 deletes 29 days of messages immediately. A keyboard user arrowing through the ComboBox deletes at each step. The caption (`SettingsPage.xaml:160`) says messages are "deleted at startup and daily", so the user doesn't expect it.
- **Fix:** when the new value is shorter, ask first and show how many messages will go, or apply it at the next daily run. Run the delete off the UI thread.

**Fixed** in e40800b: changing the value only saves it. Below the card the page counts, off the UI thread, how many messages are older than the new limit, says they go at the next start or daily clean-up, and offers **Delete now**, which deletes off the UI thread and reports how many went. The caption says a shorter time takes effect at the next clean-up.

### 8. Settings that can't be loaded or saved fail silently, and a corrupt file resets everything
`src/FlexDecoder.Core/Settings/JsonSettingsService.cs`:
- `:40-44` and `:55-58`: if settings.json can't be read (locked, or access denied), nothing changed during that session is saved. Write failures are only logged.
  - What the user sees: they turn VDL2 off, restart, and it is on again.
- `:80-84`: a corrupt file, or an unknown enum value such as `"Theme": "Blue"`, is moved to `.bad` and every setting goes back to its default. That includes channels, bookmarks, receiver host and SDR setup, and no message is shown.
- **Fix:** show a non-modal warning (an InfoBar on the Settings page or on startup) that names the file and the `.bad` copy.

### 9. Typed edits on the Tracked Signals page vanish when a hearing arrives ✔
`src/FlexDecoder/ViewModels/TrackedSignalsViewModel.cs:200-213`. `Refresh()` runs `Tracks.Clear()` on every `tracker.Changed` (`:73`). The two-way `SelectedItem` binding then pushes null, and re-selecting reloads the editor from the store (`:177-183`).
- **What the user sees:** with Watch or Scan running, text typed into Name, Format or Rule disappears. The hearings list also jumps back to the top.
- **Fix:** update rows in place, and skip `LoadEditor` when the same ID is selected again. Show an "unsaved edits" marker.

### 10. APRS stations expire only while the Map page is open ✔
The only caller of `_aprs.Expire` is `src/FlexDecoder/Views/Pages/MapPage.xaml.cs:223`. That timer stops when the page unloads.
- **What the user sees:** the APRS page says "Stations not heard for three hours are dropped" (`AprsViewModel.cs:406`), yet stations from hours ago stay listed.
- **Fix:** call `Expire` from `AprsViewModel`'s own 1 s timer, or from a hosted service like `AircraftExpiryService`.

### 11. Master Log grids reset their scroll and selection every 3 s while anything is decoding
`src/FlexDecoder/ViewModels/MasterLogViewModel.cs:96-107`; `Replace` at `:214-221` clears the list and re-adds every row.
- **What the user sees:** during HFDL traffic, History jumps to the top and the selected rows are lost. The user can't scroll back or select rows to copy.
- **Fix:** skip the refresh when nothing has changed, and update rows in place. Pause auto-refresh while the user is scrolled away from the top.

---

## Medium

### Receiver, streams and channels
12. **A rate warning is cleared as soon as data arrives.**
    - Where: `FlexDaxIqSource.cs:226` sets "The radio refused a 192 kHz DAX IQ rate…", and `:617-620` clears every status on the first packet.
    - What the user sees: the warning flashes for milliseconds, so they never learn why fewer HFDL channels fit.
    - Fix: keep sticky warnings apart from the transient "waiting…" status.
13. **No automatic reconnect.**
    - Where: `FlexDaxIqSource.cs:200-206`. A radio reboot or network blip leaves the stream `Faulted` for good.
    - The main window has no status bar either (`MainWindow.xaml`), so the fault is visible only on the Receiver page.
    - Fix: retry with backoff, showing "Reconnecting… attempt n", and add a connection indicator to the main window footer.
14. **Stop can't cancel a connect that hangs.**
    - Where: `ReceiverService.StartStreamAsync` holds `_gate` across `StartAsync` (`ReceiverService.cs:291-317`), and Stop waits on the same gate (`:337`). `FlexApiClient.ConnectAsync` (`FlexApiClient.cs:49`) has no timeout.
    - What the user sees: with a wrong IP, Stop and every other Start are blocked for about 21 s.
    - Fix: a connect timeout of about 5 s, and a cancellation token for each start that Stop can cancel.
15. **"Searching…" shows forever.**
    - Where: `FlexDiscoveryListener.cs:75-79` only logs a failed bind on UDP 4992/4991, and `ReceiverPage.xaml:42` keeps showing "Searching…".
    - Fix: show the bind error. After about 10 s with nothing heard, add the hint "broadcasts may be blocked by a firewall or another subnet; type the radio's IP".
16. **Auto channels can't be discovered.**
    - Where: `DecoderEngine.cs:157-170`; `ChannelsPage.xaml:25` says so.
    - What the user sees: VDL2 (136.700–136.975 MHz), APRS (144.390 / 144.800 MHz), HFDL and the other auto channels appear only while a stream already covers them. Nothing tells the user where to put a stream.
    - Fix: list the enabled auto channels at all times, with a state such as "Needs a stream at 136.7–137.0 MHz".
17. **"No stream" doesn't say why.**
    - It doesn't distinguish "no stream running" from "stream X covers a–b MHz, which doesn't include this channel".
    - Fix: when streams exist, name the spans they cover.
18. **Frequency list changes don't reach most auto modes until restart.**
    - Where: only SITOR-B subscribes to `IFrequencyDatabase.Changed` (`SitorBDecoderMode.cs:52`). VDL2 (`Vdl2DecoderMode.cs:42-50`), APRS, WEFAX, PSK, FT8 and WSPR re-read the list only at startup or when their switch is toggled.
    - The VDL2 caption (`SettingsPage.xaml:137`) promises to decode "any VDL2 frequency you add".
    - Fix: subscribe each list-driven `IAutoChannelMode` to `Changed => ReloadChannels()`.
19. **Duplicate channels are accepted.**
    - Where: `DecoderEngine.AddChannel` (`DecoderEngine.cs:117-131`) and `ChannelsViewModel.Add`/`AddKnown` (`:117-148`).
    - What the user sees: adding the same mode and frequency twice decodes it twice, and every message appears twice.
    - Fix: refuse the duplicate, or re-enable the existing channel.
20. **"Decode selected" can add a channel with the wrong decoder.**
    - Where: `ChannelsViewModel.cs:138` falls back to whatever mode is selected. Learned "hfvoice" frequencies have no mode (`FrequencyLearningService.cs:95`).
    - What the user sees: a channel such as ALE on a voice frequency, which never decodes.
    - Fix: disable the command when the frequency has no installed mode.
21. **Running streams aren't restored after a restart.**
    - Where: `App.xaml.cs:126-146` restarts streams only from `--daxiq` / `--daxaudio`. The stream kind (IQ or audio) isn't saved either (`ReceiverViewModel.cs:74`).
    - Fix: save the running set and offer "Restart last streams".

### Pages and lists
22. **Frequencies page cost and reset.**
    - Where: the timer at `FrequenciesViewModel.cs:72-80` runs for the life of the app once the page has been opened. It rebuilds the whole directory (`:105`, `limit: int.MaxValue`) and the rows (`:160-164`) every 5 s.
    - What the user sees: scroll and selection reset, and CPU is spent while the page is hidden.
    - Fix: refresh only while the page is loaded, and update rows in place.
23. **WEFAX schedule jumps to the top every 5 s.**
    - Where: `WefaxViewModel.cs:339-343`, which rebuilds the list just to update "in N min".
    - Fix: raise `PropertyChanged` on `InText` instead.
24. **Numeric columns sort as text.** For example, "14100.0" sorts before "7000.0", and "1,234" before "999". Affected columns:
    - Messages kHz and SNR (`MessagesPage.xaml:51-52`)
    - Master Log Heard and kHz (`MasterLogPage.xaml:43,55,59`)
    - ALE kHz (`AlePage.xaml:65`)
    - SELCAL Offset and SNR (`SelcalPage.xaml:69-70`)
    
    Fix: add `SortMemberPath`, as `FrequenciesPage.xaml:35,41,42` already does.
25. **Message text can't be selected or copied.**
    - Where: NAVTEX (`NavtexPage.xaml:73`), DSC (`DscPage.xaml:62`), SITOR-B (`SitorBPage.xaml:76`) and APRS details (`AprsPage.xaml:90`) use a `TextBlock`.
    - Fix: use a borderless read-only TextBox, as `MessagesPage.xaml:70-72` does.
26. **Master Log export freezes the window.**
    - Where: `MasterLogViewModel.cs:285-286` fetches the full history and writes the file on the UI thread.
    - Fix: run it with `Task.Run` and show "Exporting…", as the import already does.
27. **WEFAX gallery slows startup.**
    - Where: `App.xaml.cs:75`, with `WefaxViewModel.cs:295-298` / `WefaxGalleryItem.Thumbnail:28`. Up to 200 PNGs are decoded on the UI thread before the main window appears.
    - Fix: load the gallery in the background.
28. **A WEFAX chart that fails to save gives no sign.**
    - Where: `WefaxDecoderMode.cs:234-237` returns null; `WefaxViewModel.cs:268` ignores it.
    - What the user sees: the title still reads "receiving…", and the chart never reaches the gallery.
    - Fix: show "ended, could not save to {folder}".
29. **SITOR-B "Receiving now" rows never clear.**
    - Where: `SitorBViewModel.cs:94` sets `LastUpdate`, but nothing reads it. Rows go only on `TransmissionEnded` (`:203-211`).
    - What the user sees: after the stream stops, entries still show as receiving.
    - Fix: drop rows with no new text for about 2 minutes, on the existing 2 s timer.
30. **The Messages empty state is wrong when a filter or "Clear view" hides everything.**
    - Where: `MessagesPage.xaml:58` always says "No messages. Add channels and start a stream."
    - Fix: choose the text from the state, as APRS does (`AprsViewModel.cs:244-246`).
31. **Messages auto-scroll pulls the user back** on every new row (`MessagesPage.xaml.cs:14-18`).
    - Fix: auto-scroll only while the view is already at the newest row.

### Spectrum, identifier, simulator
32. **The waterfall has no zoom.**
    - Where: `WaterfallView.cs:332-387`. At 192 kHz, one pixel is 80–160 Hz, so "Decode here" on PSK31 or CW lands off-frequency unless a known frequency is within 300 Hz (`SpectrumViewModel.cs:282`). The analyzer view already has wheel zoom.
    - Fix: add wheel zoom and pan, or snap a click to the nearest peak.
33. **Sliders write the settings file on every tick.**
    - Where: Floor and Range (`SpectrumViewModel.cs:104-117`); the analyzer Ref box saves on every keystroke (`SpectrumAnalyzerViewModel.cs:145`, `SpectrumAnalyzerPage.xaml:40`).
    - What the user sees: the slider stutters.
    - Fix: debounce the save by about 500 ms.
34. **Identify on an audio stream** navigates to the Identifier page just to show "needs an I/Q stream", and the waterfall stops.
    - Where: `SpectrumViewModel.cs:328-343`, `IdentifierViewModel.cs:437-447`.
    - Fix: disable the button, with a tooltip, for audio streams.
35. **Kept captures use a lot of memory.** Five 60 s captures at 192 kHz are about 460 MB (`IdentifierViewModel.cs:108-110`, `:633-645`).
    - Fix: cap the total bytes kept, or keep captures only when they are saved or selected.
36. **The analyzer markers can measure a hidden trace**, and Hold isn't shown on the plot (`SpectrumAnalyzerView.cs:329`, `SpectrumAnalyzerViewModel.cs:291`, `:102`).
    - Fix: turn the measured trace on automatically, and draw "HOLD" on the plot.

### Settings
37. **A null section in settings.json crashes startup.**
    - Where: `JsonSettingsService.Repaired()` (`:95-123`) fixes only Receiver, Ale, Hfdl, Navtex and Wefax, although its comment says it fixes every null section.
    - Example: `"Vdl2": null` throws a NullReferenceException in `settings?.Current.Vdl2.Enabled` while the engine is built.
    - Fix: apply `Fix()` to every section and list.
38. **New default ALE and SELCAL channels never reach existing users.**
    - Where: `AppSettings.cs:312` and `:348` (uncommitted). The AlePage caption advertises the new networks, but saved lists are kept as they are, and "Defaults" also wipes the user's own channels.
    - NAVTEX already merges new defaults (`JsonSettingsService.cs:114`).
    - Fix: merge new defaults once, using a settings schema version so channels the user removed don't come back.
39. **Location boxes accept only a decimal point.**
    - Where: `SettingsViewModel.cs:89-94`.
    - What the user sees: with a comma-decimal locale, "40,71" is rejected with a message that doesn't say why, and the typed text is replaced by the old value.
    - Fix: accept the current culture as well, keep the text when it is rejected, and say "use a decimal point".

---

## Low

### Receiver and streams
40. **Panadapter messages start in lowercase**, so the stream card shows a sentence fragment (`FlexDaxIqSource.cs:393`, `:403`, used at `:350`).
41. **A stream card doesn't show how many channels the stream decodes** (`StreamItemViewModel.cs`, `ReceiverPage.xaml:643-658`). A stream whose span holds no channel looks the same as a productive one.
    - Fix: add a row "Decoding: N channels (HFDL 3, …)".
42. **A recording stopped by a fault just says "Not recording"** (`ReceiverService.cs:470-478`). A self-stop on retune does keep "Stopped: <reason>".
    - Fix: keep the last stop reason and file name on the card.

### Pages and lists
43. **VDL2 has no page.**
    - Its frames go only to Messages and the Map.
    - A VDL2-only aircraft's Map card says "Ground station unknown" (`AircraftCardViewModel.cs:174-176`).
    - An aircraft first heard on HFDL keeps its HFDL ground-station line after it is heard on VHF (`AircraftTracker.cs:79`).
    - The Settings caption doesn't say where VDL2 results appear.
    - Fix: show "Last heard on VDL2 136.975 MHz" on the card, and name Messages and Map in the caption.
44. **WEFAX live view.** It switches to any newly started chart, even one started on noise (`WefaxViewModel.cs:220`, `:237`). Charts can't be zoomed (`WefaxPage.xaml:42-43`), and the gallery has no delete.
45. **Clear buttons cover data.** On ALE and SELCAL they sit over the grid's bottom-right corner (`AlePage.xaml:79`, `SelcalPage.xaml:79`).
46. **Status wording.**
    - "Switch NAVTEX in Settings." (`NavtexViewModel.cs:143`, and DSC `DscViewModel.cs:119`) should say "Switch … on".
    - The Messages status shows the raw mode ID (`MessagesViewModel.cs:178`).
    - Ground Stations reads "on 8927" with no unit and mixes two date formats (`GroundStationsViewModel.cs:46-48`).
    - The Settings DSC caption mentions ALE but not SELCAL (`SettingsPage.xaml:87`).
47. **SITOR-B "Saved text" does nothing when no folder is set** (`SitorBViewModel.cs:166-169`).
48. **Export differs from page to page.** Messages exports only the rows shown, at most 5000 (`MessagesViewModel.cs:258`). The per-mode pages have no export.
49. **View settings are lost on restart.** These aren't saved:
    - Messages: filter, search, auto-scroll
    - NAVTEX: hide repeats
    - APRS: show bulletins
    - Frequencies: Show
    - Analyzer: traces and zoom (`SpectrumAnalyzerViewModel.cs:84-98`)
    - Waterfall: selected stream
    - Simulator: band (`SimulatorViewModel.cs:142`)
    - Identifier: Watch interval
    
    The window position is saved only on a clean close (`MainWindow.xaml.cs:63-67`).
50. **The retention ComboBox shows blank** for a saved value that isn't in its fixed list, such as 14 (`SettingsViewModel.cs:61`). The location boxes commit only on LostFocus (`SettingsPage.xaml:36-37`).

### Spectrum, identifier, simulator
51. **Waterfall and spectrum line are offset by up to one column.**
    - Where: `WaterfallView.cs:256` uses `x*width/(len-1)`.
    - Fix: use `(x+0.5)*width/len`.
52. **The waterfall allocates on every frame.** A 1.2 MB copy plus a full `WritePixels`, and new brushes, pens and FormattedText at 15 fps (`WaterfallView.cs:124-133`, `:187-330`).
    - Fix: use a ring-buffer row index, and frozen brushes and pens.
53. **"N signals found" hides the fact that only the strongest 25 were identified** (`IdentifierViewModel.cs:347-354`).
54. **Simulator row statuses can land on the wrong rows** if the user adds or removes a row during rendering (`SimulatorViewModel.cs:324`, `:177-198`).
55. **Column names.**
    - The same score is called "Match" on one page (`IdentifierPage.xaml:101`) and "Fit" on another (`TrackedSignalsPage.xaml:187`). "Fit" also names the ✓/~/✗ column.
    - "SNR" has no "(dB)".
    - "Belief" has no tooltip.

---

## Accessibility

A1. **No `AutomationProperties` anywhere** under `Views/` (0 occurrences). A screen reader announces just "button" for these, even though they have tooltips:
- The Settings toggles (`SettingsPage.xaml:50-150`)
- The location boxes
- The icon-only buttons: `ChannelsPage.xaml:60`, `ReceiverPage.xaml:107/156/210/329/381/437/489/538/574`, `MapPage.xaml:117`
- Unlabelled combo boxes: Messages mode filter `:27`, Frequencies Show `:25`, WEFAX channel `:30`, Spectrum mode and stream

Fix: set `AutomationProperties.Name`, or bind it to the card header or tooltip text.

A2. **The Spectrum page needs a mouse** (M).
- `WaterfallView.cs:58` and `SpectrumAnalyzerView.cs:52` can take focus but have no `OnKeyDown`.
- "Decode here", "Identify", "Bookmark" and "Centre here" all depend on a cursor or selection set by mouse.
- Fix: arrow keys to move the cursor (Shift to extend the selection), +/− to zoom, or a kHz entry box next to the buttons.

A3. **No keyboard shortcuts or access keys** anywhere: no `KeyBinding`s, no `_` access keys.
- Fix: at least Ctrl+F for the filter boxes and Esc to close the Map details.

A4. **Running and idle channel markers differ only by colour**, and both are labelled "▶" (`SpectrumViewModel.cs:212-213`, `WaterfallView.cs:291-294`).
- Fix: use a different glyph or suffix for idle channels, such as "⏸" or "(idle)".

A5. **Some columns have empty headers**: `IdentifierPage.xaml:77,144`, `NavtexPage.xaml:45`, `SelcalPage.xaml:72`, `SitorBPage.xaml:45`.

A6. **Slider tooltips show raw doubles** with no unit (`SpectrumPage.xaml:30,32`).
- Fix: `StringFormat='{}{0:0} dB'`.

A7. **The Map aircraft list shows no keyboard focus**, because its item template is a bare `ContentPresenter` (`MapPage.xaml:158-166`).

A8. **The waterfall and analyzer colours are hard-coded** to a dark palette and ignore the light theme. The axis text is 10–11 px (`WaterfallView.cs:187-238`, `SpectrumAnalyzerView.cs:23-33`). Contrast is acceptable, at about 4.9:1.

---

## Units and times

Every list shows UTC, which is good. The format differs on almost every page:

| Page | Time | Frequency |
|---|---|---|
| Messages | yyyy-MM-dd HH:mm:ss | kHz `0.0##` (VDL2 shows 136975.0) |
| Master Log | yyyy-MM-dd HH:mm (lists) / …:ss (history) | kHz `0.0` / `0.000` |
| ALE, SELCAL | HH:mm:ss | kHz `0.###` |
| NAVTEX | MM-dd HH:mm | kHz `0.#` |
| SITOR-B | MM-dd HH:mm | kHz `0.0` |
| DSC | MM-dd HH:mm:ss | kHz `0.0` |
| APRS | HH:mm:ss (stations), MM-dd HH:mm:ss (messages) | MHz `0.000` |
| WEFAX | MM-dd HH:mm 'UTC' / HH:mm | kHz `0.0` |
| Identifier | HH:mm:ss | kHz `0.000` (activity log `0.0`) |
| Tracked signals, Frequencies | yyyy-MM-dd HH:mm | kHz `0.0` |
| Ground Stations | dd MMM HH:mm:ss or HH:mm:ss | kHz `0`, no unit |
| Channels | n/a | `#,0.0##` in the current culture (the only page with thousands separators) |
| Spectrum cursor | n/a | `N3` in the current culture |
| Settings captions | n/a | kHz for HF, MHz for APRS and VDL2 |

U1. **ALE, SELCAL, APRS stations and Identifier show the time without a date.** After 00:00 UTC, rows from two different days look alike.

U2. **The same frequency reads as 4209.5, 4209.500 or 4,209.5** depending on the page. VHF shows in kHz (136975) in the lists but in MHz in Settings. The Channels add box takes kHz only (`ChannelsViewModel.cs:213`).

Suggested fix: one shared formatter.
- Time: `MM-dd HH:mm:ss` in the lists, `yyyy-MM-dd HH:mm:ss` in logs and exports.
- Frequency: invariant kHz `0.0##` below 30 MHz, and MHz `0.000` above. Accept a "MHz" suffix in the input boxes.
