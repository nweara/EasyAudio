using System.Runtime.InteropServices;
using NAudio.Wave;

namespace EasyEffectsWin;

/// <summary>
/// Thread-safe float ring buffer that the WASAPI output pulls from. The capture thread writes processed stereo
/// frames; the playback thread reads them.
///
/// Low-latency design:
///  - The queue is held around a small target depth (typically ~13 ms) with a drift-compensating resampler:
///    the read position advances by 1 ± up to 0.04 % frames per output frame, nudged by the distance from the
///    target. That compensates for the (small) clock difference between the microphone and the virtual cable
///    endpoint smoothly (no dropped frames, no zero-fill gaps, pitch change &lt; 0.7 cent) and stops latency from
///    creeping up over hours of use.
///  - A short pre-roll (lead) is emitted as silence when the first processed block arrives so the queue starts
///    with a stable cushion instead of racing the capture callback.
///  - The ring is hard-bounded; only a real scheduling hiccup can overflow it, and missing frames are zero-filled
///    and counted as underruns.
/// </summary>
internal sealed class OutputBufferProvider : IWaveProvider
{
    private const double MaxDriftCorrection = 0.0004; // 0.04 % speed correction = under 0.7 cent of pitch
    private const double DriftGainPerFrame = 2.0e-6;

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
    private bool _primed; // pre-roll finished; resampler is consuming audio
    private long _underrunFloats;
    private long _overrunFloats;

    public WaveFormat WaveFormat { get; }

    public OutputBufferProvider(
        int sampleRate,
        int channels,
        double capacitySeconds = 0.08,
        int leadFrames = 0,
        int targetFrames = 640)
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

    /// <summary>Target occupancy the drift controller tries to hold, in milliseconds.</summary>
    public double TargetMilliseconds => _targetFrames * 1000.0 / _sampleRate;

    /// <summary>Hard capacity of the queue in milliseconds.</summary>
    public double CapacityMilliseconds => _capacityFrames * 1000.0 / _sampleRate;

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
        var destinationFloats = destinationFrames * _channels;

        lock (_gate)
        {
            var outFrame = 0;

            // Pre-roll: emit silence after audio starts arriving without consuming buffered audio.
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
                }
            }

            if (_primed)
            {
                ProducedFrames produced = Produce(destination, outFrame, destinationFrames);
                outFrame += produced.Produced;
                if (produced.Missing > 0)
                {
                    var missingFloats = (destinationFrames - outFrame) * _channels;
                    if (missingFloats > 0)
                    {
                        destination.Slice(outFrame * _channels, missingFloats).Clear();
                    }

                    _underrunFloats += produced.Missing * (long)_channels;
                    outFrame = destinationFrames;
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
    /// Resampling reader: outputs frames at 1 ± small correction source frames per output frame. Must be called
    /// under _gate. Returns how many frames were produced and whether the ring ran dry.
    /// </summary>
    private ProducedFrames Produce(Span<float> destination, int outFrameStart, int destinationFrames)
    {
        var wanted = destinationFrames - outFrameStart;
        if (wanted <= 0)
        {
            return default;
        }

        if (_countFrames <= 1)
        {
            return new ProducedFrames(0, wanted);
        }

        // Proportional drift control around the target depth. Dead-band-free; correction is tiny and smooth.
        var errorFrames = _countFrames - _targetFrames;
        var correction = errorFrames * DriftGainPerFrame;
        if (correction > MaxDriftCorrection)
        {
            correction = MaxDriftCorrection;
        }
        else if (correction < -MaxDriftCorrection)
        {
            correction = -MaxDriftCorrection;
        }

        var step = 1.0 + correction;
        var readPos = _readPos;
        var maxPos = _countFrames - 1; // need two source frames for interpolation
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

        var missing = wanted - produced;
        if (missing > 0)
        {
            // Real starvation: drop the fractional phase so the next block starts cleanly.
            _readPos = 0.0;
        }

        return new ProducedFrames(produced, missing);
    }

    private readonly struct ProducedFrames
    {
        public ProducedFrames(int produced, int missing)
        {
            Produced = produced;
            Missing = missing;
        }

        public int Produced { get; }

        public int Missing { get; }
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
