using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using InfiniDesktop.Native;

namespace InfiniDesktop.Surface
{
    /// <summary>One monitor, in physical pixels (the process is per-monitor DPI aware).</summary>
    internal sealed class MonitorInfo
    {
        public RECT Bounds, WorkArea;
        public bool Primary;
        public float Scale = 1f; // DPI / 96
        public string Name;

        /// <summary>"x,y,w,h": how placements refer to a monitor.</summary>
        public string Key => $"{Bounds.Left},{Bounds.Top},{Bounds.Width},{Bounds.Height}";
    }

    /// <summary>Monitor enumeration and the "arrangement" key placements are remembered under (Phase 6 decision A2).</summary>
    internal static class Monitors
    {
        public static List<MonitorInfo> All()
        {
            var list = new List<MonitorInfo>();
            EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (IntPtr hmon, IntPtr hdc, ref RECT r, IntPtr data) =>
            {
                var mi = new MONITORINFOEX { cbSize = Marshal.SizeOf<MONITORINFOEX>() };
                if (GetMonitorInfo(hmon, ref mi))
                {
                    float scale = 1f;
                    try { if (GetDpiForMonitor(hmon, 0, out uint dx, out _) == 0 && dx > 0) scale = dx / 96f; } catch (DllNotFoundException) { } catch (EntryPointNotFoundException) { }
                    list.Add(new MonitorInfo { Bounds = mi.rcMonitor, WorkArea = mi.rcWork, Primary = (mi.dwFlags & 1) != 0, Scale = scale, Name = mi.szDevice });
                }
                return true;
            }, IntPtr.Zero);
            return list;
        }

        /// <summary>The monitors' bounds, sorted, as one string: the same physical setup always gives the same key.</summary>
        public static string Arrangement(IEnumerable<MonitorInfo> monitors) =>
            string.Join(";", monitors.Select(m => m.Key).OrderBy(k => k, StringComparer.Ordinal));

        public static MonitorInfo Find(IEnumerable<MonitorInfo> monitors, string key) => monitors.FirstOrDefault(m => m.Key == key);

        /// <summary>The monitor a rectangle overlaps most (null if none).</summary>
        public static MonitorInfo Containing(IEnumerable<MonitorInfo> monitors, RECT r) =>
            monitors.Select(m => (m, area: Overlap(m.Bounds, r))).Where(t => t.area > 0).OrderByDescending(t => t.area).Select(t => t.m).FirstOrDefault();

        public static long Overlap(RECT a, RECT b)
        {
            long w = Math.Min(a.Right, b.Right) - Math.Max(a.Left, b.Left);
            long h = Math.Min(a.Bottom, b.Bottom) - Math.Max(a.Top, b.Top);
            return w > 0 && h > 0 ? w * h : 0;
        }

        private delegate bool MonitorEnumProc(IntPtr hmon, IntPtr hdc, ref RECT rect, IntPtr data);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct MONITORINFOEX
        {
            public int cbSize;
            public RECT rcMonitor, rcWork;
            public uint dwFlags;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string szDevice;
        }

        [DllImport("user32")] private static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr clip, MonitorEnumProc proc, IntPtr data);
        [DllImport("user32", CharSet = CharSet.Unicode)] private static extern bool GetMonitorInfo(IntPtr hmon, ref MONITORINFOEX info);
        [DllImport("shcore")] private static extern int GetDpiForMonitor(IntPtr hmon, int type, out uint dpiX, out uint dpiY);
    }

    /// <summary>
    /// The docked mode (A2): the window registered as an application desktop toolbar (SHAppBarMessage), so the shell
    /// takes its strip out of the monitor's work area like the taskbar's, and maximized windows stop at it.
    /// </summary>
    internal sealed class AppBar : IDisposable
    {
        public enum Edge : uint { Left = 0, Top = 1, Right = 2, Bottom = 3 }

        private const uint ABM_NEW = 0, ABM_REMOVE = 1, ABM_QUERYPOS = 2, ABM_SETPOS = 3, ABM_ACTIVATE = 6, ABM_WINDOWPOSCHANGED = 9;
        private const int ABN_POSCHANGED = 1;
        private const int WM_ACTIVATE = 0x0006, WM_WINDOWPOSCHANGED = 0x0047;

        private readonly IntPtr _hwnd;
        private readonly uint _callbackMsg;
        private bool _registered;
        private Edge _edge;
        private RECT _monitor;
        private int _thickness;

        /// <summary>Raised after the shell made us re-position (another app bar or the taskbar moved).</summary>
        public event Action Moved;

        public AppBar(IntPtr hwnd)
        {
            _hwnd = hwnd;
            _callbackMsg = NativeMethods.RegisterWindowMessage("InfiniDesktop.AppBar");
        }

        public bool IsDocked => _registered;

        /// <summary>Docks (or re-docks) to <paramref name="edge"/> of a monitor, <paramref name="thickness"/> physical pixels deep.</summary>
        public RECT Dock(Edge edge, RECT monitorBounds, int thickness)
        {
            _edge = edge; _monitor = monitorBounds; _thickness = Math.Max(48, thickness);
            if (!_registered)
            {
                var data = Data();
                data.uCallbackMessage = _callbackMsg;
                _registered = SHAppBarMessage(ABM_NEW, ref data) != UIntPtr.Zero;
                if (_registered) lock (Live) Live.Add(this);
                if (!_registered) Log.Info("Registering the control surface as an app bar failed");
            }
            return Position();
        }

        /// <summary>Asks the shell for a free strip on the edge, claims it, and moves the window there.</summary>
        private RECT Position()
        {
            var data = Data();
            data.uEdge = (uint)_edge;
            data.rc = _monitor;
            if (_registered) SHAppBarMessage(ABM_QUERYPOS, ref data); // the shell shrinks rc around other bars (e.g. the taskbar)
            switch (_edge) // re-apply our thickness from the edge the shell left us (also without the shell: never the whole monitor)
            {
                case Edge.Left: data.rc.Right = data.rc.Left + _thickness; break;
                case Edge.Right: data.rc.Left = data.rc.Right - _thickness; break;
                case Edge.Top: data.rc.Bottom = data.rc.Top + _thickness; break;
                case Edge.Bottom: data.rc.Top = data.rc.Bottom - _thickness; break;
            }
            if (_registered) SHAppBarMessage(ABM_SETPOS, ref data);
            var rc = data.rc;
            NativeMethods.SetWindowPos(_hwnd, IntPtr.Zero, rc.Left, rc.Top, rc.Width, rc.Height, 0x0004 /* NOZORDER */ | 0x0010 /* NOACTIVATE */);
            return rc;
        }

        public void Undock()
        {
            lock (Live) Live.Remove(this);
            if (!_registered) return;
            var data = Data();
            SHAppBarMessage(ABM_REMOVE, ref data);
            _registered = false;
        }

        /// <summary>
        /// Explorer said its taskbar was made anew: the next Dock registers again. It says so after a restart (every
        /// registration is gone; removing ours does nothing), but also when the main monitor's scale changes, and then ours
        /// is still there: registering twice would fail, and leave its strip taken.
        /// </summary>
        public void Forget() => Undock();

        private static readonly System.Collections.Generic.HashSet<AppBar> Live = new System.Collections.Generic.HashSet<AppBar>();

        /// <summary>From the crash handler (any thread): give the screen space back so it isn't lost until Explorer restarts.</summary>
        public static void UndockAll()
        {
            AppBar[] bars;
            lock (Live) bars = Live.ToArray();
            foreach (var b in bars) try { b.Undock(); } catch { }
        }

        public IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (!_registered) return IntPtr.Zero;
            if (msg == (int)_callbackMsg)
            {
                if (wParam.ToInt64() == ABN_POSCHANGED) { Position(); Moved?.Invoke(); }
                handled = true;
            }
            else if (msg == WM_ACTIVATE)
            {
                var data = Data();
                SHAppBarMessage(ABM_ACTIVATE, ref data);
            }
            else if (msg == WM_WINDOWPOSCHANGED)
            {
                var data = Data();
                SHAppBarMessage(ABM_WINDOWPOSCHANGED, ref data);
            }
            return IntPtr.Zero;
        }

        public void Dispose() => Undock();

        private APPBARDATA Data() => new APPBARDATA { cbSize = Marshal.SizeOf<APPBARDATA>(), hWnd = _hwnd };

        [StructLayout(LayoutKind.Sequential)]
        private struct APPBARDATA
        {
            public int cbSize;
            public IntPtr hWnd;
            public uint uCallbackMessage;
            public uint uEdge;
            public RECT rc;
            public IntPtr lParam;
        }

        [DllImport("shell32")] private static extern UIntPtr SHAppBarMessage(uint msg, ref APPBARDATA data);
    }
}
