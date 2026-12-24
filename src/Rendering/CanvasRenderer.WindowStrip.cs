using System;
using System.Collections.Generic;
using System.Numerics;
using Vortice.Direct2D1;
using Vortice.Mathematics;
using Rect = System.Drawing.RectangleF;

namespace InfiniDesktop.Rendering
{
    /// <summary>Phase 36 (#85), Phase 37: the taskbar on an edge of the canvas (<see cref="WindowStrip"/>): a dock of plugin icons.</summary>
    internal sealed partial class CanvasRenderer
    {
        /// <summary>The taskbar's buttons (null: none on this view), how far it's out (0–1), its edge, and the button under the pointer.</summary>
        public IReadOnlyList<StripChip> StripChips { get; set; }
        public double StripProgress { get; set; }
        public TaskbarSide StripSide { get; set; } = TaskbarSide.Bottom;
        public int StripHover { get; set; } = -2;

        private static readonly Color4 DockBar = new Color4(0.07f, 0.08f, 0.11f, 0.90f);

        /// <summary>Screen DIPs, over everything else.</summary>
        public void DrawWindowStrip(ID2D1RenderTarget rt, double viewWidth, double viewHeight)
        {
            var chips = StripChips;
            if (chips == null || StripProgress <= 0 || StripSide == TaskbarSide.Off) return;
            var saved = rt.Transform;
            rt.Transform = Matrix3x2.Identity;
            try
            {
                var side = StripSide;
                var (strip, rects) = WindowStrip.Layout(chips.Count, viewWidth, viewHeight, StripProgress, side);
                var bar = new Rect((float)strip.X, (float)strip.Y, (float)strip.Width, (float)strip.Height);
                _brush.Color = DockBar;
                rt.FillRectangle(bar, _brush);
                _brush.Color = new Color4(1f, 1f, 1f, 0.10f);
                switch (side) // the edge towards the canvas
                {
                    case TaskbarSide.Left: rt.DrawLine(new Vector2(bar.Right - 0.5f, bar.Top), new Vector2(bar.Right - 0.5f, bar.Bottom), _brush, 1f); break;
                    case TaskbarSide.Right: rt.DrawLine(new Vector2(bar.Left + 0.5f, bar.Top), new Vector2(bar.Left + 0.5f, bar.Bottom), _brush, 1f); break;
                    default: rt.DrawLine(new Vector2(bar.Left, bar.Top + 0.5f), new Vector2(bar.Right, bar.Top + 0.5f), _brush, 1f); break;
                }
                Rect? hoverRect = null;
                string hoverText = null;
                for (int i = 0; i < rects.Count; i++)
                {
                    var c = chips[i];
                    bool more = i == rects.Count - 1 && rects.Count < chips.Count; // stands for the ones that don't fit
                    var r = new Rect((float)rects[i].X, (float)rects[i].Y, (float)rects[i].Width, (float)rects[i].Height);
                    bool hover = StripHover == i;
                    bool focused = !more && c.Focused;
                    if (focused || hover)
                    {
                        _brush.Color = focused ? new Color4(0.20f, 0.30f, 0.48f, hover ? 1f : 0.85f) : new Color4(1f, 1f, 1f, 0.14f);
                        rt.FillRoundedRectangle(new RoundedRectangle(r, 8, 8), _brush);
                    }
                    if (more) DrawDockGlyph(rt, r, "…");
                    else if (c.AllWindows) DrawAllWindowsGlyph(rt, r, c.Others);
                    else
                    {
                        float s = 28, ix = r.X + (r.Width - s) / 2, iy = r.Y + (r.Height - s) / 2;
                        var icon = ManifestIcon(c.Manifest);
                        float alpha = c.Manifest == null ? 0.4f : c.AllMinimized ? 0.6f : 1f;
                        if (icon != null && PluginBitmap(rt, icon) is ID2D1Bitmap b)
                            rt.DrawBitmap(b, new Vortice.RawRectF(ix, iy, ix + s, iy + s), alpha, BitmapInterpolationMode.Linear, null);
                        else
                        {
                            _brush.Color = new Color4(0.44f, 0.56f, 0.85f, alpha);
                            rt.FillRoundedRectangle(new RoundedRectangle(new Rect(ix, iy, s, s), 6, 6), _brush);
                            _brush.Color = new Color4(1f, 1f, 1f, alpha);
                            string letter = string.IsNullOrEmpty(c.Name) ? "?" : c.Name.Substring(0, 1).ToUpperInvariant();
                            rt.DrawText(letter, PluginFont(15, true, 1, 1, false), new Rect(ix, iy, s, s), _brush);
                        }
                        DrawWindowDots(rt, r, side, c);
                    }
                    if (hover)
                    {
                        hoverRect = r;
                        hoverText = more ? $"{chips.Count - rects.Count + 1} more: All windows…" : DockLabel(c);
                    }
                }
                if (hoverRect is Rect hr && !string.IsNullOrEmpty(hoverText)) DrawDockTip(rt, hr, hoverText, side, viewWidth, viewHeight);
            }
            finally { rt.Transform = saved; }
        }

        /// <summary>What the tip over a button says.</summary>
        internal static string DockLabel(StripChip c)
        {
            if (c.AllWindows) return c.Others > 0 ? $"All windows ({c.Others} on other desktops)" : "All windows";
            string name = c.Name ?? "";
            if (c.Manifest == null)
            {
                string computer = Canvas.PluginKeys.ComputerOf(c.Key);
                return computer != null ? $"{name} ({computer} isn't connected)" : $"{name} (not installed)";
            }
            if (c.Windows.Count == 1) return c.Windows[0].Caption + (c.Windows[0].Minimized ? " (minimized)" : "");
            if (c.Windows.Count > 1) return $"{name}: {c.Windows.Count} windows";
            return name;
        }

        /// <summary>Under the icon (beside it on a side dock): a dot per window (up to three); a bar for the one with the keyboard.</summary>
        private void DrawWindowDots(ID2D1RenderTarget rt, Rect r, TaskbarSide side, StripChip c)
        {
            int n = Math.Min(3, c.Windows.Count);
            if (n == 0) return;
            bool vertical = WindowStrip.Vertical(side);
            float dot = 4, gap = 3;
            float length = c.Focused ? 16 : n * dot + (n - 1) * gap;
            _brush.Color = c.Focused ? PluginAccent : c.AllMinimized ? new Color4(0.65f, 0.68f, 0.75f, 0.8f) : new Color4(0.85f, 0.88f, 0.95f, 1f);
            if (!vertical)
            {
                float x = r.X + (r.Width - length) / 2, y = r.Bottom - 4;
                if (c.Focused) rt.FillRoundedRectangle(new RoundedRectangle(new Rect(x, y - 1.5f, length, 3), 1.5f, 1.5f), _brush);
                else for (int i = 0; i < n; i++) rt.FillEllipse(new Ellipse(new Vector2(x + dot / 2 + i * (dot + gap), y), dot / 2, dot / 2), _brush);
            }
            else
            {
                float y = r.Y + (r.Height - length) / 2, x = side == TaskbarSide.Left ? r.X + 2 : r.Right - 2;
                if (c.Focused) rt.FillRoundedRectangle(new RoundedRectangle(new Rect(x - 1.5f, y, 3, length), 1.5f, 1.5f), _brush);
                else for (int i = 0; i < n; i++) rt.FillEllipse(new Ellipse(new Vector2(x, y + dot / 2 + i * (dot + gap)), dot / 2, dot / 2), _brush);
            }
        }

        private void DrawAllWindowsGlyph(ID2D1RenderTarget rt, Rect r, int others)
        {
            float s = 8, g = 3, total = 2 * s + g, x = r.X + (r.Width - total) / 2, y = r.Y + (r.Height - total) / 2;
            _brush.Color = new Color4(0.85f, 0.88f, 0.95f, 0.9f);
            for (int i = 0; i < 2; i++)
                for (int j = 0; j < 2; j++)
                    rt.FillRoundedRectangle(new RoundedRectangle(new Rect(x + i * (s + g), y + j * (s + g), s, s), 1.5f, 1.5f), _brush);
            if (others > 0)
            {
                string t = others > 99 ? "99+" : others.ToString();
                var badge = new Rect(r.Right - 18, r.Y + 3, 16, 13);
                _brush.Color = PluginAccent;
                rt.FillRoundedRectangle(new RoundedRectangle(badge, 6, 6), _brush);
                _brush.Color = new Color4(0.05f, 0.06f, 0.08f, 1f);
                rt.DrawText(t, PluginFont(9, true, 1, 1, false), badge, _brush);
            }
        }

        private void DrawDockGlyph(ID2D1RenderTarget rt, Rect r, string text)
        {
            _brush.Color = new Color4(0.85f, 0.88f, 0.95f, 0.9f);
            rt.DrawText(text, PluginFont(16, true, 1, 1, false), r, _brush);
        }

        /// <summary>The name of the button under the pointer, in a small box towards the canvas.</summary>
        private void DrawDockTip(ID2D1RenderTarget rt, Rect button, string text, TaskbarSide side, double viewWidth, double viewHeight)
        {
            var (tw, th) = NoteText.Measure(text, 12, 0);
            float w = (float)Math.Min(tw + 16, viewWidth - 8), h = (float)th + 8;
            float x, y;
            switch (side)
            {
                case TaskbarSide.Left: x = button.Right + 14; y = button.Y + (button.Height - h) / 2; break;
                case TaskbarSide.Right: x = button.Left - 14 - w; y = button.Y + (button.Height - h) / 2; break;
                default: x = button.X + (button.Width - w) / 2; y = button.Y - 14 - h; break;
            }
            x = (float)Math.Max(4, Math.Min(viewWidth - w - 4, x));
            y = (float)Math.Max(4, Math.Min(viewHeight - h - 4, y));
            var box = new Rect(x, y, w, h);
            _brush.Color = new Color4(0.10f, 0.11f, 0.15f, 0.96f);
            rt.FillRoundedRectangle(new RoundedRectangle(box, 5, 5), _brush);
            _brush.Color = new Color4(1f, 1f, 1f, 0.14f);
            rt.DrawRoundedRectangle(new RoundedRectangle(box, 5, 5), _brush, 1f);
            _brush.Color = new Color4(0.93f, 0.95f, 1f, 1f);
            rt.DrawText(text, PluginFont(12, false, 1, 1, false), box, _brush, DrawTextOptions.Clip);
        }
    }
}
