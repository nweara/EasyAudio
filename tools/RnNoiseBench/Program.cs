using System.Diagnostics;
using System.Runtime.InteropServices;

if (args.Length < 1)
{
    Console.WriteLine("usage: RnNoiseBench <path-to-rnnoise.dll>");
    return 1;
}

var lib = NativeLibrary.Load(args[0]);
var create = Marshal.GetDelegateForFunctionPointer<CreateFn>(NativeLibrary.GetExport(lib, "rnnoise_create"));
var destroy = Marshal.GetDelegateForFunctionPointer<DestroyFn>(NativeLibrary.GetExport(lib, "rnnoise_destroy"));
var process = Marshal.GetDelegateForFunctionPointer<ProcessFn>(NativeLibrary.GetExport(lib, "rnnoise_process_frame"));

const int frames = 480;
const int blocks = 3000; // 30 seconds of 48 kHz audio

var stateL = create(IntPtr.Zero);
var stateR = create(IntPtr.Zero);
if (stateL == IntPtr.Zero || stateR == IntPtr.Zero)
{
    Console.WriteLine("rnnoise_create failed");
    return 2;
}

var rng = new Random(42);
var input = new float[frames];
var outputL = new float[frames];
var outputR = new float[frames];

// Warm up interop and RNNoise's caches.
for (var b = 0; b < 50; b++)
{
    for (var i = 0; i < frames; i++)
    {
        input[i] = (float)((rng.NextDouble() * 2.0 - 1.0) * 3000.0);
    }

    process(stateL, outputL, input);
    process(stateR, outputR, input);
}

double outSum = 0;
var sw = Stopwatch.StartNew();
for (var b = 0; b < blocks; b++)
{
    for (var i = 0; i < frames; i++)
    {
        input[i] = (float)((rng.NextDouble() * 2.0 - 1.0) * 3000.0);
    }

    process(stateL, outputL, input);
    process(stateR, outputR, input);
    for (var i = 0; i < frames; i++)
    {
        outSum += (double)outputL[i] * outputL[i];
    }
}

sw.Stop();
destroy(stateL);
destroy(stateR);
NativeLibrary.Free(lib);

var label = Path.GetFileName(Path.GetDirectoryName(args[0])) + "\\" + Path.GetFileName(args[0]);
var msPerSecond = sw.Elapsed.TotalMilliseconds / (blocks * frames / 48000.0);
Console.WriteLine($"{label}: {msPerSecond:F1} ms CPU per 1 s of audio = {msPerSecond / 10.0:F2} % of one core (energy {outSum:E2})");
return 0;

[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
internal delegate IntPtr CreateFn(IntPtr model);

[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
internal delegate void DestroyFn(IntPtr state);

[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
internal delegate float ProcessFn(IntPtr state, [Out] float[] outFrame, [In] float[] inFrame);
