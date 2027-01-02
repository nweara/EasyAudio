# Tutorial — Easy Audio from zero to a working mic chain

This walkthrough takes you from a clean Windows PC to a working Easy Audio setup:

- your microphone (e.g. PD200X) → **RNNoise → Pitch → Compressor** → virtual cable
- Discord / VRChat / games record the processed mic from **`nigga mic`**
- optional **Personal mix** monitor so you hear what everyone else hears
- optional **Route through mic** so Spotify (or any other app) is mixed into your mic too

See [REQUIREMENTS.md](REQUIREMENTS.md) for the full hardware/software matrix and
[README.md](README.md) for the architecture.

![Studio tab](docs/screenshots/main.png)

---

## 0. How the audio routing works

Easy Audio uses **VB-Audio Virtual Cable** as a dedicated virtual device pair. Its endpoints are renamed
into a "2-bus" layout:

| Windows endpoint | Type | Role |
|---|---|---|
| `Stream mix (VB-Audio Virtual Cable)` | Playback (render) | Easy Audio plays your processed mic here; routed apps are mixed in here too. **Everyone hears what goes into this device.** |
| `nigga mic (VB-Audio Virtual Cable)` | Recording (capture) | VB-Cable loops `Stream mix` into this endpoint. **Discord, VRChat, games and OBS pick this as their microphone.** |
| `Nigga X (VB-Audio Virtual Cable)` | Playback (render) | Renamed spare VB-Cable input (`CABLE In 16ch`); unused by default. |

Separately, **Personal mix** is a headphone monitor inside Easy Audio: it plays the processed mic to your
own headphones, without changing anything that goes to `nigga mic` (it does not include the routed apps).

```
Microphone ──► RNNoise ──► Pitch ──► Compressor ──► Stream mix (playback)
                                                   ├─ + apps with "Route through mic" (process loopback)
                                                   ▼
                                          VB-Cable driver loop
                                                   ▼
                                            nigga mic (recording) ──► Discord / game / stream
Personal mix ──► your headphones (processed mic only; only you hear this)
```

---

## Step 1 — Get the repository

```powershell
git clone https://github.com/nweara/EasyAudio.git
cd EasyAudio
```

Or open <https://github.com/nweara/EasyAudio>, choose **Code → Download ZIP**, and extract it.

You only need the **`dist/`** folder to run the app; `tools/` contains the setup script and helper tools.

| Path | What it is |
|---|---|
| `dist\EasyAudio.exe` | Ready-to-run app (needs .NET 8 Desktop Runtime) |
| `dist\config.json` | Settings for the author's PC — adjust for yours in Step 5 |
| `tools\setup-own-audio-device.ps1` | Elevated script: installs VB-Cable and renames endpoints |
| `tools\vbcable\pack46\` | Bundled VB-Cable Pack 46 installer |
| `src\EasyEffectsWin\` | C# / WPF source code |
| `docs\screenshots\` | Live GUI screenshots |

---

## Step 2 — Install the .NET 8 Desktop Runtime

`dist\EasyAudio.exe` is framework-dependent. If it does not start (or Windows shows a "download .NET"
dialog), install the **.NET Desktop Runtime 8.0 (x64)**:

<https://dotnet.microsoft.com/download/dotnet/8.0> → *".NET Desktop Runtime 8.0.x – Windows x64"*

Check what is installed:

```powershell
dotnet --list-runtimes
```

You need both `Microsoft.NETCore.App 8.x` and `Microsoft.WindowsDesktop.App 8.x`.

---

## Step 3 — Install the virtual cable and rename the endpoints

Open **PowerShell as Administrator** in the repository root (Win → type *PowerShell* → right-click →
*Run as administrator*, then `cd` into the folder). Both commands change system audio configuration and
briefly restart the Windows audio endpoint service.

### 3a. Install VB-Cable and apply the first set of names

```powershell
powershell -ExecutionPolicy Bypass -File tools\setup-own-audio-device.ps1 -Target VBCable
```

What this does:

1. If VB-Cable is not installed, it runs the bundled `tools\vbcable\pack46\VBCABLE_Setup_x64.exe -i -HiddenInstall`.
2. Renames the cable's playback endpoint to `nigga headphones` and its recording endpoint to `nigga microphone`.
3. If the endpoints do not appear immediately, it tells you to reboot and registers a **one-time logon task**
   that finishes the rename automatically after your next sign-in.

If it printed `REBOOT_REQUIRED`, reboot now, sign in, wait a few seconds, then open an elevated PowerShell
again and continue.

> Already installed VB-Cable and renamed by hand? Skip to 3b — as long as the endpoints exist, 3b finds them.

### 3b. Apply the final 2-bus names

```powershell
powershell -ExecutionPolicy Bypass -File tools\setup-own-audio-device.ps1 -Target TwoBus
```

This renames the three VB-Cable endpoints to the names Easy Audio expects:

```
Stream mix  (playback)   ← processed mic + apps routed through mic
nigga mic   (recording)  ← what games and streams record
Nigga X     (playback)   ← extra cable input endpoint
```

### 3c. Verify the endpoints exist

Open **Settings → System → Sound** (or `mmsys.cpl` via Win+R), or run:

```powershell
Get-PnpDevice -Class AudioEndpoint -Status OK |
  Select-Object FriendlyName | Sort-Object FriendlyName
```

You should see `Stream mix (VB-Audio Virtual Cable)`, `Nigga X (VB-Audio Virtual Cable)` and
`nigga mic (VB-Audio Virtual Cable)`.

- Logs from the script are written to `tools\setup-own-audio-device.log` and
  `tools\setup-own-audio-device.worker.log`.
- Don't have VB-Cable and don't want to install it? Easy Audio can use another loopback virtual pair
  (for example `SteelSeries Sonar - Microphone`) as its output — pick it in the Studio tab. The
  `Stream mix` / `nigga mic` layout is simply the recommended, dedicated setup.

---

## Step 4 — Set Windows audio formats to 48 kHz

Easy Audio's engine is fixed at **48 kHz / stereo** and does not resample. It validates formats and shows
an explanatory banner if something does not match.

1. **Microphone — 48 kHz, 32-bit float**
   - Settings → System → Sound → click your microphone → set **Format** to `48000 Hz` / 32-bit float
     (or open classic **Sound Control Panel** → *Recording* → your mic → *Properties* → *Advanced* →
     *Default Format* → select `2 channel, 32-bit, 48000 Hz` float if offered, or `1 channel` on mono
     microphones → OK).
   - The app requires **32-bit float** (`IeeeFloat`/`Extensible`) and **48000 Hz**. If your mic only offers
     16/24-bit integer formats, enable a 32-bit float format in the driver or use a converter.
2. **`Stream mix` — 48 kHz, 2 channels**
   - VB-Cable defaults to 48 kHz stereo. If you changed it, set *Playback → `Stream mix` → Properties →
     Advanced* back to `48000 Hz`, 2 channels.
3. **Headphones (for Personal mix) — 48 kHz, 2 channels**
   - Windows' default shared-mode format is normally 48 kHz; if the app reports a monitor format error,
     set your headphones to `48000 Hz`, 2 channels under *Playback → Properties → Advanced*.
4. **`nigga mic`** does not need changes — it follows `Stream mix`.

---

## Step 5 — Launch Easy Audio and pick your devices

Double-click **`dist\EasyAudio.exe`**. The window opens on the **Studio** tab:

![Studio tab](docs/screenshots/main.png)

1. **Microphone** (top-left) — pick your microphone, e.g. `Microphone (PD200X Podcast Microphone)`.
2. **Stream mix output** (top-right) — pick `Stream mix (VB-Audio Virtual Cable)`. The hint underneath
   reads *"apps record from 'nigga mic'"*.
3. **Preset** (top-right) — choose one:
   - **Easy Effects** (`easy`): RNNoise wet 0 dB (full denoise, VAD off), Pitch enabled (0 st, bypassed
     while the shift is zero), Compressor −12 dB / 4:1 / 20 ms attack / 100 ms release / 6 dB knee /
     0 dB makeup.
   - **Natural Voice** (`natural`): RNNoise blended 50/50 (wet −6 dB), Pitch off, Compressor −18 dB /
     3:1 / 10 ms / 80 ms / 8 dB knee / +4 dB makeup.
4. **Effect cards** — fine-tune anything. Examples:
   - Noise Suppression: *Wet* (denoise strength), optional *Voice activity gating* (VAD) with threshold
     and release.
   - Pitch Shift: *Semitones* / *Cents* / *Octaves*; expand **Advanced settings** for quick-seek,
     anti-alias, sequence/seek/overlap lengths.
   - Compressor: threshold, ratio, attack, release, knee, makeup. The **GAIN REDUCTION** meter shows
     live compression.
   All changes apply live while running, without restarting the engine.
5. **Live levels** (bottom card) — shows input/output meters, voice activity, buffer underruns/overruns,
   and the **Personal mix** monitor:
   - Flip the switch on, choose your **headphones** (e.g. `Headphones (AWPRO H Wired Game)`) and set the
     volume (100 % is typical). This is what you hear; it does not change what goes to `nigga mic`.
6. Click **Start microphone** (top-right). The pill turns green (**Running**) and the button turns red
   (**Stop microphone**). Talk and check that the input/output meters move. The footer under the meters
   shows live buffering stats: `queue <ms> · output low-latency 2.7 ms · underruns 0 · overruns 0` (or
   `output event 10.0 ms` on endpoints that only offer standard shared mode). While the automatic gain is
   lifting a quiet microphone it also shows `auto gain +<dB>`.

> **Using this on a different PC than the author's?** `dist\config.json` starts with the author's device
> names (`PD200X`, `Headphones (AWPRO H Wired Game)`), `autoStart: true` and `routedApps: ["Spotify"]`.
> If a device is missing, press **Stop microphone**, pick the right devices in the dropdowns above, and
> make sure the monitor is on a device you actually have. Settings save automatically.

### Where settings are stored

`config.json` is resolved in this order:

1. `--config <path>` / `-c <path>` command-line argument
2. `config.json` in the current working directory
3. `config.json` next to `EasyAudio.exe` (the normal case for `dist\`)
4. `%APPDATA%\EasyEffectsWin\config.json` (created with defaults if none exists)

Changes are auto-saved ~500 ms after the last change and on exit. Comments in a hand-edited file are not
preserved once the app writes it.

---

## Step 6 — Select `nigga mic` as the microphone in your apps

In each app, choose **`nigga mic (VB-Audio Virtual Cable)`** as the microphone / input device:

- **Discord**: User Settings → Voice & Video → *Input Device* → `nigga mic (VB-Audio Virtual Cable)`.
  Turn Discord's own noise suppression / echo cancellation off if you want the app's chain to be the only
  processing. Use Discord's mic test to confirm the meter moves.
- **VRChat**: Settings → Audio → *Microphone* → `nigga mic (VB-Audio Virtual Cable)`.
- **Games / OBS / browser sites**: select the same recording device as microphone.

Do not select `Stream mix` or your physical microphone there — `Stream mix` is playback, and the physical
mic bypasses Easy Audio's processing.

---

## Step 7 — App Mixer: route app audio through your mic

Open the **App Mixer** tab:

![App Mixer tab](docs/screenshots/mixer.png)

Every app currently playing audio on the PC gets one row (duplicate sessions and multi-device apps are
merged). Each row shows:

- app badge + name, and where it is currently playing (e.g. *Playing to Headphones*)
- **Route through mic** button (green with a check mark while routed)
- live mini peak meter, mute toggle and 0–100 % volume slider
- **Refresh** and **Open Windows Volume Mixer** at the top

### Route an app through the mic

1. Make sure the microphone is running (**Running** pill is green). Otherwise the app shows
   *"Start the microphone first"*.
2. Find the app (e.g. Spotify) and click **Route through mic**.
3. The button turns green: **Routed through mic ✓**, and the subtitle reads
   *"Routed through mic — mixed into Stream mix (nigga mic)"*.

What happens: Easy Audio taps that app's audio with **WASAPI process loopback** (the app + its child
processes) and mixes it into `Stream mix`, on top of your processed mic. Everyone listening to `nigga mic`
hears both your voice and the app. The app itself keeps playing normally for you — you still hear it on
your own output device. Click **Route through mic** again to stop routing it.

Routed apps are saved in `config.json` → `"routedApps"` and re-applied on the next run when the app is
found again.

### Apps playing on a silent virtual endpoint

If an app is playing to a virtual endpoint (SteelSeries Sonar, VB-Cable, Steam Streaming), the virtual
driver swallows the audio before loopback can see it, so it cannot be tapped while playing there. In that
case Easy Audio switches the app's output to your audible headphones/speakers for future streams, then
routes it:

- **Spotify** is restarted once automatically so its live stream reopens on the headphones. If it comes
  back paused, press Play in Spotify. A banner tells you what happened.
- **Other apps** show a banner asking you to restart the app (or start the next track); after that the
  audio plays in your ears and through `nigga mic`.

### Good to know

- Mute and volume change the app's live WASAPI sessions immediately.
- Exclusive-mode apps and DRM-protected processes do not appear and cannot be controlled or tapped.
- System/helper sessions (`audiodg`, Easy Audio itself) are hidden.
- The mixer rescans sessions every 2 s only while its tab is visible or while at least one app is routed
  (to keep that app's process IDs current); otherwise it does nothing in the background. Routed apps keep
  being tapped as long as the mic is running.
- `Route through mic` only exists in this app — it is not a change to Windows' persisted default output
  devices (except for the virtual-endpoint rescue described above).

---

## Step 8 — Optional tuning

- **Pitch without latency:** at 0 semitones / 0 cents / 0 octaves the Pitch stage is bypassed completely
  (zero SoundTouch buffering). Turn the Pitch card off for the lowest possible latency, or leave it on and
  only pay the ≈80–150 ms when you actually shift pitch.
- **Buffer sizes** live in `config.json`: `captureBufferMs` (default 10) sets the WASAPI capture buffer hint.
  `outputLatencyMs` (default 10) is the latency hint for the fallback WasapiOut path (endpoints without
  low-latency shared mode) and for the Personal mix monitor. On `Stream mix` the app automatically uses the
  endpoint's minimum IAudioClient3 period (2.67 ms on VB-Cable) and holds its queue near 30 ms with drift
  compensation, so no tuning is needed for the main path.
- **Auto-start processing:** `"autoStart": true` starts the chain as soon as the window opens. This is not
  a Windows logon auto-start — launch the exe yourself (or put a shortcut in your Startup folder).
- **Pitch advanced settings:** quick-seek, anti-alias, sequence length (40 ms), seek window (15 ms) and
  overlap (8 ms) mirror Easy Effects' Pitch defaults.
- **Natural Voice preset** is a good choice if full RNNoise feels too aggressive or metallic.
- **Audio formats** can also be changed in `config.json` (`"effects"` array: enable/disable each stage,
  `wetDb`, `vadEnabled`, compressor `thresholdDb` / `ratio` / `attackMs` / `releaseMs` / `kneeDb` /
  `makeupDb`, etc.). The GUI writes these values when you move sliders.
- **Command line:** `EasyAudio.exe --config D:\my-config.json` loads and saves that config file instead.

---

## Step 9 — Verify everything works

1. **Running state:** green pill shows *Running*; input and output meters move when you talk. The footer line
   under the metres should read like `Voice activity 0.00 · queue 28 ms · output low-latency 2.7 ms ·
   underruns 0 · overruns 0` — `queue` normally stays between about 24 and 38 ms, `output low-latency 2.7 ms`
   confirms the IAudioClient3 render path is active (otherwise it says `event 10.0 ms`), and underruns /
   overruns stay at 0. When you talk into a quiet microphone, `auto gain +XX dB` appears next to them.
2. **Personal mix:** switch on and you hear your processed voice in your headphones.
3. **Games / Discord:** they record `nigga mic (VB-Audio Virtual Cable)` — their mic test meter moves
   when you talk, and stays silent when you are quiet.
4. **Pitch:** set +4 semitones while listening to Personal mix — your voice goes higher; back to 0 and it
   returns to normal with no noticeable delay.
5. **App Mixer:** Spotify row turns green after *Route through mic*; with a song playing the app's mini
   meter moves and the people in Discord hear the song together with your mic. The Spotify row subtitle
   reads *Routed through mic — mixed into Stream mix (nigga mic)*.
6. **Expected latency:** with Easy Effects preset, pitch at 0 st (bypassed) and default buffers, buffering
   inside Easy Audio is roughly 53 ms (10 ms capture block + 10 ms RNNoise frame + ~30 ms drift-controlled
   queue + 2.7 ms low-latency output period), plus the microphone/cable hardware delay. On the reference PC the
   Live Levels footer shows `output low-latency 2.7 ms` and a `queue` of about 24–38 ms with 0 underruns/overruns.
   Actively shifting pitch adds ≈80–150 ms of SoundTouch buffering.

---

## Troubleshooting

| Symptom | Fix |
|---|---|
| `EasyAudio.exe` does nothing / asks for .NET | Install **.NET 8 Desktop Runtime (x64)**; verify `dotnet --list-runtimes` lists `Microsoft.WindowsDesktop.App 8.x`. |
| Banner: *"Unsupported capture format … Set the microphone to 32-bit float"* | In Windows sound settings set the microphone's default format to **32-bit float**, 48000 Hz. |
| Banner: *"The microphone is running at 44100/96000 Hz but this build processes at 48 kHz"* | Set the mic's default format to **48000 Hz** (Sound Control Panel → Recording → mic → Properties → Advanced). |
| Banner about virtual output format / expected 48000 Hz 2 ch | Set `Stream mix` (and the monitor headphones) to 48 kHz, 2 channels in their Advanced properties. Reinstall VB-Cable if `Stream mix` is missing. |
| Banner: no device matches … | The name in `config.json` does not exist on this PC. Pick the right device in the dropdowns, or edit `config.json`. |
| Banner: monitor device error | The monitor headphone device is not connected or not 48 kHz stereo. Pick another playback device or switch Personal mix off — mic processing keeps running. |
| Banner that another process (e.g. SteelSeries Sonar) is rendering on the endpoint | Another app (Sonar) is feeding the same virtual mic and will double-feed audio. Pick `Stream mix` instead of Sonar's endpoint, or disable Sonar's mic. |
| Nobody hears me in Discord/game | Make sure the app/game's input is `nigga mic (VB-Audio Virtual Cable)` (not `Stream mix`, not the physical mic); the app shows *Running*; `Stream mix` is not muted in Windows Volume Mixer. |
| Personal mix is silent | Switch it on, pick your actual headphones, raise its volume slider. |
| App Mixer is empty | Play audio in the app, press **Refresh**. Exclusive-mode or DRM apps never appear. |
| *Route through mic* says "Start the microphone first" | Click **Start microphone** and wait for the green *Running* pill. |
| Routed app is silent for others | If it was playing to a virtual endpoint, Spotify restarts once (press Play if paused); other apps need a restart or next track. Apps in exclusive mode cannot be tapped. |
| Setup script: "not recognized as administrator" / access denied | Start PowerShell with *Run as administrator*; the script needs admin to install the driver and rename protected endpoints. |
| Setup script never finds VB-Cable endpoints | Reboot once after first install, sign in, and re-run `-Target VBCable` then `-Target TwoBus`; check `tools\setup-own-audio-device.log` and `tools\setup-own-audio-device.worker.log`. |
| Audio glitches / crackles | The output queue targets 30 ms and absorbs ~25 ms capture stalls with 0 underruns; occasional underruns mean the PC stalled longer than that — close CPU-heavy background apps or raise `captureBufferMs` slightly. Make sure `Stream mix` runs at 48 kHz stereo. If the voice is quiet or Discord says no audio input, check the Live Levels meters: automatic gain (up to +24 dB) engages once speech stays above the room-noise floor; a hardware-muted mic stays silent. |
| App crashes at start with an AVX2/illegal-instruction error | Your CPU lacks AVX2: copy `third_party\rnnoise\rnnoise-0.2\bin_scalar\rnnoise.dll` over `dist\rnnoise.dll`. |
| Config got corrupted after hand-editing | The app backs it up as `config.json.invalid.bak` and starts with defaults. Delete `config.json` to reset. |

---

## Uninstall / reset

1. Click **Stop microphone** and close Easy Audio.
2. Delete the app folder (`dist\` / cloned repo). The app installs no service and no startup entry.
3. Optional: uninstall **VB-Cable** via *Settings → Apps* or `tools\vbcable\pack46\VBCABLE_Setup_x64.exe`;
   the `Stream mix` / `nigga mic` / `Nigga X` endpoints disappear with the driver. The setup script's
   temporary scheduled tasks (`EasyEffectsWin-AudioRenameWorker`, `EasyEffectsWin-RenameVBCable`) delete
   themselves after use.
4. Settings reset: delete `config.json` next to `EasyAudio.exe` (and `%APPDATA%\EasyEffectsWin\config.json`
   if present).

---

## Building from source (short version)

```powershell
$dotnet = "$env:LOCALAPPDATA\Microsoft\dotnet\dotnet.exe"   # or any .NET 8 SDK on PATH
& $dotnet publish src\EasyEffectsWin\EasyEffectsWin.csproj -c Release -r win-x64 --self-contained false -p:PublishReadyToRun=true -o dist
Copy-Item config.json dist\config.json -Force
.\dist\EasyAudio.exe
```

Full build requirements are in [REQUIREMENTS.md](REQUIREMENTS.md).
