using System;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace DualProbe
{
    /// <summary>A press as a person would make it: the mouse's left button, or a finger (Windows' touch injection).</summary>
    internal static class Inject
    {
        [StructLayout(LayoutKind.Sequential)] private struct MOUSEINPUT { public int dx, dy, mouseData, dwFlags, time; public IntPtr extra; }
        [StructLayout(LayoutKind.Explicit)] private struct INPUT { [FieldOffset(0)] public int type; [FieldOffset(8)] public MOUSEINPUT mi; }
        [DllImport("user32", SetLastError = true)] private static extern uint SendInput(uint count, INPUT[] inputs, int size);
        [DllImport("user32")] private static extern int GetSystemMetrics(int index);

        private const int MOVE = 0x1, LEFTDOWN = 0x2, LEFTUP = 0x4, ABSOLUTE = 0x8000, VIRTUALDESK = 0x4000;

        private static INPUT Mouse(int flags, int x, int y)
        {
            // Absolute coordinates are 0..65535 across the whole virtual screen.
            int vx = GetSystemMetrics(76), vy = GetSystemMetrics(77), vw = GetSystemMetrics(78), vh = GetSystemMetrics(79);
            return new INPUT { type = 0, mi = new MOUSEINPUT { dx = (int)Math.Round((x - vx) * 65535.0 / (vw - 1)), dy = (int)Math.Round((y - vy) * 65535.0 / (vh - 1)), dwFlags = flags | ABSOLUTE | VIRTUALDESK } };
        }

        /// <summary>Moves the mouse to (x, y) (virtual-screen pixels), ahead of a press, so the move isn't part of the timing.</summary>
        public static void MouseTo(int x, int y) => SendInput(1, new[] { Mouse(MOVE, x, y) }, Marshal.SizeOf<INPUT>());

        /// <summary>Presses the left button there; returns the time it was sent (QPC ticks).</summary>
        public static long MouseDown(int x, int y)
        {
            var input = new[] { Mouse(LEFTDOWN | MOVE, x, y) };
            long t = Stopwatch.GetTimestamp();
            SendInput(1, input, Marshal.SizeOf<INPUT>());
            return t;
        }

        public static void MouseUp(int x, int y) => SendInput(1, new[] { Mouse(LEFTUP | MOVE, x, y) }, Marshal.SizeOf<INPUT>());

        // ── Touch ──
        [StructLayout(LayoutKind.Sequential)] private struct POINT { public int X, Y; }
        [StructLayout(LayoutKind.Sequential)] private struct RECT { public int L, T, R, B; }
        [StructLayout(LayoutKind.Sequential)]
        private struct POINTER_INFO
        {
            public int pointerType; public uint pointerId; public uint frameId; public int pointerFlags;
            public IntPtr sourceDevice; public IntPtr hwndTarget; public POINT ptPixelLocation; public POINT ptHimetricLocation;
            public POINT ptPixelLocationRaw; public POINT ptHimetricLocationRaw; public uint dwTime; public uint historyCount;
            public int InputData; public uint dwKeyStates; public ulong PerformanceCount; public int ButtonChangeType;
        }
        [StructLayout(LayoutKind.Sequential)]
        private struct POINTER_TOUCH_INFO
        {
            public POINTER_INFO pointerInfo; public int touchFlags; public int touchMask; public RECT rcContact; public RECT rcContactRaw;
            public uint orientation; public uint pressure;
        }
        [DllImport("user32", SetLastError = true)] private static extern bool InitializeTouchInjection(uint max, int mode);
        [DllImport("user32", SetLastError = true)] private static extern bool InjectTouchInput(uint count, [In] POINTER_TOUCH_INFO[] info);

        private const int DOWN = 0x10000, UPDATE = 0x20000, UP = 0x40000, INRANGE = 0x2, INCONTACT = 0x4;
        private static bool _touchReady;

        private static POINTER_TOUCH_INFO Finger(int x, int y, int flags)
        {
            var t = new POINTER_TOUCH_INFO();
            t.pointerInfo.pointerType = 2; t.pointerInfo.pointerFlags = flags;
            t.pointerInfo.ptPixelLocation = new POINT { X = x, Y = y };
            t.touchMask = 0x7; t.rcContact = new RECT { L = x - 2, T = y - 2, R = x + 2, B = y + 2 }; t.orientation = 90; t.pressure = 32000;
            return t;
        }

        /// <summary>A finger lands there; returns the time it was sent (QPC ticks). Keep it alive with <see cref="TouchHold"/>.</summary>
        public static long TouchDown(int x, int y)
        {
            if (!_touchReady && !(_touchReady = InitializeTouchInjection(1, 3))) throw new InvalidOperationException("touch injection unavailable (" + Marshal.GetLastWin32Error() + ")");
            var input = new[] { Finger(x, y, DOWN | INRANGE | INCONTACT) };
            long t = Stopwatch.GetTimestamp();
            if (!InjectTouchInput(1, input)) throw new InvalidOperationException("touch down failed (" + Marshal.GetLastWin32Error() + ")");
            return t;
        }

        /// <summary>The finger still there (an injected contact without updates is lifted after a while).</summary>
        public static void TouchHold(int x, int y) => InjectTouchInput(1, new[] { Finger(x, y, UPDATE | INRANGE | INCONTACT) });

        public static void TouchUp(int x, int y) => InjectTouchInput(1, new[] { Finger(x, y, UP) });
    }
}
