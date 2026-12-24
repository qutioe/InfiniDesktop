using System;
using System.Collections.Generic;
using System.Numerics;
using InfiniDesktop.Canvas;
using InfiniDesktop.Shell;
using Vortice;
using Vortice.Direct2D1;
using Vortice.DirectWrite;
using Vortice.Mathematics;
using Rect = System.Drawing.RectangleF;

namespace InfiniDesktop.Rendering
{
    /// <summary>
    /// Icon labels with an adjustable dark glow (backlog #41) and icons' own pictures (backlog #38).
    /// </summary>
    internal sealed partial class CanvasRenderer
    {
        /// <summary>Strength of the glow behind labels: 0 = the old 1-pixel shadow … 1 = a strong dark halo.</summary>
        public double LabelGlow { get; set; } = 0.5;

        /// <summary>Fisheye border: icons drawn at less than this share of their size lose their label (0 = all keep one, 1 = none).</summary>
        public double FisheyeLabelMinScale { get; set; } = 0.5;

        // Text layouts are made once per label and drawn several times (the glow is the text drawn around itself).
        private readonly Dictionary<(string text, IDWriteTextFormat format, int w, int h), IDWriteTextLayout> _labelLayouts = new Dictionary<(string, IDWriteTextFormat, int, int), IDWriteTextLayout>();

        private IDWriteTextLayout LabelLayout(string text, IDWriteTextFormat format, Rect rect)
        {
            var key = (text ?? "", format, (int)Math.Round(rect.Width), (int)Math.Round(rect.Height)); // the box decides wrapping and centring
            if (_labelLayouts.TryGetValue(key, out var layout)) return layout;
            if (_labelLayouts.Count > 4000) { foreach (var l in _labelLayouts.Values) l.Dispose(); _labelLayouts.Clear(); }
            layout = _dwrite.CreateTextLayout(key.Item1, format, rect.Width, rect.Height);
            _labelLayouts[key] = layout;
            return layout;
        }

        // Offsets (DIPs) of the glow passes: a ring at 1 and, for stronger glows, one at 2.
        private static readonly Vector2[] Ring1 = { new Vector2(-1, -1), new Vector2(1, -1), new Vector2(-1, 1), new Vector2(1, 1), new Vector2(0, -1.3f), new Vector2(0, 1.3f), new Vector2(-1.3f, 0), new Vector2(1.3f, 0) };
        private static readonly Vector2[] Ring2 = { new Vector2(-2, 0), new Vector2(2, 0), new Vector2(0, -2), new Vector2(0, 2), new Vector2(-1.5f, -1.5f), new Vector2(1.5f, -1.5f), new Vector2(-1.5f, 1.5f), new Vector2(1.5f, 1.5f) };

        private void DrawLabel(ID2D1RenderTarget rt, CanvasItem item, IDWriteTextFormat format, Rect rect, float alpha)
        {
            DrawLabelText(rt, item.Label, format, rect, alpha);
            if (item.Chat?.Gist is string gist) // #84 (Phase 33): the gist, fainter, under the title
            {
                bool right = item.Placement == LabelPlacement.Right;
                float top = right ? rect.Y + (float)CanvasScene.LabelHeightRight : rect.Y + rect.Height;
                var gistRect = new Rect(rect.X, top, rect.Width, (float)CanvasScene.ChatGistHeight);
                DrawLabelText(rt, gist, right ? _chatGist : _chatGistCentered, gistRect, alpha * ChatGistOpacity);
            }
        }

        /// <summary>#84: how strong a chat tile's gist is next to its title.</summary>
        private const float ChatGistOpacity = 0.72f;

        /// <summary>#84: a faint card behind a chat tile, so title and gist read as one thing.</summary>
        private void DrawChatCard(ID2D1RenderTarget rt, CanvasItem item, float alpha0)
        {
            var b = item.Bounds;
            var r = new Rect((float)b.X - 4, (float)b.Y - 3, (float)b.Width + 8, (float)b.Height + 6);
            _brush.Color = new Color4(0f, 0f, 0f, 0.22f * alpha0);
            rt.FillRoundedRectangle(new RoundedRectangle(r, 5, 5), _brush);
            _brush.Color = new Color4(1f, 1f, 1f, 0.10f * alpha0);
            rt.DrawRoundedRectangle(new RoundedRectangle(r, 5, 5), _brush, 1f);
        }

        private void DrawLabelText(ID2D1RenderTarget rt, string text, IDWriteTextFormat format, Rect rect, float alpha)
        {
            // The right-hand label format trims with an ellipsis; layouts keep that (it's a property of the format).
            var layout = LabelLayout(text, format, rect);
            var origin = new Vector2(rect.X, rect.Y);
            float glow = (float)Math.Max(0, Math.Min(1, LabelGlow));
            if (glow <= 0.01f)
            {
                _brush.Color = new Color4(LabelShadow.R, LabelShadow.G, LabelShadow.B, LabelShadow.A * alpha);
                rt.DrawTextLayout(origin + new Vector2(1, 1), layout, _brush, DrawTextOptions.None);
            }
            else
            {
                // Eight overlapping passes add up (1 − (1 − a)^8): pick each pass's alpha so the ring as a whole reaches
                // the strength the slider asks for, scaled with the label's own fading (a missing item's glow fades too).
                float inner = (0.35f + 0.6f * glow) * alpha, outer = 0.55f * glow * alpha;
                _brush.Color = new Color4(0f, 0f, 0f, PerPass(inner, Ring1.Length));
                foreach (var o in Ring1) rt.DrawTextLayout(origin + o, layout, _brush, DrawTextOptions.None);
                if (glow > 0.4f)
                {
                    _brush.Color = new Color4(0f, 0f, 0f, PerPass(outer, Ring2.Length));
                    foreach (var o in Ring2) rt.DrawTextLayout(origin + o, layout, _brush, DrawTextOptions.None);
                }
            }
            _brush.Color = new Color4(LabelColor.R, LabelColor.G, LabelColor.B, LabelColor.A * alpha);
            rt.DrawTextLayout(origin, layout, _brush, DrawTextOptions.None);
        }

        private static float PerPass(float target, int passes) => 1f - (float)Math.Pow(1 - Math.Min(0.99, target), 1.0 / passes);

        // ───────────────────────── Fisheye periphery labels (#16) ─────────────────────────

        /// <summary>Periphery icons and dots drawn this frame: centre x, centre y and drawn size (DIPs).</summary>
        private readonly List<(CanvasItem item, float x, float y, float size)> _peripheryLabels = new List<(CanvasItem, float, float, float)>();
        private readonly HashSet<long> _peripheryTaken = new HashSet<long>();
        /// <summary>The most labels drawn in one frame.</summary>
        private const int PeripheryLabelMax = 400;
        /// <summary>Labels shrink with their icon, but not below this share of their true size (still readable).</summary>
        private const float PeripheryLabelMinScale = 0.6f;

        /// <summary>
        /// The slider's rule: a border icon keeps its label while it's drawn at least <see cref="FisheyeLabelMinScale"/> of its
        /// true size. At 100 % no border icon has one (as before #16); at 0 % every icon and dot does.
        /// </summary>
        private bool KeepsPeripheryLabel(CanvasItem item, float drawnSize)
        {
            double min = FisheyeLabelMinScale;
            if (min >= 0.999) return false;
            return item.Size > 0 && drawnSize >= item.Size * min;
        }

        /// <summary>
        /// Labels of the border's icons: in the same place relative to the icon as on the canvas (to the right of small icons),
        /// scaled down with the icon, so an icon crossing the edge keeps its label where it was, at nearly its size. Biggest
        /// icons (nearest the 1:1 area) first; a label that would overlap one already placed is left out, so a crowded edge
        /// stays readable instead of smeared.
        /// </summary>
        private void DrawPeripheryLabels(ID2D1RenderTarget rt)
        {
            if (_peripheryLabels.Count == 0) return;
            // Thousands of candidates on a big desktop: cheap per label. A coarse occupancy grid instead of comparing with
            // every label already placed (cells are a little bigger than needed, so near-misses count as clashes too).
            _peripheryLabels.Sort((a, b) => b.size.CompareTo(a.size));
            _peripheryTaken.Clear();
            var saved = rt.Transform;
            int drawn = 0;
            foreach (var (item, cx, cy, size) in _peripheryLabels)
            {
                float k = Math.Max(PeripheryLabelMinScale, Math.Min(1f, size / (float)item.Size));
                bool right = item.Placement == LabelPlacement.Right;
                var format = right ? _labelRight : _labelBelow;
                float w = (float)(right ? CanvasScene.LabelWidthRight : CanvasScene.LabelWidthBelow);
                float h = right ? (float)Math.Max(item.Size, CanvasScene.LabelHeightRight) : (float)CanvasScene.LabelHeightBelow;
                var box = new Rect(0, 0, w, h);
                var layout = LabelLayout(item.Label, format, box);
                var m = layout.Metrics;
                float gap = (float)CanvasScene.LabelGap * k;
                float x0 = right ? cx + size / 2 + gap : cx - w * k / 2;
                float y0 = right ? cy - h * k / 2 : cy + size / 2 + gap;

                // What the text actually covers, on screen.
                var used = right ? new Rect(x0, y0 + (h - m.Height) / 2 * k, m.WidthIncludingTrailingWhitespace * k, m.Height * k)
                                 : new Rect(cx - m.Width * k / 2, y0, m.Width * k, m.Height * k);
                int c0 = (int)Math.Floor(used.X / CellW), c1 = (int)Math.Floor(used.Right / CellW);
                int r0 = (int)Math.Floor(used.Y / CellH), r1 = (int)Math.Floor(used.Bottom / CellH);
                bool clash = false;
                for (int ry = r0; ry <= r1 && !clash; ry++)
                    for (int rx = c0; rx <= c1; rx++)
                        if (_peripheryTaken.Contains(Cell(rx, ry))) { clash = true; break; }
                if (clash) continue;
                for (int ry = r0; ry <= r1; ry++)
                    for (int rx = c0; rx <= c1; rx++) _peripheryTaken.Add(Cell(rx, ry));

                float alpha = item.Missing ? 0.35f : 1f;
                rt.Transform = Matrix3x2.CreateScale(k) * Matrix3x2.CreateTranslation(x0, y0) * saved;
                if (k >= 0.75f) DrawLabelText(rt, item.Label, format, box, alpha); // near the edge: exactly the canvas's look
                else
                {
                    // Further out (and up to 400 of them): one shadow pass instead of the glow rings.
                    _brush.Color = new Color4(0f, 0f, 0f, 0.85f * alpha);
                    rt.DrawTextLayout(new Vector2(1, 1), layout, _brush, DrawTextOptions.None);
                    _brush.Color = new Color4(LabelColor.R, LabelColor.G, LabelColor.B, LabelColor.A * alpha);
                    rt.DrawTextLayout(Vector2.Zero, layout, _brush, DrawTextOptions.None);
                }
                if (++drawn >= PeripheryLabelMax) break;
            }
            rt.Transform = saved;
            _peripheryLabels.Clear();
        }

        private const float CellW = 16f, CellH = 7f;
        private static long Cell(int x, int y) => ((long)x << 32) ^ (uint)y;

        private void ReleaseLabelLayouts()
        {
            foreach (var l in _labelLayouts.Values) l.Dispose();
            _labelLayouts.Clear();
        }

        // ───────────────────────── Icons' own pictures (#38) ─────────────────────────

        /// <summary>An icon picture by its stored name: decoded pixels, or null while it's being decoded.</summary>
        public Func<string, IconPixels> CustomIconPixels { get; set; } = _ => null;

        // Each picture at a few sizes (each half the one before, made by drawing it at half size), so a big picture on a
        // small icon is a gentle reduction instead of a jagged 16:1 one.
        private readonly Dictionary<(string name, int px), ID2D1Bitmap> _customIcons = new Dictionary<(string, int), ID2D1Bitmap>();

        private ID2D1Bitmap CustomIconBitmap(ID2D1RenderTarget rt, string name, float targetPixels)
        {
            var full = CustomIconBitmap(rt, name);
            if (full == null) return null;
            var size = full.PixelSize;
            int longest = Math.Max(size.Width, size.Height);
            int want = longest;
            while (want / 2 >= targetPixels * 1.4 && want / 2 >= 8) want /= 2;
            if (want == longest) return full;
            if (_customIcons.TryGetValue((name, want), out var cached)) return cached;
            // Halve step by step from the next size up.
            var source = CustomIconBitmap(rt, name, want * 1.5f / 1.4f); // a target that selects exactly the level twice this size
            var s = source.PixelSize;
            try
            {
                // The render target owns its bitmap (disposing it frees the bitmap too), so it's kept with it.
                var target = rt.CreateCompatibleRenderTarget(new System.Drawing.SizeF(Math.Max(1, s.Width / 2), Math.Max(1, s.Height / 2)),
                                                             new System.Drawing.Size(Math.Max(1, s.Width / 2), Math.Max(1, s.Height / 2)), null, CompatibleRenderTargetOptions.None);
                target.BeginDraw();
                target.Clear(new Color4(0f, 0f, 0f, 0f));
                target.DrawBitmap(source, new RawRectF(0, 0, Math.Max(1, s.Width / 2), Math.Max(1, s.Height / 2)), 1f, BitmapInterpolationMode.Linear, null);
                target.EndDraw();
                var half = target.Bitmap;
                _iconScaleTargets.Add(target);
                _customIcons[(name, want)] = half;
                return half;
            }
            catch (Exception ex) { Log.Info($"Scaling icon picture {name} failed: {ex.Message}"); return full; }
        }

        /// <summary>The picture's rectangle inside an icon's square, keeping its proportions (a wide picture is letterboxed).</summary>
        private static RawRectF Letterboxed(ID2D1Bitmap bitmap, float x, float y, float s)
        {
            var p = bitmap.PixelSize;
            float w = s, h = s;
            if (p.Width > p.Height) h = s * p.Height / Math.Max(1, p.Width);
            else if (p.Height > p.Width) w = s * p.Width / Math.Max(1, p.Height);
            float ox = x + (s - w) / 2, oy = y + (s - h) / 2;
            return new RawRectF(ox, oy, ox + w, oy + h);
        }

        private ID2D1Bitmap CustomIconBitmap(ID2D1RenderTarget rt, string name)
        {
            if (_customIcons.TryGetValue((name, 0), out var cached)) return cached;
            var pixels = CustomIconPixels(name);
            if (pixels == null) return null;
            if (_customIcons.Count > 512) ReleaseCustomIcons();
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
            catch (Exception ex) { Log.Info($"Icon picture {name} unusable: {ex.Message}"); return null; }
            _customIcons[(name, 0)] = bitmap;
            if (!_amalgamByName.ContainsKey(name)) _amalgamByName[name] = IconColors.Amalgam(pixels);
            return bitmap;
        }

        private readonly Dictionary<string, uint> _amalgamByName = new Dictionary<string, uint>(StringComparer.OrdinalIgnoreCase);

        private readonly List<ID2D1BitmapRenderTarget> _iconScaleTargets = new List<ID2D1BitmapRenderTarget>();

        private void ReleaseCustomIcons()
        {
            foreach (var kv in _customIcons) if (kv.Key.px == 0) kv.Value.Dispose(); // the scaled ones belong to their targets
            _customIcons.Clear();
            foreach (var t in _iconScaleTargets) t.Dispose();
            _iconScaleTargets.Clear();
        }
    }
}