using System;
using System.Runtime.InteropServices;

namespace RouteNetFx
{
    public enum HRESULT : uint
    {
        S_OK = 0x0,
        E_INVALIDARG = 0x80070057
    }

    public enum EDataFlow { eRender = 0, eCapture = 1, eAll = 2 }

    [Flags]
    public enum ERole { eConsole = 0, eMultimedia = 1, eCommunications = 2 }

    [Guid("ab3d4648-e242-459f-b02f-541c70306324")]
    [InterfaceType(ComInterfaceType.InterfaceIsIInspectable)]
    public interface IAudioPolicyConfigFactoryVariantFor21H2
    {
        int __incomplete__add_CtxVolumeChange();
        int __incomplete__remove_CtxVolumeChanged();
        int __incomplete__add_RingerVibrateStateChanged();
        int __incomplete__remove_RingerVibrateStateChange();
        int __incomplete__SetVolumeGroupGainForId();
        int __incomplete__GetVolumeGroupGainForId();
        int __incomplete__GetActiveVolumeGroupForEndpointId();
        int __incomplete__GetVolumeGroupsForEndpoint();
        int __incomplete__GetCurrentVolumeContext();
        int __incomplete__SetVolumeGroupMuteForId();
        int __incomplete__GetVolumeGroupMuteForId();
        int __incomplete__SetRingerVibrateState();
        int __incomplete__GetRingerVibrateState();
        int __incomplete__SetPreferredChatApplication();
        int __incomplete__ResetPreferredChatApplication();
        int __incomplete__GetPreferredChatApplication();
        int __incomplete__GetCurrentChatApplications();
        int __incomplete__add_ChatContextChanged();
        int __incomplete__remove_ChatContextChanged();
        [PreserveSig]
        HRESULT SetPersistedDefaultAudioEndpoint(uint processId, EDataFlow flow, ERole role, IntPtr deviceId);
        [PreserveSig]
        HRESULT GetPersistedDefaultAudioEndpoint(uint processId, EDataFlow flow, ERole role, [Out, MarshalAs(UnmanagedType.HString)] out string deviceId);
        [PreserveSig]
        HRESULT ClearAllPersistedApplicationDefaultEndpoints();
    }

    static class Combase
    {
        [DllImport("combase.dll", PreserveSig = false)]
        public static extern void RoGetActivationFactory(
            [MarshalAs(UnmanagedType.HString)] string activatableClassId,
            [In] ref Guid iid,
            [Out, MarshalAs(UnmanagedType.IInspectable)] out Object factory);

        [DllImport("combase.dll", PreserveSig = false)]
        public static extern void WindowsCreateString(
            [MarshalAs(UnmanagedType.LPWStr)] string src,
            uint length,
            [Out] out IntPtr hstring);
    }

    class Program
    {
        static int Main(string[] args)
        {
            try
            {
                var iid = typeof(IAudioPolicyConfigFactoryVariantFor21H2).GUID;
                object factory;
                Combase.RoGetActivationFactory("Windows.Media.Internal.AudioPolicyConfig", ref iid, out factory);
                var f = (IAudioPolicyConfigFactoryVariantFor21H2)factory;

                IntPtr hs = IntPtr.Zero;
                string endpointId = args.Length > 0 ? args[0] : "<default>";
                if (endpointId != "<default>")
                {
                    string path = @"\\?\SWD#MMDEVAPI#" + endpointId + "#{e6327cad-dcec-4949-ae8a-991e976a79d2}";
                    Combase.WindowsCreateString(path, (uint)path.Length, out hs);
                }

                uint pid = (uint)System.Diagnostics.Process.GetCurrentProcess().Id;
                HRESULT hr1 = f.SetPersistedDefaultAudioEndpoint(pid, EDataFlow.eRender, ERole.eConsole, hs);
                HRESULT hr2 = f.SetPersistedDefaultAudioEndpoint(pid, EDataFlow.eRender, ERole.eMultimedia, hs);
                Console.WriteLine("console=0x" + ((uint)hr1).ToString("X8") + " multimedia=0x" + ((uint)hr2).ToString("X8"));
                return 0;
            }
            catch (Exception ex)
            {
                Console.WriteLine("EX: " + ex);
                return 1;
            }
        }
    }
}
