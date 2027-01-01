using System.Runtime.InteropServices;

namespace EasyEffectsWin;

/// <summary>
/// Per-application playback device routing through the Windows audio policy configuration service
/// ("Windows.Media.Internal.AudioPolicyConfig", Windows 11 interface variant, same mechanism used by
/// Windows' own Volume Mixer and EarTrumpet).
///
/// The factory is an IInspectable-derived COM object. The .NET runtime's built-in COM interop cannot marshal
/// InterfaceIsIInspectable, so the SetPersistedDefaultAudioEndpoint method is invoked directly through its
/// vtable slot (IInspectable's 6 slots + 19 preceding interface methods = slot 25).
/// </summary>
internal static class AppRouting
{
    private const string MmdevapiToken = @"\\?\SWD#MMDEVAPI#";
    private const string RenderInterfaceToken = "#{e6327cad-dcec-4949-ae8a-991e976a79d2}";

    private const int SetPersistedDefaultAudioEndpointSlot = 25;

    [DllImport("combase.dll", CharSet = CharSet.Unicode, PreserveSig = true)]
    private static extern int WindowsCreateString(
        [MarshalAs(UnmanagedType.LPWStr)] string sourceString,
        uint length,
        out IntPtr hstring);

    [DllImport("combase.dll", PreserveSig = true)]
    private static extern int WindowsDeleteString(IntPtr hstring);

    [DllImport("combase.dll", PreserveSig = true)]
    private static extern int RoGetActivationFactory(
        IntPtr activatableClassId,
        ref Guid iid,
        out IntPtr factory);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int SetPersistedDefaultAudioEndpointFn(
        IntPtr factory,
        uint processId,
        int flow,
        int role,
        IntPtr deviceId);

    private static readonly object Gate = new();
    private static IntPtr _factoryPointer;
    private static SetPersistedDefaultAudioEndpointFn? _setPersisted;

    private static SetPersistedDefaultAudioEndpointFn GetSetMethod()
    {
        lock (Gate)
        {
            if (_setPersisted != null)
            {
                return _setPersisted;
            }

            const string className = "Windows.Media.Internal.AudioPolicyConfig";
            var hr = WindowsCreateString(className, (uint)className.Length, out var classHString);
            if (hr != 0)
            {
                throw new InvalidOperationException($"WindowsCreateString failed (0x{hr:X8}).");
            }

            try
            {
                // Interface variants: Windows 11 (21H2+) first, then the downlevel (Windows 10) interface.
                string[] iids =
                {
                    "ab3d4648-e242-459f-b02f-541c70306324",
                    "2a59116d-6c4f-45e0-a74f-707e3fef9258",
                };

                var lastHr = 0;
                foreach (var guidText in iids)
                {
                    var iid = new Guid(guidText);
                    hr = RoGetActivationFactory(classHString, ref iid, out _factoryPointer);
                    lastHr = hr;

                    if (hr == 0 && _factoryPointer != IntPtr.Zero)
                    {
                        // Keep the factory pointer alive for the lifetime of the process (released by COM at exit).
                        var vtable = Marshal.ReadIntPtr(_factoryPointer);
                        var slot = Marshal.ReadIntPtr(vtable, SetPersistedDefaultAudioEndpointSlot * IntPtr.Size);
                        _setPersisted = Marshal.GetDelegateForFunctionPointer<SetPersistedDefaultAudioEndpointFn>(slot);
                        return _setPersisted;
                    }
                }

                _factoryPointer = IntPtr.Zero;
                throw new InvalidOperationException($"RoGetActivationFactory failed (0x{lastHr:X8}).");
            }
            finally
            {
                WindowsDeleteString(classHString);
            }
        }
    }

    /// <summary>
    /// Routes the given process (all of its audio sessions) to the specified render endpoint.
    /// Returns null on success or a readable error message on failure.
    /// </summary>
    public static string? SetOutputDevice(int processId, string endpointId)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(endpointId))
            {
                return "The target device has no endpoint id.";
            }

            var setPersisted = GetSetMethod();
            var hstring = IntPtr.Zero;

            if (!string.Equals(endpointId, "<default>", StringComparison.Ordinal))
            {
                var devicePath = MmdevapiToken + endpointId + RenderInterfaceToken;
                var hr = WindowsCreateString(devicePath, (uint)devicePath.Length, out hstring);
                if (hr != 0)
                {
                    return $"WindowsCreateString failed (0x{hr:X8}).";
                }
            }

            try
            {
                // EDataFlow.eRender = 0; ERole.eConsole = 0, ERole.eMultimedia = 1.
                var hrConsole = setPersisted(_factoryPointer, (uint)processId, 0, 0, hstring);
                var hrMultimedia = setPersisted(_factoryPointer, (uint)processId, 0, 1, hstring);

                if (hrConsole != 0)
                {
                    return $"Routing failed (0x{hrConsole:X8}).";
                }

                if (hrMultimedia != 0)
                {
                    return $"Routing failed (0x{hrMultimedia:X8}).";
                }

                return null;
            }
            finally
            {
                if (hstring != IntPtr.Zero)
                {
                    WindowsDeleteString(hstring);
                }
            }
        }
        catch (Exception ex)
        {
            return ex.Message;
        }
    }

    /// <summary>Makes the given render endpoint the system default playback device for all three audio roles.</summary>
    public static string? SetSystemDefaultOutputDevice(string endpointId)
    {
        try
        {
            var client = (IPolicyConfigWin7)new PolicyConfigClient();
            client.SetDefaultEndpoint(endpointId, 0); // eConsole
            client.SetDefaultEndpoint(endpointId, 1); // eMultimedia
            client.SetDefaultEndpoint(endpointId, 2); // eCommunications
            return null;
        }
        catch (Exception ex)
        {
            return ex.Message;
        }
    }

    /// <summary>Clears the persisted per-app endpoint override so the app follows the system default again.</summary>
    public static string? ResetOutputDevice(int processId)
    {
        try
        {
            var setPersisted = GetSetMethod();
            var hrConsole = setPersisted(_factoryPointer, (uint)processId, 0, 0, IntPtr.Zero);
            var hrMultimedia = setPersisted(_factoryPointer, (uint)processId, 0, 1, IntPtr.Zero);
            if (hrConsole != 0 && hrMultimedia != 0)
            {
                return $"Reset failed (0x{hrConsole:X8}).";
            }

            return null;
        }
        catch (Exception ex)
        {
            return ex.Message;
        }
    }

    [ComImport]
    [Guid("870AF99C-171D-4F9E-AF0D-E63DF40C2BC9")]
    private class PolicyConfigClient
    {
    }

    [ComImport]
    [Guid("F8679F50-850A-41CF-9C72-430F290290C8")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPolicyConfigWin7
    {
        void Unused1();
        void Unused2();
        void Unused3();
        void Unused4();
        void Unused5();
        void Unused6();
        void Unused7();
        void Unused8();
        void GetPropertyValue(IntPtr deviceId, IntPtr propertyKey, IntPtr propVariant);
        void SetPropertyValue(IntPtr deviceId, IntPtr propertyKey, IntPtr propVariant);
        void SetDefaultEndpoint([MarshalAs(UnmanagedType.LPWStr)] string deviceId, int role);
        void SetEndpointVisibility([MarshalAs(UnmanagedType.LPWStr)] string deviceId, short visible);
    }
}
