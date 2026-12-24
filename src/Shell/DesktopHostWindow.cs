using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using InfiniDesktop.Native;
using static InfiniDesktop.Native.NativeMethods;

namespace InfiniDesktop.Shell
{
    /// <summary>
    /// The borderless window that shows the canvas in the wallpaper layer.
    ///
    /// Desktop modes use two windows:
    ///   container: plain Win32 child of the Explorer-owned parent. In ProgmanChild mode it is WS_EX_LAYERED
    ///              (needed under a WS_EX_NOREDIRECTIONBITMAP parent).
    ///   └ HwndSource: the WPF surface, an ordinary child of the container.
    /// The split is needed because WPF's HwndSource strips WS_EX_LAYERED unless it runs its own slow per-pixel-alpha
    /// path (UsesPerPixelOpacity → UpdateLayeredWindow readback every frame).
    ///
    /// Framed mode (#5, Phase 14) uses the same split, with a top-level window with a frame as the container: an ordinary
    /// window, one kept below all others, or one kept on top. Maximizing it removes the frame (<see cref="Borderless"/>).
    ///
    /// When Explorer destroys the parent (restart/crash), both windows die with it; the owner then creates a new
    /// host. The visual content is created fresh per host by the caller.
    /// </summary>
    internal sealed class DesktopHostWindow : IDisposable
    {
        private const string ContainerClass = "InfiniDesktopLayer", FrameClass = "InfiniDesktopWindow";
        private static WndProc s_containerProc, s_frameProc; // rooted for the lifetime of the class registrations
        private static bool s_classRegistered, s_frameRegistered;
        private static readonly Dictionary<IntPtr, DesktopHostWindow> s_frames = new Dictionary<IntPtr, DesktopHostWindow>();

        private readonly HwndSource _source;
        private readonly IntPtr _container; // Zero in windowed mode
        private RECT _restoreRect;          // Framed and borderless: the window's rectangle with its frame
        private bool _changingFrame;        // inside SetBorderless: one resize at the end, not one per step

        public DesktopLayerTarget Target { get; }

        /// <summary>The outermost window we own (the one inserted into the desktop hierarchy, or the framed window).</summary>
        public IntPtr Handle => _container != IntPtr.Zero ? _container : _source.Handle;

        /// <summary>The WPF surface window (in framed mode, the frame's client area).</summary>
        public IntPtr SurfaceHandle => _source.Handle;

        public bool Framed => Target.Mode == DesktopLayerMode.Framed;

        /// <summary>Framed: maximized without a frame (#5).</summary>
        public bool Borderless { get; private set; }

        /// <summary>Framed: minimized.</summary>
        public bool Minimized => Framed && IsIconic(_container);

        /// <summary>Framed: moved, resized, minimized or restored (the owner refreshes its viewport).</summary>
        public event Action FrameChanged;
        /// <summary>Framed: a move or resize by the user ended, or the frame came or went (the owner saves the bounds).</summary>
        public event Action BoundsSettled;
        /// <summary>Framed: the close button, Alt+F4 or the taskbar's Close.</summary>
        public event Action CloseRequested;
        /// <summary>Framed: brought to the front (clicked, Alt+Tab, the taskbar).</summary>
        public event Action Activated;

        /// <summary>Messages to the WPF surface window, the one under the user's finger (touch, Phase 6 E2).</summary>
        public void AddHook(HwndSourceHook hook) => _source.AddHook(hook);

        /// <summary>Screen rectangle (physical pixels) the canvas currently covers (framed: the client area).</summary>
        public RECT ScreenRect { get; private set; }

        public DesktopHostWindow(DesktopLayerTarget target, Visual content, RECT screenRect, bool borderless = false)
        {
            Target = target;
            bool windowed = target.Mode == DesktopLayerMode.Windowed;

            if (Framed)
            {
                _container = CreateFrame(target.WindowMode, screenRect);
                s_frames[_container] = this;
            }
            else if (!windowed)
            {
                int ex = WS_EX_NOACTIVATE | (target.Mode == DesktopLayerMode.ProgmanChild ? WS_EX_LAYERED : 0);
                _container = CreateContainer(target.Parent, ex);
                if (target.Mode == DesktopLayerMode.ProgmanChild)
                    SetLayeredWindowAttributes(_container, 0, 255, LWA_ALPHA);
            }

            var p = new HwndSourceParameters("InfiniDesktop Canvas")
            {
                ParentWindow = _container,
                WindowStyle = (windowed ? WS_POPUP : WS_CHILD) | WS_VISIBLE | WS_CLIPSIBLINGS | WS_CLIPCHILDREN,
                ExtendedWindowStyle = windowed ? WS_EX_NOACTIVATE : 0,
                PositionX = 0,
                PositionY = 0,
                Width = 1,
                Height = 1,
            };
            _source = new HwndSource(p);
            _source.CompositionTarget.BackgroundColor = Colors.Black;
            _source.RootVisual = content;

            Log.Info($"Host window 0x{Handle.ToInt64():X} (WPF 0x{_source.Handle.ToInt64():X}) ex=0x{GetExStyle(Handle):X} under {target}");
            if (Framed)
            {
                if (borderless) SetBorderless(true);
                ShowWindow(_container, SW_SHOW);
                FitSurface();
                if (target.WindowMode == CanvasWindowMode.OnBottom) SetWindowPos(_container, HWND_BOTTOM, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
                Log.Info($"Framed window ({target.WindowMode}{(Borderless ? ", no frame" : "")}): canvas at {ScreenRect}");
            }
            else Place(screenRect);
        }

        /// <summary>Positions the window over <paramref name="screenRect"/> and restores its Z-position in the desktop layer.</summary>
        public void Place(RECT screenRect)
        {
            if (Framed) { FitSurface(); return; } // the user places a framed window
            ScreenRect = screenRect;
            RECT r = screenRect;

            if (_container == IntPtr.Zero)
            {
                SetWindowPos(_source.Handle, HWND_TOP, r.Left, r.Top, r.Width, r.Height, SWP_NOACTIVATE | SWP_SHOWWINDOW);
            }
            else
            {
                // Child windows are positioned in the parent's client coordinates (the parent spans the virtual screen).
                MapWindowPoints(IntPtr.Zero, Target.Parent, ref r, 2);
                IntPtr after = Target.Mode == DesktopLayerMode.ProgmanChild ? Target.InsertAfter : HWND_TOP;
                if (!SetWindowPos(_container, after, r.Left, r.Top, r.Width, r.Height, SWP_NOACTIVATE | SWP_SHOWWINDOW))
                    Log.Info($"SetWindowPos(container) failed: {Marshal.GetLastWin32Error()}");
                SetWindowPos(_source.Handle, HWND_TOP, 0, 0, r.Width, r.Height, SWP_NOACTIVATE | SWP_NOZORDER | SWP_SHOWWINDOW);
            }
            Log.Info($"Host placed at screen {screenRect}");
        }

        // ───────────────────────── Framed (#5) ─────────────────────────

        /// <summary>The framed window's own rectangle with its frame (while borderless: where it goes back to).</summary>
        public RECT WindowBounds
        {
            get
            {
                if (Borderless) return _restoreRect;
                var wp = new WINDOWPLACEMENT { length = Marshal.SizeOf<WINDOWPLACEMENT>() };
                if (Minimized && GetWindowPlacement(_container, ref wp)) return wp.rcNormalPosition; // workspace coordinates; close enough
                GetWindowRect(_container, out RECT r);
                return r;
            }
        }

        /// <summary>Framed: maximized without a frame (it fills the monitor's work area), or back to the window it was.</summary>
        public void SetBorderless(bool on)
        {
            if (!Framed || on == Borderless) return;
            if (IsIconic(_container)) ShowWindow(_container, SW_RESTORE);
            long style = GetWindowLongPtr(_container, GWL_STYLE).ToInt64();
            _changingFrame = true;
            try
            {
            if (on)
            {
                GetWindowRect(_container, out _restoreRect);
                SetWindowLongPtr(_container, GWL_STYLE, new IntPtr(style & ~(long)(WS_CAPTION | WS_THICKFRAME)));
                Borderless = true;
                RECT work = WorkAreaOf(_container);
                SetWindowPos(_container, IntPtr.Zero, work.Left, work.Top, work.Width, work.Height, SWP_FRAMECHANGED | SWP_NOZORDER | SWP_NOACTIVATE);
            }
            else
            {
                SetWindowLongPtr(_container, GWL_STYLE, new IntPtr(style | WS_CAPTION | WS_THICKFRAME));
                Borderless = false;
                RECT r = _restoreRect;
                SetWindowPos(_container, IntPtr.Zero, r.Left, r.Top, r.Width, r.Height, SWP_FRAMECHANGED | SWP_NOZORDER | SWP_NOACTIVATE);
            }
            }
            finally { _changingFrame = false; }
            FitSurface();
            FrameChanged?.Invoke();
            BoundsSettled?.Invoke();
        }

        /// <summary>Framed: back from minimized.</summary>
        public void BringBack() { if (Minimized) ShowWindow(_container, SW_RESTORE); }

        public void Minimize() { if (Framed) ShowWindow(_container, SW_MINIMIZE); }

        /// <summary>Sizes the WPF surface to the frame's client area and records where that is on screen.</summary>
        private void FitSurface()
        {
            if (!Framed || _source == null || _source.IsDisposed) return;
            if (IsIconic(_container)) return; // keeps its last size; nothing is shown
            GetClientRect(_container, out RECT c);
            var origin = new POINT(0, 0);
            ClientToScreen(_container, ref origin);
            ScreenRect = new RECT { Left = origin.X, Top = origin.Y, Right = origin.X + Math.Max(1, c.Width), Bottom = origin.Y + Math.Max(1, c.Height) };
            SetWindowPos(_source.Handle, IntPtr.Zero, 0, 0, Math.Max(1, c.Width), Math.Max(1, c.Height), SWP_NOACTIVATE | SWP_NOZORDER | SWP_SHOWWINDOW);
        }

        private static IntPtr CreateFrame(CanvasWindowMode mode, RECT bounds)
        {
            if (!s_frameRegistered)
            {
                s_frameProc = FrameWndProc;
                var wc = new WNDCLASSEX
                {
                    cbSize = Marshal.SizeOf<WNDCLASSEX>(),
                    lpfnWndProc = Marshal.GetFunctionPointerForDelegate(s_frameProc),
                    hInstance = GetModuleHandle(null),
                    hCursor = LoadCursor(IntPtr.Zero, IDC_ARROW),
                    lpszClassName = FrameClass,
                };
                if (RegisterClassEx(ref wc) == 0) throw new Win32Exception(Marshal.GetLastWin32Error(), "RegisterClassEx(frame)");
                s_frameRegistered = true;
            }
            int ex = WS_EX_APPWINDOW | (mode == CanvasWindowMode.OnTop ? WS_EX_TOPMOST : 0);
            IntPtr hwnd = CreateWindowEx(ex, FrameClass, "InfiniDesktop", WS_OVERLAPPEDWINDOW | WS_CLIPCHILDREN,
                                         bounds.Left, bounds.Top, bounds.Width, bounds.Height, IntPtr.Zero, IntPtr.Zero, GetModuleHandle(null), IntPtr.Zero);
            if (hwnd == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error(), "CreateWindowEx(frame)");
            try
            {
                // The taskbar button and Alt+Tab show the app's own icon, at the sizes Windows asks for.
                SendMessage(hwnd, WM_SETICON, (IntPtr)1, AppIcon.Large.Handle);
                SendMessage(hwnd, WM_SETICON, IntPtr.Zero, AppIcon.Small.Handle);
            }
            catch (Exception e) { Log.Info("Window icon: " + e.Message); }
            return hwnd;
        }

        private static IntPtr FrameWndProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
        {
            s_frames.TryGetValue(hwnd, out var self);
            switch (msg)
            {
                case 0x0014: return new IntPtr(1); // WM_ERASEBKGND: the canvas covers the client area
                case 0x0003: // WM_MOVE
                case 0x0005: // WM_SIZE
                    if (self != null && !self._changingFrame) { self.FitSurface(); self.FrameChanged?.Invoke(); }
                    break;
                case 0x0006: // WM_ACTIVATE (not WA_INACTIVE)
                    if (self != null && (wParam.ToInt64() & 0xFFFF) != 0) self.Activated?.Invoke();
                    break;
                case 0x0232: // WM_EXITSIZEMOVE
                    self?.BoundsSettled?.Invoke();
                    break;
                case 0x0007: // WM_SETFOCUS: the keyboard goes to the canvas
                    if (self != null && !self._source.IsDisposed) SetFocus(self._source.Handle);
                    return IntPtr.Zero;
                case 0x0010: // WM_CLOSE
                    if (self != null) { self.CloseRequested?.Invoke(); return IntPtr.Zero; }
                    break;
                case 0x0112: // WM_SYSCOMMAND
                {
                    int sc = (int)(wParam.ToInt64() & 0xFFF0);
                    if (self != null && sc == SC_MAXIMIZE) { self.SetBorderless(true); return IntPtr.Zero; }
                    if (self != null && sc == SC_RESTORE && self.Borderless && !IsIconic(hwnd)) { self.SetBorderless(false); return IntPtr.Zero; }
                    break;
                }
                case 0x0046: // WM_WINDOWPOSCHANGING: "always below" stays below every other window
                    if (self?.Target.WindowMode == CanvasWindowMode.OnBottom)
                    {
                        Marshal.WriteIntPtr(lParam, IntPtr.Size, HWND_BOTTOM);
                        int flagsOffset = 2 * IntPtr.Size + 16;
                        Marshal.WriteInt32(lParam, flagsOffset, Marshal.ReadInt32(lParam, flagsOffset) & ~(int)SWP_NOZORDER);
                    }
                    break;
                case 0x0024: // WM_GETMINMAXINFO: not smaller than a usable canvas
                    Marshal.WriteInt32(lParam, 24, 400);
                    Marshal.WriteInt32(lParam, 28, 300);
                    return IntPtr.Zero;
                case 0x02E0: // WM_DPICHANGED: take the size Windows suggests for the new monitor
                {
                    var r = Marshal.PtrToStructure<RECT>(lParam);
                    SetWindowPos(hwnd, IntPtr.Zero, r.Left, r.Top, r.Width, r.Height, SWP_NOZORDER | SWP_NOACTIVATE);
                    return IntPtr.Zero;
                }
            }
            return DefWindowProc(hwnd, msg, wParam, lParam);
        }

        /// <summary>The work area of the monitor <paramref name="hwnd"/> is mostly on.</summary>
        private static RECT WorkAreaOf(IntPtr hwnd)
        {
            var info = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
            IntPtr mon = MonitorFromWindow(hwnd, 2 /* MONITOR_DEFAULTTONEAREST */);
            return mon != IntPtr.Zero && GetMonitorInfo(mon, ref info) ? info.rcWork : GetPrimaryWorkArea();
        }

        private const int GWL_STYLE = -16, SW_SHOW = 5, SW_MINIMIZE = 6, SW_RESTORE = 9, SC_MAXIMIZE = 0xF030, SC_RESTORE = 0xF120;
        private const int WS_OVERLAPPEDWINDOW = 0x00CF0000, WS_CAPTION = 0x00C00000, WS_THICKFRAME = 0x00040000;
        private const int WS_EX_APPWINDOW = 0x00040000, WS_EX_TOPMOST = 0x00000008;
        private const uint SWP_FRAMECHANGED = 0x20, WM_SETICON = 0x0080;
        private static readonly IntPtr HWND_BOTTOM = new IntPtr(1), IDC_ARROW = new IntPtr(32512);

        [StructLayout(LayoutKind.Sequential)]
        private struct MONITORINFO { public int cbSize; public RECT rcMonitor; public RECT rcWork; public uint dwFlags; }

        [StructLayout(LayoutKind.Sequential)]
        private struct WINDOWPLACEMENT { public int length, flags, showCmd; public POINT ptMinPosition, ptMaxPosition; public RECT rcNormalPosition; }

        [DllImport("user32")] private static extern bool ShowWindow(IntPtr hwnd, int cmd);
        [DllImport("user32")] private static extern bool IsIconic(IntPtr hwnd);
        [DllImport("user32")] private static extern IntPtr SetFocus(IntPtr hwnd);
        [DllImport("user32")] private static extern bool GetClientRect(IntPtr hwnd, out RECT rect);
        [DllImport("user32")] private static extern bool ClientToScreen(IntPtr hwnd, ref POINT pt);
        [DllImport("user32")] private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);
        [DllImport("user32")] private static extern bool GetMonitorInfo(IntPtr monitor, ref MONITORINFO info);
        [DllImport("user32")] private static extern bool GetWindowPlacement(IntPtr hwnd, ref WINDOWPLACEMENT wp);
        [DllImport("user32")] private static extern IntPtr LoadCursor(IntPtr instance, IntPtr name);
        [DllImport("user32", CharSet = CharSet.Unicode)] private static extern IntPtr SendMessage(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

        // ───────────────────────── Desktop layer container ─────────────────────────

        private static IntPtr CreateContainer(IntPtr parent, int exStyle)
        {
            if (!s_classRegistered)
            {
                s_containerProc = ContainerWndProc;
                var wc = new WNDCLASSEX
                {
                    cbSize = Marshal.SizeOf<WNDCLASSEX>(),
                    lpfnWndProc = Marshal.GetFunctionPointerForDelegate(s_containerProc),
                    hInstance = GetModuleHandle(null),
                    lpszClassName = ContainerClass,
                };
                if (RegisterClassEx(ref wc) == 0) throw new Win32Exception(Marshal.GetLastWin32Error(), "RegisterClassEx");
                s_classRegistered = true;
            }

            IntPtr hwnd = CreateWindowEx(exStyle, ContainerClass, "InfiniDesktop", WS_CHILD | WS_VISIBLE | WS_CLIPCHILDREN | WS_CLIPSIBLINGS,
                                         0, 0, 1, 1, parent, IntPtr.Zero, GetModuleHandle(null), IntPtr.Zero);
            if (hwnd == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error(), "CreateWindowEx(container)");
            return hwnd;
        }

        private static IntPtr ContainerWndProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
        {
            const uint WM_ERASEBKGND = 0x14;
            if (msg == WM_ERASEBKGND) return new IntPtr(1); // the WPF child covers us entirely; skip the flash
            return DefWindowProc(hwnd, msg, wParam, lParam);
        }

        public void Dispose()
        {
            IntPtr parent = Target.Parent;
            if (!_source.IsDisposed)
            {
                _source.RootVisual = null;
                _source.Dispose();
            }
            if (_container != IntPtr.Zero)
            {
                s_frames.Remove(_container);
                if (IsWindow(_container)) DestroyWindow(_container);
            }

            // Let the wallpaper layer repaint where we were.
            if (parent != IntPtr.Zero && IsWindow(parent))
                RedrawWindow(parent, IntPtr.Zero, IntPtr.Zero, RDW_INVALIDATE | RDW_ERASE | RDW_ALLCHILDREN | RDW_UPDATENOW);
        }
    }
}
