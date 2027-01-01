using EasyEffectsWin;

int pid = args.Length > 0 ? int.Parse(args[0]) : 0;
if (pid == 0)
{
    foreach (var p in System.Diagnostics.Process.GetProcessesByName("Spotify"))
    {
        if (p.MainWindowHandle != IntPtr.Zero) { pid = p.Id; break; }
    }
}
if (pid == 0) { Console.WriteLine("no target pid"); return 1; }

var sink = new AppMixSink();
using var cap = new ProcessLoopbackCapture(pid, sink);
Console.WriteLine($"started={cap.WaitStarted(3000)} error={cap.Error ?? "<none>"} pid={pid}");
var buf = new float[48000 * 2];
double sum = 0; long total = 0;
var sw = System.Diagnostics.Stopwatch.StartNew();
while (sw.ElapsedMilliseconds < 1500)
{
    Thread.Sleep(100);
    int n = sink.Read(buf);
    for (int i = 0; i < n; i++) sum += (double)buf[i] * buf[i];
    total += n;
}
Console.WriteLine($"capturedSamples={total} rms={(total > 0 ? Math.Sqrt(sum / total) : 0):F5} errorAfter={cap.Error ?? "<none>"}");
return 0;
