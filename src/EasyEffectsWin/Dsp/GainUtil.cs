namespace EasyEffectsWin.Dsp;

internal static class GainUtil
{
    /// <summary>
    /// Converts dB to linear gain. Like Easy Effects, anything at or below the minimum dB level (-100 dB)
    /// is treated as silence (0.0) rather than a tiny non-zero multiplier.
    /// </summary>
    public static float DbToLinear(double db)
        => db <= -100.0 ? 0.0f : (float)Math.Pow(10.0, db / 20.0);

    public static void ApplyGain(float[] left, float[] right, int frames, float gain)
    {
        if (gain == 1.0f)
        {
            return;
        }

        for (var i = 0; i < frames; i++)
        {
            left[i] *= gain;
            right[i] *= gain;
        }
    }
}
