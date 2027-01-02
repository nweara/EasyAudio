# Easy Audio — Voice Studio

A native Windows desktop app (WPF / .NET 8) that gives you a low-latency microphone chain
(RNNoise → Pitch → Compressor) plus a virtual audio mixer with per-app "Route through mic" routing.

- **New here?** Follow [TUTORIAL.md](TUTORIAL.md) — from zero to a working mic chain.
- **System / build requirements?** See [REQUIREMENTS.md](REQUIREMENTS.md).

## Screenshots (live window capture)

| Studio — running, Easy Effects preset | App Mixer — Spotify routed through mic |
|---|---|
| ![Studio tab](docs/screenshots/main.png) | ![App Mixer tab](docs/screenshots/mixer.png) |

Captured from the running `EasyAudio.exe` window: RNNoise → Pitch → Compressor chain active, output
`Stream mix (VB-Audio Virtual Cable)`, `Personal mix` headphone monitor at 100 %, live stats reading
`queue 5 ms · output low-latency 2.7 ms · underruns 0 · overruns 0`, and the App Mixer showing Spotify
routed through the mic alongside VRChat.

---

## Quick start (TL;DR)

1. **Check requirements:** Windows 11 x64 (or Windows 10 build 20348+), .NET 8 Desktop Runtime (x64),
   x64 CPU with AVX2, microphone at **48 kHz / 32-bit float** — see [REQUIREMENTS.md](REQUIREMENTS.md).
2. **Create the virtual devices** (elevated PowerShell in the repo root):
   ```powershell
   powershell -ExecutionPolicy Bypass -File tools\setup-own-audio-device.ps1 -Target VBCable
   powershell -ExecutionPolicy Bypass -File tools\setup-own-audio-device.ps1 -Target TwoBus
   ```
   This installs the bundled VB-Cable driver (if missing) and renames its endpoints to
   **`Stream mix`** (playback), **`nigga mic`** (recording) and **`Nigga X`** (spare playback).
3. **Run `dist\EasyAudio.exe`**, pick your microphone and `Stream mix (VB-Audio Virtual Cable)` as the
   output, choose a preset, click **Start microphone**. Optionally enable **Personal mix** for your
   headphones.
4. **In Discord / VRChat / games / OBS**, select **`nigga mic (VB-Audio Virtual Cable)`** as the microphone.
5. **App Mixer tab:** click **Route through mic** on an app (e.g. Spotify) to mix that app's audio into
   `Stream mix` — everyone hears your processed mic plus the app, while the app keeps playing for you.

The full walkthrough, verification checklist and troubleshooting are in [TUTORIAL.md](TUTORIAL.md).

---

## How it works

### 2-bus virtual cable layout

```
Microphone (48 kHz, 32-bit float)
        │  WASAPI capture (shared mode)
        ▼
  RNNoise ──► Pitch (SoundTouch) ──► Compressor
        │
        ▼
Stream mix (VB-Audio Virtual Cable, playback)  ◄── apps with "Route through mic"
        │                                           (WASAPI process loopback)
        │  VB-Cable driver loops playback → recording
        ▼
nigga mic (VB-Audio Virtual Cable, recording)  ──► Discord / VRChat / games / OBS

Personal mix monitor ──► your headphones (processed mic only; does not change Stream mix)
```

| Endpoint | Direction | Purpose |
|---|---|---|
| `Stream mix (VB-Audio Virtual Cable)` | Playback | Everything the app sends: processed mic + routed apps. **This is what everyone hears.** |
| `nigga mic (VB-Audio Virtual Cable)` | Recording | What games and streams record. Hint under the output dropdown: *"apps record from 'nigga mic'"*. |
| `Nigga X (VB-Audio Virtual Cable)` | Playback | Renamed spare VB-Cable input (`CABLE In 16ch`); unused by default. |

The engine is fixed at **48 kHz / stereo float** (`SampleRate = 48000`, `Channels = 2`). Capture format
(48 kHz, 32-bit float) and render/monitor formats (48 kHz, 2 channels) are validated; mismatches show an
explanatory banner instead of silently misbehaving.

### Effect chain

| Card | Implementation | Notes |
|---|---|---|
| **Noise Suppression** | RNNoise v0.2 (`rnnoise.dll`, AVX2 build), 480-frame / 10 ms frames, wet/dry mix, optional VAD gating with threshold + release | Ported 1:1 from Easy Effects' `rnnoise` effect defaults: wet 0 dB, VAD off, threshold 50 %, release 20 ms |
| **Pitch Shift** | SoundTouch 2.3.3 (`SoundTouchDLL_x64.dll`): semitones + cents + octaves, clamped ±12 semitones, with advanced settings (quick-seek, anti-alias, sequence 40 ms, seek 15 ms, overlap 8 ms) | **Zero-shift bypass:** when the effective shift is 0, SoundTouch is skipped entirely — zero added buffering/latency |
| **Compressor** | Stereo-linked feed-forward peak compressor with soft knee (threshold, ratio, attack, release, knee, makeup, wet/dry mix, input/output gain) | Live gain-reduction meter on the card. Defaults: −12 dB / 4:1 / 20 ms / 100 ms / 6 dB knee / 0 dB makeup |

- Every slider, switch and preset applies **live** while running; enabling/disabling a card rebuilds the
  chain on the fly.
- **Presets** (top-right) rewrite effect cards only — devices and monitor settings are never touched:
  - **Easy Effects** (`easy`) — RNNoise wet 0 dB, Pitch on (0 st, bypassed), Compressor −12 dB / 4:1 /
    20 ms / 100 ms / 6 dB knee / 0 dB makeup.
  - **Natural Voice** (`natural`) — RNNoise 50/50 blend (wet −6 dB), Pitch off, Compressor −18 dB / 3:1 /
    10 ms / 80 ms / 8 dB knee / +4 dB makeup.
- **Personal mix** (Live Levels card) — independent headphone monitor output with on/off switch, device
  picker (physical playback devices only) and 0–100 % volume. It plays the processed mic; it does not
  affect what goes into `Stream mix`/`nigga mic`.

### App Mixer and "Route through mic"

The **App Mixer** tab lists every application playing audio (one row per app, even when it plays on
several devices; refreshed every 2 s while the tab is visible or an app is routed). Each row has:

- a live mini peak meter, mute toggle and 0–100 % volume slider (applied instantly to the app's live
  WASAPI sessions),
- a **Route through mic** button.

Clicking **Route through mic**:

1. Taps that app's audio with **WASAPI process loopback** (`ActivateAudioInterfaceAsync`,
   `VAD\Process_Loopback`, include-process-tree mode) and mixes it into `Stream mix` on top of your
   processed mic, while the app keeps playing normally for you.
2. Turns the button green (**Routed through mic ✓**) and shows *"Routed through mic — mixed into Stream mix
   (nigga mic)"*. Click again to unroute.
3. Persists the app name in `config.json` → `"routedApps"`; on later runs, routed apps are re-tapped
   automatically as soon as their processes are found.

Special case — **apps playing to a silent virtual endpoint** (SteelSeries Sonar, VB-Cable, Steam
Streaming): those drivers' APOs swallow the audio before loopback can see it. Easy Audio then moves the
app's persisted output to your audible headphones/speakers using the Windows per-app routing API
(`Windows.Media.Internal.AudioPolicyConfig → SetPersistedDefaultAudioEndpoint`). **Spotify** is restarted
once automatically so its live stream reopens on the headphones (a banner asks you to press Play if it
came back paused); for any other app a banner asks you to restart the app or start its next track.

Notes:

- The microphone must be running before an app can be routed (otherwise: *"Start the microphone first"*).
- Exclusive-mode apps and DRM-protected processes are not listed and cannot be tapped.
- System/helper sessions (`audiodg`, Easy Audio itself) are hidden.
- `Refresh` rescans immediately; `Open Windows Volume Mixer` opens `ms-settings:apps-volume`.
- `Route through mic` is **not** Windows' persisted device routing (except for the virtual-endpoint rescue
  above); it is a live tap inside Easy Audio.

### Low-latency path

- **IAudioClient3 low-latency output on `Stream mix`.** VB-Audio Virtual Cable offers a **128-frame
  (2.67 ms) minimum shared-mode engine period** (standard shared mode is 480 frames / 10 ms). The renderer
  `LowLatencyWasapiOut.cs` requests that period through `InitializeSharedAudioStream`, uses
  `AUDCLNT_STREAMFLAGS_EVENTCALLBACK` (the render thread sleeps on the engine event instead of polling) and
  runs the render thread at MMCSS "Pro Audio" priority. The endpoint buffer is 280 frames (5.8 ms) instead of
  the old 20 ms polling buffer + 10 ms engine period.
- **Drift-controlled queue with a click-free safety cushion.** `OutputBufferProvider.cs` holds the queue
  at a 30 ms target (1440 frames, observed ~24–38 ms) and compensates for microphone/virtual-cable clock
  differences with a smooth resampler (±0.3 % = about ±5 cents, driven by a 150 ms smoothed occupancy so the
  10 ms capture sawtooth never wobbles the pitch). A matching 30 ms pre-roll builds the cushion before audio
  starts. If the capture thread ever stalls long enough to drain the queue, the output fades out and back in
  over 2 ms and re-arms the pre-roll — no click, and the cushion rebuilds immediately. (The first low-latency
  pass used a 13.3 ms target that could dip to 4–5 ms and clicked on any hiccup or larger clock difference.)
- **Automatic gain + output limiter (`Dsp/LevelControl.cs`).** Quiet microphones are brought up by up to
  +24 dB so speech RMS lands near −20 dBFS — the level effects chains and voice-chat clients (Discord's
  voice detection / noise suppression) expect. Speech must hold ~40 ms above the tracked room-noise floor
  (+14 dB, minimum −50 dBFS) before the gain reacts, so muted mics, silence and stray blips are left
  untouched; gain rises gently (500 ms) and drops promptly (60 ms). A stereo-linked peak limiter at −0.5 dBFS
  (instant attack, 120 ms release) after the effect chain catches any peaks the boost creates. Disable with
  `"autoGain": false` in `config.json`.
- **Fallback / monitor:** if an endpoint does not offer low-latency shared mode, the app falls back to
  NAudio's event-driven `WasapiOut` (`useEventSync: true`, 10 ms buffer, 40 ms queue target) — no polling
  sleeps there either. Personal mix uses event-driven output at a 10 ms period with the same drift control
  (40 ms target).
- **DSP side:** event-driven WASAPI capture (`captureBufferMs` 10), RNNoise's 10 ms framing, zero-latency
  Pitch bypass at zero shift, unity-gain fast paths in RNNoise/Compressor and a skip of the compressor's
  per-sample `log10`/`pow` below the knee.
- **Live stats:** the Live Levels card reports `queue <ms>`, `output low-latency <period> ms` (or
  `event 10.0 ms`), `auto gain +<dB>` while the automatic gain is boosting, `underruns` and `overruns`
  every 100 ms, so the actual queueing latency and gain are visible.
- **Lightweight UI:** 10 Hz meters (1 Hz while minimised) driven by `RenderTransform` instead of layout
  changes; App Mixer endpoint names are cached (reading `MMDevice.FriendlyName` costs ~35 ms per endpoint, so
  the old 2 s scan spent ~350 ms each time); scans run every 2 s only while the App Mixer tab is visible or
  when a routed app's process ids need refreshing. Result on this PC: total process CPU with the mic chain
  running is **≈2–4 % of one core** on both tabs (was **≈17–24 %** on the App Mixer tab before these changes).
- **Typical buffering inside the app is ≈53 ms** (10 ms capture block + 10 ms RNNoise framing + ~30 ms
  queue + 2.7 ms output period). The earlier 13.3 ms queue measured lower but was fragile; the 30 ms cushion
  absorbs ~25 ms capture stalls with zero underruns. Actively shifting pitch still adds ≈80–150 ms of
  SoundTouch buffering.
- ReadyToRun-published build, `System.GC.ConserveMemory=5`; private memory ≈155–165 MB (~190–205 MB working
  set including shared runtime pages) while running with the monitor enabled.

### How it maps to Easy Effects

Reference: upstream `wwmm/easyeffects` (GPL-3.0), v8.4.0.

| Effect | Easy Effects source | Implementation here |
|---|---|---|
| Noise reduction | `src/rnnoise.{hpp,cpp}` — `librnnoise`, 480-sample frames @ 48 kHz, wet/dry mix, VAD gate | `Dsp/RnNoiseEffect.cs` + native `rnnoise.dll` built from Xiph RNNoise v0.2 |
| Pitch | `src/pitch.cpp` — SoundTouch stereo, pitch clamped ±12 st, quick seek, anti-alias, sequence/seek/overlap | `Dsp/SoundTouchPitchEffect.cs` + official SoundTouch 2.3.3 x64 DLL |
| Compressor | `src/compressor.cpp` hosts LSP `sc_compressor_stereo` | `Dsp/CompressorEffect.cs` — stereo-linked feed-forward peak compressor with soft knee and the same primary controls |

GUI defaults mirror Easy Effects' kcfg defaults. Per-effect `inputGainDb` / `outputGainDb` and compressor
`mix` exist in `config.json` (not exposed as sliders). Chain order is the order of entries in `"effects"`;
disable a stage with `"enabled": false` or the card switch.

---

## Verified on the reference PC

DSP checks (offline synthetic signals; Ryzen 7 8700F):

- **RNNoise:** white-noise test signal attenuated by ~72 dB; AVX2 build **23.6 ms CPU per second of audio
  (≈2.4 % of one core)** vs 44.5 ms (≈4.5 %) for the scalar build (`tools\RnNoiseBench`).
- **Pitch:** 440 Hz tone → 879.8 Hz at +12 st, 220.0 Hz at −12 st.
- **Compressor:** square-wave peak 0.5 (−6.02 dBFS) at threshold −18 dB / ratio 4:1 → gain reduction
  −8.98 dB, output −15.01 dBFS (matches the static curve); below threshold → no gain reduction.
- **Full chain** `rnnoise → pitch → compressor`: 3 s of audio processed in ~160 ms scalar / ~110 ms AVX2.

Live checks:

- **Loopback end-to-end:** a test tone routed via `Route through mic` (process loopback) was measured on
  `Stream mix` and at the `nigga mic` capture side (tap RMS ≈0.021, capture RMS ≈0.021, `Stream mix` peak
  ≈0.032) — confirming the full round trip into the recording endpoint games use.
- **Running state:** capture `PD200X` → auto gain → RNNoise → Pitch → Compressor → limiter → `Stream mix`.
  Live stats on the updated build read `queue 24–33 ms · output low-latency 2.7 ms · underruns 0 · overruns 0`;
  the drift controller held the queue around its 30 ms target.
- **Auto gain / limiter (offline synthetic speech, TTS at the author's mic level):** quiet speech at
  −45.5 dBFS RMS → auto gain +20.8 dB → speech output −22.5 dBFS RMS, peaks capped at −4.2 dBFS, speech/noise
  ratio still ~30 dB after RNNoise. A muted-mic recording (RMS −66 dBFS with stray blips) → auto gain stays
  at 0 dB and the output stays silent (−89 dBFS), so silence is never pumped up.
- **Low-latency output probe:** `Stream mix` reported `IAudioClient3` shared periods of default 480 frames
  (10 ms), fundamental 1, minimum 128 frames (2.67 ms), maximum 480; period-128 `InitializeSharedAudioStream`
  with `EVENTCALLBACK` succeeded, with a 280-frame (5.8 ms) endpoint buffer.
- **Loopback tone after the latency changes:** `TonePlayer` (440 Hz) routed through the mic via
  `Route through mic`; a concurrent capture of `nigga mic` measured **RMS 0.02018** (≈ the expected 0.0212
  for the 0.03-amplitude test tone), confirming the 2.67 ms renderer mixes routed apps correctly.
- **CPU / memory measurements (this PC, mic chain running):** before the pass the App Mixer tab used
  17–24 % of one core (UI thread) with 230 MB private / 281 MB working set; after it the whole process uses
  ≈2.3–4.1 % of one core on Studio and App Mixer tabs, private memory ≈155–166 MB, working set ≈190–205 MB.
- **App Mixer:** deduplicated rows per app, live meters, Spotify routed through mic (green state) alongside
  VRChat — see the screenshot above.
- **Setup script:** VB-Cable Pack 46 installed and endpoints renamed to `Stream mix`, `nigga mic`,
  `Nigga X`; names survived an AudioEndpointBuilder restart.

---

## Configuration

`config.json` is located in this order:

1. `--config <path>` (or `-c <path>`) command-line argument,
2. `config.json` in the current working directory,
3. `config.json` next to `EasyAudio.exe` (normal for `dist\`),
4. `%APPDATA%\EasyEffectsWin\config.json` (created with defaults if missing).

Settings are saved automatically ~500 ms after the last change and on exit. Comments in a hand-edited file
are not preserved once the app writes it. An invalid file is backed up as `config.json.invalid.bak` and the
app starts with defaults.

| Key | Default | Meaning |
|---|---|---|
| `inputDevice` | `"PD200X"` | Microphone name/needle (matched against active capture devices) |
| `outputDevice` | `"Stream mix"` | Virtual mic render endpoint name/needle |
| `captureBufferMs` | `10` | WASAPI capture buffer hint (minimum clamp 5 ms) |
| `outputLatencyMs` | `10` | Latency hint for the fallback WasapiOut path and Personal mix monitor; the `Stream mix` low-latency path uses the endpoint's minimum period automatically |
| `preset` | `"easy"` | Active preset id (`easy` or `natural`) |
| `autoGain` | `true` | Automatic input gain (up to +24 dB, speech target −20 dBFS RMS) before the effect chain |
| `autoStart` | `false` | Start processing when the window opens |
| `monitorEnabled` | `false` | Personal mix monitor on/off |
| `monitorDevice` | `""` | Monitor playback device name (physical device) |
| `monitorVolumePercent` | `70` | Monitor volume (0–100) |
| `routedApps` | `[]` | App names to tap with `Route through mic` (e.g. `["Spotify"]`) |
| `statsIntervalSeconds` | `5` | Stats update interval |
| `effects` | 3 entries | Per-effect settings (`type` = `rnnoise`, `pitch`, `compressor`) |

The **`dist/config.json`** shipped in the repository reflects the author's PC: input
`Microphone (PD200X Podcast Microphone)`, output `Stream mix (VB-Audio Virtual Cable)`, monitor
`Headphones (AWPRO H Wired Game)` at 100 %, `autoStart: true`, `routedApps: ["Spotify"]`. On different
hardware, select your devices in the Studio tab. The root **`config.json`** is a cleaner template.

Command line: `EasyAudio.exe [--config <path>]`. Development flags
`--screenshot <png> [--screenshot-running] [--screenshot-mixer]` render the GUI to a PNG and exit.

---

## Repository layout

```
EasyAudio/
├─ README.md, TUTORIAL.md, REQUIREMENTS.md
├─ config.json                     Configuration template
├─ docs/screenshots/               Live GUI captures (main.png, mixer.png)
├─ dist/                           Ready-to-run build (EasyAudio.exe, DLLs, config.json)
├─ src/EasyEffectsWin/
│  ├─ EasyEffectsWin.csproj        WPF app, net8.0-windows, NAudio 2.2.1
│  ├─ App.xaml(.cs), AppConfig.cs  Startup, config load/save, screenshot mode
│  ├─ MainWindow.xaml(.cs)         Full GUI, device pickers, live meters, auto-save
│  ├─ AudioEngine.cs               Capture → DSP → Stream mix render (low-latency or fallback); monitor; app mix
│  ├─ LowLatencyWasapiOut.cs       IAudioClient3 2.67 ms shared-mode event-driven renderer (MMCSS Pro Audio)
│  ├─ OutputBufferProvider.cs      Bounded float queue with pre-roll + drift-compensating resampler
│  ├─ ProcessLoopbackCapture.cs    Per-process WASAPI loopback tap (App Mixer routing)
│  ├─ AppRouting.cs                Per-app persisted output routing (virtual-endpoint rescue)
│  ├─ AudioSessionScanner.cs       Per-app WASAPI render session enumeration
│  ├─ Presets.cs                   Easy Effects / Natural Voice presets
│  ├─ Theme.xaml, Assets/          Dark theme + icon/background art
│  └─ Dsp/                         RnNoiseEffect, SoundTouchPitchEffect, CompressorEffect, LevelControl, helpers
├─ third_party/
│  ├─ rnnoise/rnnoise-0.2/         Xiph RNNoise v0.2 source + model data
│  │  ├─ bin_avx2/rnnoise.dll      Bundled AVX2 build (copied to dist by the csproj)
│  │  └─ bin_scalar/rnnoise.dll    Scalar fallback for CPUs without AVX2
│  └─ soundtouch/v2.3.3/           SoundTouch 2.3.3 DLL, header, C# wrapper
└─ tools/
   ├─ setup-own-audio-device.ps1   Elevated: install VB-Cable, rename endpoints (VBCable / TwoBus / RenameSonar)
   ├─ vbcable/pack46/              Bundled VB-Cable Pack 46 driver files
   ├─ RnNoiseBench, TonePlayer, ProcessTapTest, MicTapTest, LoopSelfTest, DevTapTest, RouteTest, Diag
   └─ *.png                         Earlier development UI renders
```

---

## Building from source

Needs .NET SDK 8.0 (the reference PC has it at `%LOCALAPPDATA%\Microsoft\dotnet\dotnet.exe`); see
[REQUIREMENTS.md](REQUIREMENTS.md) for details.

```powershell
$dotnet = "$env:LOCALAPPDATA\Microsoft\dotnet\dotnet.exe"   # or any .NET 8 SDK on PATH
& $dotnet build   src\EasyEffectsWin\EasyEffectsWin.csproj -c Release
& $dotnet publish src\EasyEffectsWin\EasyEffectsWin.csproj -c Release -r win-x64 --self-contained false -p:PublishReadyToRun=true -o dist
Copy-Item config.json dist\config.json -Force
```

Native dependencies (checked in, copied to `dist/` by the csproj):

- **`rnnoise.dll`** — MSVC build from Xiph RNNoise v0.2 sources in `third_party/rnnoise/rnnoise-0.2`
  (`/arch:AVX2`; `/DWIN32 /DRNNOISE_BUILD /DDLL_EXPORT`), taken from `bin_avx2\rnnoise.dll`. Copy
  `bin_scalar\rnnoise.dll` over `dist\rnnoise.dll` for CPUs without AVX2.
- **`SoundTouchDLL_x64.dll`** — official x64 binary from SoundTouch 2.3.3, unmodified.

---

## Known limitations / next milestones

- **48 kHz only, no resampling.** Mic must be 48 kHz 32-bit float; `Stream mix` and the monitor must be
  48 kHz / 2 channels.
- **Not bit-identical compressors:** Easy Effects hosts LSP's `sc_compressor_stereo`. Our compressor
  matches the main controls and behaviour but not LSP's upward/sidechain/lookahead/feedback modes.
- **Pitch latency:** SoundTouch buffers ≈80–150 ms whenever a non-zero pitch shift is active; at zero
  shift the stage is bypassed.
- **AVX2 needed** for the bundled `rnnoise.dll`; use the scalar DLL on older CPUs.
- **No installer / tray icon / auto-update** yet. `"autoStart": true` starts processing when the window
  opens, not at Windows logon. Closing the window stops processing.
- **App Mixer scope:** shared-mode WASAPI sessions only; exclusive-mode and DRM-protected apps are not
  listed. Apps on virtual endpoints cannot be tapped until moved to an audible physical device
  (automatic for Spotify via one restart; manual restart for others).
- **Compressor GUI ranges** are clamped to practical voice ranges (ratio 1–20, attack 0–200 ms, release
  10–1000 ms, makeup ±12/24 dB); out-of-range `config.json` values are clamped on load.
- **Footprint:** WPF/.NET 8, ≈155–165 MB private memory (≈190–205 MB working set with shared runtime pages);
  total CPU with the full mic chain + monitor + UI is ≈2–4 % of one core on the reference Ryzen 7 8700F.

---

## Licensing

Easy Audio derives its behaviour from Easy Effects (GPL-3.0-or-later) and is published under
**GPL-3.0-or-later**. Third-party parts: RNNoise (BSD-3-Clause), SoundTouch (LGPL-2.1), NAudio (MIT);
VB-Audio Virtual Cable is free/donationware from vb-audio.com (bundled installer in `tools/vbcable/`);
LSP plugins (LGPL-3.0) are only referenced, not bundled.
