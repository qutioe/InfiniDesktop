using System;
using System.Collections.Generic;

namespace InfiniDesktop.Canvas
{
    /// <summary>
    /// Camera over the bounded canvas with drag + kinetic (momentum) panning.
    /// Camera position is the canvas coordinate shown at the viewport's top-left.
    /// Edges clamp hard ("Stop" mode, no rubber band; wrap is out of scope for Phase 1).
    /// Phase 11: a per-desktop <see cref="Policy"/> can lock hand panning to one axis, and page it.
    /// </summary>
    internal sealed class KineticCamera
    {
        /// <summary>Exponential decay time constant (seconds). Fling distance ≈ releaseVelocity × Tau.</summary>
        public const double DecayTau = 0.325;
        /// <summary>Below this speed (canvas units/second) momentum stops and the render loop goes idle.</summary>
        public const double StopSpeed = 6.0;
        /// <summary>Only pointer samples this recent count toward release velocity.</summary>
        private const double VelocityWindowSeconds = 0.08;
        /// <summary>If the pointer was still for this long before release, there's no fling.</summary>
        private const double ReleaseStillSeconds = 0.05;
        /// <summary>Caps absurd flings from a single noisy sample.</summary>
        private const double MaxSpeed = 20000;

        private readonly struct Sample
        {
            public readonly double T, X, Y; // seconds, canvas units (camera position)
            public Sample(double t, double x, double y) { T = t; X = x; Y = y; }
        }

        private readonly List<Sample> _samples = new List<Sample>();
        private double _vx, _vy;

        public double X { get; private set; }
        public double Y { get; private set; }
        public double ViewWidth { get; private set; }
        public double ViewHeight { get; private set; }
        public bool IsDragging { get; private set; }
        public bool IsCoasting => !IsDragging && (_vx != 0 || _vy != 0 || _anim != null);

        /// <summary>This desktop's pan mode (Phase 11). Never null; <see cref="PanPolicy.Free"/> by default.</summary>
        public PanPolicy Policy { get => _policy; set => _policy = value ?? PanPolicy.Free; }
        private PanPolicy _policy = PanPolicy.Free;
        private double _dragStartX, _dragStartY;

        /// <summary>Speed (canvas units/s) above which a release always turns at least one page.</summary>
        public const double PageFlickSpeed = 300;
        public const double PageSettleSeconds = 0.42;

        // A fly-to (minimap click, bookmark): ease-out from where the camera was to a target, over a fixed time.
        private (double fromX, double fromY, double toX, double toY, double duration, double elapsed)? _anim;
        private bool _animBounces; // a page settle: ease out past the page a little and back (design doc §2)

        /// <summary>
        /// Glides the viewport's top-left to (x, y) (clamped) with an ease-out curve over <paramref name="seconds"/>. Any
        /// coasting stops; grabbing the canvas or another fly-to interrupts it.
        /// </summary>
        public void AnimateTo(double x, double y, double seconds = 0.25)
        {
            // A jump goes anywhere; on a paged desktop it lands on the nearest page in each paged direction.
            if (_policy.PagesX) x = NearestStop(true, x);
            if (_policy.PagesY) y = NearestStop(false, y);
            Glide(x, y, seconds, bounce: false);
        }

        private void Glide(double x, double y, double seconds, bool bounce)
        {
            _vx = _vy = 0;
            double tx = ClampX(x), ty = ClampY(y);
            if (seconds <= 0 || (Math.Abs(tx - X) < 0.5 && Math.Abs(ty - Y) < 0.5)) { _anim = null; MoveTo(tx, ty); return; }
            _anim = (X, Y, tx, ty, seconds, 0);
            _animBounces = bounce;
        }

        /// <summary>
        /// Paged desktops (keyboard): one page back (−1) or forward (+1) in a direction, from where the camera is headed, so
        /// quick presses add up. Returns false when the desktop isn't paged that way.
        /// </summary>
        public bool Page(bool horizontal, int direction)
        {
            if (!(horizontal ? _policy.PagesX : _policy.PagesY)) return false;
            var (dx, dy) = Destination;
            if (horizontal) Glide(NextStop(true, dx, Math.Sign(direction)), dy, PageSettleSeconds, bounce: true);
            else Glide(dx, NextStop(false, dy, Math.Sign(direction)), PageSettleSeconds, bounce: true);
            return true;
        }

        // Page stops in a paged direction: every page position, clamped to the canvas, so the canvas edges are stops too
        // (the page grid starts wherever paging was turned on, so it rarely lines up with the edges).
        private double AxisMax(bool h) => Math.Max(0, h ? CanvasWidth - ViewWidth : CanvasHeight - ViewHeight);
        private double ClampAxis(bool h, double v) => Math.Max(0, Math.Min(AxisMax(h), v));
        private const double StopEpsilon = 0.5;

        /// <summary>The page stop nearest to <paramref name="pos"/>.</summary>
        private double NearestStop(bool h, double pos)
        {
            double page = _policy.PageLength(h, ViewWidth, ViewHeight);
            double origin = h ? _policy.OriginX : _policy.OriginY;
            double k = Math.Floor((pos - origin) / page);
            double a = ClampAxis(h, origin + k * page), b = ClampAxis(h, origin + (k + 1) * page);
            return Math.Abs(pos - a) <= Math.Abs(pos - b) ? a : b;
        }

        /// <summary>The first page stop beyond <paramref name="pos"/> in <paramref name="dir"/> (pos itself at the canvas edge).</summary>
        private double NextStop(bool h, double pos, int dir)
        {
            double page = _policy.PageLength(h, ViewWidth, ViewHeight);
            double origin = h ? _policy.OriginX : _policy.OriginY;
            double u = (pos - origin) / page, eps = StopEpsilon / page;
            double k = dir > 0 ? Math.Floor(u + eps) + 1 : Math.Ceiling(u - eps) - 1;
            return ClampAxis(h, origin + k * page);
        }

        /// <summary>
        /// Paged desktops: puts the camera on the nearest page at once (after a viewport change, or a desktop opening at a
        /// position that isn't on a page). No-op when not paged.
        /// </summary>
        public void SnapToPageNow()
        {
            if (!_policy.Paged) return;
            MoveTo(_policy.PagesX ? NearestStop(true, X) : X, _policy.PagesY ? NearestStop(false, Y) : Y);
        }

        /// <summary>Paged desktops: glides to the nearest page (after a live minimap drag). No-op when not paged.</summary>
        public void SettleToPage()
        {
            if (!_policy.Paged || IsDragging) return;
            var (dx, dy) = Destination;
            Glide(_policy.PagesX ? NearestStop(true, dx) : dx, _policy.PagesY ? NearestStop(false, dy) : dy, PageSettleSeconds, bounce: true);
        }

        /// <summary>Where the camera is headed (the fly-to target), or where it is.</summary>
        public (double x, double y) Destination => _anim is var (_, _, tx, ty, _, _) ? (tx, ty) : (X, Y);

        /// <summary>The canvas it moves over (#8: each desktop has its own size).</summary>
        public double CanvasWidth { get; private set; } = CanvasShape.LegacySide;
        public double CanvasHeight { get; private set; } = CanvasShape.LegacySide;

        public void SetCanvas(double width, double height)
        {
            CanvasWidth = width;
            CanvasHeight = height;
            _anim = null;
            Clamp();
        }

        public void SetViewport(double width, double height)
        {
            ViewWidth = width;
            ViewHeight = height;
            Clamp();
        }

        /// <summary>Puts the viewport's top-left at (x, y), clamped to the canvas.</summary>
        public void MoveTo(double x, double y)
        {
            _anim = null;
            X = x;
            Y = y;
            Clamp();
        }

        /// <summary>Stops any coasting (e.g. when switching desktops).</summary>
        public void StopMomentum() { _vx = _vy = 0; _anim = null; }

        public void CenterOn(double x, double y)
        {
            X = x - ViewWidth / 2;
            Y = y - ViewHeight / 2;
            Clamp();
        }

        public CanvasRect ViewRect => new CanvasRect(X, Y, ViewWidth, ViewHeight);

        public void BeginDrag(double t)
        {
            IsDragging = true;
            _vx = _vy = 0; // grabbing the canvas stops any coast (or fly-to) immediately
            _anim = null;
            _dragStartX = X; _dragStartY = Y;
            _samples.Clear();
            _samples.Add(new Sample(t, X, Y));
        }

        /// <summary>Pointer moved by (dx, dy) canvas units; the canvas follows the pointer, so the camera moves opposite.</summary>
        public void DragBy(double dx, double dy, double t)
        {
            if (!IsDragging) return;
            if (_policy.MovesX) X -= dx;   // an axis-locked desktop only moves along its axis
            if (_policy.MovesY) Y -= dy;
            Clamp();
            _samples.Add(new Sample(t, X, Y));
            // Keep only what the velocity estimate can use.
            int drop = 0;
            while (drop < _samples.Count - 2 && t - _samples[drop].T > VelocityWindowSeconds * 2) drop++;
            if (drop > 0) _samples.RemoveRange(0, drop);
        }

        public void EndDrag(double t)
        {
            if (!IsDragging) return;
            IsDragging = false;
            _vx = _vy = 0;
            MeasureReleaseVelocity(t);
            if (_policy.Paged) SettleOnPage();
            else SettleIfSlow();
        }

        private void MeasureReleaseVelocity(double t)
        {
            if (_samples.Count < 2) return;
            var last = _samples[_samples.Count - 1];
            if (t - last.T > ReleaseStillSeconds) return; // pointer had stopped: no fling

            // Oldest sample inside the window → newest sample gives a smoothed velocity.
            var first = last;
            for (int i = _samples.Count - 1; i >= 0; i--)
            {
                if (last.T - _samples[i].T > VelocityWindowSeconds) break;
                first = _samples[i];
            }
            double dt = last.T - first.T;
            if (dt < 0.005) return;
            _vx = Math.Max(-MaxSpeed, Math.Min(MaxSpeed, (last.X - first.X) / dt));
            _vy = Math.Max(-MaxSpeed, Math.Min(MaxSpeed, (last.Y - first.Y) / dt));
        }

        /// <summary>
        /// Paged release (design doc §2): kinetic-then-settle. The page is picked from where the fling would have coasted to,
        /// so a fast flick skips several pages; a quick flick that wouldn't leave the starting page still turns one. Then
        /// it glides there, overshooting slightly and settling back.
        /// </summary>
        private void SettleOnPage()
        {
            double tx = _policy.PagesX ? PageAfterRelease(true, X, _vx, _dragStartX) : X;
            double ty = _policy.PagesY ? PageAfterRelease(false, Y, _vy, _dragStartY) : Y;
            _vx = _vy = 0;
            Glide(tx, ty, PageSettleSeconds, bounce: true);
        }

        /// <summary>The page a release settles on in one direction: where the fling would have coasted to; a quick flick that
        /// wouldn't leave the starting page still turns one (to the next stop in its direction).</summary>
        private double PageAfterRelease(bool h, double pos, double v, double start)
        {
            double to = NearestStop(h, pos + v * DecayTau);
            if (Math.Abs(v) >= PageFlickSpeed && (to - start) * Math.Sign(v) <= StopEpsilon) to = NextStop(h, start, Math.Sign(v));
            return to;
        }

        /// <summary>Advances momentum by <paramref name="dt"/> seconds. Returns true if the camera moved.</summary>
        public bool Step(double dt)
        {
            if (!IsCoasting || dt <= 0) return false;
            dt = Math.Min(dt, 0.1); // a stalled frame shouldn't teleport the camera

            if (_anim is var (fx, fy, tx, ty, duration, elapsed))
            {
                elapsed = Math.Min(duration, elapsed + dt);
                double u = elapsed / duration;
                double k = _animBounces ? EaseOutBack(u) : 1 - Math.Pow(1 - u, 3); // ease-out cubic
                double ax = X, ay = Y;
                X = fx + (tx - fx) * k;
                Y = fy + (ty - fy) * k;
                if (_animBounces) Clamp(); // the overshoot never shows past the canvas edge
                _anim = elapsed >= duration ? null : ((double, double, double, double, double, double)?)(fx, fy, tx, ty, duration, elapsed);
                return X != ax || Y != ay;
            }

            // Exact integral of v·e^(−t/τ) over dt, so the motion is frame-rate independent.
            double decay = Math.Exp(-dt / DecayTau);
            double travel = DecayTau * (1 - decay);
            double oldX = X, oldY = Y;
            X += _vx * travel;
            Y += _vy * travel;
            _vx *= decay;
            _vy *= decay;

            Clamp();
            SettleIfSlow();
            return X != oldX || Y != oldY;
        }

        /// <summary>Ease-out with a slight overshoot (about 4 %) that settles back: the page "lands".</summary>
        internal static double EaseOutBack(double u)
        {
            const double c1 = 1.0, c3 = c1 + 1;
            double p = u - 1;
            return 1 + c3 * p * p * p + c1 * p * p;
        }

        private void SettleIfSlow()
        {
            if (Math.Sqrt(_vx * _vx + _vy * _vy) < StopSpeed) _vx = _vy = 0;
        }

        private double ClampX(double x) => Math.Max(0, Math.Min(Math.Max(0, CanvasWidth - ViewWidth), x));
        private double ClampY(double y) => Math.Max(0, Math.Min(Math.Max(0, CanvasHeight - ViewHeight), y));

        private void Clamp()
        {
            double maxX = Math.Max(0, CanvasWidth - ViewWidth);
            double maxY = Math.Max(0, CanvasHeight - ViewHeight);
            if (X < 0) { X = 0; _vx = 0; } else if (X > maxX) { X = maxX; _vx = 0; }
            if (Y < 0) { Y = 0; _vy = 0; } else if (Y > maxY) { Y = maxY; _vy = 0; }
        }
    }
}
