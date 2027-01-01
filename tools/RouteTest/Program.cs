using EasyEffectsWin;
using NAudio.CoreAudioApi;
using NAudio.Wave;

var e = new MMDeviceEnumerator();

if (args.Length > 0 && args[0] == "default")
{
    var needle = args[1];
    var device = e.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active)
        .First(d => d.FriendlyName.Contains(needle, StringComparison.OrdinalIgnoreCase));
    Console.WriteLine($"setting default output to: {device.FriendlyName} [{device.ID}]");
    var err = AppRouting.SetSystemDefaultOutputDevice(device.ID);
    Console.WriteLine(err == null ? "SET_DEFAULT_OK" : "SET_DEFAULT_FAIL: " + err);
    var def = e.GetDefaultAudioEndpoint(DataFlow.Render, Role.Console);
    Console.WriteLine("default render now: " + def.FriendlyName);
    return;
}

if (args.Length > 0 && args[0] == "reset")
{
    var target = int.Parse(args[1]);
    var err = AppRouting.ResetOutputDevice(target);
    Console.WriteLine(err == null ? "RESET_OK" : "RESET_FAIL: " + err);
    return;
}

// Default: route active sessions of matching process name (or first active session) to its current device.
var myPid = Environment.ProcessId;
foreach (var d in e.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
{
    string name;
    try { name = d.FriendlyName; } catch { continue; }
    var mgr = d.AudioSessionManager;
    mgr.RefreshSessions();
    var ss = mgr.Sessions;
    for (int i = 0; i < ss.Count; i++)
    {
        try
        {
            var s = ss[i];
            int pid = (int)s.GetProcessID;
            if (pid == 0 || pid == myPid) continue;
            string procName = System.Diagnostics.Process.GetProcessById(pid).ProcessName;
            if (args.Length > 0 && !procName.Contains(args[0], StringComparison.OrdinalIgnoreCase)) continue;
            string error = AppRouting.SetOutputDevice(pid, d.ID);
            Console.WriteLine($"{procName}(pid {pid}) on '{name}' -> same device: {(error == null ? "ROUTE_OK" : "ROUTE_FAIL: " + error)}");
            return;
        }
        catch (Exception ex) { Console.WriteLine("session skip: " + ex.Message); }
    }
}
Console.WriteLine("no active app session found");
