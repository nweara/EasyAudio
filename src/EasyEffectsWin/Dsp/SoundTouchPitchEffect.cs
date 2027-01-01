using System.Runtime.InteropServices;

namespace EasyEffectsWin.Dsp;

/// <summary>
/// Pitch shifting based on SoundTouch, ported from Easy Effects' src/pitch.cpp.
///
/// Maps the same controls Easy Effects exposes for its "Pitch" effect:
///  - semitones + octaves * 12 + cents / 100, clamped to [-12, +12] semitones (SoundTouch's limit)
///  - quick seek, anti-alias filter, sequence length, seek window, overlap length
///  - tempo difference and rate difference (percent)
///  - dry / wet mix in dB (Easy Effects defaults: dry = -100 dB, wet = 0 dB)
///  - input / output gain in dB
///
/// Thread-safety: Process() runs on the capture thread, UpdateConfig() on the UI thread. All native
/// SoundTouch calls are serialized with a lock; scalar mix/gain controls are volatile floats.
/// </summary>
public sealed class SoundTouchPitchEffect : IAudioEffect
{
    private const int Channels = 2;
    private const float MinimumDbLevel = -100.0f;

    // SoundTouch setting ids (see SoundTouch.h)
    private const int SettingUseAaFilter = 0;
    private const int SettingUseQuickSeek = 2;
    private const int SettingSequenceMs = 3;
    private const int SettingSeekWindowMs = 4;
    private const int SettingOverlapMs = 5;

    private readonly object _lock = new();

    private volatile float _dry;
    private volatile float _wet;
    private volatile float _inputGain = 1.0f;
    private volatile float _outputGain = 1.0f;

    // When the effective pitch/tempo/rate change is zero, SoundTouch is bypassed completely (zero latency).
    private volatile bool _zeroShiftBypass;

    // Parameter fields are guarded by _lock (applied to SoundTouch via ApplySettings).
    private float _semitones;
    private float _octaves;
    private float _cents;
    private bool _quickSeek;
    private bool _antiAlias;
    private int _sequenceLengthMs = 40;
    private int _seekWindowMs = 15;
    private int _overlapLengthMs = 8;
    private float _tempoDifference;
    private float _rateDifference;

    private readonly FloatQueue _queueL = new();
    private readonly FloatQueue _queueR = new();

    private IntPtr _handle;
    private float[] _interleaved = [];
    private float[] _received = [];
    private float[] _dryL = [];
    private float[] _dryR = [];
    private float[] _tempL = new float[4096];
    private float[] _tempR = new float[4096];
    private bool _prepared;
    private bool _disposed;

    public string Name => "SoundTouch Pitch";

    public SoundTouchPitchEffect(EffectConfig config)
    {
        UpdateConfig(config);
    }

    /// <summary>Applies changed parameters live: mix/gains immediately, SoundTouch settings through its API.</summary>
    public void UpdateConfig(EffectConfig config)
    {
        _dry = config.DryDb <= MinimumDbLevel ? 0.0f : GainUtil.DbToLinear(config.DryDb);
        _wet = config.WetDb <= MinimumDbLevel ? 0.0f : GainUtil.DbToLinear(config.WetDb);
        _inputGain = GainUtil.DbToLinear(config.InputGainDb);
        _outputGain = GainUtil.DbToLinear(config.OutputGainDb);

        lock (_lock)
        {
            _semitones = (float)config.Semitones;
            _octaves = (float)config.Octaves;
            _cents = (float)config.Cents;
            _quickSeek = config.QuickSeek;
            _antiAlias = config.AntiAlias;
            _sequenceLengthMs = config.SequenceLengthMs;
            _seekWindowMs = config.SeekWindowMs;
            _overlapLengthMs = config.OverlapLengthMs;
            _tempoDifference = (float)config.TempoDifference;
            _rateDifference = (float)config.RateDifference;

            var totalSemitonesForBypass = _semitones + (_octaves * 12.0f) + (_cents / 100.0f);
            var bypass = Math.Abs(totalSemitonesForBypass) < 0.0001f &&
                         Math.Abs(_tempoDifference) < 0.0001f &&
                         Math.Abs(_rateDifference) < 0.0001f;

            if (bypass && !_zeroShiftBypass && _handle != IntPtr.Zero)
            {
                // Drop stale buffered audio when entering bypass so re-enabling starts clean.
                ResetCore();
            }

            _zeroShiftBypass = bypass;

            if (_handle != IntPtr.Zero)
            {
                ApplySettings();
            }
        }
    }

    public void Prepare(int sampleRate)
    {
        lock (_lock)
        {
            DisposeHandle();

            _handle = SoundTouchNative.soundtouch_createInstance();
            if (_handle == IntPtr.Zero)
            {
                throw new InvalidOperationException("Could not create a SoundTouch instance. Is SoundTouchDLL_x64.dll next to the executable?");
            }

            SoundTouchNative.soundtouch_setSampleRate(_handle, (uint)sampleRate);
            SoundTouchNative.soundtouch_setChannels(_handle, Channels);

            // Same order as Easy Effects' Pitch::init_soundtouch().
            ApplySettings();
            ResetCore();
            _prepared = true;
        }
    }

    /// <summary>Must be called while holding _lock.</summary>
    private void ApplySettings()
    {
        if (_handle == IntPtr.Zero)
        {
            return;
        }

        // SoundTouch restricts setPitchSemiTones to (-12 .. +12).
        var totalSemitones = Math.Clamp(_semitones + (_octaves * 12.0f) + (_cents / 100.0f), -12.0f, 12.0f);

        SoundTouchNative.soundtouch_setPitchSemiTones(_handle, totalSemitones);
        SoundTouchNative.soundtouch_setSetting(_handle, SettingUseQuickSeek, _quickSeek ? 1 : 0);
        SoundTouchNative.soundtouch_setSetting(_handle, SettingUseAaFilter, _antiAlias ? 1 : 0);
        SoundTouchNative.soundtouch_setSetting(_handle, SettingSequenceMs, _sequenceLengthMs);
        SoundTouchNative.soundtouch_setSetting(_handle, SettingSeekWindowMs, _seekWindowMs);
        SoundTouchNative.soundtouch_setSetting(_handle, SettingOverlapMs, _overlapLengthMs);
        SoundTouchNative.soundtouch_setTempoChange(_handle, _tempoDifference);
        SoundTouchNative.soundtouch_setRateChange(_handle, _rateDifference);
    }

    public void Reset()
    {
        lock (_lock)
        {
            ResetCore();
        }
    }

    private void ResetCore()
    {
        _queueL.Clear();
        _queueR.Clear();

        if (_handle != IntPtr.Zero)
        {
            SoundTouchNative.soundtouch_clear(_handle);
        }
    }

    public void Process(float[] left, float[] right, int frames)
    {
        if (!_prepared || _disposed || frames == 0)
        {
            return;
        }

        var inputGain = _inputGain;
        var outputGain = _outputGain;
        var wet = _wet;
        var dry = _dry;

        if (_zeroShiftBypass)
        {
            // No effective pitch/tempo/rate change: skip SoundTouch entirely so there is no buffering latency.
            GainUtil.ApplyGain(left, right, frames, inputGain * (wet + dry));
            GainUtil.ApplyGain(left, right, frames, outputGain);
            return;
        }

        EnsureScratchBuffers(frames);

        GainUtil.ApplyGain(left, right, frames, inputGain);

        // Keep the (post input-gain) dry signal for the mix at the end.
        Array.Copy(left, _dryL, frames);
        Array.Copy(right, _dryR, frames);

        // Interleave L/R into SoundTouch's stereo format.
        for (var i = 0; i < frames; i++)
        {
            _interleaved[i * 2] = left[i];
            _interleaved[(i * 2) + 1] = right[i];
        }

        lock (_lock)
        {
            if (_handle == IntPtr.Zero)
            {
                Array.Copy(_dryL, left, frames);
                Array.Copy(_dryR, right, frames);
                GainUtil.ApplyGain(left, right, frames, outputGain);
                return;
            }

            SoundTouchNative.soundtouch_putSamples(_handle, _interleaved, (uint)frames);

            // Drain everything SoundTouch can give us right now (same loop as Easy Effects).
            while (true)
            {
                var received = SoundTouchNative.soundtouch_receiveSamples(_handle, _received, (uint)frames);
                if (received == 0)
                {
                    break;
                }

                AppendDeinterleaved((int)received);
            }
        }

        Emit(_queueL, left, frames);
        Emit(_queueR, right, frames);

        for (var i = 0; i < frames; i++)
        {
            left[i] = (wet * left[i]) + (dry * _dryL[i]);
            right[i] = (wet * right[i]) + (dry * _dryR[i]);
        }

        GainUtil.ApplyGain(left, right, frames, outputGain);
    }

    /// <summary>Called on the capture thread after receiveSamples(); _received holds n interleaved stereo frames.</summary>
    private void AppendDeinterleaved(int n)
    {
        if (_tempL.Length < n)
        {
            _tempL = new float[n];
            _tempR = new float[n];
        }

        for (var i = 0; i < n; i++)
        {
            _tempL[i] = _received[i * 2];
            _tempR[i] = _received[(i * 2) + 1];
        }

        _queueL.Append(_tempL.AsSpan(0, n));
        _queueR.Append(_tempR.AsSpan(0, n));
    }

    private void EnsureScratchBuffers(int frames)
    {
        var interleavedFloats = frames * Channels;
        if (_interleaved.Length < interleavedFloats)
        {
            _interleaved = new float[interleavedFloats];
            _received = new float[interleavedFloats];
        }

        if (_dryL.Length < frames)
        {
            _dryL = new float[frames];
            _dryR = new float[frames];
        }
    }

    /// <summary>
    /// Emits exactly <paramref name="frames"/> samples, mirroring Easy Effects: when the internal queue has
    /// fewer samples than the block size, zeros fill the beginning and the samples are aligned to the end.
    /// </summary>
    private static void Emit(FloatQueue queue, float[] destination, int frames)
    {
        if (queue.Count >= frames)
        {
            queue.Pop(destination.AsSpan(0, frames));
            return;
        }

        var available = queue.Count;
        var offset = frames - available;
        Array.Clear(destination, 0, offset);
        queue.Pop(destination.AsSpan(offset, available));
    }

    /// <summary>Must be called while holding _lock.</summary>
    private void DisposeHandle()
    {
        if (_handle != IntPtr.Zero)
        {
            SoundTouchNative.soundtouch_destroyInstance(_handle);
            _handle = IntPtr.Zero;
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _prepared = false;
            DisposeHandle();
        }
    }
}

internal static class SoundTouchNative
{
    private const string Dll = "SoundTouchDLL_x64";

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    internal static extern IntPtr soundtouch_createInstance();

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    internal static extern void soundtouch_destroyInstance(IntPtr handle);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int soundtouch_setSampleRate(IntPtr handle, uint sampleRate);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int soundtouch_setChannels(IntPtr handle, uint channels);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    internal static extern void soundtouch_setPitchSemiTones(IntPtr handle, float newPitch);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    internal static extern void soundtouch_setTempoChange(IntPtr handle, float newTempo);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    internal static extern void soundtouch_setRateChange(IntPtr handle, float newRate);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int soundtouch_setSetting(IntPtr handle, int settingId, int value);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int soundtouch_putSamples(IntPtr handle, [In] float[] samples, uint numSamples);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    internal static extern uint soundtouch_receiveSamples(IntPtr handle, [Out] float[] outBuffer, uint maxSamples);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    internal static extern uint soundtouch_numSamples(IntPtr handle);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    internal static extern void soundtouch_clear(IntPtr handle);
}
