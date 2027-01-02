using System.Runtime.InteropServices;
using EasyEffectsWin.Dsp;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;
using NAudio.Wave;

namespace EasyEffectsWin;

public sealed class AudioStats
{
    public double InputRmsDb { get; init; }
    public double OutputRmsDb { get; init; }
    public double OutputPeakDb { get; init; }
    public float GainReductionAvgDb { get; init; }
    public float GainReductionPeakDb { get; init; }
    public float VadProbability { get; init; }
    public long UnderrunFrames { get; init; }
    public long OverrunFrames { get; init; }
    public long CaptureCallbacks { get; init; }
    public double QueueMs { get; init; }
    public double OutputEnginePeriodMs { get; init; }
    public bool LowLatencyOutput { get; init; }
    public double AutoGainDb { get; init; }
}

/// <summary>
/// Windows audio engine: WASAPI capture of the real microphone -> Easy Effects style DSP chain
/// -> WASAPI playback into a virtual microphone render endpoint (SteelSeries Sonar by default).
/// </summary>
public sealed class AudioEngine : IDisposable
{
    private const int SampleRate = 48000;
    private const int Channels = 2;

    private AppConfig _config;
    private readonly Action<string> _log;
    private readonly object _chainLock = new();
    private readonly List<IAudioEffect> _effects = [];
    private readonly List<string> _effectKeys = [];
    private readonly object _statsLock = new();

    private CompressorEffect? _compressor;
    private RnNoiseEffect? _rnnoise;
    private readonly AutoGainStage _autoGain = new();
    private readonly OutputLimiter _limiter = new();

    private MMDeviceEnumerator? _enumerator;
    private MMDevice? _captureDevice;
    private MMDevice? _renderDevice;
    private WasapiCapture? _capture;
    private IWavePlayer? _output;
    private OutputBufferProvider? _provider;
    private WaveFormat? _captureFormat;
    private double _outputEnginePeriodMs = 10.0;
    private bool _lowLatencyOutput;

    private readonly object _monitorLock = new();
    private MMDevice? _monitorDevice;
    private MMDevice? _preResolvedMonitorDevice;
    private WasapiOut? _monitorOutput;
    private OutputBufferProvider? _monitorProvider;
    private volatile float _monitorVolume = 0.7f;

    private float[] _left = [];
    private float[] _right = [];
    private float[] _outputFloats = [];
    private float[] _monitorFloats = [];
    private float[] _streamFloats = [];
    private float[] _appMixFloats = [];

    private readonly AppMixSink _appMix = new();
    private readonly Dictionary<int, ProcessLoopbackCapture> _appCaptures = new();
    private readonly object _appCaptureLock = new();

    private double _inSumSq;
    private double _outSumSq;
    private double _outPeak;
    private long _sampleCount;
    private long _captureCallbacks;

    private bool _running;
    private bool _disposed;

    public AudioEngine(AppConfig config, Action<string> log)
    {
        _config = config;
        _log = log;
    }

    public bool IsRunning => _running;

    /// <summary>Friendly name of the capture endpoint currently in use (set after Start).</summary>
    public string CaptureDeviceName { get; private set; } = "";

    /// <summary>Friendly name of the virtual-mic render endpoint currently in use (set after Start).</summary>
    public string RenderDeviceName { get; private set; } = "";

    /// <summary>Other processes that already had an active render session on the target endpoint when Start() ran.</summary>
    public IReadOnlyList<string> OtherRenderApps { get; private set; } = Array.Empty<string>();

    /// <summary>Error message from the last monitoring start attempt, or null when monitoring is fine/off.</summary>
    public string? MonitorError { get; private set; }

    /// <summary>Human-readable format summary, e.g. "48 kHz · stereo · 32-bit float".</summary>
    public string FormatSummary { get; private set; } = "48 kHz · stereo · float32";

    public void Start()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (_running)
        {
            return;
        }

        lock (_chainLock)
        {
            RebuildChainLocked(CollectEnabledEffects());
        }

        _enumerator = new MMDeviceEnumerator();
        _captureDevice = FindDevice(DataFlow.Capture, _config.InputDevice, nameof(AppConfig.InputDevice));

        // Enumerate active render endpoints once and pick both the virtual mic output and (when enabled) the
        // monitor device from the same snapshot: halves the COM enumeration work at start-up.
        var renderDevices = _enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active).ToList();
        try
        {
            _renderDevice = PickDevice(renderDevices, _config.OutputDevice, DataFlow.Render, nameof(AppConfig.OutputDevice));

            _preResolvedMonitorDevice = null;
            if (_config.MonitorEnabled && !string.IsNullOrWhiteSpace(_config.MonitorDevice))
            {
                _preResolvedMonitorDevice = renderDevices.FirstOrDefault(d =>
                    !ReferenceEquals(d, _renderDevice) &&
                    d.FriendlyName.Contains(_config.MonitorDevice, StringComparison.OrdinalIgnoreCase));
            }

            foreach (var device in renderDevices)
            {
                if (!ReferenceEquals(device, _renderDevice) && !ReferenceEquals(device, _preResolvedMonitorDevice))
                {
                    device.Dispose();
                }
            }
        }
        catch
        {
            foreach (var device in renderDevices)
            {
                if (!ReferenceEquals(device, _renderDevice) && !ReferenceEquals(device, _preResolvedMonitorDevice))
                {
                    try { device.Dispose(); } catch { }
                }
            }

            _renderDevice?.Dispose();
            _renderDevice = null;
            _preResolvedMonitorDevice?.Dispose();
            _preResolvedMonitorDevice = null;
            throw;
        }

        CaptureDeviceName = _captureDevice.FriendlyName;
        RenderDeviceName = _renderDevice.FriendlyName;
        OtherRenderApps = FindOtherRenderSessions(_renderDevice);

        _log($"Capture device : {CaptureDeviceName}");
        _log($"Render device  : {RenderDeviceName}");

        // Event-driven capture (WASAPI event callback) at a small buffer duration gives the lowest latency
        // without polling sleeps between packets.
        _capture = new WasapiCapture(_captureDevice, true, Math.Max(5, _config.CaptureBufferMs));
        _captureFormat = _capture.WaveFormat;
        ValidateCaptureFormat(_captureFormat);

        var renderFormat = _renderDevice.AudioClient.MixFormat;
        ValidateRenderFormat(renderFormat);

        // Prefer the low-latency IAudioClient3 shared stream (2.67 ms periods on VB-Cable). If the endpoint or
        // driver does not offer it, fall back to NAudio's event-driven WasapiOut (never polling sleeps).
        LowLatencyWasapiOut? lowLatency = null;
        try
        {
            lowLatency = new LowLatencyWasapiOut(_renderDevice);
        }
        catch (Exception ex)
        {
            _log($"low-latency render not available: {ex.Message}");
        }

        _provider = null;

        try
        {
            if (lowLatency == null)
            {
                throw new NotSupportedException("Endpoint does not expose a low-latency shared period.");
            }

            // Queue target 1440 frames = 30 ms with a matching pre-roll: the cushion absorbs typical scheduling
            // hiccups (capture stalls of ~25 ms) and the drift-compensating resampler (±0.3 % = ±3000 ppm range)
            // holds it there. The old 13 ms target ran as low as 4-5 ms and clicked on any hiccup or larger
            // clock difference.
            var lowLatencyProvider = new OutputBufferProvider(
                SampleRate, Channels, capacitySeconds: 0.25, leadFrames: 1440, targetFrames: 1440);
            lowLatency.Init(lowLatencyProvider);
            _provider = lowLatencyProvider;
            _output = lowLatency;
            _lowLatencyOutput = true;
            _outputEnginePeriodMs = lowLatency.EnginePeriodMs;
            _log($"Render path    : low-latency WASAPI IAudioClient3, period {lowLatency.EnginePeriodFrames} frames ({lowLatency.EnginePeriodMs:0.00} ms), endpoint buffer {lowLatency.BufferFrames} frames");
        }
        catch (Exception ex)
        {
            _log($"low-latency render unavailable ({ex.Message}); using event-driven WasapiOut");
            lowLatency?.Dispose();

            // Event-driven WasapiOut reads 480-frame blocks; a 40 ms cushion keeps a whole read block buffered.
            var fallbackProvider = new OutputBufferProvider(
                SampleRate, Channels, capacitySeconds: 0.3, leadFrames: 1920, targetFrames: 1920);
            var fallback = new WasapiOut(_renderDevice, AudioClientShareMode.Shared, true, Math.Max(10, _config.OutputLatencyMs));
            fallback.Init(fallbackProvider);
            _provider = fallbackProvider;
            _output = fallback;
            _lowLatencyOutput = false;
            _outputEnginePeriodMs = 10.0; // standard shared-mode engine period
        }

        _output.PlaybackStopped += OnPlaybackStopped;

        _capture.DataAvailable += OnDataAvailable;
        _capture.RecordingStopped += OnRecordingStopped;

        FormatSummary = $"{SampleRate / 1000.0:0.#} kHz · {Channels} ch · 32-bit float";

        _log($"Capture format : {_captureFormat.SampleRate} Hz, {_captureFormat.Channels} ch, {_captureFormat.BitsPerSample}-bit {_captureFormat.Encoding}");
        _log($"Render format  : {renderFormat.SampleRate} Hz, {renderFormat.Channels} ch, {renderFormat.BitsPerSample}-bit {renderFormat.Encoding}");

        _autoGain.Prepare(SampleRate);
        _limiter.Prepare(SampleRate);
        ResetStats();
        _running = true;

        try
        {
            // Start playback first so the virtual mic is already being fed when the first captured block arrives.
            _output.Play();
            _capture.StartRecording();
        }
        catch
        {
            _running = false;
            CloseDevices();
            throw;
        }

        // Monitoring is optional: if it cannot start, the microphone chain keeps running and the GUI shows why.
        MonitorError = null;
        lock (_monitorLock)
        {
            try
            {
                ApplyMonitorLocked();
            }
            catch (Exception ex)
            {
                MonitorError = ex.Message;
                StopMonitorLocked();
                _log($"monitor unavailable: {ex.Message}");
            }
        }
    }

    public void Stop()
    {
        if (!_running)
        {
            CloseDevices();
            return;
        }

        _running = false;
        CloseDevices();
    }

    private void CloseDevices()
    {
        StopAllAppCaptures();

        lock (_monitorLock)
        {
            StopMonitorLocked();
        }

        try
        {
            if (_capture != null)
            {
                _capture.DataAvailable -= OnDataAvailable;
                _capture.RecordingStopped -= OnRecordingStopped;
                _capture.StopRecording();
                _capture.Dispose();
                _capture = null;
            }
        }
        catch (Exception ex)
        {
            _log($"capture stop error: {ex.Message}");
        }

        try
        {
            if (_output != null)
            {
                _output.PlaybackStopped -= OnPlaybackStopped;
                _output.Stop();
                _output.Dispose();
                _output = null;
            }
        }
        catch (Exception ex)
        {
            _log($"output stop error: {ex.Message}");
        }

        CleanupDevices();
    }

    /// <summary>
    /// Sets which process trees are tapped with WASAPI process loopback and mixed into the Stream mix.
    /// The tapped applications keep playing to their own output devices. Returns null or an error message.
    /// </summary>
    public string? UpdateRoutedApps(IEnumerable<int> processIds)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        lock (_appCaptureLock)
        {
            var wanted = new HashSet<int>(processIds);

            foreach (var kv in _appCaptures.Where(kv => !wanted.Contains(kv.Key)).ToList())
            {
                try { kv.Value.Dispose(); } catch { }
                _appCaptures.Remove(kv.Key);
            }

            if (!_running)
            {
                return null;
            }

            string? error = null;
            foreach (var pid in wanted)
            {
                if (_appCaptures.ContainsKey(pid))
                {
                    continue;
                }

                var capture = new ProcessLoopbackCapture(pid, _appMix);
                if (!capture.WaitStarted(2500))
                {
                    error = "Timed out starting the app audio tap.";
                    capture.Dispose();
                    continue;
                }

                if (capture.Error != null)
                {
                    error = capture.Error;
                    capture.Dispose();
                    continue;
                }

                _appCaptures[pid] = capture;
            }

            return error;
        }
    }

    private void StopAllAppCaptures()
    {
        lock (_appCaptureLock)
        {
            foreach (var capture in _appCaptures.Values)
            {
                try { capture.Dispose(); } catch { }
            }

            _appCaptures.Clear();
            _appMix.Clear();
        }
    }

    /// <summary>
    /// Applies monitoring settings from the current config on the fly. Monitoring plays the processed microphone
    /// into a real playback device (e.g. headphones) so you can hear yourself; the virtual microphone output
    /// fed to games is not affected. Returns null on success or an error message when monitoring failed.
    /// </summary>
    public string? UpdateMonitor()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        lock (_monitorLock)
        {
            if (!_running)
            {
                return null;
            }

            try
            {
                ApplyMonitorLocked();
                MonitorError = null;
                return null;
            }
            catch (Exception ex)
            {
                MonitorError = ex.Message;
                StopMonitorLocked();
                return ex.Message;
            }
        }
    }

    /// <summary>Must be called while holding _monitorLock.</summary>
    private void ApplyMonitorLocked()
    {
        _monitorVolume = (float)Math.Clamp(_config.MonitorVolumePercent / 100.0, 0.0, 1.0);

        if (!_running || !_config.MonitorEnabled || string.IsNullOrWhiteSpace(_config.MonitorDevice))
        {
            StopMonitorLocked();
            return;
        }

        var needle = _config.MonitorDevice;

        // Already monitoring the requested device: keep it running (the volume is read per audio block).
        if (_monitorOutput != null && _monitorDevice != null &&
            _monitorDevice.FriendlyName.Contains(needle, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        StopMonitorLocked();

        if (_enumerator == null)
        {
            throw new InvalidOperationException("Audio enumeration is not available.");
        }

        MMDevice? selected = null;

        // Start() pre-resolves the monitor device from its single render-endpoint snapshot.
        if (_preResolvedMonitorDevice != null)
        {
            var pre = _preResolvedMonitorDevice;
            _preResolvedMonitorDevice = null;
            try
            {
                if (pre.FriendlyName.Contains(needle, StringComparison.OrdinalIgnoreCase))
                {
                    selected = pre;
                }
                else
                {
                    pre.Dispose();
                }
            }
            catch
            {
                try { pre.Dispose(); } catch { }
            }
        }

        var available = new List<string>();

        foreach (var device in selected != null ? Enumerable.Empty<MMDevice>() : _enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
        {
            string name;
            try
            {
                name = device.FriendlyName;
            }
            catch
            {
                device.Dispose();
                continue;
            }

            available.Add(name);

            if (selected == null && name.Contains(needle, StringComparison.OrdinalIgnoreCase))
            {
                selected = device;
            }
            else
            {
                device.Dispose();
            }
        }

        if (selected == null)
        {
            throw new InvalidOperationException(
                $"No active playback device matches monitor device \"{needle}\". Available: {string.Join("; ", available)}");
        }

        WaveFormat format;
        try
        {
            format = selected.AudioClient.MixFormat;
        }
        catch (Exception ex)
        {
            selected.Dispose();
            throw new InvalidOperationException($"Could not query monitor device format: {ex.Message}");
        }

        if (format.SampleRate != SampleRate || format.Channels != Channels)
        {
            selected.Dispose();
            throw new NotSupportedException(
                $"Monitor device is {format.SampleRate} Hz / {format.Channels} ch; expected {SampleRate} Hz stereo.");
        }

        // Monitor: event-driven output (no polling sleeps), 10 ms engine period. Target/lead 1920 frames (40 ms)
        // so whole 480-frame read blocks are always buffered and short capture stalls are absorbed.
        var provider = new OutputBufferProvider(SampleRate, Channels, capacitySeconds: 0.3, leadFrames: 1920, targetFrames: 1920);
        var output = new WasapiOut(selected, AudioClientShareMode.Shared, true, Math.Max(10, _config.OutputLatencyMs));

        try
        {
            output.Init(provider);
            output.PlaybackStopped += OnMonitorPlaybackStopped;
            output.Play();
        }
        catch
        {
            try { output.PlaybackStopped -= OnMonitorPlaybackStopped; } catch { }
            try { output.Dispose(); } catch { }
            selected.Dispose();
            throw;
        }

        _monitorDevice = selected;
        _monitorProvider = provider;
        _monitorOutput = output;
    }

    /// <summary>Must be called while holding _monitorLock.</summary>
    private void StopMonitorLocked()
    {
        if (_monitorOutput != null)
        {
            try { _monitorOutput.PlaybackStopped -= OnMonitorPlaybackStopped; } catch { }
            try { _monitorOutput.Stop(); } catch { }
            try { _monitorOutput.Dispose(); } catch { }
            _monitorOutput = null;
        }

        _monitorProvider = null;

        if (_monitorDevice != null)
        {
            try { _monitorDevice.Dispose(); } catch { }
            _monitorDevice = null;
        }
    }

    private void OnMonitorPlaybackStopped(object? sender, StoppedEventArgs e)
    {
        if (e.Exception != null)
        {
            _log($"monitor playback stopped with error: {e.Exception.Message}");
        }
    }

    private void CleanupDevices()
    {
        _preResolvedMonitorDevice?.Dispose();
        _preResolvedMonitorDevice = null;
        _captureDevice?.Dispose();
        _captureDevice = null;
        _renderDevice?.Dispose();
        _renderDevice = null;
        _enumerator?.Dispose();
        _enumerator = null;
        OtherRenderApps = Array.Empty<string>();
    }

    /// <summary>
    /// Applies a new configuration to a running engine. Parameter-only changes are applied live without
    /// resetting DSP state. If enabled effects (or their order) changed, the chain is rebuilt safely while
    /// the audio callback is paused for a moment. Device changes require Stop()/Start() instead.
    /// </summary>
    public void ApplyConfig(AppConfig config)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        var wasAutoGain = _config.AutoGain;
        _config = config;

        if (wasAutoGain != config.AutoGain)
        {
            _autoGain.Reset();
        }

        if (!_running)
        {
            return;
        }

        lock (_chainLock)
        {
            var wanted = CollectEnabledEffects();

            var sameStructure = wanted.Count == _effects.Count;
            if (sameStructure)
            {
                for (var i = 0; i < wanted.Count; i++)
                {
                    if (!string.Equals(wanted[i].Key, _effectKeys[i], StringComparison.Ordinal))
                    {
                        sameStructure = false;
                        break;
                    }
                }
            }

            if (sameStructure)
            {
                for (var i = 0; i < wanted.Count; i++)
                {
                    UpdateEffectConfig(_effects[i], wanted[i].Config);
                }
            }
            else
            {
                RebuildChainLocked(wanted);
            }
        }
    }

    private static List<(string Key, EffectConfig Config)> CollectEnabledEffects(AppConfig config)
    {
        var list = new List<(string Key, EffectConfig Config)>();
        foreach (var ec in config.Effects)
        {
            if (!ec.Enabled)
            {
                continue;
            }

            var key = NormalizeKey(ec.Type);
            list.Add((key, ec));
        }

        return list;
    }

    private List<(string Key, EffectConfig Config)> CollectEnabledEffects() => CollectEnabledEffects(_config);

    private static string NormalizeKey(string type)
    {
        var key = type.Trim().ToLowerInvariant();
        return key == "soundtouch" ? "pitch" : key;
    }

    private static IAudioEffect CreateEffect(string key, EffectConfig config) => key switch
    {
        "rnnoise" => new RnNoiseEffect(config),
        "pitch" => new SoundTouchPitchEffect(config),
        "compressor" => new CompressorEffect(config),
        _ => throw new InvalidOperationException(
            $"Unknown effect type \"{config.Type}\" in configuration. Supported types: rnnoise, pitch, compressor."),
    };

    private static void UpdateEffectConfig(IAudioEffect effect, EffectConfig config)
    {
        switch (effect)
        {
            case RnNoiseEffect rnnoise:
                rnnoise.UpdateConfig(config);
                break;
            case SoundTouchPitchEffect pitch:
                pitch.UpdateConfig(config);
                break;
            case CompressorEffect compressor:
                compressor.UpdateConfig(config);
                break;
        }
    }

    /// <summary>Must be called while holding _chainLock.</summary>
    private void RebuildChainLocked(List<(string Key, EffectConfig Config)> wanted)
    {
        foreach (var fx in _effects)
        {
            fx.Dispose();
        }

        _effects.Clear();
        _effectKeys.Clear();
        _compressor = null;
        _rnnoise = null;

        foreach (var (key, config) in wanted)
        {
            var effect = CreateEffect(key, config);
            effect.Prepare(SampleRate);
            _effects.Add(effect);
            _effectKeys.Add(key);

            if (effect is CompressorEffect compressor)
            {
                _compressor = compressor;
            }
            else if (effect is RnNoiseEffect rnnoise)
            {
                _rnnoise = rnnoise;
            }
        }

        if (_effects.Count == 0)
        {
            _log("Warning: no effects are enabled; audio will pass through unprocessed.");
        }
    }

    /// <summary>
    /// Finds other processes that already have an active render session on the virtual mic endpoint.
    /// SteelSeries Sonar, for instance, renders its own processed microphone into "Sonar - Microphone", so our
    /// signal would be mixed with it (doubled voice). The GUI shows a warning banner when this list is non-empty.
    /// </summary>
    private static IReadOnlyList<string> FindOtherRenderSessions(MMDevice renderDevice)
    {
        var others = new List<string>();

        try
        {
            var manager = renderDevice.AudioSessionManager;
            manager.RefreshSessions();
            var sessions = manager.Sessions;
            var myPid = Environment.ProcessId;

            for (var i = 0; i < sessions.Count; i++)
            {
                var session = sessions[i];
                if (session.State != AudioSessionState.AudioSessionStateActive)
                {
                    continue;
                }

                var pid = (int)session.GetProcessID;
                if (pid == 0 || pid == myPid)
                {
                    continue;
                }

                string name;
                try
                {
                    name = System.Diagnostics.Process.GetProcessById(pid).ProcessName;
                }
                catch
                {
                    name = "unknown";
                }

                others.Add($"{name} (pid {pid})");
            }
        }
        catch
        {
            // Session enumeration is diagnostic only; ignore failures.
        }

        return others;
    }

    private static MMDevice PickDevice(List<MMDevice> devices, string needle, DataFlow flow, string configKey)
    {
        if (string.IsNullOrWhiteSpace(needle))
        {
            throw new InvalidOperationException($"Configuration option \"{configKey}\" is empty.");
        }

        foreach (var device in devices)
        {
            string name;
            try
            {
                name = device.FriendlyName;
            }
            catch
            {
                continue;
            }

            if (name.Contains(needle, StringComparison.OrdinalIgnoreCase))
            {
                return device;
            }
        }

        var available = new List<string>();
        foreach (var device in devices)
        {
            try
            {
                available.Add($"\"{device.FriendlyName}\"");
            }
            catch
            {
                available.Add("\"<unavailable>\"");
            }
        }

        throw new InvalidOperationException(
            $"No active {flow} device matches \"{needle}\" ({configKey}). Available {flow} devices: {string.Join("; ", available)}");
    }

    private MMDevice FindDevice(DataFlow flow, string needle, string configKey)
    {
        if (_enumerator == null)
        {
            throw new InvalidOperationException("MMDeviceEnumerator is not initialized.");
        }

        if (string.IsNullOrWhiteSpace(needle))
        {
            throw new InvalidOperationException($"Configuration option \"{configKey}\" is empty.");
        }

        var devices = _enumerator.EnumerateAudioEndPoints(flow, DeviceState.Active);
        foreach (var device in devices)
        {
            if (device.FriendlyName.Contains(needle, StringComparison.OrdinalIgnoreCase))
            {
                return device;
            }
        }

        var available = string.Join("; ", devices.Select(d => $"\"{d.FriendlyName}\""));
        throw new InvalidOperationException(
            $"No active {flow} device matches \"{needle}\" ({configKey}). Available {flow} devices: {available}");
    }

    private static void ValidateCaptureFormat(WaveFormat format)
    {
        var isFloat32 = format.BitsPerSample == 32 &&
                        (format.Encoding == WaveFormatEncoding.IeeeFloat || format.Encoding == WaveFormatEncoding.Extensible);
        if (!isFloat32)
        {
            throw new NotSupportedException(
                $"Unsupported capture format ({format.Encoding}, {format.BitsPerSample}-bit). " +
                "Set the microphone to 32-bit float in Windows Sound settings (or add a converter).");
        }

        if (format.SampleRate != SampleRate)
        {
            throw new NotSupportedException(
                $"The microphone is running at {format.SampleRate} Hz but this build processes at 48 kHz. " +
                "Set the microphone's default format to 48000 Hz in Windows Sound settings -> Advanced.");
        }
    }

    private static void ValidateRenderFormat(WaveFormat format)
    {
        if (format.SampleRate != SampleRate || format.Channels != Channels)
        {
            throw new NotSupportedException(
                $"The virtual microphone render endpoint is {format.SampleRate} Hz / {format.Channels} ch; " +
                $"expected {SampleRate} Hz / {Channels} ch.");
        }
    }

    private void EnsureBuffers(int frames)
    {
        if (_left.Length < frames)
        {
            _left = new float[frames];
            _right = new float[frames];
            _outputFloats = new float[frames * Channels];
            _monitorFloats = new float[frames * Channels];
            _streamFloats = new float[frames * Channels];
            _appMixFloats = new float[frames * Channels];
        }
    }

    private void OnDataAvailable(object? sender, WaveInEventArgs e)
    {
        if (!_running || _captureFormat == null || _provider == null)
        {
            return;
        }

        var channels = _captureFormat.Channels;
        var frameBytes = channels * sizeof(float);
        var frames = e.BytesRecorded / frameBytes;
        if (frames <= 0)
        {
            return;
        }

        EnsureBuffers(frames);

        var source = MemoryMarshal.Cast<byte, float>(e.Buffer.AsSpan(0, frames * frameBytes));

        if (channels == 1)
        {
            for (var i = 0; i < frames; i++)
            {
                _left[i] = source[i];
                _right[i] = source[i];
            }
        }
        else
        {
            // Use the first two channels (mono mics that enumerate as stereo usually mirror the same signal).
            for (var i = 0; i < frames; i++)
            {
                _left[i] = source[i * channels];
                _right[i] = source[(i * channels) + 1];
            }
        }

        var inSumSq = 0.0;
        for (var i = 0; i < frames; i++)
        {
            inSumSq += ((double)_left[i] * _left[i]) + ((double)_right[i] * _right[i]);
        }

        lock (_chainLock)
        {
            // Level staging: bring quiet microphones up to a healthy speech level before the effects
            // (RNNoise and the compressor both assume a reasonably hot input), then limit peaks after the chain.
            if (_config.AutoGain)
            {
                _autoGain.Process(_left, _right, frames);
            }

            foreach (var effect in _effects)
            {
                effect.Process(_left, _right, frames);
            }

            _limiter.Process(_left, _right, frames);
        }

        var outSumSq = 0.0;
        var outPeak = 0.0;
        for (var i = 0; i < frames; i++)
        {
            var l = _left[i];
            var r = _right[i];
            outSumSq += ((double)l * l) + ((double)r * r);

            var absL = Math.Abs(l);
            var absR = Math.Abs(r);
            if (absL > outPeak)
            {
                outPeak = absL;
            }

            if (absR > outPeak)
            {
                outPeak = absR;
            }

            _outputFloats[i * 2] = l;
            _outputFloats[(i * 2) + 1] = r;
        }

        // Stream mix = processed microphone + audio tapped from apps routed through mic.
        var sampleCount = frames * Channels;
        Array.Copy(_outputFloats, _streamFloats, sampleCount);

        if (_appMix.Count > 0)
        {
            var got = _appMix.Read(_appMixFloats.AsSpan(0, sampleCount));
            var mixCount = got & ~1;
            for (var i = 0; i < mixCount; i++)
            {
                _streamFloats[i] = Math.Clamp(_streamFloats[i] + _appMixFloats[i], -1.0f, 1.0f);
            }
        }

        _provider.Write(_streamFloats.AsSpan(0, sampleCount));

        // Optional local monitoring: processed microphone only (apps routed through mic keep playing to their
        // own output device, so they are not duplicated here).
        var monitorProvider = _monitorProvider;
        if (monitorProvider != null)
        {
            var monitorGain = _monitorVolume;
            var monitorSamples = frames * Channels;
            for (var i = 0; i < monitorSamples; i++)
            {
                _monitorFloats[i] = _outputFloats[i] * monitorGain;
            }

            monitorProvider.Write(_monitorFloats.AsSpan(0, monitorSamples));
        }

        lock (_statsLock)
        {
            _inSumSq += inSumSq;
            _outSumSq += outSumSq;
            _outPeak = Math.Max(_outPeak, outPeak);
            _sampleCount += frames * Channels;
            _captureCallbacks++;
        }
    }

    private void OnRecordingStopped(object? sender, StoppedEventArgs e)
    {
        if (e.Exception != null)
        {
            _log($"capture stopped with error: {e.Exception.Message}");
        }
        else if (_running)
        {
            _log("capture stopped unexpectedly.");
        }
    }

    private void OnPlaybackStopped(object? sender, StoppedEventArgs e)
    {
        if (e.Exception != null)
        {
            _log($"playback stopped with error: {e.Exception.Message}");
        }
        else if (_running)
        {
            _log("playback stopped unexpectedly.");
        }
    }

    private void ResetStats()
    {
        lock (_statsLock)
        {
            _inSumSq = 0.0;
            _outSumSq = 0.0;
            _outPeak = 0.0;
            _sampleCount = 0;
            _captureCallbacks = 0;
        }

        _provider?.TakeCounters();
    }

    public AudioStats TakeStats()
    {
        lock (_statsLock)
        {
            var sampleCount = Math.Max(1, _sampleCount);
            var inputRms = _inSumSq > 0.0 ? 10.0 * Math.Log10(_inSumSq / sampleCount) : -120.0;
            var outputRms = _outSumSq > 0.0 ? 10.0 * Math.Log10(_outSumSq / sampleCount) : -120.0;
            var outputPeak = _outPeak > 0.0 ? 20.0 * Math.Log10(_outPeak) : -120.0;

            var counters = _provider?.TakeCounters() ?? default;
            var stats = new AudioStats
            {
                InputRmsDb = Math.Max(-120.0, inputRms),
                OutputRmsDb = Math.Max(-120.0, outputRms),
                OutputPeakDb = Math.Max(-120.0, outputPeak),
                GainReductionAvgDb = _compressor?.LastGainReductionDb ?? 0.0f,
                GainReductionPeakDb = _compressor?.LastPeakGainReductionDb ?? 0.0f,
                VadProbability = _rnnoise?.LastVadProbability ?? 0.0f,
                UnderrunFrames = counters.UnderrunFrames,
                OverrunFrames = counters.OverrunFrames,
                CaptureCallbacks = _captureCallbacks,
                QueueMs = _provider?.BufferedMilliseconds ?? 0.0,
                OutputEnginePeriodMs = _outputEnginePeriodMs,
                LowLatencyOutput = _lowLatencyOutput,
                AutoGainDb = 20.0 * Math.Log10(Math.Max(1e-6, _autoGain.CurrentGain)),
            };

            _inSumSq = 0.0;
            _outSumSq = 0.0;
            _outPeak = 0.0;
            _sampleCount = 0;
            _captureCallbacks = 0;
            return stats;
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        Stop();

        lock (_chainLock)
        {
            foreach (var effect in _effects)
            {
                effect.Dispose();
            }

            _effects.Clear();
            _effectKeys.Clear();
        }
    }
}
