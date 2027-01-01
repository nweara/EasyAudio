using NAudio.CoreAudioApi;
using NAudio.Wave;

using var en = new MMDeviceEnumerator();
var dev = en.GetDefaultAudioEndpoint(DataFlow.Render, Role.Console);
Console.WriteLine("loopback device: " + dev.FriendlyName);
using var cap = new WasapiLoopbackCapture(dev);
double sum = 0; long total = 0;
var fmt = cap.WaveFormat;
Console.WriteLine($"capture format: {fmt.SampleRate} Hz {fmt.Channels} ch {fmt.BitsPerSample}-bit {fmt.Encoding}");
cap.DataAvailable += (_, e) =>
{
    int ch = fmt.Channels;
    int frames = e.BytesRecorded / (4 * ch);
    var span = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, float>(e.Buffer.AsSpan(0, e.BytesRecorded));
    lock (en) { foreach (var s in span) sum += (double)s * s; total += span.Length; }
};
cap.StartRecording();
Thread.Sleep(1500);
cap.StopRecording();
Console.WriteLine($"device loopback: samples={total} rms={(total > 0 ? Math.Sqrt(sum / total) : 0):F5}");
