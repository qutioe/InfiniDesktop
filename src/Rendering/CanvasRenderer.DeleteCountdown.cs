using System;
using System.Numerics;
using Vortice.Direct2D1;
using Vortice.Mathematics;
using Rect = System.Drawing.RectangleF;

namespace InfiniDesktop.Rendering
{
    /// <summary>Where a delete countdown's ring and buttons go for an icon on screen (DIPs). Drawing and hit-testing share it.</summary>
    internal readonly struct DeleteCountdownLayout
    {
        public readonly Vector2 Center;
        public readonly float Radius;
        public readonly Rect DeleteNow, Cancel;

        /// <param name="viewWidth">Screen size (DIPs): the buttons stay on screen (above the ring near the bottom edge).</param>
        public DeleteCountdownLayout(float iconX, float iconY, float iconSize, float viewWidth = float.MaxValue, float viewHeight = float.MaxValue)
        {
            Center = new Vector2(iconX + iconSize / 2, iconY + iconSize / 2);
            Radius = Math.Max(15f, iconSize * 0.62f);
            const float h = 24, gap = 6, wNow = 78, wCancel = 62, margin = 4;
            float top = Center.Y + Radius + 6, left = Center.X - (wNow + gap + wCancel) / 2;
            left = Math.Max(margin, Math.Min(viewWidth - margin - (wNow + gap + wCancel), left));
            if (top + h > viewHeight - margin) top = Center.Y - Radius - 6 - h;
            DeleteNow = new Rect(left, top, wNow, h);
            Cancel = new Rect(left + wNow + gap, top, wCancel, h);
        }
    }

    /// <summary>Backlog #9: the countdown shown over an icon after Delete, with Delete now / Cancel.</summary>
    internal sealed partial class CanvasRenderer
    {
        private static readonly Color4 CountdownAccent = new Color4(0.95f, 0.42f, 0.32f, 1f);

        /// <param name="remaining">Share of the countdown left (1 → 0).</param>
        /// <param name="count">How many items go with it (shown when more than one).</param>
        public void DrawDeleteCountdown(ID2D1RenderTarget rt, DeleteCountdownLayout l, double remaining, int seconds, int count)
        {
            var c = l.Center;
            float r = l.Radius;
            _brush.Color = new Color4(0f, 0f, 0f, 0.62f);
            rt.FillEllipse(new Ellipse(c, r, r), _brush);
            _brush.Color = new Color4(1f, 1f, 1f, 0.18f);
            rt.DrawEllipse(new Ellipse(c, r - 2.5f, r - 2.5f), _brush, 3f);

            // The remaining time as an arc from 12 o'clock, clockwise, shrinking (short segments: no path geometry needed).
            _brush.Color = CountdownAccent;
            double sweep = Math.Max(0, Math.Min(1, remaining)) * 2 * Math.PI;
            int segments = Math.Max(1, (int)Math.Ceiling(sweep / (2 * Math.PI) * 64));
            float ar = r - 2.5f;
            var prev = new Vector2(c.X, c.Y - ar);
            for (int i = 1; i <= segments; i++)
            {
                double a = -Math.PI / 2 + sweep * i / segments;
                var next = new Vector2(c.X + ar * (float)Math.Cos(a), c.Y + ar * (float)Math.Sin(a));
                rt.DrawLine(prev, next, _brush, 3f);
                prev = next;
            }

            _brush.Color = new Color4(1f, 1f, 1f, 0.95f);
            rt.DrawText(seconds.ToString(), _chipTextCenteredLarge, new Rect(c.X - r, c.Y - r, 2 * r, 2 * r), _brush);
            if (count > 1)
            {
                var badge = new Rect(c.X + r * 0.45f, c.Y - r - 4, 28, 16);
                _brush.Color = CountdownAccent;
                rt.FillRoundedRectangle(new RoundedRectangle(badge, 8, 8), _brush);
                _brush.Color = new Color4(1f, 1f, 1f, 1f);
                rt.DrawText("×" + count, _badgeText, badge, _brush);
            }

            DrawCountdownButton(rt, l.DeleteNow, "Delete now", CountdownAccent);
            DrawCountdownButton(rt, l.Cancel, "Cancel", new Color4(0.25f, 0.27f, 0.3f, 1f));
        }

        private void DrawCountdownButton(ID2D1RenderTarget rt, Rect b, string text, Color4 fill)
        {
            _brush.Color = new Color4(0f, 0f, 0f, 0.45f);
            rt.FillRoundedRectangle(new RoundedRectangle(new Rect(b.X + 1, b.Y + 1.5f, b.Width, b.Height), 6, 6), _brush);
            _brush.Color = fill;
            rt.FillRoundedRectangle(new RoundedRectangle(b, 6, 6), _brush);
            _brush.Color = new Color4(1f, 1f, 1f, 0.25f);
            rt.DrawRoundedRectangle(new RoundedRectangle(b, 6, 6), _brush, 1f);
            _brush.Color = new Color4(1f, 1f, 1f, 1f);
            rt.DrawText(text, _chipTextCentered, b, _brush);
        }
    }
}
