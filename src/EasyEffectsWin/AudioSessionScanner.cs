using System.Diagnostics;
using NAudio.CoreAudioApi;

namespace EasyEffectsWin;

/// <summary>One WASAPI render session belonging to an application (per app, per playback device).</summary>
internal sealed class AppAudioSession
{
    /// <summary>Stable key for matching rows across refreshes (session instance identifier).</summary>
    public string Key { get; init; } = "";

    /// <summary>Friendly application name resolved from the process (file description fallback to process name).</summary>
    public string AppName { get; init; } = "";

    public string DeviceName { get; init; } = "";
    public string DeviceShortName { get; init; } = "";
    public int Pid { get; init; }

    /// <summary>The live COM session object used for volume, mute and peak metering.</summary>
    public AudioSessionControl Session { get; init; } = null!;
}

/// <summary>
/// Enumerates active audio sessions on all render endpoints, so the App Mixer can manage applications
/// individually (volume, mute, live peak, current playback device).
/// </summary>
internal static class AudioSessionScanner
{
    private static readonly Dictionary<int, string> NameCache = new();

    public static List<AppAudioSession> Scan()
    {
        var result = new List<AppAudioSession>();

        try
        {
            using var enumerator = new MMDeviceEnumerator();

            foreach (var device in enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
            {
                string deviceName;
                try
                {
                    deviceName = device.FriendlyName;
                }
                catch
                {
                    continue;
                }

                SessionCollection sessions;
                try
                {
                    var manager = device.AudioSessionManager;
                    manager.RefreshSessions();
                    sessions = manager.Sessions;
                }
                catch
                {
                    continue;
                }

                for (var i = 0; i < sessions.Count; i++)
                {
                    AudioSessionControl session;
                    int pid;
                    string key;
                    string appName;

                    try
                    {
                        session = sessions[i];
                        pid = (int)session.GetProcessID;
                        if (pid == 0)
                        {
                            // System Sounds session; not an individual application.
                            continue;
                        }

                        key = session.GetSessionInstanceIdentifier;
                        if (string.IsNullOrEmpty(key))
                        {
                            key = device.ID + "|" + pid;
                        }

                        appName = ResolveAppName(pid);
                    }
                    catch
                    {
                        continue;
                    }

                    result.Add(new AppAudioSession
                    {
                        Key = key,
                        AppName = appName,
                        DeviceName = deviceName,
                        DeviceShortName = ShortDeviceName(deviceName),
                        Pid = pid,
                        Session = session,
                    });
                }
            }
        }
        catch
        {
            // Enumeration failures are transient (device hot-plug etc.); the caller keeps existing rows.
        }

        return result;
    }

    private static string ShortDeviceName(string friendlyName)
    {
        var idx = friendlyName.IndexOf(" (", StringComparison.Ordinal);
        return idx > 0 ? friendlyName[..idx] : friendlyName;
    }

    internal static string ResolveAppName(int pid)
    {
        if (NameCache.TryGetValue(pid, out var cached))
        {
            return cached;
        }

        var name = "Unknown app";

        try
        {
            using var process = Process.GetProcessById(pid);

            string? description = null;
            try
            {
                description = process.MainModule?.FileVersionInfo?.FileDescription;
            }
            catch
            {
                // Cross-architecture or protected processes cannot expose MainModule; fall back to process name.
            }

            var processName = process.ProcessName;
            name = !string.IsNullOrWhiteSpace(description) ? CleanName(description) : CleanName(processName);
        }
        catch
        {
            // Process may have exited between session enumeration and lookup.
        }

        NameCache[pid] = name;
        return name;
    }

    private static string CleanName(string name)
    {
        var trimmed = name.Trim();

        return trimmed switch
        {
            "SteelSeriesSonar" => "SteelSeries Sonar",
            "steamwebhelper" => "Steam",
            "steam" => "Steam",
            "Discord" => "Discord",
            "VRChat" => "VRChat",
            _ => trimmed,
        };
    }
}
