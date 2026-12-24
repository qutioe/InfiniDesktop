using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

namespace InfiniDesktop.Surface
{
    /// <summary>Something that takes a finger as press, drag and release itself (the map, a reorder grip). Points are its own.</summary>
    internal interface ITouchDrag
    {
        /// <summary>False: not taken (the finger falls through to the usual handling).</summary>
        bool Down(Point at);
        void Move(Point at);
        void Up(Point at);
        void DoubleTap(Point at);
    }

    /// <summary>Something two fingers zoom (the map): the first finger's press is dropped when the second lands.</summary>
    internal interface ITouchPinch
    {
        void Begin();
        /// <summary>The fingers' distance grew by <paramref name="scale"/> since the last call (below 1: they closed), around <paramref name="center"/> (its own points).</summary>
        void Pinch(Point center, double scale);
        void End();
    }

    /// <summary>An <see cref="ITouchDrag"/> made of three actions (no double tap).</summary>
    internal sealed class TouchDrag : ITouchDrag
    {
        private readonly Func<Point, bool> _down;
        private readonly Action<Point> _move, _up;
        public TouchDrag(Func<Point, bool> down, Action<Point> move, Action<Point> up) { _down = down; _move = move; _up = up; }
        public bool Down(Point at) => _down(at);
        public void Move(Point at) => _move(at);
        public void Up(Point at) => _up(at);
        public void DoubleTap(Point at) { }
    }

    /// <summary>
    /// #64 (Phase 27, docs/phase27-touch-focus-decisions.md): fingers on the control surface, without Windows turning them into
    /// mouse input. Windows' touch-to-mouse emulation moves the real cursor to the finger, which is wrong for a touch panel
    /// beside the screen you work on, and with Deskflow (a cursor that jumps onto this screen pulls the keyboard and mouse
    /// back from the other computer). WPF can't be given a finger without that emulation (its controls only click with the
    /// real mouse button down, and only while the real cursor is over the window), so this takes each touch itself (the
    /// pointer messages, marked handled so Windows makes no mouse input) and does what a click or drag would:
    /// - tap: a button, tab, check box or menu item is clicked; a list or tree item is selected; a combo box opens; a
    ///   text box takes the keyboard (the only time the surface does) with the caret at the finger;
    /// - drag: a list scrolls, a slider or splitter moves, the map pans (<see cref="ITouchDrag"/>), a floating surface moves;
    /// - hold: the element's menu opens (as a right-click would).
    /// Pens keep Windows' usual handling. Menus and drop-downs opened from the surface get the same treatment.
    /// </summary>
    internal sealed class SurfaceTouch
    {
        private const int WM_POINTERUPDATE = 0x0245, WM_POINTERDOWN = 0x0246, WM_POINTERUP = 0x0247, WM_POINTERCAPTURECHANGED = 0x024C;
        private const int PT_TOUCH = 2;
        private const double Slop = 8;                                   // DIPs a finger may wander and still tap
        private static readonly TimeSpan HoldTime = TimeSpan.FromMilliseconds(600), DoubleTapTime = TimeSpan.FromMilliseconds(400);

        [DllImport("user32", SetLastError = true)] private static extern bool GetPointerType(uint pointerId, out int pointerType);

        private static readonly ConditionalWeakTable<DependencyObject, ITouchDrag> Drags = new ConditionalWeakTable<DependencyObject, ITouchDrag>();
        private static readonly ConditionalWeakTable<FrameworkElement, Func<ContextMenu>> Menus = new ConditionalWeakTable<FrameworkElement, Func<ContextMenu>>();
        private static readonly List<(Window window, Settings settings)> Windows = new List<(Window, Settings)>();
        private static readonly HashSet<IntPtr> Hooked = new HashSet<IntPtr>();
        private static readonly MethodInfo ButtonClick = typeof(ButtonBase).GetMethod("OnClick", BindingFlags.Instance | BindingFlags.NonPublic);

        /// <summary>What a window lets fingers do beyond its controls.</summary>
        public sealed class Settings
        {
            /// <summary>Is this the window's own drag area (an empty toolbar of a floating surface)?</summary>
            public Func<DependencyObject, bool> IsWindowGrip = d => false;
            /// <summary>A finger moved the window by its drag area (as the end of a mouse move would report).</summary>
            public Action WindowMoved = () => { };
            /// <summary>Phase 42: sees every finger press first (what's under it); true takes it (nothing else happens).</summary>
            public Func<DependencyObject, bool> TakesPress = d => false;
        }

        /// <summary>A press-drag-release element that takes fingers itself.</summary>
        public static void SetDrag(DependencyObject element, ITouchDrag drag) { Drags.Remove(element); Drags.Add(element, drag); }

        /// <summary>The element's menu, opened by a held finger (as by a right-click).</summary>
        public static void SetMenu(FrameworkElement element, Func<ContextMenu> build) { Menus.Remove(element); Menus.Add(element, build); }

        static SurfaceTouch()
        {
            // Menus and drop-downs are windows of their own: hook them as they appear, if they belong to a hooked window.
            EventManager.RegisterClassHandler(typeof(MenuItem), FrameworkElement.LoadedEvent, new RoutedEventHandler((s, e) => HookPopupOf((FrameworkElement)s)));
            EventManager.RegisterClassHandler(typeof(ComboBoxItem), FrameworkElement.LoadedEvent, new RoutedEventHandler((s, e) => HookPopupOf((FrameworkElement)s)));
            EventManager.RegisterClassHandler(typeof(ContextMenu), ContextMenu.OpenedEvent, new RoutedEventHandler((s, e) => { OpenMenus.Add((ContextMenu)s); HookPopupOf((FrameworkElement)s); }));
            EventManager.RegisterClassHandler(typeof(ContextMenu), ContextMenu.ClosedEvent, new RoutedEventHandler((s, e) => OpenMenus.Remove((ContextMenu)s)));
        }

        // A menu or drop-down closes when the mouse clicks outside it; a finger makes no mouse input, so a finger down on a
        // hooked window itself (not inside a menu or drop-down: those are windows of their own) closes them.
        private static readonly HashSet<ContextMenu> OpenMenus = new HashSet<ContextMenu>();
        private static readonly HashSet<ComboBox> OpenCombos = new HashSet<ComboBox>();

        private bool ClosePopups()
        {
            if (!(_source.RootVisual is Window)) return false;
            OpenCombos.RemoveWhere(c => !c.IsDropDownOpen);
            bool any = OpenMenus.Count > 0 || OpenCombos.Count > 0;
            foreach (var menu in new List<ContextMenu>(OpenMenus)) menu.IsOpen = false;
            foreach (var combo in OpenCombos) combo.IsDropDownOpen = false;
            OpenCombos.Clear();
            return any;
        }

        /// <summary>Hooks a window (from SourceInitialized: its HwndSource, which WPF links to the window only afterwards).</summary>
        public static bool Attach(Window window, HwndSource source, Settings settings)
        {
            if (source == null) return false;
            Windows.Add((window, settings));
            window.Closed += (s, e) => Windows.RemoveAll(w => w.window == window);
            return Hook(source, window, settings, popup: false);
        }

        private static void HookPopupOf(FrameworkElement item)
        {
            if (!(PresentationSource.FromVisual(item) is HwndSource source) || Hooked.Contains(source.Handle)) return;
            DependencyObject owner = item is ContextMenu menu ? menu : ItemsControl.ItemsControlFromItemContainer(item);
            for (var d = owner; d != null; d = d is MenuItem mi ? ItemsControl.ItemsControlFromItemContainer(mi) : null)
                if (d is ContextMenu cm) { owner = cm.PlacementTarget; break; }
            var window = owner != null ? Window.GetWindow(owner) : null;
            foreach (var (w, settings) in Windows)
                if (w == window) { Hook(source, w, settings, popup: true); return; }
        }

        private static bool Hook(HwndSource source, Window window, Settings settings, bool popup)
        {
            if (!Hooked.Add(source.Handle)) return true;
            var touch = new SurfaceTouch(source, window, settings);
            source.AddHook(touch.WndProc);
            if (!popup) Log.Info($"Touch: fingers on \"{window.Title}\" (and its menus) are taken without mouse input");
            source.Disposed += (s, e) => Hooked.Remove(source.Handle);
            return true;
        }

        private readonly HwndSource _source;
        private readonly Window _window;
        private readonly Settings _settings;
        private readonly DispatcherTimer _hold;

        private enum Mode { None, Drag, Scroll, Slider, Splitter, MoveWindow, Pinch, Done }

        private int _id = -1;
        private Mode _mode;
        private Point _start;                    // DIPs in the root
        private (int x, int y) _startScreen;
        private DependencyObject _hit;
        private ITouchDrag _drag;
        private UIElement _dragElement;
        private ScrollViewer _scroll;
        private (double h, double v) _scrollStart;
        private Slider _slider;
        private Thumb _splitter;
        private Point _splitterGrab;
        private Native.RECT _windowStart;
        private bool _moved;
        private DateTime _downAt;
        private bool _holdChecked;            // the hold was looked at once (a menu opened, or there was none)
        private (DateTime at, Point p, ITouchDrag drag) _lastTap;

        private SurfaceTouch(HwndSource source, Window window, Settings settings)
        {
            _source = source;
            _window = window;
            _settings = settings;
            _hold = new DispatcherTimer(DispatcherPriority.Input, source.Dispatcher) { Interval = HoldTime };
            _hold.Tick += (s, e) => { _hold.Stop(); Held(); };
        }

        private UIElement Root => _source.RootVisual as UIElement;

        private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (msg != WM_POINTERDOWN && msg != WM_POINTERUPDATE && msg != WM_POINTERUP && msg != WM_POINTERCAPTURECHANGED) return IntPtr.Zero;
            int id = (int)(wParam.ToInt64() & 0xFFFF);
            if (msg == WM_POINTERCAPTURECHANGED) { if (id == _id) Cancel(); return IntPtr.Zero; }
            if (!GetPointerType((uint)id, out int type) || type != PT_TOUCH) return IntPtr.Zero; // a pen: as usual
            handled = true; // no mouse input from this finger: the cursor stays where it is
            if (Root == null) return IntPtr.Zero;
            int sx = (short)(lParam.ToInt64() & 0xFFFF), sy = (short)((lParam.ToInt64() >> 16) & 0xFFFF);
            Point p;
            try { p = Root.PointFromScreen(new Point(sx, sy)); } catch (InvalidOperationException) { return IntPtr.Zero; }
            try
            {
                switch (msg)
                {
                    case WM_POINTERDOWN:
                        if (_id == -1) { _id = id; _last = (p, sx, sy); Down(p, sx, sy); }
                        else if (_id2 == -1 && _mode != Mode.Done) SecondDown(id, p); // two fingers: a pinch, where that means something
                        break;
                    case WM_POINTERUPDATE:
                        // A touchscreen reports 100+ times a second and Windows doesn't merge them as it does mouse moves:
                        // keep only the newest, and act once the waiting messages are through (else the work piles up).
                        if (id == _id) _last = (p, sx, sy);
                        else if (id == _id2) _last2 = p;
                        else break;
                        if (!_moveQueued)
                        {
                            _moveQueued = true;
                            _source.Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(FlushMove));
                        }
                        break;
                    case WM_POINTERUP:
                        if (id != _id && id != _id2) break;
                        FlushMove();
                        if (_mode == Mode.Pinch) { _pinch.End(); _mode = Mode.Done; } // the finger left on the glass does nothing more
                        if (id == _id2) { _id2 = -1; break; }
                        if (_id2 != -1) { _id = _id2; _id2 = -1; _last = (_last2, sx, sy); break; }
                        Up(p);
                        _id = -1;
                        break;
                }
            }
            catch (Exception ex)
            {
                Log.Info($"Touch on the surface: {ex.GetType().Name}: {ex.Message}");
                Cancel();
            }
            return IntPtr.Zero;
        }

        // ───────────────────────── Down, move, up ─────────────────────────

        private (Point p, int sx, int sy) _last;      // the first finger's newest place
        private Point _last2;                         // the second finger's
        private bool _moveQueued;
        private int _id2 = -1;
        private ITouchPinch _pinch;
        private UIElement _pinchElement;
        private double _pinchDistance;

        /// <summary>The newest finger places, acted on once (see WM_POINTERUPDATE).</summary>
        private void FlushMove()
        {
            if (!_moveQueued) return;
            _moveQueued = false;
            if (_id == -1) return;
            try
            {
                if (_mode == Mode.Pinch) PinchMove();
                else Move(_last.p, _last.sx, _last.sy);
            }
            catch (Exception ex)
            {
                Log.Info($"Touch on the surface: {ex.GetType().Name}: {ex.Message}");
                Cancel();
            }
        }

        /// <summary>A second finger: a pinch, if the first one is on something that zooms (the map); otherwise ignored.</summary>
        private void SecondDown(int id, Point p)
        {
            foreach (var d in Ancestors(_hit))
                if (d is ITouchPinch pinch && d is UIElement el)
                {
                    FlushMove();
                    _hold.Stop();
                    _id2 = id;
                    _last2 = p;
                    _pinch = pinch;
                    _pinchElement = el;
                    _pinchDistance = Math.Max(1, (p - _last.p).Length);
                    pinch.Begin();
                    _mode = Mode.Pinch;
                    _moved = true; // nothing to tap when the fingers lift
                    return;
                }
        }

        private void PinchMove()
        {
            double distance = Math.Max(1, (_last2 - _last.p).Length);
            double scale = distance / _pinchDistance;
            if (Math.Abs(scale - 1) < 0.02) return; // too small a change to bother redrawing for
            var center = new Point((_last.p.X + _last2.X) / 2, (_last.p.Y + _last2.Y) / 2);
            _pinch.Pinch(Root.TranslatePoint(center, _pinchElement), scale);
            _pinchDistance = distance;
        }

        private void Down(Point p, int sx, int sy)
        {
            _start = p;
            _startScreen = (sx, sy);
            _hit = Root.InputHitTest(p) as DependencyObject;
            _mode = Mode.None;
            _moved = false;
            _drag = null;
            if (_source.RootVisual is Window) RaiseWithoutFocus(_source.Handle); // in front, as a click brings it
            if (ClosePopups()) { _mode = Mode.Done; return; } // as with a mouse: a press outside an open menu only closes it
            if (_settings.TakesPress(_hit)) { _mode = Mode.Done; return; } // Phase 42: e.g. the surface's menu sheet closing
            foreach (var d in Ancestors(_hit))
                if ((d is ITouchDrag own ? own : Drags.TryGetValue(d, out var reg) ? reg : null) is ITouchDrag drag && d is UIElement el)
                {
                    if (!el.IsEnabled) break;
                    if (drag.Down(Root.TranslatePoint(p, el))) { _drag = drag; _dragElement = el; _mode = Mode.Drag; }
                    break;
                }
            _downAt = DateTime.UtcNow;
            _holdChecked = false;
            if (_mode == Mode.None) _hold.Start(); // a still finger may send nothing more, so a timer too
        }

        private void Move(Point p, int sx, int sy)
        {
            if (_mode == Mode.Done) return;
            if (_mode == Mode.Drag) { _moved |= (p - _start).Length >= Slop; _drag.Move(Root.TranslatePoint(p, _dragElement)); return; }
            if (!_moved)
            {
                if ((p - _start).Length < Slop)
                {
                    // A resting finger keeps sending updates, which can hold the timer back (Windows delivers timers last).
                    if (_mode == Mode.None && DateTime.UtcNow - _downAt >= HoldTime) { _hold.Stop(); Held(); }
                    return;
                }
                _moved = true;
                _hold.Stop();
                StartDrag();
            }
            switch (_mode)
            {
                case Mode.Scroll:
                    // Logical scrolling (lists of items) counts in items, not pixels: scale by what one pixel is worth.
                    double perPxV = _scroll.ActualHeight > 0 ? _scroll.ViewportHeight / _scroll.ActualHeight : 1;
                    double perPxH = _scroll.ActualWidth > 0 ? _scroll.ViewportWidth / _scroll.ActualWidth : 1;
                    var pan = ScrollViewer.GetPanningMode(_scroll);
                    if (pan != PanningMode.HorizontalOnly) _scroll.ScrollToVerticalOffset(_scrollStart.v - (p.Y - _start.Y) * perPxV);
                    if (pan != PanningMode.VerticalOnly) _scroll.ScrollToHorizontalOffset(_scrollStart.h - (p.X - _start.X) * perPxH);
                    break;
                case Mode.Slider: SetSlider(_slider, p); break;
                case Mode.Splitter:
                    // As a mouse drag reports it: the finger relative to the grab point, in the splitter's own (moving) frame.
                    var at = Root.TranslatePoint(p, _splitter);
                    _splitter.RaiseEvent(new DragDeltaEventArgs(at.X - _splitterGrab.X, at.Y - _splitterGrab.Y));
                    break;
                case Mode.MoveWindow:
                    Native.NativeMethods.SetWindowPos(_source.Handle, IntPtr.Zero, _windowStart.Left + sx - _startScreen.x, _windowStart.Top + sy - _startScreen.y, 0, 0,
                                                      0x0001 /* NOSIZE */ | 0x0004 /* NOZORDER */ | 0x0010 /* NOACTIVATE */);
                    break;
            }
        }

        /// <summary>The finger moved off its start: decide what it drags (the first thing that can, from the finger outwards).</summary>
        private void StartDrag()
        {
            foreach (var d in Ancestors(_hit))
            {
                if (d is UIElement el && !el.IsEnabled) return;
                if (d is Slider slider) { _slider = slider; _mode = Mode.Slider; return; }
                if (d is GridSplitter splitter)
                {
                    _splitter = splitter;
                    _splitterGrab = Root.TranslatePoint(_start, splitter);
                    splitter.RaiseEvent(new DragStartedEventArgs(_splitterGrab.X, _splitterGrab.Y));
                    _mode = Mode.Splitter;
                    return;
                }
                if (_settings.IsWindowGrip(d) && Native.NativeMethods.GetWindowRect(_source.Handle, out _windowStart)) { _mode = Mode.MoveWindow; return; }
                if (d is ScrollViewer sv && (sv.ScrollableHeight > 0 || sv.ScrollableWidth > 0) && ScrollViewer.GetPanningMode(sv) != PanningMode.None)
                {
                    _scroll = sv;
                    _scrollStart = (sv.HorizontalOffset, sv.VerticalOffset);
                    _mode = Mode.Scroll;
                    return;
                }
            }
        }

        private void Up(Point p)
        {
            _hold.Stop();
            var mode = _mode;
            _mode = Mode.None;
            switch (mode)
            {
                case Mode.Done: return;
                case Mode.Drag:
                    _drag.Up(Root.TranslatePoint(p, _dragElement));
                    if (!_moved)
                    {
                        if (_lastTap.drag == _drag && DateTime.UtcNow - _lastTap.at < DoubleTapTime && (p - _lastTap.p).Length < 2 * Slop)
                        { _drag.DoubleTap(Root.TranslatePoint(p, _dragElement)); _lastTap = default; }
                        else _lastTap = (DateTime.UtcNow, p, _drag);
                    }
                    return;
                case Mode.Splitter:
                    _splitter.RaiseEvent(new DragCompletedEventArgs(0, 0, false));
                    return;
                case Mode.MoveWindow:
                    _settings.WindowMoved();
                    return;
            }
            if (!_moved) Tap(p);
        }

        private void Cancel()
        {
            _hold.Stop();
            if (_mode == Mode.Pinch) _pinch.End();
            _id2 = -1;
            _moveQueued = false;
            if (_mode == Mode.Drag) _drag.Up(_start);
            if (_mode == Mode.Splitter) _splitter.RaiseEvent(new DragCompletedEventArgs(0, 0, true));
            _mode = Mode.None;
            _id = -1;
        }

        // ───────────────────────── What a tap and a hold do ─────────────────────────

        private void Tap(Point p)
        {
            foreach (var d in Ancestors(_hit))
            {
                if (d is UIElement el && !el.IsEnabled) return;
                switch (d)
                {
                    case TextBox box:
                        TakeKeyboard(box);
                        int at = box.GetCharacterIndexFromPoint(Root.TranslatePoint(p, box), snapToText: true);
                        box.CaretIndex = at >= 0 ? at : box.Text.Length;
                        return;
                    case PasswordBox pw: TakeKeyboard(pw); return;
                    case ComboBox combo when combo.IsEditable: TakeKeyboard(combo); return;
                    case MenuItem item:
                        if (item.HasItems) item.IsSubmenuOpen = true;
                        else (new MenuItemAutomationPeer(item) as IInvokeProvider)?.Invoke(); // clicks it and closes the menu
                        return;
                    case ComboBoxItem option:
                        option.IsSelected = true;
                        if (ItemsControl.ItemsControlFromItemContainer(option) is ComboBox owner) owner.IsDropDownOpen = false;
                        return;
                    case ButtonBase button: ButtonClick?.Invoke(button, null); return; // as a click: toggles, checks, raises Click, runs the command
                    case ComboBox combo:
                        combo.IsDropDownOpen = !combo.IsDropDownOpen;
                        if (combo.IsDropDownOpen) OpenCombos.Add(combo);
                        return;
                    case TreeViewItem node: node.IsSelected = true; return;
                    case ListBoxItem row: row.IsSelected = true; return;
                    case Slider slider: SetSlider(slider, p); return;
                }
            }
        }

        /// <summary>A held finger: the menu of what's under it (as a right-click), if it has one.</summary>
        private void Held()
        {
            if (_id == -1 || _moved || _mode != Mode.None) return;
            if (_holdChecked) return;
            _holdChecked = true;
            foreach (var d in Ancestors(_hit))
            {
                if (!(d is FrameworkElement fe)) continue;
                ContextMenu menu = Menus.TryGetValue(fe, out var build) ? build() : fe.ContextMenu is ContextMenu own && own.Items.Count > 0 ? own : null;
                if (menu == null) continue;
                if (menu.Items.Count == 0) return;
                var at = Root.TranslatePoint(_start, fe);
                menu.PlacementTarget = fe;
                menu.Placement = PlacementMode.Relative;
                menu.HorizontalOffset = at.X;
                menu.VerticalOffset = at.Y;
                menu.IsOpen = true;
                _mode = Mode.Done; // the lift that follows does nothing more
                return;
            }
        }

        // ───────────────────────── Helpers ─────────────────────────

        /// <summary>In front of other windows, as a click brings any window, but leaving the keyboard where it was.</summary>
        public static void RaiseWithoutFocus(IntPtr hwnd) =>
            Native.NativeMethods.SetWindowPos(hwnd, IntPtr.Zero /* HWND_TOP */, 0, 0, 0, 0, 0x0001 /* NOSIZE */ | 0x0002 /* NOMOVE */ | 0x0010 /* NOACTIVATE */);

        /// <summary>The keyboard, for typing: the only thing that activates the surface.</summary>
        private void TakeKeyboard(Control box)
        {
            if (!_window.IsActive) _window.Activate();
            box.Focus();
            Keyboard.Focus(box);
        }

        private void SetSlider(Slider slider, Point p)
        {
            if (!(slider.Template?.FindName("PART_Track", slider) is Track track)) return;
            double v = track.ValueFromPoint(Root.TranslatePoint(p, track));
            if (slider.IsSnapToTickEnabled && slider.TickFrequency > 0) v = Math.Round((v - slider.Minimum) / slider.TickFrequency) * slider.TickFrequency + slider.Minimum;
            slider.Value = Math.Max(slider.Minimum, Math.Min(slider.Maximum, v));
        }

        /// <summary>The element and its parents (visual tree, then logical for content elements like text runs).</summary>
        private static IEnumerable<DependencyObject> Ancestors(DependencyObject d)
        {
            for (; d != null; d = d is Visual || d is System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(d) ?? LogicalTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d))
                yield return d;
        }
    }
}
