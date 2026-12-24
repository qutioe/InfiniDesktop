using System;
using InfiniDesktop.Canvas;
using InfiniDesktop.Shell;

namespace InfiniDesktop.Rendering
{
    /// <summary>
    /// An icon's "amalgam" color (design doc §6.6/§6.7): one color that stands for the whole image, used when an icon is
    /// shown as a single dot (edge radar, fisheye periphery). Computed once per image when its pixels arrive.
    /// </summary>
    internal static class IconColors
    {
        /// <summary>Neutral grey for an image with no visible pixels.</summary>
        public const uint Fallback = 0xFF8A919E;

        /// <summary>
        /// Alpha-weighted mean color of premultiplied BGRA pixels (so transparent areas don't drag it toward black), then
        /// nudged to stay legible as a dot on a dark canvas: saturation × 1.2, value at least 0.6 (Phase 4 draft E2).
        /// </summary>
        public static uint Amalgam(IconPixels pixels)
        {
            if (pixels?.Bgra == null) return Fallback;
            return pixels.DotColor ?? (pixels.DotColor = Mean(pixels)).Value; // asked every frame for every dot
        }

        private static uint Mean(IconPixels pixels)
        {
            long b = 0, g = 0, r = 0, a = 0;
            var p = pixels.Bgra;
            for (int i = 0; i + 3 < p.Length; i += 4)
            {
                b += p[i]; g += p[i + 1]; r += p[i + 2]; a += p[i + 3];
            }
            if (a == 0) return Fallback;
            // Premultiplied: Σc / Σa is the alpha-weighted average of the straight colors.
            double rf = (double)r / a, gf = (double)g / a, bf = (double)b / a;
            RgbToHsv(rf, gf, bf, out double h, out double s, out double v);
            return CanvasScene.HsvToArgb(h, Math.Min(1, s * 1.2), Math.Max(0.6, Math.Min(1, v)));
        }

        private static void RgbToHsv(double r, double g, double b, out double h, out double s, out double v)
        {
            double max = Math.Max(r, Math.Max(g, b)), min = Math.Min(r, Math.Min(g, b)), c = max - min;
            v = max;
            s = max > 0 ? c / max : 0;
            if (c == 0) h = 0;
            else if (max == r) h = 60 * (((g - b) / c + 6) % 6);
            else if (max == g) h = 60 * ((b - r) / c + 2);
            else h = 60 * ((r - g) / c + 4);
            if (h >= 360) h -= 360;
        }
    }
}
