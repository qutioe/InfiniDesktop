using System;
using InfiniDesktop.Canvas;

namespace InfiniDesktop.Rendering
{
    /// <summary>
    /// Edge-radar dots (design doc §6.6): every icon outside the view gets a dot on the screen edge, in the direction
    /// of the icon as seen from the view center. Opacity (not brightness, which the color uses) falls with distance,
    /// with a floor so far icons never vanish. Dots may cluster; there's no anti-overlap logic.
    /// </summary>
    internal static class EdgeRadar
    {
        public const double Inset = 5;        // DIPs from the screen edge to the dot center
        public const double DotRadius = 2.5;  // DIPs
        public const double OpacityFloor = 0.2;
        public const double Falloff = 1500;   // canvas units: at this distance past the edge, opacity is ~1/e of the way to the floor

        /// <summary>
        /// Where the ray from the view center toward (dx, dy) leaves the screen rectangle, pulled in by <see cref="Inset"/>.
        /// (dx, dy) is the icon's offset from the view center in canvas units (= DIPs at 1:1).
        /// </summary>
        public static (double x, double y) Project(double viewWidth, double viewHeight, double dx, double dy)
        {
            double hw = Math.Max(0, viewWidth / 2 - Inset), hh = Math.Max(0, viewHeight / 2 - Inset);
            if (dx == 0 && dy == 0) return (viewWidth / 2, viewHeight / 2);
            double tx = dx != 0 ? hw / Math.Abs(dx) : double.PositiveInfinity;
            double ty = dy != 0 ? hh / Math.Abs(dy) : double.PositiveInfinity;
            double t = Math.Min(tx, ty);
            return (viewWidth / 2 + dx * t, viewHeight / 2 + dy * t);
        }

        /// <summary>
        /// The other placement: the point on the screen edge nearest the icon, so a dot stays level with its icon (same row on
        /// the left/right edges, same column on the top/bottom) however far away it is. Icons off at a diagonal land in the
        /// corner. (ix, iy) is the icon's position relative to the view's top-left, in DIPs.
        /// </summary>
        public static (double x, double y) ProjectNearest(double viewWidth, double viewHeight, double ix, double iy)
        {
            double x = Math.Max(Inset, Math.Min(viewWidth - Inset, ix));
            double y = Math.Max(Inset, Math.Min(viewHeight - Inset, iy));
            return (x, y);
        }

        /// <summary>Dot opacity for an icon <paramref name="distance"/> canvas units outside the view.</summary>
        public static double Opacity(double distance) =>
            OpacityFloor + (1 - OpacityFloor) * Math.Exp(-Math.Max(0, distance) / Falloff);

        /// <summary>Distance from a point to a rectangle (0 inside).</summary>
        public static double DistanceOutside(in CanvasRect view, double x, double y)
        {
            double dx = Math.Max(0, Math.Max(view.X - x, x - view.Right));
            double dy = Math.Max(0, Math.Max(view.Y - y, y - view.Bottom));
            return Math.Sqrt(dx * dx + dy * dy);
        }
    }
}
