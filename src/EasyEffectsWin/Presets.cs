namespace EasyEffectsWin;

public sealed record PresetInfo(string Id, string Name, string Description);

/// <summary>Built-in effect-chain presets. Presets only change the effect settings; device/monitor choices are kept.</summary>
public static class Presets
{
    public const string EasyId = "easy";
    public const string NaturalId = "natural";

    public static readonly IReadOnlyList<PresetInfo> All =
    [
        new PresetInfo(EasyId, "Easy Effects",
            "RNNoise full denoise + SoundTouch pitch + 4:1 compressor. Mirrors the Easy Effects input chain."),
        new PresetInfo(NaturalId, "Natural Voice",
            "Gentler: 50/50 blended denoise, no pitch stage, lighter 3:1 compression with +4 dB makeup. Keeps more room tone."),
    ];

    public static string Normalize(string? id)
        => string.Equals(id, NaturalId, StringComparison.OrdinalIgnoreCase) ? NaturalId : EasyId;

    public static void Apply(string? id, AppConfig config)
    {
        var preset = Normalize(id);
        config.Preset = preset;

        var rn = EnsureEffect(config, "rnnoise");
        var pitch = EnsureEffect(config, "pitch");
        var comp = EnsureEffect(config, "compressor");

        // Common neutral baselines.
        rn.InputGainDb = 0.0;
        rn.OutputGainDb = 0.0;
        pitch.InputGainDb = 0.0;
        pitch.OutputGainDb = 0.0;
        pitch.DryDb = -100.0;
        pitch.WetDb = 0.0;
        pitch.QuickSeek = false;
        pitch.AntiAlias = false;
        pitch.SequenceLengthMs = 40;
        pitch.SeekWindowMs = 15;
        pitch.OverlapLengthMs = 8;
        pitch.TempoDifference = 0.0;
        pitch.RateDifference = 0.0;
        comp.InputGainDb = 0.0;
        comp.OutputGainDb = 0.0;
        comp.Mix = 1.0;

        if (preset == NaturalId)
        {
            // Natural Voice: softer denoise, no pitch stage, gentle compression with makeup.
            rn.Enabled = true;
            rn.WetDb = -6.0;
            rn.VadEnabled = false;
            rn.VadThreshold = 50.0;
            rn.VadReleaseMs = 20.0;

            pitch.Enabled = false;
            pitch.Semitones = 0.0;
            pitch.Cents = 0.0;
            pitch.Octaves = 0.0;

            comp.Enabled = true;
            comp.ThresholdDb = -18.0;
            comp.Ratio = 3.0;
            comp.AttackMs = 10.0;
            comp.ReleaseMs = 80.0;
            comp.KneeDb = 8.0;
            comp.MakeupDb = 4.0;
        }
        else
        {
            // Easy Effects: the original chain.
            rn.Enabled = true;
            rn.WetDb = 0.0;
            rn.VadEnabled = false;
            rn.VadThreshold = 50.0;
            rn.VadReleaseMs = 20.0;

            pitch.Enabled = true;
            pitch.Semitones = 0.0;
            pitch.Cents = 0.0;
            pitch.Octaves = 0.0;

            comp.Enabled = true;
            comp.ThresholdDb = -12.0;
            comp.Ratio = 4.0;
            comp.AttackMs = 20.0;
            comp.ReleaseMs = 100.0;
            comp.KneeDb = 6.0;
            comp.MakeupDb = 0.0;
        }
    }

    private static EffectConfig EnsureEffect(AppConfig config, string type)
    {
        var existing = config.Effects.FirstOrDefault(e =>
            string.Equals(e.Type.Trim(), type, StringComparison.OrdinalIgnoreCase));
        if (existing != null)
        {
            return existing;
        }

        var created = new EffectConfig { Type = type, Enabled = true };
        config.Effects.Add(created);
        return created;
    }
}
