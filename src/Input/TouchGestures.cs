using System;
using System.Collections.Generic;
using System.Linq;

namespace InfiniDesktop.Input
{
    /// <summary>What a touch gesture on the canvas means (Phase 6 decision E2).</summary>
    internal interface ITouchGestureSink
    {
        /// <summary>A quick tap: a click there (two taps in a row are a double-click, which opens).</summary>
        void Tap(int x, int y, double t);
        /// <summary>A finger drag began: it pans (even when it started on an icon). Moves and the end follow.</summary>
        void PanBegin(int x, int y, double t);
        void PanMove(int x, int y, double t);
        void PanEnd(int x, int y, double t);
        /// <summary>A finger held still: it now presses what's under it. Dragging moves that icon; lifting opens its menu.</summary>
        void HoldBegin(int x, int y, double t);
        void HoldMove(int x, int y, double t);
        void HoldEnd(int x, int y, double t, bool moved);
        /// <summary>Two fingers swiped sideways: −1 (to the right: previous) or +1 (to the left: next sibling).</summary>
        void Swipe(int direction);
        /// <summary>Two fingers spread (+1, around a point) or pinched together (−1).</summary>
        void Pinch(int direction, int x, int y);
    }

    /// <summary>
    /// Turns raw touch contacts (WM_POINTER, screen pixels) into the canvas's touch gestures (Phase 6 decision E2):
    ///   one finger:  tap = click · drag = pan (with momentum) · hold ~0.5 s, then drag = move the icon, or lift = menu
    ///   two fingers: swipe sideways = next/previous sibling desktop · spread = into the folder under them · pinch = up
    /// Pure logic with injected time; the caller polls <see cref="Tick"/> so a held finger is noticed without moving.
    /// </summary>
    internal sealed class TouchGestures
    {
        public const double HoldSeconds = 0.5;
        /// <summary>Movement (pixels) that makes a touch a drag rather than a tap or hold.</summary>
        public double Slop = 12;
        /// <summary>Two-finger sideways travel (pixels) that counts as a swipe.</summary>
        public double SwipeDistance = 140;
        /// <summary>Change in finger spread (ratio) that counts as a pinch.</summary>
        public double PinchRatio = 1.35;
        /// <summary>A second tap this soon after the first, near it, lands exactly on it, so it counts as a double-click.</summary>
        public double DoubleTapSeconds = 0.5;
        private (double x, double y, double t)? _lastTap;

        private enum State { Idle, Pending, Pan, Hold, Two, Done }

        private readonly ITouchGestureSink _sink;
        private readonly Dictionary<int, (double x, double y)> _contacts = new Dictionary<int, (double, double)>();
        private State _state;
        private int _primary;
        private double _downX, _downY, _downT;
        private bool _holdMoved;
        private (double x, double y) _twoStartCenter;
        private double _twoStartSpread;

        public TouchGestures(ITouchGestureSink sink) { _sink = sink; }

        public bool IsActive => _state != State.Idle;

        public void Down(int id, int x, int y, double t)
        {
            _contacts[id] = (x, y);
            if (_contacts.Count == 1 && _state == State.Idle)
            {
                _state = State.Pending;
                _primary = id;
                _downX = x; _downY = y; _downT = t;
                _holdMoved = false;
                return;
            }
            if (_contacts.Count == 2 && (_state == State.Pending || _state == State.Pan))
            {
                // A second finger turns it into a two-finger gesture; a pan that had started ends where it is.
                if (_state == State.Pan) { var p = _contacts[_primary]; _sink.PanEnd((int)p.x, (int)p.y, t); }
                _state = State.Two;
                _twoStartCenter = Center();
                _twoStartSpread = Math.Max(1, Spread());
            }
            // A second finger during a hold, or a third finger: ignored.
        }

        public void Move(int id, int x, int y, double t)
        {
            if (!_contacts.ContainsKey(id)) return;
            _contacts[id] = (x, y);
            switch (_state)
            {
                case State.Pending when id == _primary:
                    if (Distance(x, y, _downX, _downY) <= Slop) return;
                    _state = State.Pan;
                    _sink.PanBegin((int)_downX, (int)_downY, _downT);
                    _sink.PanMove(x, y, t);
                    return;
                case State.Pan when id == _primary:
                    _sink.PanMove(x, y, t);
                    return;
                case State.Hold when id == _primary:
                    if (!_holdMoved && Distance(x, y, _downX, _downY) <= Slop) return;
                    _holdMoved = true;
                    _sink.HoldMove(x, y, t);
                    return;
                case State.Two:
                    if (_contacts.Count < 2) return;
                    var c = Center();
                    double dx = c.x - _twoStartCenter.x, dy = c.y - _twoStartCenter.y;
                    double ratio = Spread() / _twoStartSpread;
                    // Decide once: whichever crosses its threshold first wins, then the gesture is spent.
                    if (Math.Abs(dx) >= SwipeDistance && Math.Abs(dx) > 1.5 * Math.Abs(dy) && ratio < PinchRatio && ratio > 1 / PinchRatio)
                    {
                        _state = State.Done;
                        _sink.Swipe(dx < 0 ? +1 : -1);
                    }
                    else if (ratio >= PinchRatio || ratio <= 1 / PinchRatio)
                    {
                        _state = State.Done;
                        _sink.Pinch(ratio > 1 ? +1 : -1, (int)_twoStartCenter.x, (int)_twoStartCenter.y);
                    }
                    return;
            }
        }

        public void Up(int id, int x, int y, double t)
        {
            if (!_contacts.ContainsKey(id)) return;
            _contacts[id] = (x, y);
            if (id == _primary)
            {
                switch (_state)
                {
                    case State.Pending:
                        // Fingers never land on the same pixel twice; the system double-click box is a few pixels wide.
                        double tx = _downX, ty = _downY;
                        if (_lastTap is var (lx, ly, lt) && _downT - lt <= DoubleTapSeconds && Distance(tx, ty, lx, ly) <= 3 * Slop) (tx, ty) = (lx, ly);
                        _lastTap = (tx, ty, _downT);
                        _sink.Tap((int)tx, (int)ty, t);
                        _state = State.Done;
                        break;
                    case State.Pan: _sink.PanEnd(x, y, t); _state = State.Done; break;
                    case State.Hold: _sink.HoldEnd(x, y, t, _holdMoved); _state = State.Done; break;
                }
            }
            _contacts.Remove(id);
            if (_state == State.Two) _state = State.Done; // lifting a finger spends the gesture (a finger put back must not compare against the old start)
            if (_contacts.Count == 0) _state = State.Idle;
        }

        /// <summary>The contact was lost (capture changed, the window went away): end whatever it was doing.</summary>
        public void Cancel(double t)
        {
            if (_contacts.TryGetValue(_primary, out var p))
            {
                if (_state == State.Pan) _sink.PanEnd((int)p.x, (int)p.y, t);
                else if (_state == State.Hold) _sink.HoldEnd((int)p.x, (int)p.y, t, moved: true); // no menu for a lost touch
            }
            _contacts.Clear();
            _state = State.Idle;
        }

        /// <summary>A contact that is already known to be held (Windows' mouse emulation decided it): a hold right away.</summary>
        public void DownHeld(int id, int x, int y, double t)
        {
            Down(id, x, y, t);
            if (_state != State.Pending || id != _primary) return;
            _state = State.Hold;
            _sink.HoldBegin(x, y, t);
        }

        /// <summary>Call regularly while <see cref="IsActive"/>: a finger that stayed put long enough becomes a hold.</summary>
        public void Tick(double t)
        {
            if (_state != State.Pending || t - _downT < HoldSeconds) return;
            _state = State.Hold;
            _sink.HoldBegin((int)_downX, (int)_downY, t);
        }

        private (double x, double y) Center() =>
            (_contacts.Values.Take(2).Average(p => p.x), _contacts.Values.Take(2).Average(p => p.y));

        private double Spread()
        {
            var two = _contacts.Values.Take(2).ToArray();
            return two.Length < 2 ? 0 : Distance(two[0].x, two[0].y, two[1].x, two[1].y);
        }

        private static double Distance(double x0, double y0, double x1, double y1) => Math.Sqrt((x1 - x0) * (x1 - x0) + (y1 - y0) * (y1 - y0));
    }
}
