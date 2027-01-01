using NAudio.CoreAudioApi;
using NAudio.Wave;

using var en = new MMDeviceEnumerator();
var dev = en.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active).First(d => d.FriendlyName.Contains(args[0], StringComparison.OrdinalIgnoreCase));
int seconds = args.Length > 1 ? int.Parse(args[1]) : 12;
var fmt = dev.AudioClient.MixFormat;
var tone = new Tone(fmt.SampleRate, fmt.Channels);
using var output = new WasapiOut(dev, AudioClientShareMode.Shared, false, 40);
output.Init(tone.ToWaveProvider());
output.Play();
Console.WriteLine($"tone playing on {dev.FriendlyName} for {seconds}s pid={Environment.ProcessId}");
Thread.Sleep(seconds * 1000);
output.Stop();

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
