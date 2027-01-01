using System.Reflection;
using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace EasyEffectsWin;

// Minimal COM declarations for the IAudioClient3 / IAudioRenderClient methods used by LowLatencyWasapiOut.
// IAudioClient3 extends IAudioClient2 extends IAudioClient, so the base methods are redeclared in vtable order.

[ComImport, Guid("7ED4EE07-8E67-4CD4-8C1A-2B7A5987AD42"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IAudioClient3Interop
{
    [PreserveSig] int Initialize(int shareMode, uint streamFlags, long hnsBufferDuration, long hnsPeriodicity, IntPtr pFormat, ref Guid sessionGuid);
    [PreserveSig] int GetBufferSize(out uint bufferSize);
    [PreserveSig] int GetStreamLatency(out long latency);
    [PreserveSig] int GetCurrentPadding(out int currentPadding);
    [PreserveSig] int IsFormatSupported(int shareMode, IntPtr pFormat, out IntPtr closestMatchFormat);
    [PreserveSig] int GetMixFormat(out IntPtr deviceFormat);
    [PreserveSig] int GetDevicePeriod(out long defaultDevicePeriod, out long minimumDevicePeriod);
    [PreserveSig] int Start();
    [PreserveSig] int Stop();
    [PreserveSig] int Reset();
    [PreserveSig] int SetEventHandle(IntPtr eventHandle);
    [PreserveSig] int GetService(ref Guid interfaceId, out IntPtr service);
    [PreserveSig] int IsOffloadCapable(int category, out int offloadCapable);
    [PreserveSig] int SetClientProperties(IntPtr properties);
    [PreserveSig] int GetBufferSizeLimits(IntPtr format, [MarshalAs(UnmanagedType.Bool)] bool eventDriven, out long minBufferDuration, out long maxBufferDuration);
    [PreserveSig] int GetSharedModeEnginePeriod(IntPtr format, out uint defaultPeriodInFrames, out uint fundamentalPeriodInFrames, out uint minPeriodInFrames, out uint maxPeriodInFrames);
    [PreserveSig] int GetCurrentSharedModeEnginePeriod(out IntPtr format, out uint currentPeriodInFrames);
    [PreserveSig] int InitializeSharedAudioStream(uint streamFlags, uint periodInFrames, IntPtr format, ref Guid sessionGuid);
}

[ComImport, Guid("F294ACFC-3146-4483-A7BF-ADDCA7C260E2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IAudioRenderClientInterop
{
    [PreserveSig] int GetBuffer(uint numFramesRequested, out IntPtr buffer);
    [PreserveSig] int ReleaseBuffer(uint numFramesWritten, uint flags);
}

/// <summary>
/// Event-driven WASAPI shared-mode output using IAudioClient3 low-latency shared streams.
///
/// On endpoints whose driver supports it (VB-Audio Virtual Cable reports a 128-frame / 2.67 ms minimum shared
/// period instead of the default 10 ms), this renders in 2.67 ms periods instead of 10 ms, cutting the output
/// engine's contribution to mic latency by ~7 ms. It also uses AUDCLNT_STREAMFLAGS_EVENTCALLBACK so the render
/// thread sleeps on the audio engine's event instead of polling with sleeps. MMCSS "Pro Audio" priority keeps the
/// small periods glitch-free.
///
/// The constructor probes the endpoint and throws when low-latency shared mode is not offered; the caller then
/// falls back to NAudio's event-driven WasapiOut. The IAudioClient3 interface is obtained from the RCW that
/// NAudio's AudioClient wrapper already holds (NAudio 2.2.1 does not expose IAudioClient3 publicly).
/// </summary>
internal sealed class LowLatencyWasapiOut : IWavePlayer
{
    private const uint AudclntStreamFlagsEventCallback = 0x00040000;
    private static readonly Guid IidIAudioRenderClient = new("F294ACFC-3146-4483-A7BF-ADDCA7C260E2");
    private static readonly FieldInfo? AudioClientInterfaceField =
        typeof(AudioClient).GetField("audioClientInterface", BindingFlags.NonPublic | BindingFlags.Instance);
    private static readonly byte[] ZeroBytes = new byte[4096];

    private readonly SynchronizationContext? _syncContext;
    private readonly EventWaitHandle _stopEvent = new(false, EventResetMode.ManualReset);
    private IAudioClient3Interop? _client;
    private IAudioRenderClientInterop? _renderClient;
    private EventWaitHandle? _frameEvent;
    private IWaveProvider? _source;
    private Thread? _thread;
    private byte[] _readBuffer = [];
    private int _bytesPerFrame;
    private int _enginePeriodFrames;
    private uint _bufferFrames;
    private bool _initialized;
    private bool _disposed;
    private volatile PlaybackState _state = PlaybackState.Stopped;

    public event EventHandler<StoppedEventArgs>? PlaybackStopped;

    public LowLatencyWasapiOut(MMDevice device)
    {
        _syncContext = SynchronizationContext.Current;

        var audioClient = device.AudioClient; // the wrapper owns the underlying IAudioClient RCW
        var rcw = AudioClientInterfaceField?.GetValue(audioClient);
        if (rcw is not IAudioClient3Interop client)
        {
            throw new NotSupportedException("IAudioClient3 is not available on this audio endpoint.");
        }

        _client = client;

        var sampleRate = audioClient.MixFormat.SampleRate;
        var channels = audioClient.MixFormat.Channels;
        var formatPtr = AllocFloatFormat(sampleRate, channels);
        try
        {
            var hr = client.GetSharedModeEnginePeriod(formatPtr, out var defaultPeriod, out _, out var minPeriod, out _);
            if (hr != 0)
            {
                throw new COMException($"GetSharedModeEnginePeriod failed (0x{hr:X8}).", hr);
            }

            if (minPeriod == 0 || minPeriod >= defaultPeriod)
            {
                throw new NotSupportedException(
                    $"Endpoint does not offer a low-latency shared period (min {minPeriod} frames, default {defaultPeriod} frames).");
            }

            _enginePeriodFrames = (int)minPeriod;
        }
        finally
        {
            Marshal.FreeHGlobal(formatPtr);
        }
    }

    /// <summary>Engine period in frames (e.g. 128 = 2.67 ms at 48 kHz).</summary>
    public int EnginePeriodFrames => _enginePeriodFrames;

    public double EnginePeriodMs => _enginePeriodFrames * 1000.0 / (WaveFormat?.SampleRate ?? 48000);

    public uint BufferFrames => _bufferFrames;

    public WaveFormat WaveFormat { get; private set; } = null!;

    public WaveFormat OutputWaveFormat => WaveFormat;

    public PlaybackState PlaybackState => _state;

    public float Volume
    {
        get => 1.0f;
        set { }
    }

    public void Init(IWaveProvider waveProvider)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (_initialized)
        {
            throw new InvalidOperationException("Init has already been called.");
        }

        var format = waveProvider.WaveFormat;
        if (format.Encoding != WaveFormatEncoding.IeeeFloat || format.BitsPerSample != 32 ||
            format.Channels != 2 || format.SampleRate != 48000)
        {
            throw new NotSupportedException($"Low-latency renderer requires 48 kHz stereo 32-bit float (got {format}).");
        }

        _source = waveProvider;
        WaveFormat = format;
        _bytesPerFrame = format.Channels * sizeof(float);

        var formatPtr = AllocFloatFormat(format.SampleRate, format.Channels);
        try
        {
            _frameEvent = new EventWaitHandle(false, EventResetMode.AutoReset);
            var sessionGuid = Guid.Empty;
            var hr = _client!.InitializeSharedAudioStream(
                AudclntStreamFlagsEventCallback, (uint)_enginePeriodFrames, formatPtr, ref sessionGuid);
            if (hr != 0)
            {
                throw new COMException($"InitializeSharedAudioStream failed (0x{hr:X8}).", hr);
            }
        }
        finally
        {
            Marshal.FreeHGlobal(formatPtr);
        }

        try
        {
            var hr = _client!.SetEventHandle(_frameEvent.SafeWaitHandle.DangerousGetHandle());
            ThrowIfFailed(hr, "SetEventHandle");

            hr = _client.GetBufferSize(out var bufferFrames);
            ThrowIfFailed(hr, "GetBufferSize");
            _bufferFrames = bufferFrames;

            var iid = IidIAudioRenderClient;
            hr = _client.GetService(ref iid, out var renderClientPtr);
            ThrowIfFailed(hr, "GetService(IAudioRenderClient)");

            try
            {
                _renderClient = (IAudioRenderClientInterop)Marshal.GetObjectForIUnknown(renderClientPtr);
            }
            finally
            {
                Marshal.Release(renderClientPtr);
            }

            _readBuffer = new byte[_bufferFrames * _bytesPerFrame];
            _initialized = true;
        }
        catch
        {
            // Release the partially initialized stream so a fallback WasapiOut can re-initialize the client.
            try { _client?.Stop(); } catch { }
            try { _client?.Reset(); } catch { }
            CleanupStream();
            throw;
        }
    }

    public void Play()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!_initialized)
        {
            throw new InvalidOperationException("Init must be called before Play.");
        }

        if (_state == PlaybackState.Playing)
        {
            return;
        }

        if (_state == PlaybackState.Paused)
        {
            _state = PlaybackState.Playing;
            return;
        }

        _stopEvent.Reset();
        _state = PlaybackState.Playing;
        _thread = new Thread(PlayThread)
        {
            IsBackground = true,
            Name = "Easy Audio low-latency render",
        };
        _thread.Start();
    }

    public void Pause()
    {
        if (_state == PlaybackState.Playing)
        {
            _state = PlaybackState.Paused;
        }
    }

    public void Stop()
    {
        _state = PlaybackState.Stopped;
        try { _stopEvent.Set(); } catch (ObjectDisposedException) { }

        var thread = _thread;
        if (thread != null && thread != Thread.CurrentThread)
        {
            try { thread.Join(2000); } catch { }
            _thread = null;
        }
    }

    private void PlayThread()
    {
        Exception? error = null;
        uint mmcssTaskIndex = 0;
        var mmcssHandle = IntPtr.Zero;

        try
        {
            mmcssHandle = AvSetMmThreadCharacteristicsW("Pro Audio", ref mmcssTaskIndex);

            var client = _client ?? throw new InvalidOperationException("Audio client is not initialized.");
            var render = _renderClient ?? throw new InvalidOperationException("Render client is not initialized.");

            // Prefill the endpoint buffer so the audio engine starts immediately.
            var hr = client.GetCurrentPadding(out var padding);
            ThrowIfFailed(hr, "GetCurrentPadding");
            var prefill = _bufferFrames > (uint)padding ? _bufferFrames - (uint)padding : 0;
            if (prefill > 0)
            {
                WriteFrames(render, prefill);
            }

            hr = client.Start();
            ThrowIfFailed(hr, "Start");

            // One wait handle per event keeps the render thread asleep between periods (no polling sleeps).
            var handles = new WaitHandle[] { _frameEvent!, _stopEvent };
            while (_state == PlaybackState.Playing)
            {
                var signaled = WaitHandle.WaitAny(handles, 100);
                if (signaled == 1 || _state == PlaybackState.Stopped)
                {
                    break;
                }

                if (_state != PlaybackState.Playing)
                {
                    continue;
                }

                hr = client.GetCurrentPadding(out padding);
                ThrowIfFailed(hr, "GetCurrentPadding");
                var available = _bufferFrames > (uint)padding ? _bufferFrames - (uint)padding : 0;
                if (available > 0)
                {
                    WriteFrames(render, available);
                }
            }
        }
        catch (Exception ex)
        {
            error = ex;
        }
        finally
        {
            try { _client?.Stop(); } catch { }
            try { _client?.Reset(); } catch { }

            if (mmcssHandle != IntPtr.Zero)
            {
                try { AvRevertMmThreadCharacteristics(mmcssHandle); } catch { }
            }

            _state = PlaybackState.Stopped;
            RaisePlaybackStopped(error);
        }
    }

    private void WriteFrames(IAudioRenderClientInterop render, uint frames)
    {
        var bytes = (int)frames * _bytesPerFrame;
        if (_readBuffer.Length < bytes)
        {
            _readBuffer = new byte[bytes];
        }

        var read = _source!.Read(_readBuffer, 0, bytes);
        var hr = render.GetBuffer(frames, out var buffer);
        ThrowIfFailed(hr, "IAudioRenderClient.GetBuffer");

        var copy = Math.Min(read, bytes);
        if (copy > 0)
        {
            Marshal.Copy(_readBuffer, 0, buffer, copy);
        }

        if (copy < bytes)
        {
            // Provider returned less than requested (should not happen; it zero-fills). Zero the remainder
            // instead of leaving stale native buffer contents.
            var offset = copy;
            while (offset < bytes)
            {
                var chunk = Math.Min(ZeroBytes.Length, bytes - offset);
                Marshal.Copy(ZeroBytes, 0, IntPtr.Add(buffer, offset), chunk);
                offset += chunk;
            }
        }

        hr = render.ReleaseBuffer(frames, 0);
        ThrowIfFailed(hr, "IAudioRenderClient.ReleaseBuffer");
    }

    private void RaisePlaybackStopped(Exception? error)
    {
        var handler = PlaybackStopped;
        if (handler == null)
        {
            return;
        }

        if (_syncContext != null)
        {
            _syncContext.Post(_ => handler(this, new StoppedEventArgs(error)), null);
        }
        else
        {
            handler(this, new StoppedEventArgs(error));
        }
    }

    private void CleanupStream()
    {
        if (_renderClient != null)
        {
            try { Marshal.FinalReleaseComObject(_renderClient); } catch { }
            _renderClient = null;
        }

        if (_frameEvent != null)
        {
            try { _frameEvent.Dispose(); } catch { }
            _frameEvent = null;
        }

        _initialized = false;
    }

    private static IntPtr AllocFloatFormat(int sampleRate, int channels)
    {
        var format = new WaveFormatEx
        {
            FormatTag = 3, // WAVE_FORMAT_IEEE_FLOAT
            Channels = (ushort)channels,
            SamplesPerSec = (uint)sampleRate,
            AvgBytesPerSec = (uint)(sampleRate * channels * sizeof(float)),
            BlockAlign = (ushort)(channels * sizeof(float)),
            BitsPerSample = 32,
            ExtraSize = 0,
        };

        var ptr = Marshal.AllocHGlobal(Marshal.SizeOf<WaveFormatEx>());
        Marshal.StructureToPtr(format, ptr, false);
        return ptr;
    }

    private static void ThrowIfFailed(int hr, string what)
    {
        if (hr != 0)
        {
            throw new COMException($"{what} failed (0x{hr:X8}).", hr);
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        Stop();

        if (_initialized)
        {
            try { _client?.Stop(); } catch { }
            try { _client?.Reset(); } catch { }
        }

        CleanupStream();
        try { _stopEvent.Dispose(); } catch { }
        _client = null;
        _source = null;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct WaveFormatEx
    {
        public ushort FormatTag;
        public ushort Channels;
        public uint SamplesPerSec;
        public uint AvgBytesPerSec;
        public ushort BlockAlign;
        public ushort BitsPerSample;
        public ushort ExtraSize;
    }

    [DllImport("avrt.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr AvSetMmThreadCharacteristicsW(string taskName, ref uint taskIndex);

    [DllImport("avrt.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AvRevertMmThreadCharacteristics(IntPtr avrtHandle);
}
