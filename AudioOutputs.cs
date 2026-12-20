using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;

namespace HyperXAudioSwitch
{
    /// <summary>A playback device that is active now.</summary>
    internal sealed class AudioOutput
    {
        private const int SpeakersFormFactor = 1;

        public string Id;
        public string Name;
        public string Hardware;
        public int FormFactor;

        public bool IsHeadset => HeadsetLink.IsDongle(Hardware);

        /// <summary>A software device, such as the ones Steam and Oculus install.</summary>
        public bool IsVirtual => Hardware.IndexOf(@"ROOT\", StringComparison.OrdinalIgnoreCase) >= 0;

        /// <summary>Real speakers, as opposed to a monitor or a digital output.</summary>
        public bool IsPhysicalSpeakers => FormFactor == SpeakersFormFactor && !IsHeadset && !IsVirtual;
    }

    /// <summary>Lists playback devices and reads or changes the Windows default ones.</summary>
    internal static class AudioOutputs
    {
        /// <summary>Windows keeps a separate default for each: console, multimedia, communications.</summary>
        public static readonly int[] Roles = { 0, 1, 2 };

        private const int Render = 0;
        private const int ActiveDevices = 1;

        private static PropertyKey friendlyName = new PropertyKey("a45c254e-df1c-4efd-8020-67d146a850e0", 14);
        private static PropertyKey hardwarePath = new PropertyKey("b3f8fa53-0004-438e-9003-51a46e139bfc", 2);
        private static PropertyKey formFactor = new PropertyKey("1da5d803-d492-4edd-8c23-e0c0ffee7f0e", 0);

        public static List<AudioOutput> List()
        {
            var outputs = new List<AudioOutput>();
            IMMDeviceCollection devices = Enumerator().EnumAudioEndpoints(Render, ActiveDevices);
            for (int i = 0; i < devices.GetCount(); i++)
            {
                IMMDevice device = devices.Item(i);
                IPropertyStore properties = device.OpenPropertyStore(0);
                outputs.Add(new AudioOutput
                {
                    Id = device.GetId(),
                    Name = Read(properties, ref friendlyName) as string ?? "(unnamed)",
                    Hardware = Read(properties, ref hardwarePath) as string ?? "",
                    FormFactor = Read(properties, ref formFactor) as int? ?? -1,
                });
            }
            return outputs;
        }

        /// <summary>The id of the default playback device for a role, or null when there is none.</summary>
        public static string GetDefault(int role) =>
            Enumerator().GetDefaultAudioEndpoint(Render, role, out IMMDevice device) == 0 ? device.GetId() : null;

        public static void SetDefault(string id, int role)
        {
            ((IPolicyConfig)new PolicyConfigClient()).SetDefaultEndpoint(id, role);
            string now = GetDefault(role);
            if (now != id)
                throw new InvalidOperationException("Windows accepted the change but still reports " + (now ?? "no device") + " for role " + role);
        }

        /// <summary>
        /// The chosen speakers when they are active, else the PC's own speakers, else any real output but the headset,
        /// else a virtual one.
        /// </summary>
        public static AudioOutput PickSpeakers(List<AudioOutput> outputs, string chosenId) =>
            outputs.FirstOrDefault(o => o.Id == chosenId && !o.IsHeadset)
            ?? outputs.FirstOrDefault(o => o.IsPhysicalSpeakers)
            ?? outputs.FirstOrDefault(o => !o.IsHeadset && !o.IsVirtual)
            ?? outputs.FirstOrDefault(o => !o.IsHeadset);

        private static IMMDeviceEnumerator Enumerator() => (IMMDeviceEnumerator)new MMDeviceEnumerator();

        private static object Read(IPropertyStore properties, ref PropertyKey key)
        {
            properties.GetValue(ref key, out PropVariant value);
            try
            {
                switch (value.Type)
                {
                    case 19: return (int)value.Pointer;                       // VT_UI4
                    case 31: return Marshal.PtrToStringUni(value.Pointer);    // VT_LPWSTR
                    default: return null;
                }
            }
            finally
            {
                PropVariantClear(ref value);
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct PropertyKey
        {
            public Guid Format;
            public int Id;

            public PropertyKey(string format, int id)
            {
                Format = new Guid(format);
                Id = id;
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct PropVariant
        {
            public ushort Type;
            public ushort Reserved1, Reserved2, Reserved3;
            public IntPtr Pointer;
            public IntPtr Extra;
        }

        [DllImport("ole32.dll")]
        private static extern int PropVariantClear(ref PropVariant value);

        [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
        private class MMDeviceEnumerator { }

        [ComImport, Guid("870AF99C-171D-4F9E-AF0D-E63DF40C2BC9")]
        private class PolicyConfigClient { }

        [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IMMDeviceEnumerator
        {
            IMMDeviceCollection EnumAudioEndpoints(int flow, int stateMask);
            [PreserveSig] int GetDefaultAudioEndpoint(int flow, int role, out IMMDevice device);
        }

        [ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IMMDeviceCollection
        {
            int GetCount();
            IMMDevice Item(int index);
        }

        [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IMMDevice
        {
            void Activate(ref Guid iid, int context, IntPtr parameters, [MarshalAs(UnmanagedType.IUnknown)] out object result);
            IPropertyStore OpenPropertyStore(int access);
            [return: MarshalAs(UnmanagedType.LPWStr)] string GetId();
        }

        [ComImport, Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IPropertyStore
        {
            int GetCount();
            PropertyKey GetAt(int index);
            void GetValue(ref PropertyKey key, out PropVariant value);
        }

        /// <summary>What the Windows Sound settings use to set a default device. Only SetDefaultEndpoint is called.</summary>
        [ComImport, Guid("F8679F50-850A-41CF-9C72-430F290290C8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IPolicyConfig
        {
            void GetMixFormat();
            void GetDeviceFormat();
            void ResetDeviceFormat();
            void SetDeviceFormat();
            void GetProcessingPeriod();
            void SetProcessingPeriod();
            void GetShareMode();
            void SetShareMode();
            void GetPropertyValue();
            void SetPropertyValue();
            void SetDefaultEndpoint([MarshalAs(UnmanagedType.LPWStr)] string id, int role);
        }
    }
}
