# Requirements — Easy Audio

Easy Audio (version 0.3.0) is a Windows desktop app: a low-latency microphone processing chain
(RNNoise → Pitch → Compressor) plus a virtual audio mixer with per-app routing.

See [TUTORIAL.md](TUTORIAL.md) for the step-by-step setup walkthrough.

---

## 1. Running the prebuilt app (`dist/EasyAudio.exe`)

| Area | Requirement |
|---|---|
| **Operating system** | Windows 11 x64 (verified on Windows 11 24H2), or Windows 10 x64 build 20348+. "Route through mic" uses WASAPI process loopback (`VAD\Process_Loopback`), which needs Windows 10 build 20348 / Windows 11. Moving an app off a silent virtual endpoint (e.g. Spotify auto-move) uses the Windows 11 `Windows.Media.Internal.AudioPolicyConfig` API. |
| **Runtime** | **.NET 8 Desktop Runtime (x64)** — `Microsoft.NETCore.App 8.0` and `Microsoft.WindowsDesktop.App 8.0`. The build in `dist/` is framework-dependent (ReadyToRun), so the runtime must be installed. Check with `dotnet --list-runtimes`; download from <https://dotnet.microsoft.com/download/dotnet/8.0> (".NET Desktop Runtime 8.0.x – Windows x64"). |
| **CPU** | x64 CPU with **AVX2** (the bundled `dist/rnnoise.dll` is compiled `/arch:AVX2`; RNNoise alone measures ≈2.4 % of one core on a Ryzen 7 8700F). In total the app measured ≈2–4 % of one core on Studio / App Mixer tabs with the full chain, monitor and UI running. Without AVX2, replace `dist/rnnoise.dll` with `third_party/rnnoise/rnnoise-0.2/bin_scalar/rnnoise.dll` (≈4.5 % CPU for RNNoise alone). |
| **Memory / disk** | ≈155–165 MB private memory (≈190–205 MB working set including shared runtime pages) while capturing and rendering with the monitor on. `dist/` is ≈8.1 MB; a full clone is ≈60 MB. No installer — just run the exe. |
| **Display** | Any Windows display; WPF window, default ≈1160×896, per-monitor DPI aware. |
| **Microphone** | A capture device whose shared-mode format is **48,000 Hz and 32-bit float** (stereo or mono; stereo is used if present). Other formats are refused with an explanatory banner. The default config targets `Microphone (PD200X Podcast Microphone)`. |
| **Virtual cable** | **VB-Audio Virtual Cable** (Pack 46, bundled in `tools/vbcable/pack46/`) installed and its endpoints renamed to the 2-bus layout: `Stream mix` (playback), `nigga mic` (recording), `Nigga X` (spare playback). The `Stream mix` render endpoint must run at **48 kHz, 2 channels** in shared mode (VB-Cable's default). Installing the driver / renaming endpoints requires **administrator rights** once. |
| **Monitor (optional)** | A physical playback device (headphones/speakers) running at **48 kHz, 2 channels** for the `Personal mix` monitor. Virtual cables are excluded from the monitor picker. |
| **Audio mode** | Shared-mode WASAPI (`AudioClientShareMode.Shared`), 48 kHz engine (`SampleRate = 48000`, `Channels = 2`). The app does not resample. |
| **Privileges** | Standard user for `EasyAudio.exe`. Administrator only for `tools\setup-own-audio-device.ps1` (driver install, protected endpoint rename, AudioEndpointBuilder restart). |
| **Writable folder** | The app saves `config.json` beside the exe (or current directory / `%APPDATA%\EasyEffectsWin\config.json`). Keep the app folder writable if you want settings persisted. |
| **Network** | Not needed at runtime. No telemetry, no accounts, no cloud services. Network is only needed to clone the repo or download the .NET runtime. |
| **Other software** | None — no Python, Node.js, Qt or LSP runtime. Only the two native DLLs (`rnnoise.dll`, `SoundTouchDLL_x64.dll`) and NAudio managed DLLs shipped in `dist/`. |

### What the app connects to

```
Microphone (48 kHz, 32-bit float)
   → Easy Audio: RNNoise → Pitch (SoundTouch) → Compressor
   → Stream mix (VB-Audio Virtual Cable, playback)
        │  + "Route through mic" apps (WASAPI process loopback) mixed in
        ▼
   VB-Cable driver loops playback → recording
        ▼
nigga mic (VB-Audio Virtual Cable, recording)
   → Discord / VRChat / games / OBS select this as their microphone

Personal mix monitor → your headphones (only what you hear; does not change Stream mix)
```

- **Games / Discord / VRChat / OBS** must select `nigga mic (VB-Audio Virtual Cable)` as their input device.
- **`Stream mix`** is a playback endpoint — do not select it as a microphone.
- **`Nigga X`** is the renamed spare VB-Cable playback endpoint (`CABLE In 16ch`); unused by default.
- The bundled `dist/config.json` reflects the original author's PC (input `Microphone (PD200X Podcast Microphone)`, output `Stream mix (VB-Audio Virtual Cable)`, monitor `Headphones (AWPRO H Wired Game)` at 100 %, `autoStart: true`, `routedApps: ["Spotify"]`). On other hardware, pick your devices in the Studio tab; a missing device name shows an error banner.
- App Mixer sees standard shared-mode playback sessions. WASAPI-exclusive apps and DRM-protected processes are not listed and cannot be tapped.
- Apps playing on a virtual endpoint (SteelSeries Sonar / VB-Cable / Steam Streaming) cannot be tapped directly because the virtual driver swallows the audio before loopback sees it; Easy Audio switches such an app to your audible headphones. Spotify is restarted once automatically for this.

---

## 2. Building from source

| Component | Requirement |
|---|---|
| **.NET SDK** | .NET **8.0 SDK x64** (developed with 8.0.428). The project targets `net8.0-windows` with `UseWPF=true`. On the reference PC the SDK is installed at `%LOCALAPPDATA%\Microsoft\dotnet\dotnet.exe` while the system `dotnet.exe` has only the runtime — use the full path or any SDK 8 `dotnet` on `PATH`. |
| **NuGet package** | `NAudio 2.2.1` (restored from nuget.org or the local NuGet cache). |
| **MSVC (optional)** | Visual Studio 2022 Build Tools with the C compiler are needed only to rebuild `rnnoise.dll` from `third_party/rnnoise/rnnoise-0.2` (sources + model data are included). Prebuilt AVX2 and scalar DLLs are checked in, so a normal build needs no C toolchain. |
| **PowerShell** | Windows PowerShell 5.1+ for `tools\setup-own-audio-device.ps1`. |
| **OS** | Same as the run requirements (Windows 10 build 20348+ / Windows 11 x64). |

```powershell
# from the repository root
$dotnet = "$env:LOCALAPPDATA\Microsoft\dotnet\dotnet.exe"   # or just `dotnet` if SDK 8 is on PATH
& $dotnet build   src\EasyEffectsWin\EasyEffectsWin.csproj -c Release
& $dotnet publish src\EasyEffectsWin\EasyEffectsWin.csproj -c Release -r win-x64 --self-contained false -p:PublishReadyToRun=true -o dist
Copy-Item config.json dist\config.json -Force
```

- Native dependencies are already checked in and copied to `dist/` by the csproj:
  - `rnnoise.dll` — Xiph RNNoise v0.2 built with MSVC `/arch:AVX2` (`third_party/rnnoise/rnnoise-0.2/bin_avx2/rnnoise.dll`).
  - `SoundTouchDLL_x64.dll` — official SoundTouch 2.3.3 x64 DLL (`third_party/soundtouch/v2.3.3/SoundTouchDLL_x64.dll`).
- Development screenshots can be generated with `EasyAudio.exe --screenshot <png> [--screenshot-running] [--screenshot-mixer]`.

---

## 3. Third-party components and licenses

| Component | Version / source | License | Used for |
|---|---|---|---|
| **RNNoise** | v0.2, Xiph (`third_party/rnnoise/rnnoise-0.2`) | BSD-3-Clause | Noise suppression (`rnnoise.dll`, AVX2 + scalar builds) |
| **SoundTouch** | 2.3.3 (official DLL, `third_party/soundtouch/v2.3.3`) | LGPL-2.1 | Pitch shifting (`SoundTouchDLL_x64.dll`) |
| **NAudio** | 2.2.1 (NuGet) | MIT | WASAPI capture / playback |
| **VB-Audio Virtual Cable** | Pack 46 (`tools/vbcable/pack46`) | Free / donationware (vb-audio.com) | Virtual audio cable driver — installed separately by the setup script |
| **Easy Effects** | 8.4.0 (upstream reference only, GPL-3.0) | GPL-3.0-or-later | Behaviour reference for chain / defaults; not bundled |
| **Easy Audio** | 0.3.0, this repository | GPL-3.0-or-later | Application |

---

## 4. Reference environment used for verification

- Windows 11 24H2 x64
- AMD Ryzen 7 8700F (AVX2), .NET SDK 8.0.428, .NET 8 Desktop Runtime
- Microphone: `Microphone (PD200X Podcast Microphone)` — 48 kHz, 2 ch, 32-bit float
- Monitor: `Headphones (AWPRO H Wired Game)` at 100 %
- VB-Cable Pack 46 installed, renamed via `tools\setup-own-audio-device.ps1 -Target TwoBus`
- Easy Audio 0.3.0, ReadyToRun framework-dependent build in `dist/`
- Output path verified on this PC: `Stream mix` supports an IAudioClient3 shared period of 128 frames (2.67 ms; default 480 / 10 ms, endpoint buffer 280 frames). Live stats held `queue 24–33 ms · output low-latency 2.7 ms · underruns 0 · overruns 0` (30 ms queue target); total process CPU ≈2–4 % of one core, private memory ≈155–166 MB.
- Input level staging verified offline on speech at the reference mic's quiet level (−45.5 dBFS RMS): auto gain +20.8 dB brought speech to −22.5 dBFS RMS with peaks at −4.2 dBFS; a muted-mic recording (RMS −66 dBFS) stayed at 0 dB gain and silent.

---

## 5. Known constraints

- **48 kHz stereo only.** The engine is fixed at 48 kHz / 2 channels; the mic must be 48 kHz 32-bit float, and `Stream mix` + the monitor must be 48 kHz / 2 ch.
- **No device format conversion:** the engine processes 48 kHz float only. Inside the output queue a small ±0.3 % drift-compensating resample keeps the 30 ms cushion stable; it is not a general sample-rate converter.
- **Pitch latency:** SoundTouch adds ≈80–150 ms when pitch shifting is active. At an effective shift of 0 semitones the app bypasses SoundTouch entirely (zero added latency). Turn the Pitch card off for the lowest latency. The path keeps ≈53 ms of buffering inside the app: 10 ms capture block + 10 ms RNNoise frame + ~30 ms drift-controlled queue + 2.67 ms low-latency output period (plus mic/cable hardware delay). On the reference PC `Stream mix` exposes an IAudioClient3 minimum shared period of 128 frames (2.67 ms); the app uses it automatically and reports `output low-latency 2.7 ms` plus the live queue depth in the Live Levels footer.
- **Virtual cable format:** `Stream mix` must accept 48 kHz stereo float for the low-latency shared stream (`InitializeSharedAudioStream` with the IEEE-float format). If a driver/endpoint does not offer a lower shared period or rejects the float stream, Easy Audio falls back to event-driven NAudio `WasapiOut` (10 ms buffer, 40 ms queue target) and reports `output event 10.0 ms`.
- **Input level:** automatic gain adds up to +24 dB ahead of the effects chain (speech target −20 dBFS RMS) and a −0.5 dBFS peak limiter follows it; disable with `"autoGain": false`.
- **AVX2** is required by the bundled `rnnoise.dll`; use the scalar DLL on older CPUs.
- **No installer / auto-update / tray icon** yet. `"autoStart": true` starts processing when the window opens, not at Windows logon.
- **Compressor** matches the main controls of LSP's compressor in Easy Effects but is not bit-identical (no upward/sidechain/lookahead modes).
- **VB-Cable** is a third-party kernel-mode driver; installing it briefly interrupts audio (AudioEndpointBuilder restart) and may require one reboot on first install.
