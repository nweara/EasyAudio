namespace EasyEffectsWin.Dsp;

/// <summary>
/// A stereo, in-place audio effect operating on planar float buffers at 48 kHz.
/// Mirrors the effect model used by Easy Effects (which always processes stereo 48 kHz streams).
/// </summary>
public interface IAudioEffect : IDisposable
{
    string Name { get; }

    /// <summary>Allocate/initialize DSP resources for the given sample rate (always 48000 in this app).</summary>
    void Prepare(int sampleRate);

    /// <summary>Process <paramref name="frames"/> samples in-place on the planar left/right buffers.</summary>
    void Process(float[] left, float[] right, int frames);

    /// <summary>Discard buffered audio state (used when the stream restarts).</summary>
    void Reset();
}
