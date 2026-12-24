using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows.Threading;
using InfiniDesktop.Canvas;
using InfiniDesktop.Input;
using InfiniDesktop.Navigation;

namespace InfiniDesktop
{
    /// <summary>
    /// Touch on the canvas (Phase 6 decision E2). Fingers on the canvas window arrive as WM_POINTER messages; we take the
    /// touch ones (pen and mouse keep their usual path), so Windows doesn't also turn them into mouse input. The gestures
    /// become the same pointer events the mouse hook queues, so breadcrumb, portals, plugins and the corner map all work
    /// by touch too; only a finger drag differs from a mouse drag (it pans even when it starts on an icon).
    ///
    /// When Explorer's own icons are showing, its icon window covers ours and gets the touches instead; Windows then
    /// turns them into mouse input, which the hook handles as clicks and drags (no two-finger gestures).
    /// </summary>
    internal sealed partial class AppController : ITouchGestureSink
    {
        private const int WM_POINTERUPDATE = 0x0245, WM_POINTERDOWN = 0x0246, WM_POINTERUP = 0x0247, WM_POINTERCAPTURECHANGED = 0x024C;
        private const int WM_POINTER_FIRST = 0x0241 /* WM_NCPOINTERUPDATE */, WM_POINTER_LAST = 0x0253 /* WM_POINTERROUTEDOUT */;
        private const int PT_TOUCH = 2;

        private TouchGestures _touch;
        private bool _holdOnCornerMap; // Phase 40
        private DispatcherTimer _holdTimer;
        private RawTouchInput _rawTouch;
        private Native.RECT? _touchMonitor;
        private bool _rawTwo, _ignoreHookTouch;
        private double _rawTwoEnded = double.NegativeInfinity, _lastRawFrame;
        private bool _touchFromHook;                                                        // the active touch came through the mouse hook
        private readonly System.Collections.Generic.HashSet<int> _passedThrough = new System.Collections.Generic.HashSet<int>(); // pointer ids left to Windows
        private readonly System.Collections.Generic.HashSet<int> _rawIds = new System.Collections.Generic.HashSet<int>();

        /// <summary>Two-finger gestures read the touchscreen directly (see <see cref="RawTouchInput"/>).</summary>
        private void InitTouch()
        {
            _touchMonitor = RawTouchInput.TouchMonitor();
            if (_touchMonitor == null) { Log.Info("No touchscreen yet (one-finger touch still works; two-finger gestures start with the first touch)"); return; }
            Log.Info($"Touchscreen on the monitor at {_touchMonitor}");
            _rawTouch = new RawTouchInput();
            _controlWindow.AddHook(_rawTouch.WndProc);
            _rawTouch.Contacts += OnRawContacts;
            _rawTouch.Register(_controlWindow.Handle);
        }

        private (int x, int y) RawToScreen((double x, double y) p)
        {
            var m = _touchMonitor.Value;
            return ((int)(m.Left + p.x * m.Width), (int)(m.Top + p.y * m.Height));
        }

        /// <summary>
        /// The touchscreen's contacts changed. Two or more fingers starting on the canvas take over from the mouse emulation
        /// (which only reports the first finger) until all of them lift; one finger is left to the emulation.
        /// </summary>
        private void OnRawContacts(System.Collections.Generic.IReadOnlyDictionary<int, (double x, double y)> contacts)
        {
            EnsureTouch();
            double t = Now();
            _lastRawFrame = t;
            if (!_rawTwo)
            {
                if (contacts.Count < 2) return;
                var first = RawToScreen(System.Linq.Enumerable.First(contacts.Values));
                if (!IsCanvasPoint(new Native.POINT(first.x, first.y))) return; // fingers on another window (the control surface…)
                _rawTwo = true;
                _ignoreHookTouch = _touch.IsActive && _touchFromHook; // the emulated first finger's remaining events (until its release)
                _touch.Cancel(t);
                _rawIds.Clear();
                Log.Info($"Touch: {contacts.Count} fingers");
            }
            foreach (var id in System.Linq.Enumerable.ToList(_rawIds))
                if (!contacts.ContainsKey(id)) { _rawIds.Remove(id); _touch.Up(1000 + id, 0, 0, t); }
            foreach (var kv in contacts)
            {
                var (x, y) = RawToScreen(kv.Value);
                if (_rawIds.Add(kv.Key)) _touch.Down(1000 + kv.Key, x, y, t);
                else _touch.Move(1000 + kv.Key, x, y, t);
            }
            if (contacts.Count == 0) { _rawTwo = false; _rawTwoEnded = t; }
            else if (!_holdTimer.IsEnabled) _holdTimer.Start(); // its watchdog notices if the last frame never comes
            EnsureRenderLoop();
        }

        private IntPtr TouchWndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (msg < WM_POINTER_FIRST || msg > WM_POINTER_LAST) return IntPtr.Zero;
            // #64: WPF's pointer input is on (for the control surface), but the canvas keeps Windows' own handling of every
            // pointer message it doesn't take: Windows turns them into mouse input, which the hook reads, as before.
            IntPtr ToWindows(ref bool h) { h = true; return Native.NativeMethods.DefWindowProc(hwnd, (uint)msg, wParam, lParam); }
            int id = (int)(wParam.ToInt64() & 0xFFFF);
            if (msg == WM_POINTERCAPTURECHANGED)
            {
                _touch?.Cancel(Now());
                return ToWindows(ref handled);
            }
            if (msg != WM_POINTERDOWN && msg != WM_POINTERUPDATE && msg != WM_POINTERUP) return ToWindows(ref handled);
            if (!GetPointerType((uint)id, out int type) || type != PT_TOUCH) return ToWindows(ref handled);

            // Screen pixels (we're per-monitor DPI aware), as the mouse hook reports them.
            int x = (short)(lParam.ToInt64() & 0xFFFF), y = (short)((lParam.ToInt64() >> 16) & 0xFFFF);
            EnsureTouch();
            // A menu or rename box is open: Windows gets this finger, all of it (down to up), so a tap dismisses the menu.
            if (msg == WM_POINTERDOWN && _claimsSuspended) _passedThrough.Add(id);
            if (_passedThrough.Contains(id)) { if (msg == WM_POINTERUP) _passedThrough.Remove(id); return ToWindows(ref handled); }
            double t = Now();
            if (msg == WM_POINTERDOWN) _touchFromHook = false;
            switch (msg)
            {
                case WM_POINTERDOWN: _touch.Down(id, x, y, t); break;
                case WM_POINTERUPDATE: _touch.Move(id, x, y, t); break;
                case WM_POINTERUP: _touch.Up(id, x, y, t); break;
            }
            if (_touch.IsActive) { if (!_holdTimer.IsEnabled) _holdTimer.Start(); }
            else _holdTimer.Stop();
            handled = true; // no mouse promotion: the gesture is ours
            return IntPtr.Zero;
        }

        /// <summary>
        /// A finger on the desktop, as Windows' mouse emulation reported it to the hook (the usual case: Explorer's window
        /// lies over the canvas and gets the touch). One contact only; the recognizer turns it into canvas gestures.
        /// </summary>
        private bool TouchFromHook(PointerEvent ev, double t)
        {
            EnsureTouch();
            if (_rawTouch == null && ev.Kind == PointerEventKind.Down) InitTouch(); // a touchscreen attached after startup
            // Windows may deliver the first finger's emulated press late (at release): not a tap after a two-finger gesture.
            if (ev.Kind == PointerEventKind.Down && t - _rawTwoEnded < 0.4) _ignoreHookTouch = true;
            if (_rawTwo || _ignoreHookTouch)
            {
                // Two fingers are being read from the touchscreen directly: the emulated first finger is ignored to its end.
                if (ev.Kind == PointerEventKind.Up) _ignoreHookTouch = false;
                return ev.Kind == PointerEventKind.Down || ev.Kind == PointerEventKind.Move || ev.Kind == PointerEventKind.Up || ev.Kind == PointerEventKind.TouchHold;
            }
            const int Id = 1;
            switch (ev.Kind)
            {
                case PointerEventKind.Down: _touchFromHook = true; _touch.Down(Id, ev.X, ev.Y, t); break;
                case PointerEventKind.TouchHold: _touchFromHook = true; _touch.DownHeld(Id, ev.X, ev.Y, t); break;
                case PointerEventKind.Move: _touch.Move(Id, ev.X, ev.Y, t); break;
                case PointerEventKind.Up: _touch.Up(Id, ev.X, ev.Y, t); break;
                default: return false;
            }
            if (_touch.IsActive) { if (!_holdTimer.IsEnabled) _holdTimer.Start(); }
            else _holdTimer.Stop();
            return true;
        }

        private void EnsureTouch()
        {
            if (_touch != null) return;
            _touch = new TouchGestures(this) { DoubleTapSeconds = GetDoubleClickTime() / 1000.0 };
            _holdTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(50), DispatcherPriority.Input, (s, e) => TouchTick(), _dispatcher);
            _holdTimer.Stop();
        }

        private void TouchTick()
        {
            double t = Now();
            if (_rawTwo && t - _lastRawFrame > 0.5)
            {
                // The touchscreen went quiet mid-gesture (secure desktop, unplugged, a read error): end it.
                Log.Info("Touch: two-finger gesture lost");
                _rawTwo = false;
                _rawIds.Clear();
                _rawTwoEnded = t;
                _touch?.Cancel(t);
            }
            if (_touch == null || (!_touch.IsActive && !_rawTwo)) { _holdTimer?.Stop(); return; }
            _touch.Tick(t);
        }

        /// <summary>A gesture was abandoned (lost button-up, secure desktop): forget any touch in progress.</summary>
        private void ResetTouch()
        {
            double t = Now();
            if (_touch?.IsActive == true) _touch.Cancel(t);
            _rawTwo = false;
            _rawIds.Clear();
            _ignoreHookTouch = false;
            _holdTimer?.Stop();
            _cornerPress = null;
            _cornerDragging = false;
            _renderer.CornerMapFrozen = null;
        }


        private static double Now() => Stopwatch.GetTimestamp() / TicksPerSecond;

        private void Queue(PointerEventKind kind, int x, int y, double t, bool panOnly = false)
        {
            _mouse.Events.Enqueue(new PointerEvent(kind, x, y, (long)(t * TicksPerSecond), InputModifiers.None, 0, panOnly));
            EnsureRenderLoop();
        }

        // ───────────────────────── Gestures → pointer events ─────────────────────────

        void ITouchGestureSink.Tap(int x, int y, double t)
        {
            Log.Info($"Touch: tap at ({x},{y})");
            Queue(PointerEventKind.Down, x, y, t);
            Queue(PointerEventKind.Up, x, y, t);
        }

        void ITouchGestureSink.PanBegin(int x, int y, double t) => Queue(PointerEventKind.Down, x, y, t, panOnly: true);
        void ITouchGestureSink.PanMove(int x, int y, double t) => Queue(PointerEventKind.Move, x, y, t);
        void ITouchGestureSink.PanEnd(int x, int y, double t) => Queue(PointerEventKind.Up, x, y, t);

        void ITouchGestureSink.HoldBegin(int x, int y, double t)
        {
            Log.Info($"Touch: hold at ({x},{y})");
            // Phase 40: a finger held on the corner map picks up a window, a note or the selected icons, as the middle button does.
            _holdOnCornerMap = CornerMapPoint(x, y) != null;
            if (_holdOnCornerMap) { Queue(PointerEventKind.MiddleDown, x, y, t); return; }
            Queue(PointerEventKind.Down, x, y, t); // presses (selects) what's there, ready to be dragged
        }

        void ITouchGestureSink.HoldMove(int x, int y, double t) => Queue(PointerEventKind.Move, x, y, t);

        void ITouchGestureSink.HoldEnd(int x, int y, double t, bool moved)
        {
            if (_holdOnCornerMap) { _holdOnCornerMap = false; Queue(PointerEventKind.MiddleUp, x, y, t); return; } // Phase 40
            Queue(PointerEventKind.Up, x, y, t);
            if (!moved) Queue(PointerEventKind.ContextMenu, x, y, t); // hold and lift = right-click (E1)
        }

        void ITouchGestureSink.Swipe(int direction)
        {
            Log.Info($"Touch: two-finger swipe {(direction > 0 ? "to the next" : "to the previous")} sibling");
            _dispatcher.BeginInvoke(new Action(() =>
            {
                if (_nav == null || _currentFolder == null || _zones.EditMode) return;
                NavigateTo(_nav.Sibling(_currentFolder, direction), direction > 0 ? TransitionKind.Forward : TransitionKind.Back);
            }));
        }

        void ITouchGestureSink.Pinch(int direction, int x, int y)
        {
            Log.Info($"Touch: {(direction > 0 ? "spread" : "pinch")} at ({x},{y})");
            _dispatcher.BeginInvoke(new Action(() =>
            {
                if (_views.Count > 1) FocusView(ViewAt(x, y)); // #14: the monitor under the fingers
                if (_nav == null || _currentFolder == null || _zones.EditMode) return;
                if (direction < 0) { NavigateTo(_nav.Parent(_currentFolder), TransitionKind.Back); return; }
                // Spread: into the folder between the fingers, like the wheel's "in" over a folder icon.
                var (cx, cy) = ScreenToCanvas(x, y);
                if (!CanTouchCanvasAt(x, y)) return;
                var item = _scene.HitTest(cx, cy);
                if (item == null || !(item.IsFolder || item.Kind == CanvasItemKind.VirtualDesktop))
                {
                    // Small icons are rarely exactly between two fingertips: take the nearest folder within reach.
                    const double Reach = 80;
                    double best = Reach * Reach;
                    var near = new System.Collections.Generic.List<CanvasItem>();
                    _scene.Query(new CanvasRect(cx - Reach, cy - Reach, 2 * Reach, 2 * Reach), near);
                    foreach (var i in near)
                    {
                        if (!(i.Kind == CanvasItemKind.File && i.IsFolder || i.Kind == CanvasItemKind.VirtualDesktop) || i.Hidden) continue;
                        double dx = i.X + i.Size / 2 - cx, dy = i.Y + i.Size / 2 - cy, d = dx * dx + dy * dy;
                        if (d < best) { best = d; item = i; }
                    }
                }
                if (item != null && (item.Kind == CanvasItemKind.File && item.IsFolder || item.Kind == CanvasItemKind.VirtualDesktop)) NavigateTo(item.Path, TransitionKind.Forward);
            }));
        }

        [DllImport("user32")] private static extern bool GetPointerType(uint pointerId, out int pointerType);
    }
}
