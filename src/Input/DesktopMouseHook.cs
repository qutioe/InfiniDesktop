using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using InfiniDesktop.Native;
using static InfiniDesktop.Native.NativeMethods;

namespace InfiniDesktop.Input
{
    /// <summary>History: a mouse side button was clicked; Delta is −1 (back) or +1 (forward).</summary>
    /// <summary>RightDown: a right-button drag began (backlog #21); its moves and release follow as Move / Up.</summary>
    internal enum PointerEventKind { Down, Move, Up, ContextMenu, Wheel, History, TouchHold, RightDown, MiddleDown /* Phase 40: on a corner map */, MiddleUp }

    internal readonly struct PointerEvent
    {
        public readonly PointerEventKind Kind;
        public readonly int X, Y;          // screen pixels
        public readonly long Timestamp;    // Stopwatch ticks
        public readonly InputModifiers Modifiers; // keyboard state at the time of the event (Down, Up, ContextMenu)
        public readonly int Delta;                // Wheel: WHEEL_DELTA units (120 per notch), positive = away from the user
        /// <summary>Down from a finger drag (Phase 6 E2): on the canvas it pans even when it starts on an icon.</summary>
        public readonly bool PanOnly;
        /// <summary>Windows made this mouse event from a finger (Phase 6 E2): the owner reads it as touch, not as a mouse.</summary>
        public readonly bool FromTouch;
        /// <summary>Up that ends a right-drag without a real release (the left button was pressed, or the button was found up): no menu.</summary>
        public readonly bool Cancelled;
        public PointerEvent(PointerEventKind kind, int x, int y, long ts, InputModifiers mods = InputModifiers.None, int delta = 0, bool panOnly = false, bool fromTouch = false, bool cancelled = false)
        { Kind = kind; X = x; Y = y; Timestamp = ts; Modifiers = mods; Delta = delta; PanOnly = panOnly; FromTouch = fromTouch; Cancelled = cancelled; }
    }

    /// <summary>
    /// Why a hook: the canvas sits *behind* Explorer's desktop icon ListView, which covers the whole desktop
    /// and receives all mouse input. So we watch input globally (WH_MOUSE_LL) and claim a left-button drag
    /// only when it starts on blank desktop space over the canvas: not on a real desktop icon, not on a placeholder
    /// icon, and not on any other window. Claimed button events are swallowed, so Explorer doesn't start a rubber-band
    /// selection. Moves always pass through (swallowing them would freeze the cursor).
    ///
    /// Runs on its own thread with its own message loop, so a busy UI thread can't stall system-wide mouse
    /// input. Events go to a queue the UI thread drains once per frame; <see cref="DragStarted"/> /
    /// <see cref="DragEnded"/> are raised on the hook thread to wake the UI.
    /// </summary>
    internal sealed class DesktopMouseHook : IDisposable
    {
        /// <summary>Decides, on the hook thread, whether a screen point belongs to the canvas. Must be fast and thread-safe.</summary>
        public Func<POINT, bool> IsCanvasPoint;

        public event Action DragStarted;
        public event Action DragEnded;

        public ConcurrentQueue<PointerEvent> Events { get; } = new ConcurrentQueue<PointerEvent>();

        private readonly Thread _thread;
        private readonly ManualResetEventSlim _started = new ManualResetEventSlim();
        private LowLevelMouseProc _proc; // keep the delegate alive while the hook is installed
        private IntPtr _hook;
        private uint _threadId;
        private volatile bool _dragging;

        /// <summary>
        /// When true, button-up mouse moves are reported through <see cref="Hover"/> (on the hook thread) for hover
        /// effects. The owner keeps it off when nothing on the canvas reacts to hover.
        /// </summary>
        public volatile bool TrackHover;
        public event Action<POINT> Hover;

        /// <summary>
        /// Phase 20 (#11): canvas icons are being dragged out to another program (a Windows drag-and-drop). Windows never saw
        /// the claimed press, so the drag-and-drop asks this hook whether the button is still down; and the release is
        /// let through (still reported) so the drop happens at once, where it is.
        /// </summary>
        public volatile bool PassLeftUp;
        /// <summary>
        /// #11: the extra info of the left-button press InfiniDesktop injects when a drag goes out to another program, so that
        /// Windows (which never saw the claimed press) knows the button is down. The hook lets it through untouched.
        /// </summary>
        public static readonly IntPtr DragOutPressMarker = (IntPtr)0x1D0D0D0D;

        /// <summary>
        /// Phase 40: where a middle-button press is taken (the corner maps, screen pixels; set by the owner). Anywhere else the
        /// middle button goes on to Windows untouched.
        /// </summary>
        public volatile RECT[] MiddleAreas = new RECT[0];
        private volatile bool _middleDragging;

        /// <summary>The left button's claimed drag is still under way (its release hasn't come).</summary>
        public bool LeftDragging => _dragging && !_rightDragging && !_touchHold;

        /// <summary>Forget an in-progress drag whose button-up was never seen (called from the UI thread).</summary>
        public void CancelDrag()
        {
            if (_rightDragging) _rightCancelled = true; // its button-up, if it still comes, opens no menu
            _middleDragging = false;
            _rightDragging = false;
            _dragging = false;
            _touchHold = false;
            // A claimed right press whose release was lost: its later moves mustn't turn into a box (state owned by the hook thread).
            Post(() => { if (_rightClaimed) _rightCancelled = true; _rightDragging = false; });
        }


        /// <summary>
        /// Stay well under LowLevelHooksTimeout (default ~300 ms on Win10+). Past this, Windows may already have forwarded
        /// the press to the next hook / target window.
        /// </summary>
        private const double MaxClaimDecisionMs = 200;

        private readonly ConcurrentQueue<Action> _work = new ConcurrentQueue<Action>();

        /// <summary>Runs <paramref name="work"/> on the hook thread (for state only the hook thread touches).</summary>
        public void Post(Action work)
        {
            _work.Enqueue(work);
            PostThreadMessage(_threadId, WM_APP, IntPtr.Zero, IntPtr.Zero);
        }

        private const int WM_APP = 0x8000;

        public DesktopMouseHook()
        {
            _thread = new Thread(Run) { IsBackground = true, Name = "DesktopMouseHook" };
            _thread.Start();
            _started.Wait();
        }

        private void Run()
        {
            _threadId = GetCurrentThreadId();
            _proc = HookProc;
            _hook = SetWindowsHookEx(WH_MOUSE_LL, _proc, GetModuleHandle(null), 0);
            Log.Info(_hook == IntPtr.Zero ? $"Mouse hook FAILED: {Marshal.GetLastWin32Error()}" : "Mouse hook installed");
            _started.Set();

            // Hook callbacks are dispatched inside GetMessage; WM_APP wakes us for queued work.
            while (GetMessage(out MSG msg, IntPtr.Zero, 0, 0) > 0)
                while (_work.TryDequeue(out Action work))
                    try { work(); } catch (Exception ex) { Log.Info("Hook-thread work failed: " + ex.Message); }

            if (_hook != IntPtr.Zero) UnhookWindowsHookEx(_hook);
            _hook = IntPtr.Zero;
        }

        /// <summary>
        /// Incremented on every hook callback. Windows silently unhooks a low-level hook whose callbacks time out
        /// (LowLevelHooksTimeout), so the owner watches this to detect a dead hook and reinstall it.
        /// </summary>
        public int CallbackCount => Volatile.Read(ref _callbackCount);
        private int _callbackCount;

        /// <summary>
        /// Phase 32: an exception leaving a hook callback would end the whole program (it unwinds through Windows), with
        /// Explorer's icons hidden. One bad event is logged and passed on to Windows instead.
        /// </summary>
        private IntPtr HookProc(int nCode, IntPtr wParam, IntPtr lParam)
        {
            try { return HookBody(nCode, wParam, lParam); }
            catch (Exception ex)
            {
                if (_hookErrors++ < 20) Log.Info("Mouse hook callback failed: " + ex);
                return CallNextHookEx(_hook, nCode, wParam, lParam);
            }
        }

        private int _hookErrors; // only on the hook thread; caps the log if something fails on every move

        private IntPtr HookBody(int nCode, IntPtr wParam, IntPtr lParam)
        {
            _callbackCount++; // only written on the hook thread
            if (nCode >= 0)
            {
                int msg = wParam.ToInt32();
                // Every mouse move system-wide lands here; keep the not-dragging path as cheap as possible.
                if (msg == WM_MOUSEMOVE && !_dragging && (!_rightClaimed || _rightCancelled))
                {
                    if (TrackHover) Hover?.Invoke(Marshal.PtrToStructure<MSLLHOOKSTRUCT>(lParam).pt);
                }
                else if (msg == WM_MOUSEWHEEL)
                {
                    // Wheel over the canvas drives navigation (design doc §5.2). Not claimed mid-drag or over real icons.
                    var data = Marshal.PtrToStructure<MSLLHOOKSTRUCT>(lParam);
                    long now = Stopwatch.GetTimestamp();
                    if (!_dragging && ShouldClaim(data.pt, now, logClaim: false))
                    {
                        Events.Enqueue(new PointerEvent(PointerEventKind.Wheel, data.pt.X, data.pt.Y, now, ReadModifiers(), (short)(data.mouseData >> 16)));
                        DragEnded?.Invoke(); // wakes the UI thread
                        return new IntPtr(1);
                    }
                }
                else if (msg == WM_XBUTTONDOWN || msg == WM_XBUTTONUP)
                {
                    // Mouse side buttons over the canvas: back / forward through navigation history, as in Explorer.
                    // Claimed on press (so Explorer's desktop doesn't see half a click), acted on at release.
                    var data = Marshal.PtrToStructure<MSLLHOOKSTRUCT>(lParam);
                    long now = Stopwatch.GetTimestamp();
                    int button = (int)(data.mouseData >> 16); // XBUTTON1 = back, XBUTTON2 = forward
                    int bit = button == 2 ? 2 : 1;            // claims are tracked per button: X1 and X2 can overlap
                    if (msg == WM_XBUTTONDOWN)
                    {
                        bool claim = ClaimSideButtons && !_dragging && ShouldClaim(data.pt, now, logClaim: false);
                        _xClaimed = claim ? _xClaimed | bit : _xClaimed & ~bit;
                        if (claim) return new IntPtr(1);
                    }
                    else if ((_xClaimed & bit) != 0)
                    {
                        _xClaimed &= ~bit;
                        Events.Enqueue(new PointerEvent(PointerEventKind.History, data.pt.X, data.pt.Y, now, delta: button == 2 ? 1 : -1));
                        DragEnded?.Invoke(); // wakes the UI thread
                        return new IntPtr(1);
                    }
                }
                else if (msg == WM_LBUTTONDOWN || msg == WM_LBUTTONUP || msg == WM_MOUSEMOVE || msg == WM_RBUTTONDOWN || msg == WM_RBUTTONUP || msg == WM_MBUTTONDOWN || msg == WM_MBUTTONUP)
                {
                    var data = Marshal.PtrToStructure<MSLLHOOKSTRUCT>(lParam);
                    if (data.dwExtraInfo == DragOutPressMarker) return CallNextHookEx(_hook, nCode, wParam, lParam); // #11: our own press, for Windows' sake
                    if (Handle(msg, data.pt, IsFromTouch(data.dwExtraInfo))) return new IntPtr(1); // swallow
                }
            }
            return CallNextHookEx(_hook, nCode, wParam, lParam);
        }

        private const int WM_MBUTTONDOWN = 0x207, WM_MBUTTONUP = 0x208;
        private const int WM_RBUTTONDOWN = 0x204, WM_RBUTTONUP = 0x205, WM_MOUSEWHEEL = 0x20A, WM_XBUTTONDOWN = 0x20B, WM_XBUTTONUP = 0x20C;
        private bool _rightClaimed;
        // Backlog #21: a claimed right press that moves past the drag threshold becomes a selection-box drag.
        private POINT _rightStart;
        private long _rightPressed;
        private InputModifiers _rightMods;
        private volatile bool _rightDragging, _rightCancelled;
        private const int SM_CXDRAG = 68, SM_CYDRAG = 69;
        [DllImport("user32")] private static extern int GetSystemMetrics(int index);
        private volatile bool _touchHold;
        private int _xClaimed; // bit 1 = XBUTTON1, bit 2 = XBUTTON2

        /// <summary>Whether side buttons over the canvas mean back/forward right now (off without navigation, or in zone edit).</summary>
        public volatile bool ClaimSideButtons = true;


        private bool InMiddleArea(POINT pt)
        {
            foreach (var r in MiddleAreas) if (r.Contains(pt.X, pt.Y)) return true;
            return false;
        }

        /// <summary>The claim decision for a button press (left or right), with the timing guard.</summary>
        private bool ShouldClaim(POINT pt, long started, bool logClaim = true)
        {
            bool claim;
            try { claim = IsCanvasPoint?.Invoke(pt) ?? false; }
            catch (Exception ex) { Log.Info($"Hit test threw: {ex.Message}"); claim = false; }
            double elapsedMs = (Stopwatch.GetTimestamp() - started) * 1000.0 / Stopwatch.Frequency;
            if (claim && elapsedMs > MaxClaimDecisionMs)
            {
                // Too slow: Windows may already have timed out and passed the press to Explorer. Claiming now
                // would swallow only the button-up and leave Explorer mid rubber-band. Let it go.
                Log.Info($"Hit test took {elapsedMs:0} ms; not claiming this press");
                return false;
            }
            if (claim && logClaim) Log.Info($"Canvas press at ({pt.X},{pt.Y}); hit test took {elapsedMs:0.0} ms");
            return claim;
        }

        /// <summary>
        /// Mouse input Windows synthesized from touch carries a signature in its extra info (MI_WP_SIGNATURE 0xFF515700;
        /// bit 0x80 set for touch, clear for pen). Explorer's desktop window lies over the canvas and gets the finger
        /// itself, so this is how touches on the desktop reach us.
        /// </summary>
        public static bool IsFromTouch(IntPtr extraInfo) => ((ulong)extraInfo.ToInt64() & 0xFFFFFF80) == 0xFF515780;

        /// <summary>Returns true if the event should be swallowed.</summary>
        private bool Handle(int msg, POINT pt, bool touch = false)
        {
            long now = Stopwatch.GetTimestamp();
            switch (msg)
            {
                case WM_LBUTTONDOWN when _middleDragging:
                    // Left pressed while carrying something on a map: the carry is cancelled, and this press is judged by itself.
                    _middleDragging = false;
                    _dragging = false;
                    Events.Enqueue(new PointerEvent(PointerEventKind.MiddleUp, pt.X, pt.Y, now, cancelled: true));
                    DragEnded?.Invoke();
                    if (!ShouldClaim(pt, now)) return false;
                    _dragging = true;
                    Events.Enqueue(new PointerEvent(PointerEventKind.Down, pt.X, pt.Y, now, ReadModifiers(), fromTouch: touch));
                    DragStarted?.Invoke();
                    return true;

                case WM_MBUTTONDOWN:
                    // Phase 40: only on a corner map (moving windows, notes and selected icons); elsewhere it's Windows'.
                    if (_dragging || !InMiddleArea(pt) || !ShouldClaim(pt, now)) return false;
                    _dragging = true;
                    _middleDragging = true;
                    Events.Enqueue(new PointerEvent(PointerEventKind.MiddleDown, pt.X, pt.Y, now, ReadModifiers()));
                    DragStarted?.Invoke();
                    return true;

                case WM_MBUTTONUP:
                    if (!_middleDragging) return false;
                    _middleDragging = false;
                    _dragging = false;
                    Events.Enqueue(new PointerEvent(PointerEventKind.MiddleUp, pt.X, pt.Y, now, ReadModifiers()));
                    DragEnded?.Invoke();
                    return true;

                case WM_LBUTTONDOWN:
                    if (_rightDragging)
                    {
                        // Left pressed mid right-drag: the box ends here, and the right button's release opens no menu.
                        _rightDragging = false;
                        _rightCancelled = true;
                        _dragging = false;
                        Events.Enqueue(new PointerEvent(PointerEventKind.Up, pt.X, pt.Y, now, cancelled: true));
                        DragEnded?.Invoke();
                    }
                    else if (_dragging)
                    {
                        // The previous drag's button-up never reached us (e.g. it happened on the secure desktop).
                        // End that drag and judge this press on its own merits rather than eating it.
                        Log.Info("Button-down during a drag: previous button-up was lost; ending that drag");
                        _dragging = false;
                        _touchHold = false;
                        Events.Enqueue(new PointerEvent(PointerEventKind.Up, pt.X, pt.Y, now));
                        DragEnded?.Invoke();
                    }
                    if (!ShouldClaim(pt, now)) return false;
                    _dragging = true;
                    Events.Enqueue(new PointerEvent(PointerEventKind.Down, pt.X, pt.Y, now, ReadModifiers(), fromTouch: touch));
                    DragStarted?.Invoke();
                    return true;

                case WM_MOUSEMOVE:
                    if (_dragging) Events.Enqueue(new PointerEvent(PointerEventKind.Move, pt.X, pt.Y, now, fromTouch: touch));
                    else if (_rightClaimed && !_rightCancelled &&
                             (Math.Abs(pt.X - _rightStart.X) > GetSystemMetrics(SM_CXDRAG) || Math.Abs(pt.Y - _rightStart.Y) > GetSystemMetrics(SM_CYDRAG)))
                    {
                        // Backlog #21: the right button moved past the drag threshold, so it's a selection box, not a click.
                        _dragging = true;
                        _rightDragging = true;
                        Events.Enqueue(new PointerEvent(PointerEventKind.RightDown, _rightStart.X, _rightStart.Y, _rightPressed, _rightMods));
                        Events.Enqueue(new PointerEvent(PointerEventKind.Move, pt.X, pt.Y, now));
                        DragStarted?.Invoke();
                    }
                    return false;

                case WM_LBUTTONUP:
                    if (!_dragging || _rightDragging || _middleDragging) return false;
                    _dragging = false;
                    Events.Enqueue(new PointerEvent(PointerEventKind.Up, pt.X, pt.Y, now, ReadModifiers(), fromTouch: touch)); // e.g. Ctrl at drop = copy
                    DragEnded?.Invoke();
                    return !PassLeftUp; // #11: during a drag-and-drop out, Windows needs the release too

                // Right button: claimed on the canvas (not on real Explorer icons) so the canvas can show its own shell
                // menu. Like Windows, the menu opens on release.
                case WM_RBUTTONDOWN when touch:
                    // A finger held still: Windows' mouse emulation turns it into a right-button press at that moment
                    // (and sends no left-button events). For us it's a hold, which can then drag (Phase 6 E2).
                    if (_dragging || !ShouldClaim(pt, now)) return false;
                    _dragging = true;
                    _touchHold = true;
                    Events.Enqueue(new PointerEvent(PointerEventKind.TouchHold, pt.X, pt.Y, now, fromTouch: true));
                    DragStarted?.Invoke();
                    return true;

                case WM_RBUTTONUP when _touchHold:
                    _touchHold = false;
                    _dragging = false;
                    Events.Enqueue(new PointerEvent(PointerEventKind.Up, pt.X, pt.Y, now, fromTouch: true));
                    DragEnded?.Invoke();
                    return true;

                case WM_RBUTTONDOWN:
                    _rightClaimed = !_dragging && ShouldClaim(pt, now);
                    _rightCancelled = false;
                    if (_rightClaimed) { _rightStart = pt; _rightPressed = now; _rightMods = ReadModifiers(); }
                    return _rightClaimed;

                case WM_RBUTTONUP:
                    if (!_rightClaimed) return false;
                    _rightClaimed = false;
                    if (_rightDragging)
                    {
                        _rightDragging = false;
                        _dragging = false;
                        Events.Enqueue(new PointerEvent(PointerEventKind.Up, pt.X, pt.Y, now, ReadModifiers()));
                    }
                    else if (!_rightCancelled) Events.Enqueue(new PointerEvent(PointerEventKind.ContextMenu, pt.X, pt.Y, now, ReadModifiers()));
                    _rightCancelled = false;
                    DragEnded?.Invoke(); // wakes the UI thread
                    return true;
            }
            return false;
        }

        /// <summary>Keyboard modifiers right now. (Keys aren't swallowed, so the async key state is accurate for them.)</summary>
        private static InputModifiers ReadModifiers()
        {
            const int VK_SHIFT = 0x10, VK_CONTROL = 0x11, VK_MENU = 0x12;
            var mods = InputModifiers.None;
            if ((GetAsyncKeyState(VK_CONTROL) & 0x8000) != 0) mods |= InputModifiers.Ctrl;
            if ((GetAsyncKeyState(VK_SHIFT) & 0x8000) != 0) mods |= InputModifiers.Shift;
            if ((GetAsyncKeyState(VK_MENU) & 0x8000) != 0) mods |= InputModifiers.Alt;
            return mods;
        }

        [DllImport("user32")] private static extern short GetAsyncKeyState(int vKey);

        public void Dispose()
        {
            if (_threadId != 0) PostThreadMessage(_threadId, WM_QUIT, IntPtr.Zero, IntPtr.Zero);
            _thread.Join(1000);
            _started.Dispose();
        }
    }
}
