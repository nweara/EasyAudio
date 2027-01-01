using NAudio.CoreAudioApi;
using NAudio.Wave;

using var en = new MMDeviceEnumerator();
var dev = en.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active).First(d => d.FriendlyName.Contains("nigga mic", StringComparison.OrdinalIgnoreCase));
using var cap = new WasapiCapture(dev);
var fmt = cap.WaveFormat;
double sum = 0; long total = 0;
cap.DataAvailable += (_, e) =>
{
    var span = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, float>(e.Buffer.AsSpan(0, e.BytesRecorded));
    foreach (var s in span) sum += (double)s * s;
    total += span.Length;
};
cap.StartRecording();
Thread.Sleep(1500);
cap.StopRecording();
Console.WriteLine($"nigga mic capture: rate={fmt.SampleRate} ch={fmt.Channels} samples={total} rms={(total > 0 ? Math.Sqrt(sum / total) : 0):F5}");
