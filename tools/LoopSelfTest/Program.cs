using EasyEffectsWin;
using NAudio.CoreAudioApi;
using NAudio.Wave;

var sink = new AppMixSink();
var pid = Environment.ProcessId;
using var cap = new ProcessLoopbackCapture(pid, sink);
Console.WriteLine($"tap started={cap.WaitStarted(3000)} err={cap.Error ?? "-"} pid={pid}");

using var en = new MMDeviceEnumerator();
var dev = args.Length > 0 ? en.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active).First(d => d.FriendlyName.Contains(args[0])) : en.GetDefaultAudioEndpoint(DataFlow.Render, Role.Console);
Console.WriteLine($"playing sine to: {dev.FriendlyName}");
var tone = new Tone(dev.AudioClient.MixFormat.SampleRate, dev.AudioClient.MixFormat.Channels); // uses the endpoint mix format
using var output = new WasapiOut(dev, AudioClientShareMode.Shared, false, 40);
output.Init(tone.ToWaveProvider());
output.Play();
var buf = new float[48000 * 2];
double sum = 0; long total = 0;
var sw = System.Diagnostics.Stopwatch.StartNew();
while (sw.ElapsedMilliseconds < 1500) { Thread.Sleep(50); var n = sink.Read(buf); for (int i = 0; i < n; i++) sum += (double)buf[i] * buf[i]; total += n; }
output.Stop();
Console.WriteLine($"capturedSamples={total} rms={(total > 0 ? Math.Sqrt(sum / total) : 0):F5} (expected ~0.021 for amp 0.03)");

sealed class Tone : ISampleProvider
{
    private readonly WaveFormat _f; private long _pos;
    public Tone(int rate, int ch) { _f = WaveFormat.CreateIeeeFloatWaveFormat(rate, ch); }
    public WaveFormat WaveFormat => _f;
    public int Read(float[] buffer, int offset, int count)
    {
        for (int i = 0; i < count; i++) { long frame = (_pos + i) / _f.Channels; buffer[offset + i] = 0.03f * (float)Math.Sin(2 * Math.PI * 440 * frame / _f.SampleRate); }
        _pos += count; return count;
    }
}
