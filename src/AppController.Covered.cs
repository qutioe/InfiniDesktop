using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using InfiniDesktop.Canvas;
using InfiniDesktop.Native;
using InfiniDesktop.Plugins;

namespace InfiniDesktop
{
    /// <summary>
    /// #77 (Phase 35, docs/phase35-decisions.md): nothing is drawn for a monitor whose canvas is covered (a full-screen game
    /// or video, a maximized window), and plugins are told when an instance can't be seen (covered, or scrolled well off
    /// screen) so they stop animating it. Plugins already understand that message (protocol "visibility"); InfiniDesktop
    /// never sent it before.
    /// </summary>
    internal sealed partial class AppController
    {
        private System.Windows.Threading.DispatcherTimer _coverTimer;
        private long _lastVisibilityUpdate;

        /// <summary>Every second: which monitors are covered.</summary>
        private void StartCoverWatch()
        {
            _coverTimer = new System.Windows.Threading.DispatcherTimer(TimeSpan.FromSeconds(1), System.Windows.Threading.DispatcherPriority.Background,
                (s, e) => CheckCovered(), _dispatcher);
            _coverTimer.Start();
            // …and at once when the foreground window changes, or a window is minimized, restored, moved or resized.
            _coverEventProc = (hook, evt, hwnd, idObject, idChild, thread, time) => { if (idObject == 0) CheckCoveredSoon(); };
            foreach (var (from, to) in new[] { (0x0003u, 0x0003u) /* FOREGROUND */, (0x000Bu, 0x000Bu) /* MOVESIZEEND */, (0x0016u, 0x0017u) /* MINIMIZESTART..END */ })
            {
                IntPtr h = SetWinEventHook(from, to, IntPtr.Zero, _coverEventProc, 0, 0, 0 /* WINEVENT_OUTOFCONTEXT */);
                if (h != IntPtr.Zero) _coverHooks.Add(h);
            }
        }

        private readonly List<IntPtr> _coverHooks = new List<IntPtr>();
        private WinEventProc _coverEventProc; // kept alive: Windows calls it
        private bool _coverCheckPosted;

        /// <summary>A burst of window events makes one check, after Windows has finished moving things.</summary>
        private void CheckCoveredSoon()
        {
            if (_coverCheckPosted) return;
            _coverCheckPosted = true;
            _dispatcher.BeginInvoke(new Action(() => { _coverCheckPosted = false; CheckCovered(); }), System.Windows.Threading.DispatcherPriority.Background);
        }

        private void StopCoverWatch()
        {
            _coverTimer?.Stop();
            foreach (var h in _coverHooks) UnhookWinEvent(h);
            _coverHooks.Clear();
        }

        private void CheckCovered()
        {
            if (_disposed) return;
            var covers = CoveringWindows();
            foreach (var view in _views.ToArray())
            {
                bool covered = _settings.PauseWhenCovered && view.Host != null && !view.Host.Framed && !view.Host.Minimized && covers.Any(r => Covers(r, view.Host.ScreenRect));
                if (covered == view.Covered) continue;
                view.Covered = covered;
                Log.Info($"{view.Label}: {(covered ? "covered by another window; not drawn, its plugins paused" : "showing again")}");
                if (!covered) WithView(view, InvalidateThisView); // whatever changed meanwhile
            }
            UpdatePluginVisibility();
        }

        /// <summary>A window covers the canvas when it hides at least 97% of it (a maximized window leaves the taskbar).</summary>
        internal static bool Covers(RECT window, RECT canvas)
        {
            long l = Math.Max(window.Left, canvas.Left), t = Math.Max(window.Top, canvas.Top);
            long r = Math.Min(window.Right, canvas.Right), b = Math.Min(window.Bottom, canvas.Bottom);
            if (r <= l || b <= t) return false;
            long area = (long)canvas.Width * canvas.Height;
            return area > 0 && (r - l) * (b - t) >= area * 0.97;
        }

        /// <summary>The rectangles of other programs' windows that could cover a canvas: visible, not minimized or cloaked, not the shell or an overlay.</summary>
        private static List<RECT> CoveringWindows()
        {
            var list = new List<RECT>();
            int self = Process.GetCurrentProcess().Id;
            EnumWindows((hwnd, _) =>
            {
                if (!IsWindowVisible(hwnd) || IsIconic(hwnd)) return true;
                GetWindowThreadProcessId(hwnd, out int pid);
                if (pid == self) return true;
                int ex = GetWindowLong(hwnd, -20 /* GWL_EXSTYLE */);
                if ((ex & 0x20 /* WS_EX_TRANSPARENT */) != 0) return true;                             // click-through overlays
                if ((ex & 0x80000 /* WS_EX_LAYERED */) != 0 && (ex & 0x8 /* WS_EX_TOPMOST */) != 0) return true; // e.g. game overlays
                if (DwmGetWindowAttribute(hwnd, 14 /* DWMWA_CLOAKED */, out int cloaked, 4) == 0 && cloaked != 0) return true;
                var cls = new StringBuilder(64); GetClassNameRaw(hwnd, cls, 64);
                string c = cls.ToString();
                if (c == "Progman" || c == "WorkerW" || c == "Shell_TrayWnd" || c == "Shell_SecondaryTrayWnd") return true;
                if (LiveWindows.LiveNative.Bounds(hwnd) is RECT r && r.Width > 0 && r.Height > 0) list.Add(r);
                return true;
            }, IntPtr.Zero);
            return list;
        }

        /// <summary>From the frame loop, at most every 100 ms: plugins scrolled into or out of view hear about it promptly.</summary>
        private void UpdatePluginVisibilitySoon()
        {
            long now = Stopwatch.GetTimestamp();
            if (now - _lastVisibilityUpdate < Stopwatch.Frequency / 10) return;
            UpdatePluginVisibility();
        }

        /// <summary>
        /// Tells each running plugin instance whether it can be seen: on a view that isn't covered, within a screen's
        /// width of what that view shows (so one about to scroll in is already drawing), or in a portal or pinned there.
        /// </summary>
        private void UpdatePluginVisibility()
        {
            _lastVisibilityUpdate = Stopwatch.GetTimestamp();
            if (_plugins == null) return;
            foreach (var inst in _plugins.Instances.ToArray())
            {
                if (!inst.Live) continue;
                if (inst.Minimized) { _plugins.SetVisible(inst, false); continue; } // Phase 36: folded to its icon
                bool visible = false;
                foreach (var view in _views)
                {
                    if (view.Covered || view.Host == null || view.Host.Minimized) continue;
                    if (view.PinnedPlugins.Contains(inst) || view.Portals.Any(p => p.Scene == inst.Scene)) { visible = true; break; }
                    if (inst.Scene != view.Scene || inst.Item == null || view.Camera == null) continue;
                    var near = view.Camera.ViewRect;
                    near = new CanvasRect(near.X - near.Width, near.Y - near.Height, near.Width * 3, near.Height * 3);
                    if (inst.Item.Bounds.Intersects(near)) { visible = true; break; }
                }
                _plugins.SetVisible(inst, visible);
            }
        }

        [DllImport("user32")] private static extern bool IsWindowVisible(IntPtr hwnd);
        [DllImport("user32")] private static extern bool IsIconic(IntPtr hwnd);
        [DllImport("user32")] private static extern int GetWindowLong(IntPtr hwnd, int index);
        [DllImport("user32")] private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out int pid);
        [DllImport("user32", EntryPoint = "GetClassNameW", CharSet = CharSet.Unicode)] private static extern int GetClassNameRaw(IntPtr hwnd, StringBuilder name, int max);
        [DllImport("dwmapi")] private static extern int DwmGetWindowAttribute(IntPtr hwnd, int attr, out int value, int size);
        private delegate void WinEventProc(IntPtr hook, uint evt, IntPtr hwnd, int idObject, int idChild, uint thread, uint time);
        [DllImport("user32")] private static extern IntPtr SetWinEventHook(uint min, uint max, IntPtr module, WinEventProc proc, uint pid, uint thread, uint flags);
        [DllImport("user32")] private static extern bool UnhookWinEvent(IntPtr hook);
        private delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr lParam);
        [DllImport("user32")] private static extern bool EnumWindows(EnumWindowsProc proc, IntPtr lParam);
    }
}
