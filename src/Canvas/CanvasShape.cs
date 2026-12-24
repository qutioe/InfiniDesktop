using System;
using System.Runtime.InteropServices;

namespace InfiniDesktop.Canvas
{
    /// <summary>
    /// Backlog #8 (Phase 14): a desktop's canvas is shaped like the main monitor, with the area the old 20,000 × 20,000
    /// square had (16:9 → 26,700 × 15,000). Each desktop keeps its shape once saved (docs/phase14-menus-decisions.md).
    /// </summary>
    internal static class CanvasShape
    {
        /// <summary>The side of the square every desktop had before #8 (layout version 1).</summary>
        public const double LegacySide = 20000;

        /// <summary>Smallest and largest side accepted from a layout file (a hand-edited or corrupt one).</summary>
        public const double MinSide = 2000, MaxSide = 200000;

        /// <summary>The main monitor's width / height. Overridable for tests.</summary>
        public static Func<double> MainAspect = ScreenAspect;

        /// <summary>The shape a desktop gets when it has none yet: the main monitor's.</summary>
        public static (double width, double height) Default => ForAspect(MainAspect());

        /// <summary>The legacy square's area in <paramref name="aspect"/> (width / height), rounded to 100s.</summary>
        public static (double width, double height) ForAspect(double aspect)
        {
            if (double.IsNaN(aspect) || aspect <= 0) aspect = 1;
            aspect = Math.Max(0.25, Math.Min(4, aspect)); // portrait or ultrawide monitors, within reason
            double w = Math.Sqrt(LegacySide * LegacySide * aspect);
            return (Math.Round(w / 100) * 100, Math.Round(LegacySide * LegacySide / w / 100) * 100);
        }

        public static bool Valid(double side) => !double.IsNaN(side) && side >= MinSide && side <= MaxSide;

        private static double ScreenAspect()
        {
            int w = GetSystemMetrics(0 /* SM_CXSCREEN */), h = GetSystemMetrics(1 /* SM_CYSCREEN */);
            return w > 0 && h > 0 ? (double)w / h : 16.0 / 9;
        }

        [DllImport("user32.dll")]
        private static extern int GetSystemMetrics(int index);
    }
}
