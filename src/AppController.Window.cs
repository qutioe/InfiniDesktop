using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Threading;
using InfiniDesktop.Native;
using InfiniDesktop.Shell;
using static InfiniDesktop.Native.NativeMethods;

namespace InfiniDesktop
{
    /// <summary>
    /// #5 (Phase 14, docs/phase14-menus-decisions.md): the canvas on the desktop, or in a window of its own (an ordinary
    /// one, one always below other windows, or one always on top). In a window the real desktop is Windows' own again.
    /// Maximizing the window removes its frame; F11 toggles that, Esc leaves it, and resting the pointer at the top edge
    /// shows a small strip with Restore / Minimize / Close.
    /// </summary>
    internal sealed partial class AppController
    {

        /// <summary>The active view's (#14: per monitor). Another monitor starts on the desktop.</summary>
        public CanvasWindowMode WindowMode => CanvasWindowModes.Parse(_v.Record != null ? _v.Record.WindowMode : _settings.WindowMode);

        private int[] WindowBoundsSetting
        {
            get => _v.Record != null ? _v.Record.WindowBounds : _settings.WindowBounds;
            set { if (_v.Record != null) _v.Record.WindowBounds = value; else _settings.WindowBounds = value; }
        }

        private bool WindowBorderlessSetting
        {
            get => _v.Record != null ? _v.Record.WindowBorderless : _settings.WindowBorderless;
            set { if (_v.Record != null) _v.Record.WindowBorderless = value; else _settings.WindowBorderless = value; }
        }

        /// <summary>The canvas is in a framed window (not the --windowed debug popup).</summary>
        private bool InWindow => !_windowed && WindowMode != CanvasWindowMode.Desktop;

        /// <summary>False with --windowed (the debug popup has no modes).</summary>
        public bool WindowModesAvailable => !_windowed;

        public void SetWindowMode(CanvasWindowMode mode)
        {
            if (_windowed || mode == WindowMode) return;
            bool wasWindow = InWindow;
            if (wasWindow && _host?.Framed == true) SaveWindowBounds();
            if (_v.Record != null) _v.Record.WindowMode = mode.ToString();
            else _settings.WindowMode = mode.ToString();
            _settings.Save();
            Log.Info($"Canvas window mode{(_v.Main ? "" : " on " + _v.Label)}: {mode}");
            // In a window, the desktop is Windows' own again: its icons come back if we were hiding them.
            if (InWindow && _v.Main) ExplorerDesktopIcons.RestoreIfHiddenByUs(); // (the main monitor's canvas decides, #14)
            Attach();
            if (!InWindow && _v.Main) EnforceExplorerIconsPreference();
            UpdateStripTimer();
            NotifySurfaceState();
            SurfacePlacementChanged();
        }

        private DesktopLayerTarget FramedTarget() => new DesktopLayerTarget { Mode = DesktopLayerMode.Framed, WindowMode = WindowMode };

        /// <summary>Where the window opens: where it was last (if that is still on a monitor), else 3/4 of the main work area.</summary>
        private RECT SavedWindowBounds()
        {
            if (WindowBoundsSetting is int[] b && b.Length == 4)
            {
                var r = new RECT { Left = b[0], Top = b[1], Right = b[0] + b[2], Bottom = b[1] + b[3] };
                if (MonitorFromRect(ref r, 0 /* MONITOR_DEFAULTTONULL */) != IntPtr.Zero) return r;
            }
            RECT work = _v.Monitor?.WorkArea ?? GetPrimaryWorkArea(); // on its own monitor
            int w = work.Width * 3 / 4, h = work.Height * 3 / 4;
            int x = work.Left + (work.Width - w) / 2, y = work.Top + (work.Height - h) / 2;
            return new RECT { Left = x, Top = y, Right = x + w, Bottom = y + h };
        }

        /// <summary>A new framed host: its events.</summary>
        private void HookFrame(DesktopHostWindow host)
        {
            host.FrameChanged += Bound(OnFrameChanged);
            host.BoundsSettled += Bound(SaveWindowBounds);
            var close = Bound(ConfirmCloseWindow);
            host.CloseRequested += () => _dispatcher.BeginInvoke(close);
            var view = _v;
            host.Activated += () => FocusView(view); // the keyboard follows a canvas window brought to the front (Alt+Tab, its title bar)
            host.AddHook(CanvasKeyHook);
        }

        /// <summary>The framed window moved, resized, minimized or came back: the canvas follows.</summary>
        private void OnFrameChanged()
        {
            if (_host == null || !_host.Framed) return;
            if (_host.Minimized) { _view = null; PublishSnapshots(); HideTitleStrip(); OwnSurface(); return; } // nothing to click on
            float dpi = ViewScale();
            if (!_host.ScreenRect.Equals(_viewportRect) || dpi != _dpiScale)
            {
                UpdateViewport();
                Invalidate();
                SurfacePlacementChanged();
            }
            Invalidate(); // back from minimized, or moved: draw it (cheap when nothing changed)
            PublishView();
            UpdateStripTimer();
            OwnSurface();
        }

        private void SaveWindowBounds()
        {
            if (_host == null || !_host.Framed) return;
            RECT r = _host.WindowBounds;
            if (r.Width < 200 || r.Height < 150) return;
            WindowBoundsSetting = new[] { r.Left, r.Top, r.Width, r.Height };
            WindowBorderlessSetting = _host.Borderless;
            _settings.Save();
        }

        /// <summary>The window's close button (or Alt+F4 on it): the same question as Exit on the control surface.</summary>
        private void ConfirmCloseWindow()
        {
            if (_host != null) ShellContextMenu.ForceForeground(_host.Handle);
            bool suspended = _claimsSuspended;
            _claimsSuspended = true; // the dialog's buttons must get the clicks
            try
            {
                var answer = MessageBox.Show("Exit InfiniDesktop?\n\nThe canvas closes until you start InfiniDesktop again.",
                                             "InfiniDesktop", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No);
                if (answer != MessageBoxResult.Yes) return;
            }
            finally { _claimsSuspended = suspended; }
            Log.Info("Exit chosen by closing the canvas window");
            Application.Current.Shutdown();
        }

        /// <summary>Keys typed into the framed window go where the control window's keys go.</summary>
        private IntPtr CanvasKeyHook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            const int WM_KEYDOWN = 0x0100, WM_KEYUP = 0x0101, WM_CHAR = 0x0102, WM_SYSKEYDOWN = 0x0104, WM_SYSKEYUP = 0x0105;
            if (msg == WM_KEYDOWN || msg == WM_KEYUP || msg == WM_CHAR || msg == WM_SYSKEYDOWN || msg == WM_SYSKEYUP)
                return ControlWndProcCore(msg, wParam, lParam, ref handled);
            return IntPtr.Zero;
        }

        /// <summary>A click on the canvas takes the keyboard, like a click on the real desktop (or on a window).</summary>
        private void TakeKeyboard()
        {
            if (_host?.Framed == true) ShellContextMenu.ForceForeground(_host.Handle);
            else if (!TaskbarButton.Is(GetForegroundWindow())) ShellContextMenu.ForceForeground(_controlWindow.Handle); // (Phase 44: a stand-in has it: keys come here all the same)
        }

        /// <summary>F11, the window's maximize button, the strip's Restore: the frame goes or comes back.</summary>
        private void ToggleBorderless()
        {
            if (_host?.Framed != true) return;
            _host.SetBorderless(!_host.Borderless);
            if (!_host.Borderless) HideTitleStrip();
            UpdateStripTimer();
        }

        // ───────────────────────── The strip at the top edge ─────────────────────────

        private void UpdateStripTimer()
        {
            bool want = _host?.Framed == true && _host.Borderless && !_host.Minimized;
            if (!want) { _stripTimer?.Stop(); HideTitleStrip(); return; }
            if (_stripTimer == null)
            {
                _stripTimer = new DispatcherTimer(DispatcherPriority.Background, _dispatcher) { Interval = TimeSpan.FromMilliseconds(100) };
                var check = Bound(CheckTitleStrip);
                _stripTimer.Tick += (s, e) => check();
            }
            _stripTimer.Start();
        }

        private void CheckTitleStrip()
        {
            if (_host?.Framed != true || !_host.Borderless || _host.Minimized || !GetCursorPos(out POINT p)) { HideTitleStrip(); return; }
            long now = System.Diagnostics.Stopwatch.GetTimestamp();
            double Seconds(long since) => (now - since) / (double)System.Diagnostics.Stopwatch.Frequency;
            RECT area = _host.ScreenRect;

            if (_titleStrip?.IsVisible != true)
            {
                bool atTop = p.Y <= area.Top + 1 && p.X >= area.Left && p.X < area.Right;
                if (!atTop) { _topEdgeSince = 0; return; }
                if (_topEdgeSince == 0) { _topEdgeSince = now; return; }
                if (Seconds(_topEdgeSince) < 0.25) return; // resting there, not passing by
                if (_titleStrip == null) _titleStrip = new TitleStrip(Bound(ToggleBorderless), Bound(() => { HideTitleStrip(); _host?.Minimize(); }), Bound(() => { HideTitleStrip(); ConfirmCloseWindow(); }));
                _titleStrip.ShowAt(area);
                _stripAwaySince = 0;
                return;
            }

            RECT s = _titleStrip.ScreenRect;
            int margin = (int)(30 * _dpiScale);
            bool near = p.X >= s.Left - margin && p.X < s.Right + margin && p.Y >= s.Top - margin && p.Y < s.Bottom + margin;
            if (near) { _stripAwaySince = 0; return; }
            if (_stripAwaySince == 0) { _stripAwaySince = now; return; }
            if (Seconds(_stripAwaySince) > 0.6) HideTitleStrip();
        }

        private void HideTitleStrip()
        {
            _topEdgeSince = 0;
            if (_titleStrip?.IsVisible == true) _titleStrip.Hide();
        }

        /// <summary>
        /// The control surface stays above a canvas window ("in a window", "always on top") by being owned by it. Not when
        /// the window is kept below everything (the surface would go down with it), nor on the desktop. Owned windows die
        /// with their owner, so the surface is let go before a host is destroyed.
        /// </summary>
        private void OwnSurface()
        {
            if (_surfaceWindow == null) return;
            IntPtr surface = new System.Windows.Interop.WindowInteropHelper(_surfaceWindow).Handle;
            if (surface == IntPtr.Zero) return;
            // #14: the focused monitor's canvas window, if it's a visible one (an owned window hides with a minimized owner).
            var view = _focused ?? _v;
            var host = view.Host;
            var mode = WithView(view, () => WindowMode);
            bool own = host?.Framed == true && !host.Minimized && mode != CanvasWindowMode.OnBottom;
            IntPtr owner = own ? host.Handle : IntPtr.Zero;
            if (GetWindowLongPtr(surface, -8) != owner) SetWindowLongPtr(surface, -8 /* GWLP_HWNDPARENT */, owner);
            // Above its owner now, and in the topmost band with an always-on-top canvas.
            bool top = own && mode == CanvasWindowMode.OnTop;
            if (_surfaceWindow.Topmost != top) _surfaceWindow.Topmost = top;
            if (own) SetWindowPos(surface, top ? new IntPtr(-1) : IntPtr.Zero, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
        }

        /// <summary>Before <paramref name="host"/> is destroyed: the surface must not be its owned window (it would go with it).</summary>
        private void ReleaseSurfaceFrom(DesktopHostWindow host)
        {
            if (_surfaceWindow == null || host == null) return;
            IntPtr surface = new System.Windows.Interop.WindowInteropHelper(_surfaceWindow).Handle;
            if (surface != IntPtr.Zero && GetWindowLongPtr(surface, -8) == host.Handle) SetWindowLongPtr(surface, -8, IntPtr.Zero);
        }

        /// <summary>
        /// "Always on top" steps out of the topmost band while a dialog, menu or rename box is up (everything that suspends the
        /// canvas's clicks), so it can't open behind the canvas. Nothing moves on screen.
        /// </summary>
        private void KeepOnTop(bool on)
        {
            foreach (var view in _views.Count > 0 ? _views.ToArray() : new[] { _v }) // #14: every monitor's
            {
                var host = view.Host;
                if (host?.Framed != true || WithView(view, () => WindowMode) != CanvasWindowMode.OnTop) continue;
                SetWindowPos(host.Handle, on ? new IntPtr(-1) /* HWND_TOPMOST */ : new IntPtr(-2) /* HWND_NOTOPMOST */, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
            }
        }

        [DllImport("user32")] private static extern IntPtr MonitorFromRect(ref RECT rect, uint flags);
    }
}
