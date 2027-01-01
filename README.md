# Easy Audio — Voice Studio

A native Windows desktop app (renamed from Easy Effects for Windows) that reproduces the Easy Effects input
chain you use on Linux:

```
Microphone (PD200X) ──► RNNoise ──► Pitch (SoundTouch) ──► Compressor ──► Virtual microphone
                      noise reduction   pitch shift        dynamics      (SteelSeries Sonar / VB-Cable)
```

It captures your real microphone with WASAPI, runs the same DSP Easy Effects uses, and renders the
result into a virtual microphone endpoint that Discord, games and other apps can record from.

## Screenshots (live window capture)

| Studio — running, Easy Effects preset | App Mixer — Spotify routed through mic |
|---|---|
| ![Studio tab](docs/screenshots/main.png) | ![App Mixer tab](docs/screenshots/mixer.png) |

Captured from the running `EasyAudio.exe` window: RNNoise → Pitch → Compressor chain active, output `Stream mix (VB-Audio Virtual Cable)`, `Personal mix` headphone monitor at 100 %, and the App Mixer showing Spotify routed through the mic alongside VRChat, Discord and OpenCode.

---

## Quick start

1. **Run `dist\EasyAudio.exe`** (double-click; app icon = the winged character under the moon). No console,
   no CLI — a single starry-sky window opens with the artwork behind frosted cards.
2. **Pick your devices** at the top (they are auto-selected from `config.json`):
   - **Microphone** — defaults to `Microphone (PD200X Podcast Microphone)`.
   - **Virtual microphone output** — defaults to **`nigga headphones (VB-Audio Virtual Cable)`**, this app's
     own dedicated playback endpoint (created by `tools/setup-own-audio-device.ps1`, see below). The hint under
     the dropdown reads “apps record from **‘nigga microphone’**”.
3. **Set your pitch** on the Pitch Shift card (Semitones / Cents / Octaves — whatever value you use in
   Easy Effects). Everything else already defaults to Easy Effects' own defaults.
4. **Press “Start microphone”** in the top-right corner. The status pill turns green (**Running**) and the
   button becomes red (**Stop microphone**).
5. **In Discord / games / VRChat**: select **`nigga microphone (VB-Audio Virtual Cable)`** as the microphone
   input. It is the capture side of the app's own VB-Cable pair, independent of SteelSeries Sonar — so there
   is no Sonar double-mic conflict and no amber warning when using it.
   *(If you deliberately pick `SteelSeries Sonar - Microphone` as the output instead, the amber banner
   reappears because Sonar feeds its own mic into that device: disable Sonar's Mic input or pick a silent
   input device such as `Microphone (Steam Streaming Microphone)` in Sonar → Mic.)*
6. **Talk and watch** — the LIVE LEVELS card shows input/output levels, voice activity and buffer health;
   the Compressor card shows live gain reduction.

### GUI behaviour

- **Everything applies live while running.** Drag any slider or flip any switch — parameters update the
  audio chain immediately without restarting. Enabling/disabling an effect rebuilds the chain on the fly.
- **Changing a device while running** restarts capture/render automatically; errors appear in a red banner.
- **Settings save automatically** (500 ms after the last change, and on exit) to the `config.json` next to
  the executable (or the config path given with `--config <path>`). Comments in a hand-edited file are not
  preserved once the app saves.
- **Warning banner** appears at start-up when another process (e.g. `SteelSeries Sonar (pid 19932)`) already
  has an active render session on the chosen virtual microphone. “Dismiss” hides it until the next start.
- **Custom window chrome** (drag the header to move, double-click to maximize, resize from edges) with a
  dark theme, effect cards, custom sliders/toggles/dropdowns and live meters.
- **Pitch → Advanced settings** expands quick-seek, anti-alias, sequence, seek-window and overlap controls.
- **Monitor** (in the Live Levels card) — plays the processed microphone into a real playback device
  (headphones/speakers, virtual cables excluded) with its own on/off switch and volume slider, so you can hear
  exactly what the game receives without changing the virtual microphone output. Monitoring volume does not
  affect the virtual mic. If the monitor device cannot be opened a red banner explains why while processing
  keeps running.
- **Output validation** — if a normal speaker/headphone endpoint is selected as Virtual Microphone Output,
  the hint turns amber and an amber banner explains that games cannot record from it (use `nigga headphones`
  for the game and Monitor to listen).
- **Auto-start** — `"autoStart": true` in `config.json` starts processing as soon as the window opens.
- **Presets** (top-right selector, stored in `config.json` as `"preset"`):
  - **Easy Effects** (`easy`) — the original chain: RNNoise wet 0 dB, Pitch enabled (0 st, auto-bypassed at zero
    shift), Compressor −12 dB / 4:1 / 20 ms / 100 ms / 6 dB knee / 0 dB makeup.
  - **Natural Voice** (`natural`) — alternative for when the full denoise feels too processed: RNNoise blended
    50/50 (wet −6 dB), Pitch off, softer Compressor −18 dB / 3:1 / 10 ms / 80 ms / 8 dB knee / +4 dB makeup.
  Clicking a preset rewrites the effect cards immediately (live if running); tweaking sliders afterwards keeps
  your edits until you click a preset again. Device and monitor settings are never touched by presets.
- **Per-app audio rerouting** — each App Mixer row has its own **PLAYBACK DEVICE** dropdown. Choosing a device
  calls the Windows audio policy service (`Windows.Media.Internal.AudioPolicyConfig` → `SetPersistedDefaultAudioEndpoint`,
  the same mechanism as Windows Volume Mixer) for that app's process id(s), so that app's audio is rerouted to
  the chosen device. Windows applies the persisted route when the app opens its next audio stream (many apps
  move immediately). Errors (e.g. the app has no active stream — Windows returns `E_INVALIDARG`/PROCESS_NO_AUDIO)
  are reported in the red banner and the dropdown snaps back.
- **Low-latency audio path** — event-driven WASAPI capture (10 ms buffer), 20 ms output latency, RNNoise's
  10 ms framing and **zero-latency Pitch bypass when the effective shift is 0** (SoundTouch's ~80–150 ms
  buffering is skipped entirely). Typical processed-mic latency is ~40–55 ms instead of ~150–250 ms. Start-up
  enumerates render endpoints once (shared between virtual output and monitor) and the button paints
  “Starting…” immediately before the WASAPI setup runs.
- **Lighter footprint** — ReadyToRun-published build (faster start, less JIT), `System.GC.ConserveMemory=5`,
  UI polling drops from 20 Hz to 2 Hz when the window is minimised, App Mixer scans only while its tab is open.
- **App Mixer tab** — manages individual applications playing audio on this PC. Every active app appears
  automatically (grouped per app + playback device, refreshed every 2 s) with:
  - app badge + friendly name, and the playback device it is currently sending to,
  - a live mini peak meter,
  - a mute button (speaker icon toggles),
  - a 0–100 % volume slider.
  Changes apply instantly to the app's live WASAPI session. “Refresh” rescans immediately;
  “Open Windows Volume Mixer” opens `ms-settings:apps-volume`, where Windows lets you change which playback
  device each app uses. System/helper sessions (`audiodg`, this app itself) are hidden.
  The tab switch itself is instant: switching never blocks — the session scan runs incrementally (one render
  endpoint per dispatcher slice, yielding in between, coalescing overlapping refresh requests), so rows appear
  progressively while the window stays responsive and existing rows remain usable from cache.

### Command-line (optional)

```
EasyEffectsWin.exe [--config <path>]
```

Everything else is done in the window. `--seconds`/`list`/`probe`/`selftest` from the earlier CLI build are
gone.

---

## What actually reaches the game (signal flow)

```
PD200X microphone (recording device)
        │  WASAPI capture by EasyEffectsWin
        ▼
RNNoise → Pitch → Compressor  (Easy Effects chain)
        │  WASAPI playback by EasyEffectsWin
        ▼
Virtual Microphone Output render endpoint      "nigga headphones (VB-Audio Virtual Cable)"
        │  the VB-Cable driver loops playback back to recording
        ▼
Recording endpoint                             "nigga microphone (VB-Audio Virtual Cable)"
        │                                      ^ the game selects this as its MICROPHONE
        ▼
Game / VRChat / Discord  ← this is the final output of the app; nothing else is sent to the game
```

- The game records the **recording side** of the virtual device named in the Virtual Microphone Output hint
  (`nigga microphone` for the default own-device setup; also works with `SteelSeries Sonar - Microphone` or
  `CABLE Output` if you point the output elsewhere).
- The App Mixer handles **playback** apps (what you hear / what apps play); it does not route other apps'
  audio into the game. That stays with SteelSeries Sonar / Windows Volume Mixer if wanted.
- The `--screenshot [--screenshot-running|--screenshot-mixer]` development flags render the GUI off-screen
  to a PNG and exit (used to produce the screenshots above).

---

## Giving the app its own audio device (custom endpoint names)

**Status on this PC: done.** VB-Cable (pack 46) is installed, its playback endpoint is now
`nigga headphones (VB-Audio Virtual Cable)` and its recording endpoint is `nigga microphone (VB-Audio Virtual
Cable)`. `config.json` already targets `nigga headphones`; no reboot was required. The names survived an
AudioEndpointBuilder restart (verified).

Windows audio devices come from drivers; user-mode code cannot invent one. The practical way to give this app
a dedicated pair is to use **VB-Audio Virtual Cable** (free, signed driver) and rename its two endpoints. Both
steps are automated in `tools/setup-own-audio-device.ps1` (must run elevated):

```powershell
# Option 1 (recommended): own independent VB-Cable pair, renamed to:
#   playback endpoint  "CABLE Input"  -> "nigga headphones"
#   recording endpoint "CABLE Output" -> "nigga microphone"
# First run installs the bundled VB-Cable driver silently (reboot needed); re-run after reboot to rename.
powershell -ExecutionPolicy Bypass -File tools\setup-own-audio-device.ps1 -Target VBCable

# Option 2 (no install): rename Sonar's existing virtual mic pair instead
#   render side  "SteelSeries Sonar - Microphone" -> "nigga headphones"
#   capture side "SteelSeries Sonar - Microphone" -> "nigga microphone"
powershell -ExecutionPolicy Bypass -File tools\setup-own-audio-device.ps1 -Target RenameSonar
```

After renaming, pick `nigga headphones` as the **Virtual Microphone Output** in Studio (the hint reads
“apps record from ‘nigga microphone’”) and select `nigga microphone` as the microphone in the game/Discord.
The VB-Cable pair is independent from SteelSeries Sonar, so the Sonar double-mic warning disappears.
The bundled installer lives in `tools/vbcable/pack46/` (`VBCABLE_Driver_Pack46.zip`, 1.3 MB, from vb-audio.com).
A custom kernel-mode virtual audio driver would require the WDK, driver signing / test-signing and is not bundled.

Implementation notes for the script:

- Pack 46 exposes the playback side as `Speakers (VB-Audio Virtual Cable)` before the driver's first service
  restart and as `CABLE Input (VB-Audio Virtual Cable)` afterwards (plus an extra `CABLE In 16ch` endpoint that
  is left untouched); the recording side is `CABLE Output (VB-Audio Virtual Cable)`. The script matches all of
  those names, installs silently (`VBCABLE_Setup_x64.exe -i -HiddenInstall`), and waits for the endpoints to
  appear so no reboot is usually needed.
- On Windows 11 24H2 the authoritative endpoint store is `HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\
  MMDevices\Audio\<flow>\{guid}` and its `Properties` subkey, whose ACLs block writes even for administrators.
  The script therefore starts a one-shot scheduled task as `NT AUTHORITY\SYSTEM`
  (`EasyEffectsWin-AudioRenameWorker`) which takes ownership (`SeTakeOwnershipPrivilege` / `SeRestorePrivilege`),
  grants full control, writes the friendly-name properties (`{a45c254e-...},2`, `{a45c254e-...},14`,
  `{b3f8fa53-...},6`) plus `FriendlyName` and mirrors them into `Enum\SWD\MMDEVAPI`, then restarts
  `AudioEndpointBuilder`. A one-time logon task (`EasyEffectsWin-RenameVBCable`) is only registered when a reboot
  really is required; both tasks clean themselves up.
- Logs: `tools/setup-own-audio-device.log` (orchestrator) and `tools/setup-own-audio-device.worker.log` (SYSTEM
  worker).

---

## How it maps to Easy Effects

Reference: upstream `wwmm/easyeffects` (GPL-3.0), v8.4.0.

| Effect | Easy Effects source | Implementation here |
|---|---|---|
| Noise reduction | `src/rnnoise.{hpp,cpp}` — `librnnoise`, 480-sample frames @ 48 kHz per channel, `× (SHRT_MAX+1)` scaling, optional VAD gate with release frames, wet/dry mix, zero-fill latency handling | Ported 1:1 in `Dsp/RnNoiseEffect.cs` against a native `rnnoise.dll` built from Xiph RNNoise v0.2 + its standard model |
| Pitch | `src/pitch.cpp` — SoundTouch stereo, `setPitchSemiTones(clamp(semitones + octaves*12 + cents/100, -12, 12))`, quick seek, anti-alias, sequence/seek/overlap lengths, tempo/rate difference, dry/wet mix, FIFO zero-fill latency handling | Ported in `Dsp/SoundTouchPitchEffect.cs` using the official SoundTouch 2.3.3 x64 DLL |
| Compressor | `src/compressor.cpp` hosts LSP `sc_compressor_stereo`; defaults from `easyeffects_db_compressor.kcfg` | Stereo-linked feed-forward peak compressor in `Dsp/CompressorEffect.cs` with the same primary controls (threshold, ratio, attack, release, knee, makeup, mix, input/output gain) |

GUI defaults mirror Easy Effects' kcfg defaults: RNNoise wet 0 dB / VAD off / threshold 50 % / release 20 ms;
Pitch dry −100 dB / wet 0 dB / sequence 40 ms / seek 15 ms / overlap 8 ms / quick seek & anti-alias off;
Compressor threshold −12 dB / ratio 4:1 / attack 20 ms / release 100 ms / knee 6 dB / makeup 0 dB / full wet.

Per-effect `inputGainDb` / `outputGainDb` and compressor `mix` exist in `config.json` (not exposed as sliders
in the GUI). Chain order is the order of entries in `"effects"`; disable with `"enabled": false` or the card
switch.

**Latency:** RNNoise framing adds 10 ms. Pitch (SoundTouch) buffers roughly 80–150 ms even at 0 semitones;
turn the Pitch card off if you want the lowest latency and no pitch shift. Total end-to-end path includes the
20 ms capture buffer + 40 ms WASAPI output hint.

---

## Verified behaviour

DSP checks run during development (offline synthetic signals):

- RNNoise: white-noise test signal attenuated by ~72 dB; **AVX2 build: 23.6 ms CPU per second of audio
  (~2.36 % of one core)** vs 44.5 ms (~4.45 %) for the scalar build — measured with `tools\RnNoiseBench` on the
  Ryzen 7 8700F in this PC (both channels, 48 kHz, 30 s of audio).
- Pitch: 440 Hz tone → 879.8 Hz at +12 st, 220.0 Hz at −12 st.
- Compressor: square-wave peak 0.5 (−6.02 dBFS) at threshold −18 dB / ratio 4:1 → gain reduction −8.98 dB,
  output −15.01 dBFS as predicted by the static curve; below threshold → no gain reduction.
- Full chain `rnnoise → pitch → compressor`: 3 s of audio processed in ~160 ms (scalar build; ~110 ms with AVX2).

Live checks on this PC:

- Off-screen UI renders (screenshots above) confirm the GUI launches, populates device pickers, renders
  sliders/toggles, starts the engine, updates live meters, shows the App Mixer rows, and (with Sonar selected)
  shows the conflict banner.
- Running with the own device pair shows `nigga headphones (VB-Audio Virtual Cable)` as output and the hint
  “apps record from ‘nigga microphone’”, with no conflict banner (`tools/gui-own-device.png`).
- Live runs: capture from `PD200X` → chain → render into the virtual mic with 0 underruns / 0 overruns after start.
- `SteelSeries Sonar` (pid 19932) renders its own processed PD200X into `Sonar - Microphone`; the app detects
  another active renderer on the chosen endpoint and shows the amber banner when that endpoint is selected.

## Performance / lightweight footprint

- **CPU (steady state):** RNNoise AVX2 ≈ 2.4 % of one core; Pitch/Compressor per-sample C# is negligible at
  48 kHz; capture + render buffers are plain pre-allocated float arrays. Measured on this PC: RNNoise 23.6 ms per
  second of audio; total DSP for the full chain ≈ 110 ms per second of audio including SoundTouch/compressor.
- **When stopped or idle:** no audio threads, module-level timers only poll UI stats every 50 ms for meters;
  App Mixer rescans sessions only while its tab is visible (every 2 s), otherwise it does nothing.
- **Memory:** typical WPF/.NET footprint measured on this build: ~160 MB peak working set while capturing and
  rendering (includes WPF + .NET runtime + 30 MB compiled RNNoise model data). No background services are
  installed by the app; the only system additions are the VB-Cable driver and the renamed endpoints.
- **Zero extra runtime dependencies:** no Qt/LSP/PipeWire runtime, only the two small native DLLs
  (`rnnoise.dll` ≈ 5.6 MB, `SoundTouchDLL_x64.dll` ≈ 0.26 MB) + NAudio managed DLLs.
- **Optional further savings:** turn the Pitch card off when not pitch-shifting (removes SoundTouch buffering
  CPU/latency); reduce `statsIntervalSeconds` load by closing the window to tray isn't implemented yet.

---

## Repository layout

```
EasyEffectsWin/
├─ README.md
├─ config.json                     Configuration template (with comments)
├─ dist/                           Ready-to-run GUI build (exe, WPF + DLLs, config.json)
├─ tools/
│  ├─ gui-idle.png, gui-running.png, gui-mixer.png, gui-own-device.png  Off-screen UI renders (docs)
│  ├─ inspect_sonar.py             Read-only inspection of SteelSeries Sonar's SQLite settings
│  ├─ setup-own-audio-device.ps1   Elevated script: install VB-Cable / rename virtual endpoints
│  ├─ swap-dist-on-exit.ps1        One-shot helper: swaps dist_new into dist after the old instance closes
│  ├─ RnNoiseBench/                Tiny benchmark comparing scalar vs AVX2 rnnoise.dll CPU cost
│  └─ vbcable/pack46/              VB-Cable driver package (VBCABLE_Driver_Pack46.zip)
├─ src/EasyEffectsWin/
│  ├─ EasyEffectsWin.csproj        WPF app, net8.0-windows, NAudio 2.2.1
│  ├─ app.manifest                 Per-monitor DPI awareness
│  ├─ App.xaml / App.xaml.cs       Startup, config loading (with invalid-file recovery), screenshot mode
│  ├─ Theme.xaml                   Dark theme: brushes, buttons, sliders, switches, dropdown, scrollbar
│  ├─ MainWindow.xaml / .xaml.cs   Full GUI + device enumeration, live updates, meters, auto-save
│  ├─ AppConfig.cs                 JSON configuration model, defaults, Save(), ResolveConfigPath()
│  ├─ AudioEngine.cs               WASAPI capture → DSP chain → ring buffer → WASAPI render, live ApplyConfig
│  ├─ OutputBufferProvider.cs      Thread-safe float ring buffer pulled by WasapiOut
│  ├─ AudioSessionScanner.cs       Enumerates per-app WASAPI render sessions (App Mixer)
│  └─ Dsp/
│     ├─ IAudioEffect.cs, GainUtil.cs, FloatQueue.cs
│     ├─ RnNoiseEffect.cs          Easy Effects RNNoise port + P/Invoke + live UpdateConfig
│     ├─ SoundTouchPitchEffect.cs  Easy Effects Pitch port + SoundTouch P/Invoke + live UpdateConfig
│     └─ CompressorEffect.cs       Compressor + live UpdateConfig
└─ third_party/
   ├─ rnnoise/rnnoise-0.2/         Xiph RNNoise v0.2 source + model
   │  ├─ bin\rnnoise.dll           Bundled build: MSVC /arch:AVX2 (≈2.4 % CPU on this PC)
   │  ├─ bin_avx2\rnnoise.dll      Same AVX2 build (kept for reference)
   │  └─ bin_scalar\rnnoise.dll    Scalar fallback for CPUs without AVX2 (≈4.5 % CPU)
   ├─ soundtouch/v2.3.3/           Official SoundTouch 2.3.3 DLL + headers + C# wrapper (reference)
   ├─ werman/v1.22/                werman RNNoise VST/LV2 release (reference, not used at runtime)
   └─ NAudio-src/                  NAudio source (API reference only)
```

---

## Building from source

Toolchain on this PC: .NET SDK 8.0.428 installed under `%LOCALAPPDATA%\Microsoft\dotnet` (the system
`dotnet.exe` only has the runtime), NAudio 2.2.1 from NuGet, VS Build Tools 2022 for the native DLLs.

```powershell
$dotnet = "$env:LOCALAPPDATA\Microsoft\dotnet\dotnet.exe"
& $dotnet build   src\EasyEffectsWin\EasyEffectsWin.csproj -c Release
& $dotnet publish src\EasyEffectsWin\EasyEffectsWin.csproj -c Release -o dist
copy config.json dist\config.json
```

Native dependencies (already built/copied into `dist`):

- **rnnoise.dll** — built with MSVC from Xiph RNNoise v0.2 (`src/denoise.c rnn.c pitch.c kiss_fft.c celt_lpc.c
  nnet.c nnet_default.c parse_lpcnet_weights.c rnnoise_data.c rnnoise_tables.c`, model `rnnoise_data-0b50c45.tar.gz`
  from media.xiph.org, `/DWIN32 /DRNNOISE_BUILD /DDLL_EXPORT`). The bundled `bin\rnnoise.dll` is compiled with
  `/arch:AVX2` (intrinsics path in `vec_avx.h`, ~1.9× faster than scalar). `bin_scalar\rnnoise.dll` is the
  non-vectorised fallback for CPUs without AVX2 — copy it over if needed. A small `src/os_support.h` shim was
  added for that fallback path.
- **SoundTouchDLL_x64.dll** — official x64 binary from `soundtouch_dll-2.3.3.zip` (surina.net), unmodified.

The csproj copies both DLLs next to the executable and into `dist` automatically.

A development aid is built in: `EasyEffectsWin.exe --screenshot <png> [--screenshot-running]` renders the UI
off-screen to a PNG (used to produce the images above) and exits.

---

## Known limitations / next milestones

- **Not bit-identical compressors:** Easy Effects hosts LSP's `sc_compressor_stereo`. Our compressor matches
  the main controls and behavior (soft-knee, stereo-linked peak detector, feed-forward) but not LSP's extra
  modes (upward/boosting, sidechain HPF/LPF, lookahead, hold, feedback/feed-forward selection). Building LSP
  for Windows (LGPLv3, MinGW) and hosting its CLAP/LV2/VST3 build would give exact parity if needed.
- **48 kHz / 32-bit float only:** PD200X and the Sonar virtual mic already run at 48 kHz float. If the mic's
  default format differs, the app shows a hint and refuses to start with an explanatory message; set it to
  48000 Hz 32-bit float in Windows Sound settings → Advanced.
- **No tray icon / auto-start yet:** the window must stay open while running; closing the window stops
  processing. Next steps: minimize-to-tray, start with Windows, preset hotkeys, importing an Easy Effects
  preset JSON directly.
- **Sonar double-feed** only matters if you choose Sonar's `SteelSeries Sonar - Microphone` as the output;
  the default `nigga headphones` VB-Cable pair is independent and shows no warning.
- **Compressor range in the GUI** is limited to practical voice ranges (ratio 1–20, attack 0–200 ms,
  release 10–1000 ms, makeup ±12/24 dB) even though Easy Effects allows wider ranges; values in `config.json`
  outside those ranges are clamped when the GUI loads them.
- **App Mixer scope:** volume, mute, live peak and playback-device display are in-app; changing which output
  device an individual app uses is delegated to Windows' own Volume Mixer button. Apps that render with WASAPI
  exclusive mode or protected processes (DRM) won't show a controllable session.
- **AVX2:** the bundled `rnnoise.dll` needs an AVX2-capable CPU (all modern Intel/AMD x64 CPUs; this PC has a
  Ryzen 7 8700F). For older CPUs replace it with `third_party\rnnoise\rnnoise-0.2\bin_scalar\rnnoise.dll`.
- **App footprint:** WPF/.NET 8 app, ~160 MB working set while running; not as small as a native Win32 app, but
  DSP CPU stays around 2–3 % of one core. Tray/auto-start and a lighter native UI remain optional future work.

---

## Licensing

The app is GPL-3.0-compatible and derives behavior from Easy Effects (GPL-3.0-or-later), so publish it under
GPL-3.0-or-later with source. Third-party parts: RNNoise (BSD-3-Clause), SoundTouch (LGPL-2.1), NAudio (MIT);
LSP plugins (LGPL-3.0) are only referenced, not bundled.
