using System.IO;
using System.Text.Json;

namespace EasyEffectsWin;

public sealed class AppConfig
{
    /// <summary>Substring of the capture endpoint's friendly name (e.g. "PD200X").</summary>
    public string InputDevice { get; set; } = "PD200X";

    /// <summary>
    /// Substring of the render endpoint's friendly name that receives our processed audio.
    /// Default targets this app's own renamed VB-Cable playback endpoint ("Stream mix", created by
    /// tools\setup-own-audio-device.ps1); games record its capture side "nigga mic". Any other render
    /// endpoint (for instance SteelSeries Sonar's "SteelSeries Sonar - Microphone") can be used instead.
    /// </summary>
    public string OutputDevice { get; set; } = "Stream mix";

    /// <summary>Capture buffer length requested from WASAPI in milliseconds (event-driven capture).</summary>
    public int CaptureBufferMs { get; set; } = 10;

    /// <summary>
    /// Output latency hint in milliseconds for the fallback WasapiOut render path and the Personal mix monitor.
    /// The Stream mix output uses the endpoint's lowest IAudioClient3 shared period automatically when available.
    /// </summary>
    public int OutputLatencyMs { get; set; } = 10;

    /// <summary>Currently selected effect preset: "easy" or "natural".</summary>
    public string Preset { get; set; } = "easy";

    /// <summary>
    /// Automatic input gain: brings quiet microphones up (up to +24 dB) so speech sits around -20 dBFS RMS,
    /// the level voice-chat clients and the effects chain expect. Set false to feed the raw input level in.
    /// </summary>
    public bool AutoGain { get; set; } = true;

    /// <summary>How often the console status line is printed.</summary>
    public int StatsIntervalSeconds { get; set; } = 5;

    /// <summary>When true, audio processing starts automatically as soon as the window opens.</summary>
    public bool AutoStart { get; set; } = false;

    /// <summary>When true, the processed microphone is also played to MonitorDevice so you can hear yourself.</summary>
    public bool MonitorEnabled { get; set; } = false;

    /// <summary>Substring of the real playback device used for monitoring (e.g. your headphones).</summary>
    public string MonitorDevice { get; set; } = "";

    /// <summary>Monitoring volume in percent (0..100). Does not affect the virtual microphone fed to games.</summary>
    public double MonitorVolumePercent { get; set; } = 70.0;

    /// <summary>Application names currently tapped and mixed into the Stream mix ("Route through mic").</summary>
    public List<string> RoutedApps { get; set; } = [];

    /// <summary>Effects in processing order. Reorder or disable entries to change the chain.</summary>
    public List<EffectConfig> Effects { get; set; } = [];

    public static AppConfig CreateDefault() => new()
    {
        Effects =
        [
            new EffectConfig { Type = "rnnoise" },
            new EffectConfig { Type = "pitch" },
            new EffectConfig { Type = "compressor" },
        ],
    };

    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        WriteIndented = true,
    };

    public static AppConfig Load(string path)
    {
        if (!File.Exists(path))
        {
            throw new FileNotFoundException($"Configuration file not found: {path}", path);
        }

        var json = File.ReadAllText(path);
        var config = JsonSerializer.Deserialize<AppConfig>(json, SerializerOptions)
                     ?? throw new InvalidDataException($"Configuration file is empty or invalid: {path}");

        config.Effects ??= [];
        return config;
    }

    public static string SerializeDefault() => JsonSerializer.Serialize(CreateDefault(), SerializerOptions);

    /// <summary>Writes the current configuration to disk as JSON (comments in an existing file are not preserved).</summary>
    public void Save(string path)
    {
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        File.WriteAllText(path, JsonSerializer.Serialize(this, SerializerOptions));
    }

    /// <summary>
    /// Locates the configuration file: explicit path, else config.json in the current directory, else next to the
    /// executable, else %APPDATA%\EasyEffectsWin\config.json (created with defaults if missing).
    /// </summary>
    public static string ResolveConfigPath(string? explicitPath = null)
    {
        if (!string.IsNullOrWhiteSpace(explicitPath))
        {
            return Path.GetFullPath(explicitPath);
        }

        var cwd = Path.Combine(Environment.CurrentDirectory, "config.json");
        if (File.Exists(cwd))
        {
            return cwd;
        }

        var besideExe = Path.Combine(AppContext.BaseDirectory, "config.json");
        if (File.Exists(besideExe))
        {
            return besideExe;
        }

        var appDataDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "EasyEffectsWin");
        Directory.CreateDirectory(appDataDir);
        var appDataPath = Path.Combine(appDataDir, "config.json");
        if (!File.Exists(appDataPath))
        {
            CreateDefault().Save(appDataPath);
        }

        return appDataPath;
    }
}

/// <summary>
/// Per-effect configuration. A single flat class keeps the JSON simple and forgiving; each effect only reads
/// the properties that apply to it. Defaults follow Easy Effects' own defaults (kcfg files) where applicable.
/// </summary>
public sealed class EffectConfig
{
    /// <summary>"rnnoise", "pitch" or "compressor".</summary>
    public string Type { get; set; } = "";

    public bool Enabled { get; set; } = true;

    /// <summary>Generic per-effect input gain in dB (Easy Effects "inputGain").</summary>
    public double InputGainDb { get; set; } = 0.0;

    /// <summary>Generic per-effect output gain in dB (Easy Effects "outputGain").</summary>
    public double OutputGainDb { get; set; } = 0.0;

    // ----- RNNoise ("Noise reduction") -----

    /// <summary>Wet amount in dB (0 = fully processed, -100 = bypass-like dry). Easy Effects default: 0.</summary>
    public double WetDb { get; set; } = 0.0;

    /// <summary>Voice activity gating. Easy Effects default: false.</summary>
    public bool VadEnabled { get; set; } = false;

    /// <summary>VAD threshold in percent (0..100). Easy Effects default: 50.</summary>
    public double VadThreshold { get; set; } = 50.0;

    /// <summary>Grace period after speech is detected before VAD mutes the output, in milliseconds. Easy Effects default: 20.</summary>
    public double VadReleaseMs { get; set; } = 20.0;

    // ----- Pitch (SoundTouch) -----

    /// <summary>Dry amount in dB. Easy Effects default: -100 (off).</summary>
    public double DryDb { get; set; } = -100.0;

    /// <summary>Pitch shift in semitones, -12..+12.</summary>
    public double Semitones { get; set; } = 0.0;

    /// <summary>Pitch shift cents, -100..+100.</summary>
    public double Cents { get; set; } = 0.0;

    /// <summary>Pitch shift octaves, -3..+3. Total shift is clamped to +-12 semitones by SoundTouch.</summary>
    public double Octaves { get; set; } = 0.0;

    public bool QuickSeek { get; set; } = false;

    public bool AntiAlias { get; set; } = false;

    /// <summary>SoundTouch sequence length in ms. Easy Effects default: 40.</summary>
    public int SequenceLengthMs { get; set; } = 40;

    /// <summary>SoundTouch seek window in ms. Easy Effects default: 15.</summary>
    public int SeekWindowMs { get; set; } = 15;

    /// <summary>SoundTouch overlap length in ms. Easy Effects default: 8.</summary>
    public int OverlapLengthMs { get; set; } = 8;

    /// <summary>Tempo difference in percent (normally 0 for a pure pitch shift).</summary>
    public double TempoDifference { get; set; } = 0.0;

    /// <summary>Rate difference in percent (normally 0 for a pure pitch shift).</summary>
    public double RateDifference { get; set; } = 0.0;

    // ----- Compressor -----

    /// <summary>Threshold in dB. Easy Effects default: -12.</summary>
    public double ThresholdDb { get; set; } = -12.0;

    /// <summary>Compression ratio (&gt;= 1). Easy Effects default: 4.</summary>
    public double Ratio { get; set; } = 4.0;

    /// <summary>Attack time in ms. Easy Effects default: 20.</summary>
    public double AttackMs { get; set; } = 20.0;

    /// <summary>Release time in ms. Easy Effects default: 100.</summary>
    public double ReleaseMs { get; set; } = 100.0;

    /// <summary>Soft-knee width in dB. Easy Effects default shows 6 dB (stored as -6 in its kcfg).</summary>
    public double KneeDb { get; set; } = 6.0;

    /// <summary>Makeup gain in dB. Easy Effects default: 0.</summary>
    public double MakeupDb { get; set; } = 0.0;

    /// <summary>Wet/dry mix, 0..1 (1 = full compression). Easy Effects default: 1.</summary>
    public double Mix { get; set; } = 1.0;
}
