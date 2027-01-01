using System.Runtime.InteropServices;

namespace EasyEffectsWin.Dsp;

/// <summary>
/// Noise reduction based on Xiph RNNoise, ported from Easy Effects' src/rnnoise.{hpp,cpp}.
///
/// Behaviour mirrored from Easy Effects:
///  - RNNoise runs on fixed 480-sample frames at 48 kHz, independently per channel (left and right).
///  - Samples are scaled by (SHRT_MAX + 1) = 32768 before being handed to rnnoise_process_frame.
///  - Optional VAD gating: while the voice probability is below the threshold (and the grace period expires)
///    the frame is muted. Disabled by default, matching Easy Effects' default configuration.
///  - Wet/dry mix is linear in amplitude, derived from the "wet" dB control (0 dB = 100% wet,
///    -100 dB = fully dry).
///  - The 480-sample framing introduces one frame of latency; missing output at the start of the stream is
///    zero-filled at the beginning of the block, exactly like Easy Effects does.
///
/// Thread-safety: Process() runs on the capture thread; UpdateConfig() runs on the UI thread and only writes
/// scalar volatile fields (wet/dry, gains, VAD settings), so no audio state has to be reset.
/// </summary>
public sealed class RnNoiseEffect : IAudioEffect
{
    private const int FrameSize = 480;                 // fixed RNNoise frame size at 48 kHz
    private const int RnNoiseRate = 48000;
    private const float ShortScale = 32768.0f;         // SHRT_MAX + 1
    private const float InvShortScale = 1.0f / ShortScale;

    private volatile float _wet;
    private volatile float _dry;
    private volatile float _inputGain = 1.0f;
    private volatile float _outputGain = 1.0f;
    private volatile bool _vadEnabled;
    private volatile float _vadThreshold;              // 0..1
    private volatile int _releaseFrames;

    private readonly float[] _accL = new float[FrameSize];
    private readonly float[] _accR = new float[FrameSize];
    private readonly float[] _frameIn = new float[FrameSize];
    private readonly float[] _frameDry = new float[FrameSize];
    private readonly float[] _frameOut = new float[FrameSize];
    private readonly float[] _mixed = new float[FrameSize];

    private readonly FloatQueue _outL = new();
    private readonly FloatQueue _outR = new();

    private IntPtr _stateL;
    private IntPtr _stateR;
    private int _accCount;
    private int _vadGraceL;
    private int _vadGraceR;
    private bool _prepared;
    private bool _disposed;

    /// <summary>Last voice probability reported by RNNoise for the left channel (diagnostics).</summary>
    public volatile float LastVadProbability;

    public string Name => "RNNoise";

    public RnNoiseEffect(EffectConfig config)
    {
        UpdateConfig(config);
    }

    /// <summary>Applies changed parameters live (no audio state reset).</summary>
    public void UpdateConfig(EffectConfig config)
    {
        var wetRatio = config.WetDb <= -100.0 ? 0.0f : GainUtil.DbToLinear(config.WetDb);
        _wet = wetRatio;
        _dry = 1.0f - wetRatio;
        _inputGain = GainUtil.DbToLinear(config.InputGainDb);
        _outputGain = GainUtil.DbToLinear(config.OutputGainDb);
        _vadEnabled = config.VadEnabled;
        _vadThreshold = (float)(Math.Clamp(config.VadThreshold, 0.0, 100.0) * 0.01);
        _releaseFrames = (int)Math.Round(RnNoiseRate * Math.Max(0.0, config.VadReleaseMs) / 1000.0 / FrameSize, MidpointRounding.AwayFromZero);
    }

    public void Prepare(int sampleRate)
    {
        if (sampleRate != RnNoiseRate)
        {
            throw new NotSupportedException($"RNNoise requires 48 kHz audio (got {sampleRate} Hz).");
        }

        DisposeStates();

        _stateL = RNNoiseNative.rnnoise_create(IntPtr.Zero);
        _stateR = RNNoiseNative.rnnoise_create(IntPtr.Zero);
        if (_stateL == IntPtr.Zero || _stateR == IntPtr.Zero)
        {
            throw new InvalidOperationException("Could not create RNNoise state. Is rnnoise.dll next to the executable?");
        }

        Reset();
        _prepared = true;
    }

    public void Reset()
    {
        _accCount = 0;
        _outL.Clear();
        _outR.Clear();
        _vadGraceL = _releaseFrames;
        _vadGraceR = _releaseFrames;
    }

    public void Process(float[] left, float[] right, int frames)
    {
        if (!_prepared || _disposed)
        {
            return;
        }

        var inputGain = _inputGain;
        var outputGain = _outputGain;

        GainUtil.ApplyGain(left, right, frames, inputGain);

        for (var i = 0; i < frames; i++)
        {
            _accL[_accCount] = left[i];
            _accR[_accCount] = right[i];
            _accCount++;

            if (_accCount == FrameSize)
            {
                ProcessFrame();
                _accCount = 0;
            }
        }

        Emit(_outL, left, frames);
        Emit(_outR, right, frames);

        GainUtil.ApplyGain(left, right, frames, outputGain);
    }

    private void ProcessFrame()
    {
        ProcessChannel(_stateL, _accL, ref _vadGraceL, _outL, out var vad);
        LastVadProbability = vad;

        ProcessChannel(_stateR, _accR, ref _vadGraceR, _outR, out _);
    }

    private void ProcessChannel(IntPtr state, float[] samples, ref int grace, FloatQueue outQueue, out float vad)
    {
        vad = 0.0f;

        if (state == IntPtr.Zero)
        {
            outQueue.Append(ZeroFrame());
            return;
        }

        // RNNoise expects 16-bit-scaled floats, exactly like Easy Effects does.
        for (var i = 0; i < FrameSize; i++)
        {
            _frameIn[i] = samples[i] * ShortScale;
        }

        // Only keep the dry frame when it contributes to the mix (wet = 0 dB / dry = 0 is the default).
        if (_dry != 0.0f)
        {
            Array.Copy(_frameIn, _frameDry, FrameSize);
        }

        vad = RNNoiseNative.rnnoise_process_frame(state, _frameOut, _frameIn);

        if (_vadEnabled)
        {
            if (vad >= _vadThreshold)
            {
                grace = _releaseFrames;
            }

            if (grace >= 0)
            {
                --grace;
                MixAndNormalize();
            }
            else
            {
                Array.Clear(_mixed, 0, FrameSize);
            }
        }
        else
        {
            MixAndNormalize();
        }

        outQueue.Append(_mixed);
    }

    private void MixAndNormalize()
    {
        var wet = _wet;
        var dry = _dry;

        if (dry == 0.0f)
        {
            // Pure wet path (the default): avoid touching the dry frame entirely.
            var scale = wet * InvShortScale;
            for (var i = 0; i < FrameSize; i++)
            {
                _mixed[i] = _frameOut[i] * scale;
            }

            return;
        }

        if (wet == 0.0f)
        {
            var scale = dry * InvShortScale;
            for (var i = 0; i < FrameSize; i++)
            {
                _mixed[i] = _frameDry[i] * scale;
            }

            return;
        }

        for (var i = 0; i < FrameSize; i++)
        {
            _mixed[i] = ((_frameOut[i] * wet) + (_frameDry[i] * dry)) * InvShortScale;
        }
    }

    private static float[] ZeroFrame() => new float[FrameSize];

    /// <summary>
    /// Emits exactly <paramref name="frames"/> samples, mirroring Easy Effects: if the queue holds fewer
    /// samples than requested, zeros are written at the beginning of the block and the available samples
    /// are aligned to the end.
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

    private void DisposeStates()
    {
        if (_stateL != IntPtr.Zero)
        {
            RNNoiseNative.rnnoise_destroy(_stateL);
            _stateL = IntPtr.Zero;
        }

        if (_stateR != IntPtr.Zero)
        {
            RNNoiseNative.rnnoise_destroy(_stateR);
            _stateR = IntPtr.Zero;
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _prepared = false;
        DisposeStates();
    }
}

internal static class RNNoiseNative
{
    private const string Dll = "rnnoise";

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    internal static extern IntPtr rnnoise_create(IntPtr model);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    internal static extern void rnnoise_destroy(IntPtr state);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    internal static extern float rnnoise_process_frame(IntPtr state, [Out] float[] outFrame, [In] float[] inFrame);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int rnnoise_get_frame_size();
}
