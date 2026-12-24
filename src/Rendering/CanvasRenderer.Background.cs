using System;
using System.Collections.Generic;
using System.Numerics;
using InfiniDesktop.Backgrounds;
using Vortice;
using Vortice.Direct2D1;
using Vortice.Mathematics;
using Rect = System.Drawing.RectangleF;

namespace InfiniDesktop.Rendering
{
    /// <summary>
    /// Desktop backgrounds (design doc §10, Phase 8): the colour, and an image that is screen-fixed (sized like Windows'
    /// wallpaper) or placed on a parallax layer (tiled or single), with its own visibility; plus the grid's visibility.
    /// </summary>
    internal sealed partial class CanvasRenderer
    {
        private static readonly Color4 DefaultBackground = new Color4(0.075f, 0.082f, 0.098f, 1f);

        /// <summary>The background of the desktop being drawn (swapped for portals). Null = the app's plain default.</summary>
        public ResolvedBackground DesktopBackground { get; set; }

        /// <summary>False while drawing the blurred next-desktop preview (B8: it shows no background image).</summary>
        public bool DrawBackgroundImage { get; set; } = true;

        /// <summary>
        /// B8b: when drawing into a portal, where its content sits on the screen and how big the screen is (DIPs), so a
        /// screen-fixed background shows the part behind the portal at full size. Null = drawing the screen itself.
        /// </summary>
        public (double x, double y, double w, double h)? ScreenFrame { get; set; }

        /// <summary>Draw no background at all, not even the colour or the grid (the blurred preview, B8): transparent.</summary>
        public bool NoBackground { get; set; }

        private Color4 BgColour => DesktopBackground != null ? ToColor(DesktopBackground.ColourArgb) : DefaultBackground;
        private float GridAlpha => NoBackground ? 0f : (float)(DesktopBackground?.GridOpacity ?? GlobalGridOpacity);

        /// <summary>The grid's visibility where a desktop has no background of its own (B5b).</summary>
        public double GlobalGridOpacity { get; set; } = 1;
        private Color4 GridMinorColor => new Color4(1f, 1f, 1f, 0.035f * GridAlpha);
        private Color4 GridMajorColor => new Color4(1f, 1f, 1f, 0.08f * GridAlpha);

        private readonly Dictionary<string, (ID2D1Bitmap bitmap, long used)> _backgroundBitmaps = new Dictionary<string, (ID2D1Bitmap, long)>(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _backgroundFailed = new HashSet<string>(StringComparer.OrdinalIgnoreCase); // until the device is replaced

        /// <summary>Fills <paramref name="clip"/> (screen DIPs; the visible part of the canvas) with the background.</summary>
        private void DrawBackgroundLayer(ID2D1RenderTarget rt, double camX, double camY, double vw, double vh, Rect clip)
        {
            if (NoBackground) return;
            var saved = rt.Transform;
            rt.Transform = Matrix3x2.Identity;
            try
            {
                _brush.Color = BgColour;
                rt.FillRectangle(clip, _brush);
                var bg = DesktopBackground;
                if (bg == null || !bg.HasImage || !DrawBackgroundImage) return;
                var bitmap = BackgroundBitmap(rt, bg);
                if (bitmap == null) return;

                var s = bg.Settings;
                float opacity = (float)s.ImageOpacity;
                double ox = 0, oy = 0, sw = vw, sh = vh;
                if (ScreenFrame is var (fx, fy, fw, fh)) { ox = fx; oy = fy; sw = fw; sh = fh; }
                // The image's natural size in DIPs (a pixel is a device pixel).
                // (its real size, not the size it was decoded at, so Center shows a big picture 1:1 like Windows)
                int pw = bg.Pixels.OriginalWidth > 0 ? bg.Pixels.OriginalWidth : bg.Pixels.Width, ph = bg.Pixels.OriginalHeight > 0 ? bg.Pixels.OriginalHeight : bg.Pixels.Height;
                double nw = pw / Math.Max(0.5, _iconDpi), nh = ph / Math.Max(0.5, _iconDpi);

                rt.PushAxisAlignedClip(clip, AntialiasMode.Aliased);
                try
                {
                    if (s.Parallax <= 0.001)
                    {
                        // Screen-fixed: laid out on the whole screen; a portal shows the part behind it.
                        var (x, y, w, h) = BackgroundLayout.ScreenFixed(nw, nh, sw, sh, s.Sizing);
                        rt.DrawBitmap(bitmap, new RawRectF((float)(x - ox), (float)(y - oy), (float)(x - ox + w), (float)(y - oy + h)), opacity, BitmapInterpolationMode.Linear, null);
                        return;
                    }
                    var (tw, th) = BackgroundLayout.TileSize(nw, nh, sw, sh, s.Scale); // a full screen's size, in a portal too
                    var (cx, cy) = BackgroundLayout.Centre(s.AnchorX, s.AnchorY, camX, camY, s.Parallax, vw, vh);
                    if (s.Overflow == "Single")
                    {
                        rt.DrawBitmap(bitmap, new RawRectF((float)(cx - tw / 2), (float)(cy - th / 2), (float)(cx + tw / 2), (float)(cy + th / 2)), opacity, BitmapInterpolationMode.Linear, null);
                        return;
                    }
                    using (var brush = rt.CreateBitmapBrush(bitmap, new BitmapBrushProperties(ExtendMode.Wrap, ExtendMode.Wrap, BitmapInterpolationMode.Linear)))
                    {
                        var size = bitmap.Size;
                        brush.Transform = Matrix3x2.CreateScale((float)(tw / size.Width), (float)(th / size.Height))
                                        * Matrix3x2.CreateTranslation((float)(cx - tw / 2), (float)(cy - th / 2));
                        brush.Opacity = opacity;
                        rt.FillRectangle(clip, brush);
                    }
                }
                finally { rt.PopAxisAlignedClip(); }
            }
            finally { rt.Transform = saved; }
        }

        private ID2D1Bitmap BackgroundBitmap(ID2D1RenderTarget rt, ResolvedBackground bg)
        {
            if (bg.ImageKey == null || _backgroundFailed.Contains(bg.ImageKey)) return null;
            if (_backgroundBitmaps.TryGetValue(bg.ImageKey, out var cached))
            {
                _backgroundBitmaps[bg.ImageKey] = (cached.bitmap, _frame);
                return cached.bitmap;
            }
            // Keep a handful; drop the least recently drawn, never one drawn in this frame.
            while (_backgroundBitmaps.Count >= 6)
            {
                string oldest = null; long oldestUse = long.MaxValue;
                foreach (var kv in _backgroundBitmaps) if (kv.Value.used < oldestUse && kv.Value.used != _frame) { oldest = kv.Key; oldestUse = kv.Value.used; }
                if (oldest == null) break;
                _backgroundBitmaps[oldest].bitmap.Dispose();
                _backgroundBitmaps.Remove(oldest);
            }
            var pixels = bg.Pixels;
            var props = new BitmapProperties(new Vortice.DCommon.PixelFormat(Vortice.DXGI.Format.B8G8R8A8_UNorm, Vortice.DCommon.AlphaMode.Premultiplied));
            ID2D1Bitmap bitmap;
            try
            {
                unsafe
                {
                    fixed (byte* p = pixels.Bgra)
                        bitmap = rt.CreateBitmap(new System.Drawing.Size(pixels.Width, pixels.Height), (IntPtr)p, pixels.Width * 4, props);
                }
            }
            catch (Exception ex)
            {
                Log.Info($"Background image unusable ({pixels.Width}×{pixels.Height}): {ex.Message}");
                _backgroundFailed.Add(bg.ImageKey); // not every frame; a new device gets another try
                return null;
            }
            _backgroundBitmaps[bg.ImageKey] = (bitmap, _frame);
            return bitmap;
        }

        private void ReleaseBackgroundBitmaps()
        {
            foreach (var b in _backgroundBitmaps.Values) b.bitmap.Dispose();
            _backgroundBitmaps.Clear();
            _backgroundFailed.Clear();
        }
    }
}
