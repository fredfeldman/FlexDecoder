# FlexDecoder: Remote API plan

Let other programs use FlexDecoder: read what it decodes as it happens, search the history,
see and change the channel list, start and stop streams, and run the signal identifier. The
API is served by FlexDecoder itself (the WPF app), and later by a headless host for a shack
PC or a server with no screen.

## Goals

1. **Live decodes out.** Any program (a logger, a map, a dashboard, a bot, a feeder to an
   aggregator) can subscribe to the `DecodeEvent` stream with one connection and no polling.
2. **Control in.** Channels, streams, tuning and the identifier can be driven remotely, so a
   script or a second app can run FlexDecoder without its window.
3. **History.** The message store and the Master Log can be queried as the Messages and
   Master Log pages query them.
4. **Speak existing formats** where programs already expect one (WSJT-X UDP, dumphfdl /
   acarsdec JSON), so they work with no new code on their side.
5. **Safe by default.** Off until switched on, local machine only until opened to the
   network, a key for anything that changes state, and **nothing that transmits**.

## Non-goals

- No remote audio or I/Q streaming in v1 (a later phase may add a spectrum feed; raw I/Q is
  too much bandwidth for the value and is what the radio's own network protocols are for).
- No remote UI. Pages stay in WPF; the API is for programs.
- No TX, ATU or PTT commands, ever (same rule as the FlexRadio notes in the roadmap).
- No user accounts or multi-tenant rights. One API key level for reading, one for control.

## What exists today (and what has to move)

- Everything downstream already depends only on `DecodeEvent` (`DecodedMessage`,
  `DecoderStatus`, in `FlexDecoder.Core/Decoding/DecodeEvent.cs`). That is the API's event
  model almost as it stands.
- `DecoderEngine` (`FlexDecoder.Engine`) already exposes what control needs: `Modes`,
  `AddChannel`, `RemoveChannel`, `SetEnabled`, `GetChannelStatuses`, `EventReceived`,
  `ChannelsChanged`.
- `MessageStore` and `MasterLog` (`FlexDecoder.Storage`) have `Query` / `History` /
  `Frequencies` / `Types` methods that map one-to-one onto history endpoints.
- `ReceiverService` and `MessageService` live in the **WPF project** (`src/FlexDecoder/Services`)
  but use no WPF types. They must move to a library before a headless host can use them.
- WEFAX charts are not `DecodeEvent`s: `WefaxDecoderMode` raises `ImageStarted`,
  `LineReceived` and `ChartFinished` and saves PNGs under `Images`. The API needs an image
  event, or the mode has to publish one.
- The app already uses `Microsoft.Extensions.Hosting`, so Kestrel can be added as one more
  hosted service in the same host, with the same DI container and the same singletons.

## Architecture

```
src/
├─ FlexDecoder.Services     (new) ReceiverService, ReceiverStream, MessageService,
│                           FrequencyLearningService, AircraftExpiryService, AppPaths;
│                           plus AddFlexDecoderCore(services) that registers modes, engine,
│                           storage, identifier. Used by the WPF app and the headless host.
├─ FlexDecoder.Api          (new) ASP.NET Core minimal APIs + WebSocket/SSE hub + output
│                           adapters. Contracts (DTOs) in FlexDecoder.Api.Contracts.
├─ FlexDecoder.Api.Contracts (new, netstandard2.0 + net10.0) DTOs and the JSON schema, so
│                           .NET clients can reference it without the app.
├─ FlexDecoder.Server       (new, later) headless host: console app, also runs as a Windows
│                           service; same services, API only.
└─ FlexDecoder (WPF)        calls AddFlexDecoderCore + AddFlexDecoderApi; the API is off
                            unless switched on in Settings.
```

- **One process, one engine.** The API is a view on the same `DecoderEngine` and stores the
  UI uses. A channel added remotely appears on the Channels page and vice versa.
- **Kestrel in the WPF host.** `WebApplication` cannot share the generic host the app builds,
  so `FlexDecoder.Api` provides an `IHostedService` that builds its own small `WebApplication`
  whose services are forwarded from the app's container (the singletons are resolved from the
  app's `IServiceProvider`, never created twice).
- **Event fan-out.** An `EventHub` subscribes once to `DecoderEngine.EventReceived` (and to
  the WEFAX events) and writes each event to a bounded `Channel<T>` per client. A slow client
  loses its own oldest events and is told how many (`dropped` counter in a `gap` frame); it
  never slows a decoder thread. Same rule as the decoders' own bounded queues.
- **Threading.** Engine events arrive on decoder threads; the hub only serialises and
  enqueues. Control calls go straight to the engine and services, which already lock.

## Transports

| Transport | Use | Why |
|---|---|---|
| **HTTP + JSON (REST)** | Queries and control | Works from any language, curl, browsers |
| **WebSocket** `/api/v1/events` | Live events, two-way (subscribe / filter changes) | One connection, low latency, filters changed without reconnecting |
| **Server-Sent Events** `/api/v1/events/sse` | Live events, one-way | Trivial clients (`EventSource`, `curl -N`); proxies love it |
| **UDP / TCP JSON lines** (adapters) | Feeding existing tools | dumphfdl / acarsdec / acarshub style consumers |
| **WSJT-X UDP protocol** (adapter) | FT8 / FT4 / WSPR to loggers (GridTracker, JTAlert, N1MM) | They already speak it |

gRPC is **not** in v1: REST + WebSocket covers every language without code generation. It
can be added later on the same contracts if a client asks for it.

## API surface (v1)

All under `/api/v1`. JSON uses camelCase, times are ISO-8601 UTC, frequencies are Hz as
numbers (no kHz strings), mode IDs are the stable `IDecoderMode.Id` values.

### Info

- `GET /info`: version, API version, uptime, installed modes count, streams count.
- `GET /modes`: `[{ id, displayName, category, description, channel: { signalOffsetHz,
  passbandHalfWidthHz, targetRate }, auto }]`.

### Live events

- `GET /events` (WebSocket) and `GET /events/sse`.
- Filters as query parameters, and changeable on the WebSocket with a `subscribe` message:
  `modes=hfdl,navtex`, `kinds=message,status,image`, `minHz` / `maxHz`, `stream`,
  `text=` (substring of summary).
- Frames:

```json
{ "type": "message", "seq": 18234, "modeId": "navtex", "time": "2026-12-10T08:12:03.512Z",
  "frequencyHz": 518000, "source": "FlexRadio 192.168.1.5 DAX IQ 1",
  "summary": "ZCZC GA42 …", "fields": [ { "name": "Station", "value": "G" } ],
  "raw": "…", "snrDb": 14.2, "storedId": 99120 }
{ "type": "status", "seq": 18235, "modeId": "hfdl", "time": "…", "frequencyHz": 8977000,
  "source": "…", "text": "Sync gained" }
{ "type": "image", "seq": 18236, "phase": "started|line|finished", "modeId": "wefax",
  "imageId": "…", "url": "/api/v1/images/…", "lines": 812 }
{ "type": "channels" }                      // channel list changed: re-read /channels
{ "type": "gap", "dropped": 42 }            // this client fell behind
```

- `fields` stays an **ordered array** of name/value pairs (as `DecodedMessage.Fields`), not an
  object: order is meaningful and names may repeat.
- `seq` is a per-run counter so clients can spot gaps; `storedId` links to the history row
  once `MessageService` has stored it (null for status events).
- `Last-Event-ID` / `?since=seq` replays from a small in-memory ring (e.g. last 2000 events)
  after a short disconnect.

### History

- `GET /messages?mode=&text=&from=&to=&limit=` → `MessageStore.Query`.
- `GET /messages/{id}`.
- `GET /messages/export?format=csv|json&…` → `MessageExport`.
- `GET /log/types`, `GET /log/frequencies?type=&text=`, `GET /log/history?type=&frequencyHz=&text=&from=`
  → `MasterLog`.
- `GET /images`, `GET /images/{id}` (PNG) and `/images/{id}/meta` → saved WEFAX (later SSTV) charts.
- `GET /frequencies?text=&mode=` → `IFrequencyDatabase` (known, learned, bookmarks).

### Channels (control)

- `GET /channels` → `ChannelStatus[]` (id, mode, frequency, enabled, state, stream, rate,
  stats, dropped, error, auto).
- `POST /channels` `{ modeId, frequencyHz }` → `201` with id.
- `PATCH /channels/{id}` `{ enabled }`; `DELETE /channels/{id}` (auto channels: `409`, they
  belong to their mode; disable the mode's list instead).

### Streams (control)

- `GET /streams`: id, name, kind, state, centre, rate, coverage (low/high Hz), tunable,
  recording, stats.
- `POST /streams` with a discriminated body: `{ kind: "flexDaxIq", host, daxIqChannel, rate }`,
  `flexDaxAudio`, `airspyHf`, `sdrplay`, `file` (path must be inside the recordings folder or
  an allowed folder), `simulator`.
- `DELETE /streams/{id}`; `POST /streams/{id}/tune` `{ frequencyHz }` (only `ITunableSource`;
  `409` otherwise); `POST /streams/{id}/recording` / `DELETE …/recording`.
- `GET /devices/flex` (discovery list), `/devices/airspyhf`, `/devices/sdrplay`.

### Identifier

- `POST /identify` `{ streamId, lowHz, highHz, probe: true }` → candidates with scores,
  features and probe result (`SignalIdentifier.Identify` on a fresh capture). Long-running:
  returns `202` + `Location: /identify/jobs/{id}`, result polled or pushed as an `identify`
  event.
- `GET /signatures`.

### Errors and versioning

- RFC 7807 `application/problem+json` for every error.
- Version in the path (`/api/v1`). Additive changes (new fields, new event types) stay v1;
  clients must ignore unknown fields and event types. Breaking changes mean `/api/v2` and
  v1 kept for at least one release.
- OpenAPI document at `/api/v1/openapi.json` (built-in `Microsoft.AspNetCore.OpenApi`), and
  a JSON Schema for event frames in `FlexDecoder.Api.Contracts`.

## Output adapters (push to existing tools)

Each adapter is an `IEventSink` fed by the same `EventHub`, configured in Settings, off by
default.

- **JSON lines over UDP or TCP** (one event per line, same shape as the WebSocket frames):
  the generic feed for Node-RED, Telegraf, Logstash, home-grown scripts.
- **ACARS-family JSON**: HFDL in the dumphfdl JSON shape, so
  acarshub / acars_router accept FlexDecoder as a source. Needs the structured HFDL fields
  (`FlexDecoder.Modes.Acars`) mapped to that schema; documented field by field, with tests
  against captured dumphfdl output (format compared, no GPL code copied).
- **WSJT-X UDP** (`Decode`, `WSPRDecode`, `Status`, `Heartbeat`; QDataStream encoding): FT8,
  FT4 and WSPR decodes into GridTracker, JTAlert, N1MM and loggers. Read-only: `Reply`,
  `HaltTx` and other control messages are ignored (FlexDecoder never transmits).
- Later, opt-in: PSK Reporter / WSPRnet spotting, APRS-IS (receive-only igate). These send to
  public services, so they get their own consent switch and callsign settings (see the
  legal note in the roadmap's Risks).

## Security

- **Off by default.** Settings → Remote API: on/off, port (default 8473), bind address.
- **Loopback only** (`127.0.0.1` and `[::1]`) by default. Binding to the LAN is a separate,
  explicit switch with a warning.
- **API keys.** Two keys, generated on first enable and shown once (stored hashed in
  settings): a *read* key (events, history, status) and a *control* key (channels, streams,
  tuning, identify, recording). Sent as `Authorization: Bearer …` or, for browser
  WebSockets / SSE, `?access_token=`. Loopback may optionally allow read access without a key.
- **HTTPS** when bound to the LAN: a self-signed certificate made on first use (thumbprint
  shown in Settings), or a user-provided PFX. Plain HTTP only on loopback.
- **CORS** off by default; an allow-list of origins in Settings for browser dashboards.
- **File paths** from clients (playback, recording folder) are restricted to the recordings
  folder and folders the user lists, to stop the API being used to read or write anywhere.
- **Rate limits** on control endpoints (built-in ASP.NET Core rate limiter) and a cap on
  WebSocket / SSE clients (default 16).
- **No transmit surface.** No endpoint sends `xmit`, TX, ATU or PTT commands to any radio;
  a test enumerates the routes and checks that none reaches `FlexApiClient` with such a
  command.
- Every control call is logged (Serilog) with the key's name and the client address.

## Phases

### Phase A: Split the services out of WPF
- [x] New `FlexDecoder.Services` project (net10.0, no WPF); moved `ReceiverService`,
      `ReceiverStream`, `MessageService`, `FrequencyLearningService`, `AircraftExpiryService`,
      `AppPaths` (namespaces unchanged, history kept with `git mv`).
- [x] `AddFlexDecoderCore(IServiceCollection)` registers settings, databases, every mode, the
      engine, identifier, stores and hosted services; `App.BuildHost` now calls it and adds only
      its pages, `ThemeService` and `AppOptions`.
- [x] `DecodedImage : DecodeEvent` (in `FlexDecoder.Core`) with `Started` / `Line` (8-bit grey
      pixels) / `Finished` (saved path), one `ImageId` per image; WEFAX emits it through
      `ChannelContext.Emit`, not for probes. The Messages page skips these events before
      dispatching to the UI thread; the message store ignores them (it stores only `DecodedMessage`).
- [ ] No behaviour change: every existing test passes, the app runs as before.

### Phase B: Read-only API
- [ ] `FlexDecoder.Api` + `FlexDecoder.Api.Contracts`; Kestrel hosted service in the WPF host.
- [ ] `/info`, `/modes`, `/channels` (GET), `/streams` (GET), history and Master Log endpoints,
      images.
- [ ] `EventHub` with bounded per-client queues, replay ring, WebSocket and SSE, filters.
- [ ] Settings page section: on/off, port, loopback/LAN, keys, connected clients.
- [ ] OpenAPI document; contract tests (`WebApplicationFactory`) for every route; a load test
      with a fake decoder emitting 1000 events/s to 16 clients, one of them stalled, checking
      that decoders never block and the stalled client gets a `gap`.

### Phase C: Control
- [ ] Channels POST / PATCH / DELETE; streams start / stop / tune / record; device lists.
- [ ] Control key, rate limits, path allow-list, audit log.
- [ ] Identifier jobs (`/identify`).
- [ ] Tests: auth matrix (no key / read key / control key per route), path traversal attempts
      rejected, no-transmit route test.

### Phase D: Output adapters
- [ ] JSON lines over UDP / TCP.
- [ ] WSJT-X UDP for FT8, FT4, WSPR; checked with GridTracker and JTAlert.
- [ ] dumphfdl-shaped JSON for HFDL; checked with acarshub.

### Phase E: Headless host and clients
- [ ] `FlexDecoder.Server`: console app and Windows service (`UseWindowsService`), settings
      file shared with the app's format; streams and channels restored at start.
- [ ] Sample clients in `samples/`: Python (websockets + requests), C# (using
      `FlexDecoder.Api.Contracts`), a single-page HTML dashboard served from `/` (optional).
- [ ] README section: enabling the API, keys, examples with curl.
- [ ] Optional later: spectrum feed (`/streams/{id}/spectrum`, binary WebSocket of dB rows at
      a few frames per second from `SpectrumAnalyzer`), gRPC on the same contracts.

**Done when:** a Python script on another PC, with the read key, prints every NAVTEX and
HFDL message live from FlexDecoder; with the control key it adds a channel, retunes a
FlexRadio pan or an Airspy and starts a recording; GridTracker shows FT8 decodes from
FlexDecoder; acarshub shows its HFDL messages; and a stalled client never costs a decode.

## Open decisions

| # | Decision | Recommended default |
|---|---|---|
| 1 | Host the API in the WPF app, in a separate server, or both | **Both, app first.** Same services; the server comes in Phase E. |
| 2 | Live transport | **WebSocket + SSE.** gRPC only if asked for. |
| 3 | Default port | **8473**, configurable. Check the IANA registry before release. |
| 4 | Auth | **Two API keys** (read, control); loopback read without key optional. No OAuth. |
| 5 | Remote control of SmartSDR pans / slices | Only what `ITunableSource` already supports; nothing that needs the GUI-client route until that is settled in the main roadmap. |
| 6 | Field names in `fields` | Kept as each mode's display names in v1 (what the UI shows). A stable machine key per field (`key`, e.g. `icao`, `flight`) is added mode by mode, additive. |

## Risks

- **Field stability.** Clients will parse `fields` by name; renaming a field in a mode
  breaks them. Add machine `key`s (decision 6) and a test per mode that pins its keys.
- **Exposure.** A LAN-bound control API can start recordings and fill a disk. Keys, rate
  limits, the path allow-list and loopback-by-default are the answer; HTTPS on the LAN.
- **Back-pressure.** A busy HFDL night can produce hundreds of events a minute across many
  channels; per-client bounded queues and the `gap` frame keep decoders safe.
- **Legal.** Re-publishing non-broadcast content (HFDL / ACARS, ALE, DSC) is restricted in
  some countries. The API serves the local user's programs; adapters that send to public
  services are opt-in with their own switch, as the roadmap already requires.
