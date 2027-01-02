using System.Runtime.InteropServices;
using NAudio.Wave;

namespace EasyEffectsWin;

/// <summary>
/// Thread-safe float ring buffer that the WASAPI output pulls from. The capture thread writes processed stereo
/// frames; the playback thread reads them.
///
/// Design (v2, quality-first):
///  - The queue is held around a comfortable target depth (tens of milliseconds) by a drift-compensating
///    resampler. Clock differences between the microphone and the playback endpoint, plus scheduling jitter,
///    are absorbed smoothly by reading at 1 ± a small correction. The correction is derived from a smoothed
///    (EMA) occupancy, so the 10 ms capture sawtooth does not wobble the resampling ratio, and the clamp
///    (±0.3 %, about 5 cents) covers far larger clock differences than the old ±0.04 % limit.
///  - A short pre-roll of silence is emitted when the first processed block arrives (and after a starvation)
///    so playback starts from a healthy cushion instead of racing the capture callback.
///  - If the queue ever does run dry (e.g. the capture thread was stalled), the output fades out over ~2 ms
///    and the next audio fades back in, so there is no click; a fresh pre-roll then rebuilds the cushion.
/// </summary>
internal sealed class OutputBufferProvider : IWaveProvider
{
    private const double MaxDriftCorrection = 0.003;      // ±0.3 % (about ±5 cents)
    private const double DriftGainPerFrame = 1.0e-5;      // correction per frame of smoothed queue error
    private const double QueueSmoothingSeconds = 0.15;    // EMA time constant for the occupancy used by the servo
    private const double MaxCorrectionSlewPerRead = 3.0e-5;
    private const int FadeFrames = 96;                    // 2 ms click-free fade at starvation boundaries

    private readonly object _gate = new();
    private readonly int _channels;
    private readonly int _capacityFrames;
    private readonly float[] _ring; // interleaved, capacityFrames * channels floats
    private readonly int _leadFrames;
    private readonly int _targetFrames;
    private readonly double _sampleRate;

    private int _headFrames;
    private int _countFrames;
    private int _leadRemaining;
    private double _readPos; // fractional frame offset from the head (0..1 after consuming whole frames)
    private bool _hasReceivedAudio;
    private bool _primed;    // pre-roll finished; the resampler is consuming audio
    private int _fadeInRemaining;
    private bool _haveEma;
    private double _emaFrames;
    private double _correction;
    private long _underrunFloats;
    private long _overrunFloats;

    public WaveFormat WaveFormat { get; }

    public OutputBufferProvider(
        int sampleRate,
        int channels,
        double capacitySeconds = 0.25,
        int leadFrames = 480,
        int targetFrames = 1152)
    {
        _channels = channels;
        _sampleRate = sampleRate;
        _leadFrames = Math.Max(0, leadFrames);
        _targetFrames = Math.Max(4, targetFrames);
        _capacityFrames = Math.Max(64, (int)Math.Round(sampleRate * capacitySeconds));
        _ring = new float[_capacityFrames * channels];
        WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(sampleRate, channels);
    }

    /// <summary>Current whole-frame occupancy of the queue (audio still waiting to be played).</summary>
    public double BufferedMilliseconds
    {
        get
        {
            lock (_gate)
            {
                return _countFrames * 1000.0 / _sampleRate;
            }
        }
    }

    /// <summary>Target occupancy the drift controller holds, in milliseconds.</summary>
    public double TargetMilliseconds => _targetFrames * 1000.0 / _sampleRate;

    /// <summary>Hard capacity of the queue in milliseconds.</summary>
    public double CapacityMilliseconds => _capacityFrames * 1000.0 / _sampleRate;

    /// <summary>Current resampler speed correction (diagnostics only).</summary>
    public double CurrentCorrection
    {
        get
        {
            lock (_gate)
            {
                return _correction;
            }
        }
    }

    public void Write(ReadOnlySpan<float> samples)
    {
        if (samples.IsEmpty)
        {
            return;
        }

        var incomingFrames = samples.Length / _channels;
        if (incomingFrames <= 0)
        {
            return;
        }

        lock (_gate)
        {
            if (!_hasReceivedAudio)
            {
                // First processed block: arm the pre-roll cushion.
                _hasReceivedAudio = true;
                _leadRemaining = _leadFrames;
            }

            if (incomingFrames > _capacityFrames)
            {
                samples = samples[^(_capacityFrames * _channels)..];
                incomingFrames = _capacityFrames;
            }

            var overflowFrames = (_countFrames + incomingFrames) - _capacityFrames;
            if (overflowFrames > 0)
            {
                var dropped = Math.Min(_countFrames, overflowFrames);
                _headFrames = (_headFrames + dropped) % _capacityFrames;
                _countFrames -= dropped;
                _overrunFloats += dropped * (long)_channels;
            }

            var tailFrame = (_headFrames + _countFrames) % _capacityFrames;
            var firstFrames = Math.Min(incomingFrames, _capacityFrames - tailFrame);
            samples[..(firstFrames * _channels)].CopyTo(_ring.AsSpan(tailFrame * _channels));
            if (firstFrames < incomingFrames)
            {
                samples[(firstFrames * _channels)..].CopyTo(_ring.AsSpan(0));
            }

            _countFrames += incomingFrames;
        }
    }

    public int Read(byte[] buffer, int offset, int count)
    {
        var fullFloats = count / sizeof(float);
        var floatBytes = fullFloats * sizeof(float);
        var destination = MemoryMarshal.Cast<byte, float>(buffer.AsSpan(offset, floatBytes));
        var destinationFrames = fullFloats / _channels;

        lock (_gate)
        {
            var outFrame = 0;

            // Pre-roll: emit silence after audio starts arriving (or after starvation) without consuming audio.
            if (_hasReceivedAudio && !_primed)
            {
                if (_leadRemaining > 0)
                {
                    var lead = Math.Min(destinationFrames, _leadRemaining);
                    destination[..(lead * _channels)].Clear();
                    _leadRemaining -= lead;
                    outFrame = lead;
                }

                if (_leadRemaining == 0)
                {
                    _primed = true;
                    _fadeInRemaining = FadeFrames;
                    _haveEma = false;
                }
            }

            if (_primed)
            {
                if (outFrame < destinationFrames)
                {
                    var startFrame = outFrame;
                    var wanted = destinationFrames - startFrame;

                    // Occupancy servo: smoothed occupancy keeps the speed correction steady instead of
                    // following the block-rate sawtooth.
                    if (!_haveEma)
                    {
                        _emaFrames = _countFrames - _readPos;
                        _haveEma = true;
                    }
                    else
                    {
                        var window = wanted / _sampleRate;
                        var alpha = 1.0 - Math.Exp(-window / QueueSmoothingSeconds);
                        _emaFrames += alpha * ((_countFrames - _readPos) - _emaFrames);
                    }

                    var error = _emaFrames - _targetFrames;
                    var desired = Math.Clamp(error * DriftGainPerFrame, -MaxDriftCorrection, MaxDriftCorrection);
                    var delta = Math.Clamp(desired - _correction, -MaxCorrectionSlewPerRead, MaxCorrectionSlewPerRead);
                    _correction += delta;

                    var produced = Produce(destination, startFrame, destinationFrames, 1.0 + _correction);
                    outFrame += produced;

                    if (produced > 0 && _fadeInRemaining > 0)
                    {
                        // Fade back in after a previous starvation.
                        var fade = Math.Min(_fadeInRemaining, produced);
                        for (var f = 0; f < fade; f++)
                        {
                            var g = (FadeFrames - _fadeInRemaining + f) / (float)FadeFrames;
                            var idx = (startFrame + f) * _channels;
                            destination[idx] *= g;
                            destination[idx + 1] *= g;
                        }

                        _fadeInRemaining -= fade;
                    }

                    if (produced < wanted)
                    {
                        // Starvation: fade the tail of what was produced down to zero, zero-fill the rest, and
                        // re-arm a pre-roll so the cushion is rebuilt before audio resumes (no hard click).
                        var fade = Math.Min(FadeFrames, produced);
                        if (fade > 0)
                        {
                            var fadeStart = (outFrame - fade) * _channels;
                            for (var f = 0; f < fade; f++)
                            {
                                var g = (fade - f) / (float)fade;
                                destination[fadeStart + (f * _channels)] *= g;
                                destination[fadeStart + (f * _channels) + 1] *= g;
                            }
                        }

                        var missingFrames = wanted - produced;
                        if (missingFrames > 0)
                        {
                            destination.Slice(outFrame * _channels, missingFrames * _channels).Clear();
                            _underrunFloats += missingFrames * (long)_channels;
                        }

                        outFrame = destinationFrames;
                        _readPos = 0.0;
                        _primed = false;
                        _leadRemaining = _leadFrames;
                        _haveEma = false;
                        _fadeInRemaining = 0;
                    }
                }
            }
            else if (outFrame < destinationFrames)
            {
                // Waiting for the first processed block: expected startup silence, not counted as underrun.
                destination.Slice(outFrame * _channels, (destinationFrames - outFrame) * _channels).Clear();
                outFrame = destinationFrames;
            }

            // Zero any leftover floats that do not fill a full frame.
            if (outFrame * _channels < fullFloats)
            {
                destination.Slice(outFrame * _channels, fullFloats - (outFrame * _channels)).Clear();
            }
        }

        // Zero any trailing bytes that do not make up a whole float (should not happen with WASAPI).
        if (floatBytes < count)
        {
            Array.Clear(buffer, offset + floatBytes, count - floatBytes);
        }

        return count;
    }

    /// <summary>
    /// Resampling reader: outputs frames at <paramref name="step"/> source frames per output frame. Must be
    /// called under _gate. Returns how many frames were produced (may be less than requested when the ring
    /// runs dry).
    /// </summary>
    private int Produce(Span<float> destination, int outFrameStart, int destinationFrames, double step)
    {
        var wanted = destinationFrames - outFrameStart;
        if (wanted <= 0)
        {
            return 0;
        }

        var countFrames = _countFrames;
        if (countFrames < 2)
        {
            return 0;
        }

        var readPos = _readPos;
        var maxPos = countFrames - 1; // need two source frames for interpolation
        var produced = 0;

        while (produced < wanted && readPos < maxPos)
        {
            var j = (int)readPos;
            var frac = (float)(readPos - j);
            var i0 = ((_headFrames + j) % _capacityFrames) * _channels;
            var i1 = ((_headFrames + j + 1) % _capacityFrames) * _channels;
            var o = (outFrameStart + produced) * _channels;

            for (var c = 0; c < _channels; c++)
            {
                var a = _ring[i0 + c];
                var b = _ring[i1 + c];
                destination[o + c] = a + ((b - a) * frac);
            }

            readPos += step;
            produced++;
        }

        _readPos = readPos;

        var consumed = (int)Math.Floor(_readPos);
        if (consumed > _countFrames)
        {
            consumed = _countFrames;
        }

        if (consumed > 0)
        {
            _headFrames = (_headFrames + consumed) % _capacityFrames;
            _countFrames -= consumed;
            _readPos -= consumed;
            if (_readPos < 0.0)
            {
                _readPos = 0.0;
            }
        }

        return produced;
    }

    /// <summary>Returns and resets the underrun/overrun counters (in sample frames).</summary>
    public (long UnderrunFrames, long OverrunFrames) TakeCounters()
    {
        lock (_gate)
        {
            var underruns = _underrunFloats / _channels;
            var overruns = _overrunFloats / _channels;
            _underrunFloats = 0;
            _overrunFloats = 0;
            return (underruns, overruns);
        }
    }
}
