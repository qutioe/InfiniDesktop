using System;
using InfiniDesktop.Canvas;

namespace InfiniDesktop.Rendering
{
    /// <summary>
    /// One axis of the focus+context view (design doc §6.7): a 1D map from canvas position to screen position.
    ///
    /// The middle <c>focus</c> share of the screen shows the canvas at 1:1, exactly where normal panning would put it.
    /// Beyond it, each side compresses the rest of the canvas on that side into the remaining screen space with
    ///     m(d) = a·ln(1 + d/a)
    /// (d = canvas distance past the focus edge, m = screen distance past it). m(0) = 0 and m'(0) = 1, so the map is
    /// smooth at the focus edge, and <c>a</c> is solved so the canvas edge lands exactly on the screen edge. The local
    /// scale m'(d) = 1/(1 + d/a) shrinks icons with distance (Phase 4 draft F2).
    /// When a side has less canvas left than screen (camera near an edge), that side stays 1:1.
    /// </summary>
    internal readonly struct FisheyeAxis
    {
        private readonly double _half, _focusHalf, _center;
        private readonly double _aLow, _aHigh; // compression constant per side; 0 = linear

        /// <param name="viewLength">Screen length of this axis (DIPs).</param>
        /// <param name="focus">Share of the screen at 1:1 (0..1).</param>
        /// <param name="center">Canvas coordinate at the screen center (camera position + view/2).</param>
        /// <param name="canvasLength">Canvas extent on this axis.</param>
        public FisheyeAxis(double viewLength, double focus, double center, double canvasLength)
        {
            _half = viewLength / 2;
            _focusHalf = _half * Math.Max(0, Math.Min(1, focus));
            _center = center;
            double periphery = _half - _focusHalf;
            _aLow = SolveA(periphery, center - _focusHalf);
            _aHigh = SolveA(periphery, canvasLength - center - _focusHalf);
        }

        /// <summary>Screen interval [lo, hi] shown at 1:1.</summary>
        public double FocusLow => _half - _focusHalf;
        public double FocusHigh => _half + _focusHalf;

        public double ToScreen(double x)
        {
            double u = x - _center;
            if (Math.Abs(u) <= _focusHalf) return _half + u;
            double d = Math.Abs(u) - _focusHalf;
            double a = u < 0 ? _aLow : _aHigh;
            double m = a > 0 ? a * Math.Log(1 + d / a) : d;
            return u < 0 ? _half - _focusHalf - m : _half + _focusHalf + m;
        }

        /// <summary>Inverse of <see cref="ToScreen"/>.</summary>
        public double ToCanvas(double s)
        {
            double v = s - _half;
            if (Math.Abs(v) <= _focusHalf) return _center + v;
            double m = Math.Abs(v) - _focusHalf;
            double a = v < 0 ? _aLow : _aHigh;
            double d = a > 0 ? a * (Math.Exp(m / a) - 1) : m;
            return v < 0 ? _center - _focusHalf - d : _center + _focusHalf + d;
        }

        /// <summary>Local magnification at a canvas position: 1 in the focus region, falling toward 0 outward.</summary>
        public double Scale(double x)
        {
            double u = x - _center;
            if (Math.Abs(u) <= _focusHalf) return 1;
            double a = u < 0 ? _aLow : _aHigh;
            return a > 0 ? 1 / (1 + (Math.Abs(u) - _focusHalf) / a) : 1;
        }

        /// <summary>
        /// The screen interval drawn at 1:1: the focus region, extended to the screen edge on a side that isn't compressed
        /// (the camera is near that canvas edge, so the whole side is 1:1). Without this, a strip along each canvas edge
        /// could never be touched: the camera can't move further to bring it into the focus region.
        /// </summary>
        public double TouchLow => _aLow > 0 ? FocusLow : 0;
        public double TouchHigh => _aHigh > 0 ? FocusHigh : 2 * _half;

        public bool InFocus(double screen) => screen >= TouchLow && screen <= TouchHigh;

        /// <summary>
        /// The <c>a</c> with a·ln(1 + length/a) = periphery: the canvas edge maps onto the screen edge. 0 (linear) when
        /// there's no more canvas than screen. a·ln(1 + L/a) rises monotonically from 0 to L, so bisection finds it.
        /// </summary>
        internal static double SolveA(double periphery, double length)
        {
            if (periphery <= 0 || length <= periphery) return 0;
            double lo = 1e-9, hi = 1e12;
            for (int i = 0; i < 200; i++)
            {
                double mid = Math.Sqrt(lo * hi); // bisect in log space: the root can be anywhere from tiny to huge
                if (mid * Math.Log(1 + length / mid) < periphery) lo = mid; else hi = mid;
                if (hi / lo < 1 + 1e-12) break;
            }
            return Math.Sqrt(lo * hi);
        }
    }

    /// <summary>Both axes of the fisheye view for one camera position.</summary>
    internal readonly struct FisheyeView
    {
        public readonly FisheyeAxis X, Y;

        public FisheyeView(double cameraX, double cameraY, double viewWidth, double viewHeight, double focus,
                           double canvasWidth = CanvasShape.LegacySide, double canvasHeight = CanvasShape.LegacySide)
        {
            X = new FisheyeAxis(viewWidth, focus, cameraX + viewWidth / 2, canvasWidth);
            Y = new FisheyeAxis(viewHeight, focus, cameraY + viewHeight / 2, canvasHeight);
        }

        /// <summary>The 1:1 region in screen DIPs.</summary>
        public CanvasRect FocusRect => new CanvasRect(X.FocusLow, Y.FocusLow, X.FocusHigh - X.FocusLow, Y.FocusHigh - Y.FocusLow);

        /// <summary>Everything drawn at 1:1 and touchable: <see cref="FocusRect"/> plus any uncompressed sides.</summary>
        public CanvasRect TouchRect => new CanvasRect(X.TouchLow, Y.TouchLow, X.TouchHigh - X.TouchLow, Y.TouchHigh - Y.TouchLow);

        /// <summary>The axes map independently, so a canvas rectangle maps to a screen rectangle.</summary>
        public CanvasRect ToScreen(in CanvasRect r)
        {
            double x0 = X.ToScreen(r.X), y0 = Y.ToScreen(r.Y);
            return new CanvasRect(x0, y0, X.ToScreen(r.Right) - x0, Y.ToScreen(r.Bottom) - y0);
        }
    }
}
