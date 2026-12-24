using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using InfiniDesktop.Native;

namespace InfiniDesktop.LiveWindows
{
    /// <summary>#12: this computer's windows worth showing live (as the Window list shows them), and the Win32 calls used.</summary>
    internal static class LiveNative
    {
        /// <summary>Visible, titled application windows on this Windows desktop (not ours, tool windows, the shell, or cloaked ones).</summary>
        public static List<(IntPtr hwnd, string title, string process)> Windows()
        {
            var list = new List<(IntPtr, string, string)>();
            int self = Process.GetCurrentProcess().Id;
            EnumWindows((hwnd, _) =>
            {
                if (!IsWindowVisible(hwnd)) return true;
                int ex = GetWindowLong(hwnd, -20 /* GWL_EXSTYLE */);
                if ((ex & 0x80 /* WS_EX_TOOLWINDOW */) != 0) return true;
                if (GetWindow(hwnd, 4 /* GW_OWNER */) != IntPtr.Zero && (ex & 0x40000 /* WS_EX_APPWINDOW */) == 0) return true;
                if (DwmGetWindowAttribute(hwnd, 14 /* DWMWA_CLOAKED */, out int cloaked, 4) == 0 && cloaked != 0) return true;
                var cls = new StringBuilder(64); GetClassName(hwnd, cls, 64);
                string c = cls.ToString();
                if (c == "Progman" || c == "WorkerW" || c == "Shell_TrayWnd" || c == "Shell_SecondaryTrayWnd") return true;
                string title = Title(hwnd);
                if (title.Length == 0) return true;
                GetWindowThreadProcessId(hwnd, out int pid);
                if (pid == self) return true;
                string process = "";
                try { using (var p = Process.GetProcessById(pid)) process = p.ProcessName; } catch (Exception) { }
                list.Add((hwnd, title, process));
                return true;
            }, IntPtr.Zero);
            return list;
        }

        public static string Title(IntPtr hwnd)
        {
            int len = GetWindowTextLength(hwnd);
            if (len <= 0) return "";
            var sb = new StringBuilder(len + 1);
            GetWindowText(hwnd, sb, sb.Capacity);
            return sb.ToString();
        }

        /// <summary>The window's visible bounds on screen (without the invisible resize border), physical pixels.</summary>
        public static RECT? Bounds(IntPtr hwnd) =>
            DwmGetWindowAttribute(hwnd, 9 /* DWMWA_EXTENDED_FRAME_BOUNDS */, out RECT r, Marshal.SizeOf<RECT>()) == 0 || GetWindowRect(hwnd, out r) ? r : (RECT?)null;

        /// <summary>
        /// The screen point of a window (<paramref name="bounds"/>) under point (x, y) of its picture, which shows the whole
        /// window fitted into <paramref name="pictureW"/>×<paramref name="pictureH"/> keeping its shape, centred. Null outside it.
        /// </summary>
        public static (int x, int y)? MapToWindow(double pictureW, double pictureH, RECT bounds, double x, double y)
        {
            if (bounds.Width <= 0 || bounds.Height <= 0 || pictureW <= 0 || pictureH <= 0) return null;
            double s = Math.Min(pictureW / bounds.Width, pictureH / bounds.Height);
            double fw = bounds.Width * s, fh = bounds.Height * s, ox = (pictureW - fw) / 2, oy = (pictureH - fh) / 2;
            double fx = (x - ox) / fw, fy = (y - oy) / fh;
            if (fx < 0 || fx >= 1 || fy < 0 || fy >= 1) return null;
            return (bounds.Left + (int)(fx * bounds.Width), bounds.Top + (int)(fy * bounds.Height));
        }

        /// <summary>
        /// #61: a small picture of the window drawn by the window itself (PrintWindow, as the Window list does): for maps when
        /// there's no capture (a DWM thumbnail gives no pixels). Null if minimized or if it can't be drawn.
        /// </summary>
        public static Shell.IconPixels PrintWindowPixels(IntPtr hwnd, int maxWidth)
        {
            if (IsIconic(hwnd) || !GetWindowRect(hwnd, out RECT r)) return null;
            int w = r.Width, h = r.Height;
            if (w < 8 || h < 8 || w > 16384 || h > 16384) return null;
            using (var full = new System.Drawing.Bitmap(w, h, System.Drawing.Imaging.PixelFormat.Format32bppRgb))
            {
                using (var g = System.Drawing.Graphics.FromImage(full))
                {
                    IntPtr dc = g.GetHdc();
                    bool ok;
                    try { ok = PrintWindow(hwnd, dc, 2 /* PW_RENDERFULLCONTENT */); }
                    finally { g.ReleaseHdc(dc); }
                    if (!ok) return null;
                }
                var data = full.LockBits(new System.Drawing.Rectangle(0, 0, w, h), System.Drawing.Imaging.ImageLockMode.ReadOnly, System.Drawing.Imaging.PixelFormat.Format32bppRgb);
                try { return WindowCapture.Shrink(data.Scan0, data.Stride, w, h, maxWidth); }
                finally { full.UnlockBits(data); }
            }
        }

        [DllImport("user32")] private static extern bool PrintWindow(IntPtr hwnd, IntPtr dc, uint flags);

        /// <summary>
        /// Phase 24: where a window of <paramref name="bounds"/> on a monitor with work area <paramref name="from"/> goes on one
        /// with work area <paramref name="to"/>: the same place relative to the work area, made to fit (smaller if it must).
        /// </summary>
        public static RECT PlaceOn(RECT bounds, RECT from, RECT to)
        {
            int w = Math.Min(bounds.Width, to.Width), h = Math.Min(bounds.Height, to.Height);
            int x = to.Left + (bounds.Left - from.Left), y = to.Top + (bounds.Top - from.Top);
            x = Math.Max(to.Left, Math.Min(to.Right - w, x));
            y = Math.Max(to.Top, Math.Min(to.Bottom - h, y));
            return new RECT { Left = x, Top = y, Right = x + w, Bottom = y + h };
        }

        /// <summary>Phase 24: moves a window to another monitor (a maximized one stays maximized there), without activating it.</summary>
        public static void MoveTo(IntPtr hwnd, Surface.MonitorInfo from, Surface.MonitorInfo to)
        {
            bool maximized = IsZoomed(hwnd), minimized = IsIconic(hwnd);
            if (maximized || minimized) ShowWindow(hwnd, 4 /* SW_SHOWNOACTIVATE: back to its normal size first */);
            if (!GetWindowRect(hwnd, out RECT r)) return;
            var place = PlaceOn(r, from?.WorkArea ?? r, to.WorkArea);
            SetWindowPos(hwnd, IntPtr.Zero, place.Left, place.Top, place.Width, place.Height, 0x14 /* NOZORDER | NOACTIVATE */);
            if (maximized) ShowWindow(hwnd, 3 /* SW_MAXIMIZE */);
            else if (minimized) ShowWindow(hwnd, 7 /* SW_SHOWMINNOACTIVE */);
        }

        [DllImport("user32")] private static extern bool IsZoomed(IntPtr hwnd);
        [DllImport("user32")] private static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int w, int h, uint flags);

        /// <summary>Brings a window to the front (restoring it if minimized).</summary>
        public static void BringToFront(IntPtr hwnd)
        {
            if (IsIconic(hwnd)) ShowWindow(hwnd, 9 /* SW_RESTORE */);
            Shell.ShellContextMenu.ForceForeground(hwnd);
        }

        // ───────────────────────── Passing the pointer in (decided: clicks go into the window) ─────────────────────────

        private const int WM_MOUSEMOVE = 0x0200, WM_LBUTTONDOWN = 0x0201, WM_LBUTTONUP = 0x0202, WM_MOUSEWHEEL = 0x020A, WM_NCHITTEST = 0x0084;
        private const int MK_LBUTTON = 0x0001, HTCLIENT = 1;

        /// <summary>
        /// Posts a pointer event at screen point (sx, sy) of <paramref name="top"/> to the innermost child window there, as if
        /// the pointer were really on it (the window may be covered). Only the client area: the title bar and borders aren't
        /// driven this way. Many programs follow these; some (Chrome, Electron, WPF) ignore or misplace them.
        /// </summary>
        public static void Post(IntPtr top, string kind, int sx, int sy, bool buttonDown, int wheelDelta = 0)
        {
            var target = top;
            for (int depth = 0; depth < 16; depth++)
            {
                var pt = new POINT(sx, sy);
                ScreenToClient(target, ref pt);
                IntPtr child = RealChildWindowFromPoint(target, pt);
                if (child == IntPtr.Zero || child == target) break;
                target = child;
            }
            IntPtr screenLParam = (IntPtr)((sy << 16) | (sx & 0xFFFF));
            if (SendMessageTimeout(target, WM_NCHITTEST, IntPtr.Zero, screenLParam, 2 /* SMTO_ABORTIFHUNG */, 100, out IntPtr hit) != IntPtr.Zero && hit.ToInt64() != HTCLIENT && kind != "wheel")
                return; // the frame, a scroll bar's arrows…: not sent
            var client = new POINT(sx, sy);
            ScreenToClient(target, ref client);
            IntPtr lParam = (IntPtr)((client.Y << 16) | (client.X & 0xFFFF));
            IntPtr keys = (IntPtr)(buttonDown ? MK_LBUTTON : 0);
            switch (kind)
            {
                case "move": PostMessage(target, WM_MOUSEMOVE, keys, lParam); break;
                case "down": PostMessage(target, WM_MOUSEMOVE, IntPtr.Zero, lParam); PostMessage(target, WM_LBUTTONDOWN, (IntPtr)MK_LBUTTON, lParam); break;
                case "up": PostMessage(target, WM_LBUTTONUP, IntPtr.Zero, lParam); break;
                case "wheel": PostMessage(target, WM_MOUSEWHEEL, (IntPtr)((wheelDelta << 16) | (buttonDown ? MK_LBUTTON : 0)), screenLParam); break;
            }
        }

        // ───────────────────────── Win32 ─────────────────────────

        private delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr lParam);
        [DllImport("user32")] private static extern bool EnumWindows(EnumWindowsProc proc, IntPtr lParam);
        [DllImport("user32")] private static extern bool IsWindowVisible(IntPtr hwnd);
        [DllImport("user32")] public static extern bool IsIconic(IntPtr hwnd);
        [DllImport("user32")] public static extern bool IsWindow(IntPtr hwnd);
        [DllImport("user32")] private static extern int GetWindowLong(IntPtr hwnd, int index);
        [DllImport("user32")] private static extern IntPtr GetWindow(IntPtr hwnd, uint cmd);
        [DllImport("user32", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr hwnd, StringBuilder name, int max);
        [DllImport("user32", CharSet = CharSet.Unicode)] private static extern int GetWindowTextLength(IntPtr hwnd);
        [DllImport("user32", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr hwnd, StringBuilder text, int max);
        [DllImport("user32")] private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out int pid);
        [DllImport("user32")] private static extern bool GetWindowRect(IntPtr hwnd, out RECT rect);
        [DllImport("user32")] private static extern bool ShowWindow(IntPtr hwnd, int cmd);
        [DllImport("user32")] private static extern bool ScreenToClient(IntPtr hwnd, ref POINT pt);
        [DllImport("user32")] private static extern IntPtr RealChildWindowFromPoint(IntPtr parent, POINT pt);
        [DllImport("user32")] private static extern bool PostMessage(IntPtr hwnd, int msg, IntPtr w, IntPtr l);
        [DllImport("user32")] private static extern IntPtr SendMessageTimeout(IntPtr hwnd, int msg, IntPtr w, IntPtr l, int flags, int timeout, out IntPtr result);
        [DllImport("dwmapi")] private static extern int DwmGetWindowAttribute(IntPtr hwnd, int attr, out int value, int size);
        [DllImport("dwmapi")] private static extern int DwmGetWindowAttribute(IntPtr hwnd, int attr, out RECT value, int size);
    }
}
