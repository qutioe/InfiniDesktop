using System;
using System.Collections.Generic;
using System.Globalization;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using InfiniDesktop.PluginSdk;
using InfiniDesktop.Shell;

namespace InfiniDesktop.Surface
{
    /// <summary>
    /// Phase 20: a plugin's last frame as a small WPF drawing for the control surface's map. It's made from the frame's
    /// display list (the same one the canvas draws), so it needs no screen capture and stays when the plugin stops: the
    /// map shows how the plugin last looked. Pictures in it are scaled down to at most <see cref="MaxImageSide"/> pixels.
    /// </summary>
    internal static class PluginMapPicture
    {
        public const int MaxImageSide = 160;

        /// <summary>The frame at the instance's own size (DIPs), clipped to it. Frozen: usable from the map's drawing.</summary>
        public static Drawing Build(IReadOnlyList<DrawOp> ops, Func<int, IconPixels> image, double width, double height)
        {
            var group = new DrawingGroup();
            using (var dc = group.Open())
            {
                dc.PushClip(new RectangleGeometry(new Rect(0, 0, Math.Max(1, width), Math.Max(1, height))));
                var images = new Dictionary<int, BitmapSource>();
                foreach (var op in ops)
                {
                    if (op == null) continue;
                    try { Draw(dc, op, image, images); }
                    catch { /* one bad op is skipped, as on the canvas */ }
                }
                dc.Pop();
            }
            group.Freeze();
            return group;
        }

        private static void Draw(DrawingContext dc, DrawOp op, Func<int, IconPixels> image, Dictionary<int, BitmapSource> images)
        {
            var r = new Rect(op.X, op.Y, Math.Max(0, op.W), Math.Max(0, op.H));
            var brush = Brush(op.Color);
            double thickness = op.Thickness > 0 ? op.Thickness : 1;
            switch (op.Kind)
            {
                case DrawKind.FillRect: dc.DrawRectangle(brush, null, r); break;
                case DrawKind.StrokeRect: dc.DrawRectangle(null, new Pen(brush, thickness), r); break;
                case DrawKind.FillRoundRect: dc.DrawRoundedRectangle(brush, null, r, op.Radius, op.Radius); break;
                case DrawKind.StrokeRoundRect: dc.DrawRoundedRectangle(null, new Pen(brush, thickness), r, op.Radius, op.Radius); break;
                case DrawKind.Line: dc.DrawLine(new Pen(brush, thickness), new Point(op.X, op.Y), new Point(op.X + op.W, op.Y + op.H)); break;
                case DrawKind.Text when !string.IsNullOrEmpty(op.Text) && op.W > 0 && op.H > 0:
                    var t = new FormattedText(op.Text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
                        new Typeface(new FontFamily("Segoe UI"), FontStyles.Normal, op.Bold ? FontWeights.SemiBold : FontWeights.Normal, FontStretches.Normal),
                        op.FontSize > 0 ? Math.Min(200, op.FontSize) : 12, brush, 1.0)
                    {
                        MaxTextWidth = op.W, MaxTextHeight = op.H,
                        TextAlignment = op.Align == 1 ? TextAlignment.Center : op.Align == 2 ? TextAlignment.Right : TextAlignment.Left,
                        Trimming = TextTrimming.CharacterEllipsis,
                    };
                    if (!op.Wrap) t.MaxLineCount = 1;
                    double y = op.VAlign == 1 ? op.Y + (op.H - t.Height) / 2 : op.VAlign == 2 ? op.Y + op.H - t.Height : op.Y;
                    dc.DrawText(t, new Point(op.X, Math.Max(op.Y, y)));
                    break;
                case DrawKind.Image:
                    if (!images.TryGetValue(op.ImageId, out var bmp)) images[op.ImageId] = bmp = Small(image?.Invoke(op.ImageId));
                    if (bmp == null) break;
                    if (op.Opacity > 0 && op.Opacity < 1) dc.PushOpacity(op.Opacity);
                    dc.DrawImage(bmp, r);
                    if (op.Opacity > 0 && op.Opacity < 1) dc.Pop();
                    break;
            }
        }

        /// <summary>A picture shrunk (nearest pixel) to fit <see cref="MaxImageSide"/>: the map is small, and memory is kept low.</summary>
        private static BitmapSource Small(IconPixels p)
        {
            if (p?.Bgra == null || p.Width <= 0 || p.Height <= 0 || p.Bgra.Length < p.Width * p.Height * 4) return null;
            double s = Math.Min(1, (double)MaxImageSide / Math.Max(p.Width, p.Height));
            int w = Math.Max(1, (int)(p.Width * s)), h = Math.Max(1, (int)(p.Height * s));
            var small = new byte[w * h * 4];
            for (int y = 0; y < h; y++)
            {
                int sy = Math.Min(p.Height - 1, (int)(y / s));
                for (int x = 0; x < w; x++)
                {
                    int sx = Math.Min(p.Width - 1, (int)(x / s));
                    Buffer.BlockCopy(p.Bgra, (sy * p.Width + sx) * 4, small, (y * w + x) * 4, 4);
                }
            }
            var bmp = BitmapSource.Create(w, h, 96, 96, PixelFormats.Pbgra32, null, small, w * 4);
            bmp.Freeze();
            return bmp;
        }

        private static Brush Brush(uint argb)
        {
            var b = new SolidColorBrush(Color.FromArgb((byte)(argb >> 24), (byte)(argb >> 16), (byte)(argb >> 8), (byte)argb));
            b.Freeze();
            return b;
        }
    }
}
