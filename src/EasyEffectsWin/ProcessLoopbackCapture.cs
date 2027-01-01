using System.Runtime.InteropServices;

namespace EasyEffectsWin;

/// <summary>Thread-safe stereo float FIFO where tapped application audio is accumulated for mixing into Stream mix.</summary>
internal sealed class AppMixSink
{
    private readonly object _gate = new();
    private readonly float[] _buffer;
    private int _head;
    private int _count;

    public AppMixSink(int capacityFrames = 48000 * 4)
    {
        _buffer = new float[capacityFrames * 2];
    }

    public int Count
    {
        get
        {
            lock (_gate)
            {
                return _count;
            }
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            _head = 0;
            _count = 0;
        }
    }

    public void Write(ReadOnlySpan<float> interleavedStereo)
    {
        var samples = interleavedStereo.Length & ~1; // keep whole stereo frames only
        if (samples == 0)
        {
            return;
        }

        lock (_gate)
        {
            if (samples >= _buffer.Length)
            {
                interleavedStereo = interleavedStereo[^_buffer.Length..];
                samples = _buffer.Length;
                _head = 0;
                _count = 0;
            }

            var overflow = (_count + samples) - _buffer.Length;
            if (overflow > 0)
            {
                var drop = (overflow + 1) & ~1;
                if (drop > _count)
                {
                    drop = _count;
                }

                _head = (_head + drop) % _buffer.Length;
                _count -= drop;
            }

            var tail = (_head + _count) % _buffer.Length;
            var first = Math.Min(samples, _buffer.Length - tail);
            interleavedStereo[..first].CopyTo(_buffer.AsSpan(tail));
            if (first < samples)
            {
                interleavedStereo[first..samples].CopyTo(_buffer.AsSpan(0));
            }

            _count += samples;
        }
    }

    public int Read(Span<float> destination)
    {
        lock (_gate)
        {
            var n = Math.Min(destination.Length, _count) & ~1;
            if (n <= 0)
            {
                return 0;
            }

            var first = Math.Min(n, _buffer.Length - _head);
            _buffer.AsSpan(_head, first).CopyTo(destination[..first]);
            if (first < n)
            {
                _buffer.AsSpan(0, n - first).CopyTo(destination[first..n]);
            }

            _head = (_head + n) % _buffer.Length;
            _count -= n;
            return n;
        }
    }
}

/// <summary>
/// Captures the audio of one application (its whole process tree) with WASAPI process loopback
/// (ActivateAudioInterfaceAsync + VIRTUAL_AUDIO_DEVICE_PROCESS_LOOPBACK, include-target mode) and writes
/// 48 kHz stereo float samples into an <see cref="AppMixSink"/>. The app keeps playing to its own device.
/// </summary>
internal sealed class ProcessLoopbackCapture : IDisposable
{
    private const int SampleRate = 48000;
    private const int Channels = 2;
    private const int BitsPerSample = 16;
    private const int BlockAlign = Channels * BitsPerSample / 8;
    private const long BufferDuration100ns = 200000; // 20 ms

    private const uint AudclntStreamflagsLoopback = 0x00020000;
    private const uint AudclntStreamflagsEventcallback = 0x00040000;
    private const uint AudclntStreamflagsAutoconvertPcm = 0x80000000;
    private const uint AudclntBufferflagsSilent = 0x2;

    private const int ProcessLoopbackModeIncludeTargetTree = 0;

    private static readonly Guid IidAudioClient = new("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2");
    private static readonly Guid IidAudioCaptureClient = new("C8ADBD64-E71E-48a0-A4DE-185C395CD317");

    private readonly int _includeProcessId;
    private readonly AppMixSink _sink;
    private readonly Thread _thread;
    private readonly ManualResetEventSlim _started = new(false);
    private volatile bool _stopRequested;
    private volatile string? _error;
    private bool _disposed;

    public ProcessLoopbackCapture(int includeProcessId, AppMixSink sink)
    {
        _includeProcessId = includeProcessId;
        _sink = sink;
        _thread = new Thread(Run)
        {
            IsBackground = true,
            Name = $"Process loopback tap (pid {includeProcessId})",
        };
        _thread.SetApartmentState(ApartmentState.MTA);
        _thread.Start();
    }

    /// <summary>Activation error, or null while running normally.</summary>
    public string? Error => _error;

    /// <summary>Waits until activation has completed (successfully or with an error).</summary>
    public bool WaitStarted(int timeoutMilliseconds = 3000)
    {
        return _started.Wait(timeoutMilliseconds);
    }

    private void Run()
    {
        IAudioClient? client = null;
        AutoResetEvent? packetReady = null;

        try
        {
            client = ActivateProcessLoopback((uint)_includeProcessId);

            var format = AllocWaveFormat();
            try
            {
                // Shared mode + loopback + event callback + format conversion from 16-bit PCM to the engine format.
                client.Initialize(
                    0,
                    AudclntStreamflagsLoopback | AudclntStreamflagsEventcallback | AudclntStreamflagsAutoconvertPcm,
                    BufferDuration100ns,
                    0,
                    format,
                    IntPtr.Zero);
            }
            finally
            {
                Marshal.FreeHGlobal(format);
            }

            packetReady = new AutoResetEvent(false);
            client.SetEventHandle(packetReady.SafeWaitHandle.DangerousGetHandle());

            client.GetService(IidAudioCaptureClient, out var captureObject);
            var capture = (IAudioCaptureClient)captureObject;

            client.Start();
            _started.Set();

            var buffer = new byte[(SampleRate / 10) * BlockAlign];
            var floats = new float[buffer.Length / sizeof(short)];

            while (!_stopRequested)
            {
                packetReady.WaitOne(100);
                if (_stopRequested)
                {
                    break;
                }

                capture.GetNextPacketSize(out var packetFrames);
                while (packetFrames > 0)
                {
                    capture.GetBuffer(out var data, out var frames, out var flags, out _, out _);

                    var sampleCount = (int)frames * Channels;
                    if (sampleCount > 0)
                    {
                        if (floats.Length < sampleCount)
                        {
                            floats = new float[sampleCount];
                        }

                        if ((flags & AudclntBufferflagsSilent) != 0)
                        {
                            Array.Clear(floats, 0, sampleCount);
                        }
                        else
                        {
                            var bytes = sampleCount * sizeof(short);
                            if (buffer.Length < bytes)
                            {
                                buffer = new byte[bytes];
                            }

                            Marshal.Copy(data, buffer, 0, bytes);
                            for (var i = 0; i < sampleCount; i++)
                            {
                                floats[i] = BitConverter.ToInt16(buffer, i * sizeof(short)) / 32768.0f;
                            }
                        }

                        _sink.Write(floats.AsSpan(0, sampleCount));
                    }

                    capture.ReleaseBuffer(frames);
                    capture.GetNextPacketSize(out packetFrames);
                }
            }
        }
        catch (Exception ex)
        {
            _error = ex.Message;
            _started.Set();
        }
        finally
        {
            try
            {
                client?.Stop();
            }
            catch
            {
                // Stopping a closed stream throws; ignore.
            }

            packetReady?.Dispose();
        }
    }

    private static IntPtr AllocWaveFormat()
    {
        // WAVEFORMATEX, WAVE_FORMAT_PCM (16-bit, 48 kHz, stereo)
        var pointer = Marshal.AllocHGlobal(18);
        Marshal.WriteInt16(pointer, 0, 1);
        Marshal.WriteInt16(pointer, 2, Channels);
        Marshal.WriteInt32(pointer, 4, SampleRate);
        Marshal.WriteInt32(pointer, 8, SampleRate * BlockAlign);
        Marshal.WriteInt16(pointer, 12, BlockAlign);
        Marshal.WriteInt16(pointer, 14, BitsPerSample);
        Marshal.WriteInt16(pointer, 16, 0);
        return pointer;
    }

    private static IAudioClient ActivateProcessLoopback(uint includePid)
    {
        // AUDIOCLIENT_ACTIVATION_PARAMS { PROCESS_LOOPBACK, { pid, INCLUDE_TARGET_PROCESS_TREE } }
        var activationParams = Marshal.AllocHGlobal(12);
        Marshal.WriteInt32(activationParams, 0, 1); // AUDIOCLIENT_ACTIVATION_TYPE_PROCESS_LOOPBACK
        Marshal.WriteInt32(activationParams, 4, (int)includePid);
        Marshal.WriteInt32(activationParams, 8, ProcessLoopbackModeIncludeTargetTree);

        // PROPVARIANT { VT_BLOB, BLOB { cbSize, pBlobData } }
        var propVariant = Marshal.AllocHGlobal(24);
        for (var i = 0; i < 24; i++)
        {
            Marshal.WriteByte(propVariant, i, 0);
        }

        Marshal.WriteInt16(propVariant, 0, 65); // VT_BLOB
        Marshal.WriteInt32(propVariant, 8, 12);
        Marshal.WriteIntPtr(propVariant, IntPtr.Size == 8 ? 16 : 12, activationParams);

        try
        {
            var handler = new CompletionHandler();
            ActivateAudioInterfaceAsync("VAD\\Process_Loopback", IidAudioClient, propVariant, handler, out var operation);

            if (!handler.Done.Wait(5000))
            {
                throw new TimeoutException("Audio interface activation timed out.");
            }

            operation.GetActivateResult(out var activateResult, out var activated);
            if (activateResult != 0)
            {
                Marshal.ThrowExceptionForHR(activateResult);
            }

            return (IAudioClient)activated;
        }
        finally
        {
            Marshal.FreeHGlobal(propVariant);
            Marshal.FreeHGlobal(activationParams);
        }
    }

    [DllImport("Mmdevapi.dll", ExactSpelling = true, PreserveSig = false)]
    private static extern void ActivateAudioInterfaceAsync(
        [MarshalAs(UnmanagedType.LPWStr)] string deviceInterfacePath,
        [MarshalAs(UnmanagedType.LPStruct)] Guid riid,
        IntPtr activationParams,
        IActivateAudioInterfaceCompletionHandler completionHandler,
        out IActivateAudioInterfaceAsyncOperation activationOperation);

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _stopRequested = true;
        try
        {
            _thread.Join(1500);
        }
        catch
        {
            // Best-effort teardown.
        }
    }

    // Managed CCWs aggregate the free-threaded marshaler; IAgileObject declares it to COM.
    private sealed class CompletionHandler : IActivateAudioInterfaceCompletionHandler, IAgileObject
    {
        public readonly ManualResetEventSlim Done = new(false);

        public void ActivateCompleted(IActivateAudioInterfaceAsyncOperation activateOperation)
        {
            Done.Set();
        }
    }
}

[ComImport, Guid("94ea2b94-e9cc-49e0-c0ff-ee64ca8f5b90"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IAgileObject
{
}

[ComImport, Guid("41D949AB-9862-444A-80F6-C261334DA5EB"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IActivateAudioInterfaceCompletionHandler
{
    void ActivateCompleted(IActivateAudioInterfaceAsyncOperation activateOperation);
}

[ComImport, Guid("72A22D78-CDE4-431D-B8CC-843A71199B6D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IActivateAudioInterfaceAsyncOperation
{
    void GetActivateResult(out int activateResult, [MarshalAs(UnmanagedType.IUnknown)] out object activatedInterface);
}

[ComImport, Guid("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IAudioClient
{
    void Initialize(int shareMode, uint streamFlags, long hnsBufferDuration, long hnsPeriodicity, IntPtr pFormat, IntPtr audioSessionGuid);
    void GetBufferSize(out uint numBufferFrames);
    void GetStreamLatency(out long hnsLatency);
    void GetCurrentPadding(out uint numPaddingFrames);
    void IsFormatSupported(int shareMode, IntPtr pFormat, out IntPtr ppClosestMatch);
    void GetMixFormat(out IntPtr ppDeviceFormat);
    void GetDevicePeriod(out long hnsDefaultDevicePeriod, out long hnsMinimumDevicePeriod);
    void Start();
    void Stop();
    void Reset();
    void SetEventHandle(IntPtr eventHandle);
    void GetService([MarshalAs(UnmanagedType.LPStruct)] Guid riid, [MarshalAs(UnmanagedType.IUnknown)] out object ppv);
}

[ComImport, Guid("C8ADBD64-E71E-48a0-A4DE-185C395CD317"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IAudioCaptureClient
{
    void GetBuffer(out IntPtr ppData, out uint numFramesToRead, out uint pdwFlags, out ulong pu64DevicePosition, out ulong pu64QPCPosition);
    void ReleaseBuffer(uint numFramesRead);
    void GetNextPacketSize(out uint numFramesInNextPacket);
}
