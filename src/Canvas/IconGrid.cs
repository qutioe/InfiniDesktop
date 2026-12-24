using System;

namespace InfiniDesktop.Canvas
{
    /// <summary>
    /// The open canvas's icon grid (backlog #3 Line up, #4 snap to grid): one slot per icon and label, sized by the icon
    /// (small icons with labels beside them sit in short wide slots; big ones with labels below in tall ones).
    /// </summary>
    internal static class IconGrid
    {
        public const double Origin = 12;

        /// <summary>The icon sizes offered in the menu (backlog #38).</summary>
        public static readonly (double size, string name)[] Sizes = { (16, "Small"), (32, "Medium"), (48, "Large"), (96, "Extra large"), (256, "Jumbo") };

        /// <summary>#89 (Phase 35): the grids a desktop can snap to: one slot per icon and label (0), or an even grid of this many units.</summary>
        public static readonly (double step, string name)[] Steps = { (0, "Icon slots"), (64, "Fine (64)"), (32, "Finer (32)"), (16, "Finest (16)") };

        public static (double w, double h) Pitch(double iconSize, double step = 0)
        {
            if (step > 0) return (step, step); // #89: an even grid, whatever the icon size
            if (iconSize < CanvasScene.LargeIconSize) return (CanvasScene.SmallIconSize + CanvasScene.LabelGap + CanvasScene.LabelWidthRight + 18, Math.Max(32, iconSize + 12));
            return (Math.Max(128, iconSize + 32), iconSize + CanvasScene.LabelGap + CanvasScene.LabelHeightBelow + 14);
        }

        /// <summary>The grid point nearest an icon's top-left.</summary>
        public static (double x, double y) Nearest(double x, double y, double iconSize, double step = 0)
        {
            var (w, h) = Pitch(iconSize, step);
            return (Origin + Math.Round((x - Origin) / w) * w, Origin + Math.Round((y - Origin) / h) * h);
        }

        /// <summary>Grid points around (x, y) in rings of growing distance (for finding a free one).</summary>
        public static System.Collections.Generic.IEnumerable<(double x, double y)> Around(double x, double y, double iconSize, int maxRing = 60, double step = 0)
        {
            var (w, h) = Pitch(iconSize, step);
            var (cx, cy) = Nearest(x, y, iconSize, step);
            yield return (cx, cy);
            for (int ring = 1; ring <= maxRing; ring++)
                for (int dy = -ring; dy <= ring; dy++)
                    for (int dx = -ring; dx <= ring; dx++)
                        if (Math.Max(Math.Abs(dx), Math.Abs(dy)) == ring) yield return (cx + dx * w, cy + dy * h);
        }
    }
}