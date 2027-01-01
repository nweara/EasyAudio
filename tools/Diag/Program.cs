using NAudio.CoreAudioApi;
using NAudio.Wave;

static string Fmt(WaveFormat f) => $"{f.SampleRate} Hz, {f.Channels} ch, {f.BitsPerSample}-bit {f.Encoding}";

var e = new MMDeviceEnumerator();
Console.WriteLine("== Render endpoints ==");
foreach (var d in e.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
{
    string extra = "";
    try
    {
        var mgr = d.AudioSessionManager; mgr.RefreshSessions(); var ss = mgr.Sessions;
        var list = new List<string>();
        for (int i = 0; i < ss.Count; i++) { var s = ss[i]; try { list.Add($"pid={(int)s.GetProcessID} state={s.State} peak={s.AudioMeterInformation.MasterPeakValue:F4}"); } catch { } }
        extra = " | sessions: " + string.Join("; ", list);
    } catch (Exception ex) { extra = " | session err: " + ex.Message; }
    Console.WriteLine($"- {d.FriendlyName} [{Fmt(d.AudioClient.MixFormat)}]{extra}");
}
Console.WriteLine("== Capture endpoints ==");
foreach (var d in e.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active))
{
    Console.WriteLine($"- {d.FriendlyName} [{Fmt(d.AudioClient.MixFormat)}]");
}
try { var defOut = e.GetDefaultAudioEndpoint(DataFlow.Render, Role.Console); Console.WriteLine($"Default render: {defOut.FriendlyName}"); } catch { }
try { var defIn = e.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Console); Console.WriteLine($"Default capture: {defIn.FriendlyName}"); } catch { }
