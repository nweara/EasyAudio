namespace EasyEffectsWin.Dsp;

/// <summary>
/// Stereo-linked, feed-forward downward compressor with soft knee, modelled on the controls Easy Effects
/// exposes for its "Compressor" effect (which hosts LSP's sc_compressor_stereo):
/// threshold (dB), ratio, attack (ms), release (ms), knee (dB), makeup (dB), wet/dry mix and input/output gain.
///
/// Implementation notes:
///  - The detector is the peak of |L| and |R| (stereo-linked).
///  - The envelope is smoothed per sample in the linear amplitude domain with attack/release time constants
///    (63 % in the configured time). Smoothing in dB would over-react to the steep drop around zero crossings.
///  - A static soft-knee curve turns the smoothed envelope into gain reduction, which is applied to both
///    channels together with the makeup gain.
///  - A "Dry/Wet" mix lets part of the unprocessed (but input-gain adjusted) signal through.
///
/// Thread-safety: Process() runs on the capture thread and copies the parameter snapshot under a short lock;
/// UpdateConfig() runs on the UI thread and recomputes derived values under the same lock.
/// </summary>
public sealed class CompressorEffect : IAudioEffect
{
    private const double FloorDb = -140.0;

    private readonly object _lock = new();

    private double _thresholdDb = -12.0;
    private double _ratio = 4.0;
    private double _kneeDb = 6.0;
    private double _makeupDb;
    private double _mix = 1.0;
    private float _inputGain = 1.0f;
    private float _outputGain = 1.0f;
    private double _attackMs = 20.0;
    private double _releaseMs = 100.0;
    private double _attackCoef;
    private double _releaseCoef;
    private double _noCompressionLinear = 1.0;
    private int _sampleRate = 48000;

    private double _envLinear;
    private bool _prepared;
    private bool _disposed;

    /// <summary>Average gain reduction (dB, &lt;= 0) applied during the last Process() call (diagnostics).</summary>
    public volatile float LastGainReductionDb;

    /// <summary>Strongest gain reduction (dB, &lt;= 0) applied during the last Process() call (diagnostics).</summary>
    public volatile float LastPeakGainReductionDb;

    public string Name => "Compressor";

    public CompressorEffect(EffectConfig config)
    {
        UpdateConfig(config);
    }

    /// <summary>Applies changed parameters live (no audio state reset).</summary>
    public void UpdateConfig(EffectConfig config)
    {
        lock (_lock)
        {
            _thresholdDb = config.ThresholdDb;
            _ratio = Math.Max(1.0, config.Ratio);
            _kneeDb = Math.Max(0.0, config.KneeDb);
            _makeupDb = config.MakeupDb;
            _mix = Math.Clamp(config.Mix, 0.0, 1.0);
            _inputGain = GainUtil.DbToLinear(config.InputGainDb);
            _outputGain = GainUtil.DbToLinear(config.OutputGainDb);
            _attackMs = Math.Max(0.0, config.AttackMs);
            _releaseMs = Math.Max(0.0, config.ReleaseMs);

            if (_sampleRate > 0)
            {
                _attackCoef = SmoothingCoefficient(_attackMs, _sampleRate);
                _releaseCoef = SmoothingCoefficient(_releaseMs, _sampleRate);
                _noCompressionLinear = Math.Pow(10.0, (_thresholdDb - (_kneeDb * 0.5)) / 20.0);
            }
        }
    }

    public void Prepare(int sampleRate)
    {
        lock (_lock)
        {
            _sampleRate = sampleRate;
            _attackCoef = SmoothingCoefficient(_attackMs, sampleRate);
            _releaseCoef = SmoothingCoefficient(_releaseMs, sampleRate);
            _noCompressionLinear = Math.Pow(10.0, (_thresholdDb - (_kneeDb * 0.5)) / 20.0);
            _envLinear = 0.0;
            _prepared = true;
        }
    }

    private static double SmoothingCoefficient(double milliseconds, int sampleRate)
    {
        if (milliseconds <= 0.0)
        {
            return 0.0;
        }

        return Math.Exp(-1.0 / (milliseconds * 0.001 * sampleRate));
    }

    public void Reset()
    {
        _envLinear = 0.0;
        LastGainReductionDb = 0.0f;
        LastPeakGainReductionDb = 0.0f;
    }

    public void Process(float[] left, float[] right, int frames)
    {
        if (!_prepared || _disposed || frames == 0)
        {
            return;
        }

        double thresholdDb;
        double ratio;
        double kneeDb;
        double makeupDb;
        double mix;
        float inputGain;
        float outputGain;
        double attackCoef;
        double releaseCoef;
        double noCompressionLinear;

        lock (_lock)
        {
            thresholdDb = _thresholdDb;
            ratio = _ratio;
            kneeDb = _kneeDb;
            makeupDb = _makeupDb;
            mix = _mix;
            inputGain = _inputGain;
            outputGain = _outputGain;
            attackCoef = _attackCoef;
            releaseCoef = _releaseCoef;
            noCompressionLinear = _noCompressionLinear;
        }

        GainUtil.ApplyGain(left, right, frames, inputGain);

        var slope = 1.0 - (1.0 / ratio);
        var dryMix = 1.0 - mix;

        var grSum = 0.0;
        var grMin = 0.0;

        for (var i = 0; i < frames; i++)
        {
            double l = left[i];
            double r = right[i];

            // Stereo-linked peak detector.
            var peak = Math.Max(Math.Abs(l), Math.Abs(r));

            if (peak > _envLinear)
            {
                _envLinear = (attackCoef * _envLinear) + ((1.0 - attackCoef) * peak);
            }
            else
            {
                _envLinear = (releaseCoef * _envLinear) + ((1.0 - releaseCoef) * peak);
            }

            // Below the knee there is no gain reduction: skip the expensive log10/pow entirely.
            double grDb;
            if (_envLinear <= noCompressionLinear)
            {
                grDb = 0.0;
            }
            else
            {
                var envDb = _envLinear > 1e-7 ? 20.0 * Math.Log10(_envLinear) : FloorDb;
                var over = envDb - thresholdDb;
                if (kneeDb <= 0.0)
                {
                    grDb = over > 0.0 ? -over * slope : 0.0;
                }
                else if (over >= (kneeDb / 2.0))
                {
                    grDb = -over * slope;
                }
                else
                {
                    var t = over + (kneeDb / 2.0);
                    grDb = -slope * t * t / (2.0 * kneeDb);
                }
            }

            if (grDb != 0.0)
            {
                grSum += grDb;
                if (grDb < grMin)
                {
                    grMin = grDb;
                }
            }

            if (grDb == 0.0 && makeupDb == 0.0)
            {
                // Unity gain and unity mix: the compressor passes the sample through unchanged.
                left[i] = (float)l;
                right[i] = (float)r;
            }
            else
            {
                var gain = Math.Pow(10.0, (grDb + makeupDb) / 20.0);
                left[i] = (float)(((l * gain) * mix) + (l * dryMix));
                right[i] = (float)(((r * gain) * mix) + (r * dryMix));
            }
        }

        LastGainReductionDb = (float)(grSum / frames);
        LastPeakGainReductionDb = (float)grMin;

        GainUtil.ApplyGain(left, right, frames, outputGain);
    }

    public void Dispose()
    {
        lock (_lock)
        {
            _disposed = true;
            _prepared = false;
        }
    }
}
