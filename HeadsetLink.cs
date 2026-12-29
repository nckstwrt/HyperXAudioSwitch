using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

namespace HyperXAudioSwitch
{
    /// <summary>
    /// The command channel of the HyperX Cloud III S Wireless dongle (USB 03F0:02CC or 03F0:06BE): the only HID
    /// collection of the dongle that takes and sends 64-byte reports.
    ///
    ///   ask      0C 02 03 01 00 02          "is a headset linked?"
    ///   answer   0C 02 03 01 00 02 nn       nn = 02 headset on, 00 headset off
    ///   notice   0D .. .. .. 0C nn          sent by the dongle itself on a change: nn = 01 on, 00 off
    ///
    /// The dongle answers this question itself, so asking sends nothing over the air to the headset.
    ///
    /// The headset's auto power-off delay, in seconds (big-endian), which only the headset itself answers:
    ///
    ///   ask      0C 02 03 01 00 4B
    ///   answer   0C 02 03 01 00 4B hh ll
    ///   set      0C 02 03 00 00 4A hh ll    7AC0 is what HyperX's NGENUITY sends for "never"
    /// </summary>
    internal sealed class HeadsetLink : IDisposable
    {
        private static readonly string[] usbIds = { "VID_03F0&PID_02CC", "VID_03F0&PID_06BE" };

        private const int ReportSize = 64;
        private const byte AnswerReport = 0x0C;
        private const byte NoticeReport = 0x0D;
        private const byte ReadAccess = 0x01;
        private const byte WriteAccess = 0x00;
        private const byte LinkQuestion = 0x02;
        private const byte LinkNotice = 0x0C;
        private const byte AutoOffQuestion = 0x4B;
        private const byte AutoOffSetting = 0x4A;

        /// <summary>What HyperX's own app sends for "never".</summary>
        public const int AutoOffNever = 0x7AC0;

        private readonly FileStream stream;
        private readonly byte[] buffer = new byte[ReportSize];
        private Task<int> pending;

        private HeadsetLink(SafeFileHandle handle)
        {
            // Buffer size 1 = no buffering. With room for a whole report, FileStream would hold a question back
            // until the next one is written.
            stream = new FileStream(handle, FileAccess.ReadWrite, 1, true);
            pending = stream.ReadAsync(buffer, 0, ReportSize);
        }

        /// <summary>Signalled when <see cref="Take"/> has a report to return.</summary>
        public WaitHandle Readable => ((IAsyncResult)pending).AsyncWaitHandle;

        /// <summary>Whether a Windows device path belongs to the dongle.</summary>
        public static bool IsDongle(string devicePath) =>
            usbIds.Any(id => devicePath.IndexOf(id, StringComparison.OrdinalIgnoreCase) >= 0);

        /// <summary>Opens the dongle, or returns null when it is not plugged in.</summary>
        public static HeadsetLink TryOpen()
        {
            foreach (string path in HidPaths())
            {
                if (!IsDongle(path))
                    continue;
                using (SafeFileHandle query = CreateFile(path, 0, ShareReadWrite, IntPtr.Zero, OpenExisting, 0, IntPtr.Zero))
                {
                    if (query.IsInvalid || !IsCommandChannel(query))
                        continue;
                }
                SafeFileHandle handle = CreateFile(path, GenericReadWrite, ShareReadWrite, IntPtr.Zero, OpenExisting, FlagOverlapped, IntPtr.Zero);
                if (handle.IsInvalid)
                    throw new IOException("Cannot open the dongle: " + new Win32Exception().Message);
                return new HeadsetLink(handle);
            }
            return null;
        }

        /// <summary>Asks whether a headset is linked. The answer arrives through <see cref="Take"/>.</summary>
        public void Ask() => Send(Request(ReadAccess, LinkQuestion));

        /// <summary>Asks the headset for its auto power-off delay. The answer arrives through <see cref="Take"/>.</summary>
        public void AskAutoOff() => Send(Request(ReadAccess, AutoOffQuestion));

        /// <summary>Sets the headset's auto power-off delay, in seconds.</summary>
        public void SetAutoOff(int seconds) => Send(AutoOffRequest(seconds));

        public static byte[] AutoOffRequest(int seconds) => Request(WriteAccess, AutoOffSetting, (byte)(seconds >> 8), (byte)seconds);

        public static byte[] Request(byte access, byte opcode, params byte[] values)
        {
            var report = new byte[ReportSize];
            report[0] = AnswerReport;
            report[1] = 0x02;
            report[2] = 0x03;
            report[3] = access;
            report[5] = opcode;
            values.CopyTo(report, 6);
            return report;
        }

        private void Send(byte[] report)
        {
            if (!stream.WriteAsync(report, 0, report.Length).Wait(2000))
                throw new IOException("The dongle did not accept a request");
        }

        /// <summary>Returns the report that arrived and starts waiting for the next one.</summary>
        public byte[] Take()
        {
            int length = pending.GetAwaiter().GetResult();
            var report = new byte[ReportSize];
            Array.Copy(buffer, report, length);
            pending = stream.ReadAsync(buffer, 0, ReportSize);
            return report;
        }

        public static bool IsNotice(byte[] report) => report[0] == NoticeReport;

        /// <summary>The headset's auto power-off delay in seconds, or null when the report is about something else.</summary>
        public static int? ReadAutoOff(byte[] report) =>
            report[0] == AnswerReport && report[3] == ReadAccess && report[5] == AutoOffQuestion ? (report[6] << 8) | report[7] : (int?)null;

        public static string DescribeAutoOff(int seconds) =>
            seconds == AutoOffNever ? "never"
            : seconds % 3600 == 0 ? Count(seconds / 3600, "hour")
            : seconds % 60 == 0 ? Count(seconds / 60, "minute")
            : Count(seconds, "second");

        private static string Count(int number, string unit) => number + " " + unit + (number == 1 ? "" : "s");

        /// <summary>True = headset on, false = headset off, null = the report is about something else.</summary>
        public static bool? ReadLinkState(byte[] report)
        {
            if (report[0] == AnswerReport && report[3] == ReadAccess && report[5] == LinkQuestion)
                return report[6] == 0x02;
            if (report[0] == NoticeReport && report[4] == LinkNotice)
                return report[5] == 0x01;
            return null;
        }

        public void Dispose() => stream.Dispose();

        private static bool IsCommandChannel(SafeFileHandle handle)
        {
            if (!HidD_GetPreparsedData(handle, out IntPtr data))
                return false;
            try
            {
                var caps = new ushort[32]; // HIDP_CAPS: usage, usage page, input size, output size, 28 more fields
                HidP_GetCaps(data, caps);
                return caps[2] == ReportSize && caps[3] == ReportSize;
            }
            finally
            {
                HidD_FreePreparsedData(data);
            }
        }

        private static List<string> HidPaths()
        {
            var paths = new List<string>();
            HidD_GetHidGuid(out Guid hid);
            IntPtr set = SetupDiGetClassDevs(ref hid, null, IntPtr.Zero, PresentInterfaces);
            if (set == new IntPtr(-1))
                throw new IOException("Cannot list HID devices: " + new Win32Exception().Message);
            try
            {
                var item = new DeviceInterfaceData { Size = Marshal.SizeOf(typeof(DeviceInterfaceData)) };
                for (int i = 0; SetupDiEnumDeviceInterfaces(set, IntPtr.Zero, ref hid, i, ref item); i++)
                {
                    SetupDiGetDeviceInterfaceDetail(set, ref item, IntPtr.Zero, 0, out int size, IntPtr.Zero);
                    IntPtr detail = Marshal.AllocHGlobal(size);
                    try
                    {
                        Marshal.WriteInt32(detail, 8); // SP_DEVICE_INTERFACE_DETAIL_DATA_W.cbSize on 64-bit
                        if (SetupDiGetDeviceInterfaceDetail(set, ref item, detail, size, out _, IntPtr.Zero))
                            paths.Add(Marshal.PtrToStringUni(detail + 4));
                    }
                    finally
                    {
                        Marshal.FreeHGlobal(detail);
                    }
                }
            }
            finally
            {
                SetupDiDestroyDeviceInfoList(set);
            }
            return paths;
        }

        private const uint GenericReadWrite = 0xC0000000;
        private const int ShareReadWrite = 3;
        private const int OpenExisting = 3;
        private const int FlagOverlapped = 0x40000000;
        private const int PresentInterfaces = 0x12;

        [StructLayout(LayoutKind.Sequential)]
        private struct DeviceInterfaceData
        {
            public int Size;
            public Guid Class;
            public int Flags;
            public IntPtr Reserved;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern SafeFileHandle CreateFile(string name, uint access, int share, IntPtr security, int creation, int flags, IntPtr template);

        [DllImport("hid.dll")]
        private static extern void HidD_GetHidGuid(out Guid guid);

        [DllImport("hid.dll")]
        [return: MarshalAs(UnmanagedType.U1)]
        private static extern bool HidD_GetPreparsedData(SafeFileHandle handle, out IntPtr data);

        [DllImport("hid.dll")]
        [return: MarshalAs(UnmanagedType.U1)]
        private static extern bool HidD_FreePreparsedData(IntPtr data);

        [DllImport("hid.dll")]
        private static extern int HidP_GetCaps(IntPtr data, [Out] ushort[] caps);

        [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr SetupDiGetClassDevs(ref Guid guid, string enumerator, IntPtr parent, int flags);

        [DllImport("setupapi.dll", SetLastError = true)]
        private static extern bool SetupDiEnumDeviceInterfaces(IntPtr set, IntPtr device, ref Guid guid, int index, ref DeviceInterfaceData data);

        [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool SetupDiGetDeviceInterfaceDetail(IntPtr set, ref DeviceInterfaceData data, IntPtr detail, int size, out int required, IntPtr device);

        [DllImport("setupapi.dll")]
        private static extern bool SetupDiDestroyDeviceInfoList(IntPtr set);
    }
}
