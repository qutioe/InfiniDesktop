using System;

namespace InfiniDesktop.Input
{
    /// <summary>
    /// Design doc §9 magnetic/sticky snap, one per drag:
    ///   Free (caught up) → icon tracks the pointer pixel-for-pixel; when the unsnapped target comes within
    ///                      <see cref="CaptureRadius"/> of a grid point → Magnetized.
    ///   Magnetized(p)    → icon stays locked on p even as the pointer keeps moving, until the target is more than
    ///                      <see cref="ReleaseDistance"/> away → Free (catching up).
    ///   Free (catching up) → icon eases toward the target (time-based) until it has caught up → Free (caught up).
    /// Capture and release are separately tunable; release &gt; capture gives the "sticky" hysteresis.
    /// </summary>
    internal sealed class MagneticSnap
    {
        public enum State { Free, Magnetized, CatchingUp }

        public double CaptureRadius = 10;     // canvas units
        public double ReleaseDistance = 24;   // canvas units
        public double CatchUpTau = 0.06;      // seconds (exponential ease)

        /// <summary>Nearest grid point for an unsnapped position, or null where there's no grid (outside grid zones).</summary>
        public Func<double, double, (double x, double y)?> NearestGridPoint;

        public State Current { get; private set; } = State.Free;
        public double X { get; private set; }
        public double Y { get; private set; }
        private double _gx, _gy;
        private double _tx, _ty;

        public void Reset(double x, double y)
        {
            Current = State.Free;
            X = _tx = x;
            Y = _ty = y;
        }

        /// <summary>The pointer moved: <paramref name="tx"/>,<paramref name="ty"/> is where the icon would be without snapping.</summary>
        public void SetTarget(double tx, double ty, double dt)
        {
            _tx = tx;
            _ty = ty;
            Step(dt);
        }

        /// <summary>Advances the catch-up ease by <paramref name="dt"/> seconds (call every frame while dragging).</summary>
        public void Step(double dt)
        {
            switch (Current)
            {
                case State.Free:
                    X = _tx; Y = _ty;
                    TryCapture();
                    break;

                case State.Magnetized:
                    if (Dist(_tx, _ty, _gx, _gy) > ReleaseDistance) { Current = State.CatchingUp; goto case State.CatchingUp; }
                    X = _gx; Y = _gy;
                    break;

                case State.CatchingUp:
                    double k = 1 - Math.Exp(-Math.Max(0, dt) / CatchUpTau);
                    X += (_tx - X) * k;
                    Y += (_ty - Y) * k;
                    if (Dist(X, Y, _tx, _ty) < 0.5)
                    {
                        X = _tx; Y = _ty;
                        Current = State.Free; // caught up: may capture again from here
                    }
                    break;
            }
        }

        public bool IsAnimating => Current == State.CatchingUp;

        private void TryCapture()
        {
            var gp = NearestGridPoint?.Invoke(_tx, _ty);
            if (gp is (double gx, double gy) && Dist(_tx, _ty, gx, gy) <= CaptureRadius)
            {
                Current = State.Magnetized;
                _gx = gx; _gy = gy;
                X = gx; Y = gy;
            }
        }

        private static double Dist(double ax, double ay, double bx, double by) => Math.Sqrt((ax - bx) * (ax - bx) + (ay - by) * (ay - by));
    }
}
