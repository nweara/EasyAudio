using System.Runtime.InteropServices;
using NAudio.Wave;

namespace EasyEffectsWin;

/// <summary>
/// Thread-safe float ring buffer that WasapiOut pulls from. The capture thread writes processed stereo frames;
/// the playback thread reads them. If there is not enough data, silence is returned and the underrun counter
/// is incremented. If the buffer grows too large, the oldest audio is dropped (keeps latency bounded).
/// </summary>
internal sealed class OutputBufferProvider : IWaveProvider
{
    private readonly object _gate = new();
    private readonly int _channels;
    private readonly int _capacityFloats;
    private readonly float[] _ring;
    private int _head;
    private int _count;
    private bool _hasReceivedAudio;
    private long _underrunFrames;
    private long _overrunFrames;

    public WaveFormat WaveFormat { get; }

    public OutputBufferProvider(int sampleRate, int channels, int capacitySeconds = 1)
    {
        _channels = channels;
        WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(sampleRate, channels);
        _capacityFloats = sampleRate * channels * capacitySeconds;
        _ring = new float[_capacityFloats];
    }

    public void Write(ReadOnlySpan<float> samples)
    {
        if (samples.IsEmpty)
        {
            return;
        }

        lock (_gate)
        {
            if (samples.Length > _capacityFloats)
            {
                samples = samples[^_capacityFloats..];
            }

            var overflow = (_count + samples.Length) - _capacityFloats;
            if (overflow > 0)
            {
                var dropped = Math.Min(_count, overflow);
                _head = (_head + dropped) % _capacityFloats;
                _count -= dropped;
                Interlocked.Add(ref _overrunFrames, dropped / _channels);
            }

            var tail = (_head + _count) % _capacityFloats;
            var first = Math.Min(samples.Length, _capacityFloats - tail);
            samples[..first].CopyTo(_ring.AsSpan(tail));
            if (first < samples.Length)
            {
                samples[first..].CopyTo(_ring.AsSpan(0));
            }

            _count += samples.Length;
            _hasReceivedAudio = true;
        }
    }

    public int Read(byte[] buffer, int offset, int count)
    {
        var fullFloats = count / sizeof(float);
        var floatBytes = fullFloats * sizeof(float);
        var destination = MemoryMarshal.Cast<byte, float>(buffer.AsSpan(offset, floatBytes));

        lock (_gate)
        {
            var n = Math.Min(destination.Length, _count);
            if (n > 0)
            {
                var first = Math.Min(n, _capacityFloats - _head);
                _ring.AsSpan(_head, first).CopyTo(destination[..first]);
                if (first < n)
                {
                    _ring.AsSpan(0, n - first).CopyTo(destination[first..n]);
                }

                _head = (_head + n) % _capacityFloats;
                _count -= n;
            }

            if (n < destination.Length)
            {
                destination[n..].Clear();
                var missingFloats = destination.Length - n;
                // Silence played before the first processed block arrives is expected startup behaviour,
                // so only real underruns after audio has started flowing are counted.
                if (_hasReceivedAudio && missingFloats >= _channels)
                {
                    Interlocked.Add(ref _underrunFrames, missingFloats / _channels);
                }
            }
        }

        // Zero any trailing bytes that do not make up a whole float (should not happen with WASAPI).
        if (floatBytes < count)
        {
            Array.Clear(buffer, offset + floatBytes, count - floatBytes);
        }

        return count;
    }

    /// <summary>Returns and resets the underrun/overrun counters (in frames).</summary>
    public (long UnderrunFrames, long OverrunFrames) TakeCounters()
    {
        var underruns = Interlocked.Exchange(ref _underrunFrames, 0);
        var overruns = Interlocked.Exchange(ref _overrunFrames, 0);
        return (underruns, overruns);
    }
}
