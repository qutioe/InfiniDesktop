using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;

namespace InfiniDesktop.Input
{
    /// <summary>
    /// Reads touchscreen contacts straight from the digitizer (HID raw input, usage page 0x0D / usage 0x04), whatever
    /// window is under the fingers. Needed for two-finger gestures on the canvas (Phase 6 E2): Explorer's desktop window
    /// lies over the canvas and receives the touches, and Windows' mouse emulation reports only the first finger.
    ///
    /// Reports positions as 0..1 of the digitizer's range; the owner maps them to the screen. Supports the standard
    /// multi-touch report layout (one logical collection per contact with Contact ID, Tip Switch, X, Y; a Contact
    /// Count in the top-level collection), in parallel and hybrid modes.
    /// </summary>
    internal sealed class RawTouchInput
    {
        private const int WM_INPUT = 0x00FF;
        private const uint RID_INPUT = 0x10000003, RIDI_PREPARSEDDATA = 0x20000005, RIM_TYPEHID = 2, RIDEV_INPUTSINK = 0x100;
        private const ushort PageDigitizer = 0x0D, PageGeneric = 0x01;
        private const ushort UsageTouchScreen = 0x04, UsageTip = 0x42, UsageContactId = 0x51, UsageContactCount = 0x54, UsageX = 0x30, UsageY = 0x31;
        private const int HIDP_STATUS_SUCCESS = 0x00110000;

        private sealed class Device
        {
            public IntPtr Preparsed;
            public HIDP_VALUE_CAPS[] Values;
            public List<ushort> Links;              // link collections that hold a contact (have X and a contact id)
            public Dictionary<ushort, (int min, int max)> XRange = new Dictionary<ushort, (int, int)>(), YRange = new Dictionary<ushort, (int, int)>();
            public int Expected;                      // hybrid mode: contacts still to come in this frame
            public readonly Dictionary<int, (double x, double y)> Frame = new Dictionary<int, (double, double)>();
            public readonly Dictionary<int, (double x, double y)> Contacts = new Dictionary<int, (double, double)>();
        }

        private readonly Dictionary<IntPtr, Device> _devices = new Dictionary<IntPtr, Device>();
        private bool _loggedFailure;

        /// <summary>The contacts touching now (id → 0..1 position), after every complete frame. UI thread.</summary>
        public event Action<IReadOnlyDictionary<int, (double x, double y)>> Contacts;

        public bool Register(IntPtr hwnd)
        {
            var dev = new[] { new RAWINPUTDEVICE { usUsagePage = PageDigitizer, usUsage = UsageTouchScreen, dwFlags = RIDEV_INPUTSINK, hwndTarget = hwnd } };
            bool ok = RegisterRawInputDevices(dev, 1, (uint)Marshal.SizeOf<RAWINPUTDEVICE>());
            Log.Info(ok ? "Touchscreen raw input registered (two-finger gestures)" : $"Touchscreen raw input unavailable ({Marshal.GetLastWin32Error()})");
            return ok;
        }

        public IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (msg != WM_INPUT) return IntPtr.Zero;
            try { Read(lParam); }
            catch (Exception ex) { if (!_loggedFailure) { _loggedFailure = true; Log.Info("Reading touchscreen input failed: " + ex.Message); } }
            return IntPtr.Zero; // DefWindowProc must still see WM_INPUT
        }

        private void Read(IntPtr hRawInput)
        {
            uint size = 0, header = (uint)Marshal.SizeOf<RAWINPUTHEADER>();
            GetRawInputData(hRawInput, RID_INPUT, IntPtr.Zero, ref size, header);
            if (size == 0) return;
            IntPtr buf = Marshal.AllocHGlobal((int)size);
            try
            {
                if (GetRawInputData(hRawInput, RID_INPUT, buf, ref size, header) != size) return;
                var h = Marshal.PtrToStructure<RAWINPUTHEADER>(buf);
                if (h.dwType != RIM_TYPEHID) return;
                var dev = DeviceFor(h.hDevice);
                if (dev == null) return;
                int sizeHid = Marshal.ReadInt32(buf, (int)header), count = Marshal.ReadInt32(buf, (int)header + 4);
                IntPtr data = buf + (int)header + 8;
                for (int i = 0; i < count; i++) Report(dev, data + i * sizeHid, sizeHid);
            }
            finally { Marshal.FreeHGlobal(buf); }
        }

        private Device DeviceFor(IntPtr handle)
        {
            if (_devices.TryGetValue(handle, out var known)) return known;
            Device dev = null;
            try
            {
                uint size = 0;
                GetRawInputDeviceInfo(handle, RIDI_PREPARSEDDATA, IntPtr.Zero, ref size);
                if (size == 0) return null;
                IntPtr pre = Marshal.AllocHGlobal((int)size); // kept for the device's lifetime
                if (GetRawInputDeviceInfo(handle, RIDI_PREPARSEDDATA, pre, ref size) == unchecked((uint)-1)) { Marshal.FreeHGlobal(pre); return null; }
                if (HidP_GetCaps(pre, out HIDP_CAPS caps) != HIDP_STATUS_SUCCESS) { Marshal.FreeHGlobal(pre); return null; }
                ushort n = caps.NumberInputValueCaps;
                var values = new HIDP_VALUE_CAPS[n];
                if (n > 0 && HidP_GetValueCaps(0 /* input */, values, ref n, pre) != HIDP_STATUS_SUCCESS) { Marshal.FreeHGlobal(pre); return null; }
                dev = new Device { Preparsed = pre, Values = values.Take(n).ToArray() };
                foreach (var v in dev.Values)
                {
                    ushort usage = v.IsRange ? v.UsageMin : v.UsageMin; // NotRange.Usage shares the slot with UsageMin
                    if (v.UsagePage == PageGeneric && usage == UsageX) dev.XRange[v.LinkCollection] = (v.LogicalMin, v.LogicalMax);
                    if (v.UsagePage == PageGeneric && usage == UsageY) dev.YRange[v.LinkCollection] = (v.LogicalMin, v.LogicalMax);
                }
                dev.Links = dev.Values.Where(v => v.UsagePage == PageDigitizer && v.UsageMin == UsageContactId).Select(v => v.LinkCollection)
                                      .Where(l => dev.XRange.ContainsKey(l) && dev.YRange.ContainsKey(l)).Distinct().ToList();
                Log.Info($"Touchscreen: {dev.Links.Count} contact slot(s) per report");
            }
            catch (Exception ex) { Log.Info("Touchscreen description unreadable: " + ex.Message); dev = null; }
            _devices[handle] = dev; // null too: don't retry a device we can't read
            return dev;
        }

        private void Report(Device dev, IntPtr report, int length)
        {
            // Hybrid mode: the first report of a frame carries the total contact count; later ones carry 0.
            if (HidP_GetUsageValue(0, PageDigitizer, 0, UsageContactCount, out uint total, dev.Preparsed, report, (uint)length) == HIDP_STATUS_SUCCESS && total > 0)
            {
                dev.Expected = (int)total;
                dev.Frame.Clear();
            }

            foreach (var link in dev.Links)
            {
                if (HidP_GetUsageValue(0, PageDigitizer, link, UsageContactId, out uint id, dev.Preparsed, report, (uint)length) != HIDP_STATUS_SUCCESS) continue;
                if (HidP_GetUsageValue(0, PageGeneric, link, UsageX, out uint x, dev.Preparsed, report, (uint)length) != HIDP_STATUS_SUCCESS) continue;
                if (HidP_GetUsageValue(0, PageGeneric, link, UsageY, out uint y, dev.Preparsed, report, (uint)length) != HIDP_STATUS_SUCCESS) continue;
                bool tip = TipDown(dev, link, report, length);
                var (x0, x1) = dev.XRange[link];
                var (y0, y1) = dev.YRange[link];
                double nx = x1 > x0 ? ((int)x - x0) / (double)(x1 - x0) : 0, ny = y1 > y0 ? ((int)y - y0) / (double)(y1 - y0) : 0;
                if (dev.Expected > 0 && dev.Frame.Count >= dev.Expected) break; // padding slots past the contact count
                dev.Frame[(int)id] = tip ? (nx, ny) : (double.NaN, double.NaN);
            }

            if (dev.Expected > 0 && dev.Frame.Count < dev.Expected) return; // more reports to come for this frame
            // Frame complete: the contacts with their tip down are touching; the rest lifted.
            dev.Contacts.Clear();
            foreach (var kv in dev.Frame) if (!double.IsNaN(kv.Value.x)) dev.Contacts[kv.Key] = kv.Value;
            dev.Frame.Clear();
            dev.Expected = 0;
            Contacts?.Invoke(dev.Contacts);
        }

        private static bool TipDown(Device dev, ushort link, IntPtr report, int length)
        {
            var usages = new ushort[16];
            uint n = (uint)usages.Length;
            if (HidP_GetUsages(0, PageDigitizer, link, usages, ref n, dev.Preparsed, report, (uint)length) != HIDP_STATUS_SUCCESS) return false;
            for (int i = 0; i < n; i++) if (usages[i] == UsageTip) return true;
            return false;
        }

        /// <summary>
        /// The screen rectangle (physical pixels) the touchscreen covers: the monitor Windows associates with the first
        /// touch digitizer. Null if there's no touchscreen. (Several touchscreens: the first; logged.)
        /// </summary>
        public static Native.RECT? TouchMonitor()
        {
            try
            {
                uint count = 0;
                if (!GetPointerDevices(ref count, null) || count == 0) return null;
                var devices = new POINTER_DEVICE_INFO[count];
                if (!GetPointerDevices(ref count, devices)) return null;
                var touch = devices.Take((int)count).Where(d => d.pointerDeviceType == 3 /* POINTER_DEVICE_TYPE_TOUCH */).ToList();
                if (touch.Count == 0) return null;
                if (touch.Count > 1) Log.Info($"{touch.Count} touchscreens; two-finger gestures use the first one's monitor");
                var mi = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
                return GetMonitorInfo(touch[0].monitor, ref mi) ? mi.rcMonitor : (Native.RECT?)null;
            }
            catch (Exception ex) { Log.Info("Finding the touchscreen's monitor failed: " + ex.Message); return null; }
        }

        // ───────────────────────── Interop ─────────────────────────

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct POINTER_DEVICE_INFO
        {
            public uint displayOrientation;
            public IntPtr device;
            public int pointerDeviceType;
            public IntPtr monitor;
            public uint startingCursorId;
            public ushort maxActiveContacts;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 520)] public string productString;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MONITORINFO { public int cbSize; public Native.RECT rcMonitor, rcWork; public uint dwFlags; }

        [DllImport("user32", SetLastError = true)] private static extern bool GetPointerDevices(ref uint count, [In, Out] POINTER_DEVICE_INFO[] devices);
        [DllImport("user32")] private static extern bool GetMonitorInfo(IntPtr monitor, ref MONITORINFO info);

        [StructLayout(LayoutKind.Sequential)]
        private struct RAWINPUTDEVICE { public ushort usUsagePage, usUsage; public uint dwFlags; public IntPtr hwndTarget; }

        [StructLayout(LayoutKind.Sequential)]
        private struct RAWINPUTHEADER { public uint dwType, dwSize; public IntPtr hDevice, wParam; }

        [StructLayout(LayoutKind.Sequential)]
        private struct HIDP_CAPS
        {
            public ushort Usage, UsagePage, InputReportByteLength, OutputReportByteLength, FeatureReportByteLength;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 17)] public ushort[] Reserved;
            public ushort NumberLinkCollectionNodes, NumberInputButtonCaps, NumberInputValueCaps, NumberInputDataIndices,
                          NumberOutputButtonCaps, NumberOutputValueCaps, NumberOutputDataIndices,
                          NumberFeatureButtonCaps, NumberFeatureValueCaps, NumberFeatureDataIndices;
        }

        [StructLayout(LayoutKind.Sequential, Pack = 4)]
        private struct HIDP_VALUE_CAPS
        {
            public ushort UsagePage;
            public byte ReportID;
            [MarshalAs(UnmanagedType.U1)] public bool IsAlias;
            public ushort BitField, LinkCollection, LinkUsage, LinkUsagePage;
            [MarshalAs(UnmanagedType.U1)] public bool IsRange, IsStringRange, IsDesignatorRange, IsAbsolute, HasNull;
            public byte Reserved;
            public ushort BitSize, ReportCount;
            public ushort Reserved2a, Reserved2b, Reserved2c, Reserved2d, Reserved2e;
            public uint UnitsExp, Units;
            public int LogicalMin, LogicalMax, PhysicalMin, PhysicalMax;
            // Range (or NotRange: Usage, Reserved1, StringIndex, Reserved2, DesignatorIndex, Reserved3, DataIndex, Reserved4)
            public ushort UsageMin, UsageMax, StringMin, StringMax, DesignatorMin, DesignatorMax, DataIndexMin, DataIndexMax;
        }

        [DllImport("user32", SetLastError = true)] private static extern bool RegisterRawInputDevices(RAWINPUTDEVICE[] devices, uint count, uint size);
        [DllImport("user32")] private static extern uint GetRawInputData(IntPtr hRawInput, uint command, IntPtr data, ref uint size, uint headerSize);
        [DllImport("user32", CharSet = CharSet.Unicode)] private static extern uint GetRawInputDeviceInfo(IntPtr device, uint command, IntPtr data, ref uint size);
        [DllImport("hid")] private static extern int HidP_GetCaps(IntPtr preparsed, out HIDP_CAPS caps);
        [DllImport("hid")] private static extern int HidP_GetValueCaps(int reportType, [Out] HIDP_VALUE_CAPS[] caps, ref ushort length, IntPtr preparsed);
        [DllImport("hid")] private static extern int HidP_GetUsageValue(int reportType, ushort usagePage, ushort linkCollection, ushort usage, out uint value, IntPtr preparsed, IntPtr report, uint reportLength);
        [DllImport("hid")] private static extern int HidP_GetUsages(int reportType, ushort usagePage, ushort linkCollection, [Out] ushort[] usages, ref uint length, IntPtr preparsed, IntPtr report, uint reportLength);
    }
}
