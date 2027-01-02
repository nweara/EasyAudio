namespace EasyEffectsWin.Dsp;

/// <summary>
/// Automatic microphone gain.
///
/// Many USB microphones (the PD200X on the reference machine included) deliver speech around -40 to -45 dBFS RMS
/// at Windows' default level. The effects chain, RNNoise and especially voice chat clients assume a healthy input:
/// Discord's voice detection / noise suppression treats a very quiet stream as background noise, the compressor
/// never reaches its threshold, and the result is quiet, choppy and artefact-prone.
///
/// This stage measures the speech level per block (ignoring blocks below a noise gate, so the gain does not pump
/// up room noise), then applies up to +24 dB of gain to bring speech RMS to -20 dBFS. Gain increases slowly
/// (500 ms) and decreases quickly (60 ms); the first detected speech block snaps to the needed gain so the opening
/// syllable is not lost. The OutputLimiter after the effects chain catches any peaks that the boost creates.
/// </summary>
internal sealed class AutoGainStage
{
    public const double TargetSpeechRmsDb = -20.0;
    public const double MaxBoostDb = 24.0;

    private const double GateFloorDb = -50.0;            // never treat anything quieter than this as speech
    private const double GateAboveNoise = 5.0;           // speech must also stand ~14 dB above the tracked room noise
    private const int SpeechConfirmBlocks = 4;           // ~40 ms of level above the gate before it counts as speech
    private const int SpeechHoldBlocks = 50;             // ~500 ms of pauses (word gaps) before re-evaluating the level
    private const double NoiseFloorFallPerBlock = 0.25;  // follow a quieter noise floor quickly
    private const double NoiseFloorRisePerBlock = 0.0005; // let the noise floor creep up over tens of seconds
    private const double LevelAttackPerBlock = 0.25;     // track a louder block quickly so the gain doesn't overshoot
    private const double LevelReleasePerBlock = 0.02;    // speech level estimate eases down slowly
    private const double GainAttackMs = 60.0;            // when the input gets louder, lower the gain promptly
    private const double GainReleaseMs = 500.0;          // when the input is quiet, raise the gain gently

    private double _targetLevel;
    private double _maxGain;
    private double _gateFloor;
    private double _noiseFloor;
    private double _gain = 1.0;
    private double _targetGain = 1.0;
    private double _speechLevel;
    private int _aboveGateRun;
    private int _blocksSinceSpeech;
    private bool _inSpeech;
    private bool _everDetectedSpeech;
    private double _attackCoef;
    private double _releaseCoef;
    private bool _prepared;

    /// <summary>Current applied linear gain (diagnostics / tests).</summary>
    public double CurrentGain => _gain;

    public void Prepare(int sampleRate)
    {
        _targetLevel = Math.Pow(10.0, TargetSpeechRmsDb / 20.0);
        _maxGain = Math.Pow(10.0, MaxBoostDb / 20.0);
        _gateFloor = Math.Pow(10.0, GateFloorDb / 20.0);
        _attackCoef = Math.Exp(-1.0 / (GainAttackMs * 0.001 * sampleRate));
        _releaseCoef = Math.Exp(-1.0 / (GainReleaseMs * 0.001 * sampleRate));
        Reset();
        _prepared = true;
    }

    public void Reset()
    {
        _gain = 1.0;
        _targetGain = 1.0;
        _speechLevel = 0.0;
        _noiseFloor = 1e-4;
        _aboveGateRun = 0;
        _blocksSinceSpeech = int.MaxValue;
        _inSpeech = false;
        _everDetectedSpeech = false;
    }

    /// <summary>Applies automatic gain in place to a stereo block.</summary>
    public void Process(float[] left, float[] right, int frames)
    {
        if (!_prepared || frames <= 0)
        {
            return;
        }

        double sumSq = 0.0;
        for (var i = 0; i < frames; i++)
        {
            var l = left[i];
            var r = right[i];
            sumSq += ((double)l * l) + ((double)r * r);
        }

        // Per-channel RMS (for L == R, sqrt(mean over both channels) equals the channel RMS).
        var blockRms = Math.Sqrt(sumSq / (frames * 2.0));

        // Track the room noise floor: drop quickly, creep up slowly on blocks that are below the speech gate
        // (so continuous speech never drags the floor up with it).
        var gate = Math.Max(_gateFloor, _noiseFloor * GateAboveNoise);
        if (blockRms < _noiseFloor)
        {
            _noiseFloor += NoiseFloorFallPerBlock * (blockRms - _noiseFloor);
        }
        else if (blockRms < gate)
        {
            _noiseFloor += NoiseFloorRisePerBlock * (blockRms - _noiseFloor);
        }

        if (blockRms >= gate)
        {
            _aboveGateRun++;
        }
        else
        {
            _aboveGateRun = 0;
        }

        if (_aboveGateRun >= SpeechConfirmBlocks)
        {
            if (!_inSpeech)
            {
                // Start of a speech segment: seed the level estimate with this block.
                _inSpeech = true;
                _speechLevel = blockRms;
            }
            else if (blockRms > _speechLevel)
            {
                _speechLevel += LevelAttackPerBlock * (blockRms - _speechLevel);
            }
            else
            {
                _speechLevel += LevelReleasePerBlock * (blockRms - _speechLevel);
            }

            _targetGain = Math.Clamp(_targetLevel / _speechLevel, 1.0, _maxGain);
            _blocksSinceSpeech = 0;

            if (!_everDetectedSpeech)
            {
                // First confirmed speech: jump straight to the gain it needs so the opening words are heard.
                _everDetectedSpeech = true;
                _gain = _targetGain;
            }
        }
        else
        {
            if (_inSpeech && ++_blocksSinceSpeech >= SpeechHoldBlocks)
            {
                // Long enough pause: re-evaluate the level when speech resumes, but hold the current gain.
                _inSpeech = false;
                _targetGain = _gain;
            }
            else if (!_inSpeech)
            {
                // Not in speech: hold the gain steady (no creeping up on room noise).
                _targetGain = _gain;
            }
        }

        var coef = _targetGain < _gain ? _attackCoef : _releaseCoef;
        var gain = _gain;
        var target = _targetGain;

        for (var i = 0; i < frames; i++)
        {
            gain = (coef * gain) + ((1.0 - coef) * target);
            var g = (float)gain;
            left[i] *= g;
            right[i] *= g;
        }

        _gain = gain;
    }
}

/// <summary>
/// Stereo-linked peak limiter placed after the effects chain. Transparent below the ceiling; instant attack,
/// 120 ms release. Prevents the automatic gain, compressor makeup or pitch stage from ever clipping the virtual
/// microphone output (which would crackle on the receiving side).
/// </summary>
internal sealed class OutputLimiter
{
    public const double Ceiling = 0.94; // about -0.5 dBFS

    private double _gain = 1.0;
    private double _releaseCoef;
    private bool _prepared;

    /// <summary>Smallest linear gain applied since the last call to <see cref="TakeMinGain"/> (diagnostics).</summary>
    public double MinGain { get; private set; } = 1.0;

    public void Prepare(int sampleRate)
    {
        _releaseCoef = Math.Exp(-1.0 / (120.0 * 0.001 * sampleRate));
        _gain = 1.0;
        _prepared = true;
    }

    public void Reset()
    {
        _gain = 1.0;
        MinGain = 1.0;
    }

    public void Process(float[] left, float[] right, int frames)
    {
        if (!_prepared || frames <= 0)
        {
            return;
        }

        if (MinGain > 1.0)
        {
            MinGain = 1.0;
        }

        var gain = _gain;
        var release = _releaseCoef;

        for (var i = 0; i < frames; i++)
        {
            var l = left[i];
            var r = right[i];
            var peak = Math.Max(Math.Abs(l), Math.Abs(r));

            // Release gently towards unity.
            gain = (release * gain) + (1.0 - release);

            // Instant attack: never let a sample through above the ceiling.
            if (peak * gain > Ceiling)
            {
                gain = Ceiling / peak;
            }

            var g = (float)gain;
            left[i] = l * g;
            right[i] = r * g;
        }

        _gain = gain;
        if (gain < MinGain)
        {
            MinGain = gain;
        }
    }

    public double TakeMinGain()
    {
        var min = MinGain;
        MinGain = 1.0;
        return min;
    }
}
