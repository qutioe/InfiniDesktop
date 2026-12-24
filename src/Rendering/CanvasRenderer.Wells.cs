using System;
using InfiniDesktop.Canvas;
using Vortice;
using Vortice.Direct2D1;
using Vortice.Mathematics;
using Rect = System.Drawing.RectangleF;

namespace InfiniDesktop.Rendering
{
    /// <summary>Desktop wells (Phase 13): each a slim square-cornered row (picture + label); a group's outline on hover.</summary>
    internal sealed partial class CanvasRenderer
    {
        private static readonly Color4 WellFill = new Color4(0.07f, 0.09f, 0.13f, 0.74f);
        private static readonly Color4 WellBorder = new Color4(1f, 1f, 1f, 0.30f);

        /// <summary>The wells of <see cref="Zones"/> that touch <paramref name="view"/>, in the current (canvas) transform.</summary>
        private void DrawWells(ID2D1RenderTarget rt, CanvasRect view, float dpiScale)
        {
            var wells = Zones?.Wells;
            if (wells == null || wells.Groups.Count == 0) return;
            float hair = 1f / dpiScale;
            foreach (var g in wells.Groups)
            {
                if (!g.Bounds.Intersects(view)) continue;
                if (g.OutlineAlpha > 0.01)
                {
                    float a = (float)g.OutlineAlpha;
                    var b = ToRect(g.Bounds);
                    _brush.Color = new Color4(1f, 1f, 1f, 0.05f * a);
                    rt.FillRoundedRectangle(new RoundedRectangle(b, 4, 4), _brush);
                    _brush.Color = new Color4(1f, 1f, 1f, 0.38f * a);
                    rt.DrawRoundedRectangle(new RoundedRectangle(b, 4, 4), _brush, hair);
                }
                foreach (var w in g.Wells)
                {
                    bool dragged = wells.Dragging?.well == w;
                    DrawWell(rt, w, ToRect(wells.RectOf(g, w)), dpiScale, w == wells.DropTarget, dragged);
                }
            }
        }

        private void DrawWell(ID2D1RenderTarget rt, Well w, Rect r, float dpiScale, bool dropTarget, bool dragged)
        {
            float hair = 1f / dpiScale, alpha = w.Missing ? 0.45f : 1f;
            if (dropTarget)
            {
                // "Drop here to move into this well's folder": the same green as a folder icon's drop highlight.
                _brush.Color = new Color4(0.35f, 0.75f, 0.45f, 0.45f);
                rt.FillRectangle(r, _brush);
                _brush.Color = new Color4(0.45f, 0.9f, 0.55f, 0.95f);
                rt.DrawRectangle(r, _brush, 1.5f);
            }
            else
            {
                _brush.Color = new Color4(WellFill.R, WellFill.G, WellFill.B, WellFill.A * alpha);
                rt.FillRoundedRectangle(new RoundedRectangle(r, 2, 2), _brush);
                _brush.Color = dragged ? EditAccent : new Color4(WellBorder.R, WellBorder.G, WellBorder.B, WellBorder.A * alpha);
                rt.DrawRoundedRectangle(new RoundedRectangle(r, 2, 2), _brush, dragged ? 1.5f : hair);
            }

            float s = (float)WellSet.IconSize, ix = r.X + (float)WellSet.InnerPad, iy = r.Y + (r.Height - s) / 2;
            var own = w.Picture != null ? CustomIconBitmap(rt, w.Picture, s * dpiScale) : null;
            var bitmap = own == null && w.IconItem != null ? GetIconBitmap(rt, w.IconItem, dpiScale) : null;
            if (own != null) rt.DrawBitmap(own, Letterboxed(own, ix, iy, s), alpha, BitmapInterpolationMode.Linear, null);
            else if (bitmap != null) rt.DrawBitmap(bitmap, new RawRectF(ix, iy, ix + s, iy + s), alpha, BitmapInterpolationMode.Linear, null);
            else
            {
                _brush.Color = new Color4(0.95f, 0.78f, 0.35f, 0.9f * alpha); // a plain folder-coloured square until the icon arrives
                rt.FillRoundedRectangle(new RoundedRectangle(new Rect(ix + 1, iy + 3, s - 2, s - 5), 2, 2), _brush);
            }

            float lx = ix + s + (float)WellSet.IconGap;
            var labelBox = new Rect(lx, r.Y, Math.Max(10, r.Right - lx - 4), r.Height);
            DrawLabelText(rt, w.DisplayLabel, _labelRight, labelBox, alpha);

            if (w.Copy.Active)
            {
                // Phase 16: a copy onto a remote well: a thin bar along its foot (its text is in the well's menu and the log).
                float fraction = (float)Math.Max(0, Math.Min(1, w.Copy.Progress));
                _brush.Color = w.Copy.Failed
                    ? new Color4(0.95f, 0.45f, 0.40f, 0.95f) : new Color4(0.45f, 0.65f, 1f, 0.95f);
                rt.FillRectangle(new Rect(r.X + 1, r.Bottom - 3, (r.Width - 2) * fraction, 2f), _brush);
            }
        }
    }
}
