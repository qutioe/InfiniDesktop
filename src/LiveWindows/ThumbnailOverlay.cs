using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using InfiniDesktop.Native;

namespace InfiniDesktop.LiveWindows
{
    /// <summary>
    /// #12 (Phase 23): where DWM-thumbnail pictures are shown. A thumbnail has to belong to a top-level window, and the
    /// canvas usually isn't one (in desktop mode it lives inside Explorer's desktop). So each canvas gets this: a
    /// see-through, click-through window exactly over it, kept just above the desktop layer (or owned by the canvas's own
    /// window in the window modes). Windows draws the thumbnails into it, on top of whatever the canvas has there.
    /// </summary>
    internal sealed class ThumbnailOverlay : IDisposable
    {
        private const string ClassName = "InfiniDesktopThumbnails";
        private static WndProcDelegate s_proc; // rooted for the class registration
        private static bool s_registered;
        private const uint KeyColor = 0x00010001; // painted everywhere, and made transparent

        public readonly IntPtr Hwnd;
        private readonly Dictionary<IntPtr, IntPtr> _thumbnails = new Dictionary<IntPtr, IntPtr>(); // source window → DWM thumbnail
        private RECT _placed;
        private bool _placeFailedLogged;

        public ThumbnailOverlay(IntPtr owner)
        {
            Register();
            int ex = 0x80000 /* LAYERED */ | 0x20 /* TRANSPARENT */ | 0x80 /* TOOLWINDOW */ | 0x08000000 /* NOACTIVATE */;
            Hwnd = CreateWindowEx(ex, ClassName, "InfiniDesktop Thumbnails", unchecked((int)0x80000000) /* WS_POPUP */, 0, 0, 1, 1, owner, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
            SetLayeredWindowAttributes(Hwnd, KeyColor, 0, 1 /* LWA_COLORKEY */);
        }

        /// <summary>Over the canvas at <paramref name="screen"/> (physical pixels). In desktop mode, just above
        /// <paramref name="desktopRoot"/> (the desktop window holding the canvas); otherwise above its owner.</summary>
        public void Place(RECT screen, IntPtr desktopRoot)
        {
            const uint NOACTIVATE = 0x10, SHOWWINDOW = 0x40, NOMOVE = 0x2, NOSIZE = 0x1, NOZORDER = 0x4;
            bool moved = screen.Left != _placed.Left || screen.Top != _placed.Top || screen.Right != _placed.Right || screen.Bottom != _placed.Bottom;
            _placed = screen;
            uint flags = NOACTIVATE | SHOWWINDOW | (moved ? 0 : NOMOVE | NOSIZE);
            if (desktopRoot != IntPtr.Zero)
            {
                // Just above the desktop: below the first window above it that Windows lets us go under (an administrator's
                // program refuses, e.g. Synergy's hidden window right above the desktop). Never past a visible window: the
                // pictures would then cover a real program.
                for (IntPtr w = GetWindow(desktopRoot, 3 /* GW_HWNDPREV */), tries = IntPtr.Zero; w != IntPtr.Zero; w = GetWindow(w, 3))
                {
                    if (w == Hwnd) { if (moved || !IsWindowVisible(Hwnd)) SetWindowPos(Hwnd, IntPtr.Zero, screen.Left, screen.Top, screen.Width, screen.Height, flags | NOZORDER); return; }
                    if (SetWindowPos(Hwnd, w, screen.Left, screen.Top, screen.Width, screen.Height, flags)) return;
                    if (IsWindowVisible(w) || (tries += 1).ToInt64() > 32) break;
                }
                if (!_placeFailedLogged) { Log.Info($"Live window thumbnails: no place just above the desktop ({Marshal.GetLastWin32Error()}); shown without it"); _placeFailedLogged = true; }
                SetWindowPos(Hwnd, IntPtr.Zero, screen.Left, screen.Top, screen.Width, screen.Height, flags | NOZORDER);
            }
            else SetWindowPos(Hwnd, IntPtr.Zero, screen.Left, screen.Top, screen.Width, screen.Height, flags | NOZORDER);
        }

        /// <summary>
        /// Shows these windows' thumbnails at these rectangles (overlay client pixels), fitted inside them keeping their
        /// shape; any other thumbnail is removed. Returns the fitted rectangles (for pointer mapping).
        /// </summary>
        public void Show(IReadOnlyList<(IntPtr source, RECT box)> shown)
        {
            foreach (var gone in _thumbnails.Keys.Where(s => !shown.Any(x => x.source == s)).ToList())
            {
                DwmUnregisterThumbnail(_thumbnails[gone]);
                _thumbnails.Remove(gone);
            }
            foreach (var (source, box) in shown)
            {
                if (!_thumbnails.TryGetValue(source, out IntPtr thumb))
                {
                    if (DwmRegisterThumbnail(Hwnd, source, out thumb) != 0) continue;
                    _thumbnails[source] = thumb;
                }
                if (DwmQueryThumbnailSourceSize(thumb, out SIZE size) != 0 || size.cx <= 0 || size.cy <= 0) continue;
                double s = Math.Min((double)box.Width / size.cx, (double)box.Height / size.cy);
                int w = (int)Math.Round(size.cx * s), h = (int)Math.Round(size.cy * s);
                var dest = new RECT { Left = box.Left + (box.Width - w) / 2, Top = box.Top + (box.Height - h) / 2 };
                dest.Right = dest.Left + w; dest.Bottom = dest.Top + h;
                var props = new DWM_THUMBNAIL_PROPERTIES
                {
                    dwFlags = 0x1 /* RECTDESTINATION */ | 0x4 /* OPACITY */ | 0x8 /* VISIBLE */ | 0x10 /* SOURCECLIENTAREAONLY */,
                    rcDestination = dest, opacity = 255, fVisible = true, fSourceClientAreaOnly = false,
                };
                DwmUpdateThumbnailProperties(thumb, ref props);
            }
        }

        public void HideAll() => Show(Array.Empty<(IntPtr, RECT)>());

        public void Dispose()
        {
            HideAll();
            DestroyWindow(Hwnd);
        }

        private static void Register()
        {
            if (s_registered) return;
            s_proc = Proc;
            var wc = new WNDCLASSEX
            {
                cbSize = Marshal.SizeOf<WNDCLASSEX>(), lpfnWndProc = Marshal.GetFunctionPointerForDelegate(s_proc), lpszClassName = ClassName,
                hbrBackground = CreateSolidBrush(KeyColor),
            };
            RegisterClassEx(ref wc);
            s_registered = true;
        }

        private static IntPtr Proc(IntPtr hwnd, int msg, IntPtr w, IntPtr l)
        {
            if (msg == 0x0084 /* WM_NCHITTEST */) return (IntPtr)(-1); // HTTRANSPARENT: clicks go through
            return DefWindowProc(hwnd, msg, w, l);
        }

        [StructLayout(LayoutKind.Sequential)] private struct SIZE { public int cx, cy; }

        [StructLayout(LayoutKind.Sequential)]
        private struct DWM_THUMBNAIL_PROPERTIES
        {
            public int dwFlags;
            public RECT rcDestination, rcSource;
            public byte opacity;
            [MarshalAs(UnmanagedType.Bool)] public bool fVisible;
            [MarshalAs(UnmanagedType.Bool)] public bool fSourceClientAreaOnly;
        }

        private delegate IntPtr WndProcDelegate(IntPtr hwnd, int msg, IntPtr w, IntPtr l);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct WNDCLASSEX
        {
            public int cbSize, style; public IntPtr lpfnWndProc; public int cbClsExtra, cbWndExtra;
            public IntPtr hInstance, hIcon, hCursor, hbrBackground; public string lpszMenuName, lpszClassName; public IntPtr hIconSm;
        }

        [DllImport("user32", CharSet = CharSet.Unicode)] private static extern ushort RegisterClassEx(ref WNDCLASSEX wc);
        [DllImport("user32", CharSet = CharSet.Unicode)] private static extern IntPtr CreateWindowEx(int ex, string cls, string name, int style, int x, int y, int w, int h, IntPtr parent, IntPtr menu, IntPtr inst, IntPtr param);
        [DllImport("user32")] private static extern IntPtr DefWindowProc(IntPtr hwnd, int msg, IntPtr w, IntPtr l);
        [DllImport("user32")] private static extern bool DestroyWindow(IntPtr hwnd);
        [DllImport("user32")] private static extern bool SetLayeredWindowAttributes(IntPtr hwnd, uint key, byte alpha, uint flags);
        [DllImport("user32", SetLastError = true)] private static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int w, int h, uint flags);
        [DllImport("user32")] private static extern IntPtr GetWindow(IntPtr hwnd, uint cmd);
        [DllImport("user32")] private static extern bool IsWindowVisible(IntPtr hwnd);
        [DllImport("gdi32")] private static extern IntPtr CreateSolidBrush(uint color);
        [DllImport("dwmapi")] private static extern int DwmRegisterThumbnail(IntPtr dest, IntPtr source, out IntPtr thumb);
        [DllImport("dwmapi")] private static extern int DwmUnregisterThumbnail(IntPtr thumb);
        [DllImport("dwmapi")] private static extern int DwmQueryThumbnailSourceSize(IntPtr thumb, out SIZE size);
        [DllImport("dwmapi")] private static extern int DwmUpdateThumbnailProperties(IntPtr thumb, ref DWM_THUMBNAIL_PROPERTIES props);
    }
}
