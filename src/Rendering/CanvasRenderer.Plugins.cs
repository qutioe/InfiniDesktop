using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using InfiniDesktop.Canvas;
using InfiniDesktop.PluginSdk;
using InfiniDesktop.Plugins;
using InfiniDesktop.Shell;
using Vortice;
using Vortice.Direct2D1;
using Vortice.DirectWrite;
using Vortice.Mathematics;
using Rect = System.Drawing.RectangleF;

namespace InfiniDesktop.Rendering
{
    /// <summary>
    /// Plugin instances (Phase 5; design doc §12.1 "compositing-native content"): the host draws each instance's retained
    /// display list itself, so plugin content is crisp, clipped to its rectangle, and takes part in transitions, portals,
    /// the preview and fisheye like any canvas content.
    /// </summary>
    internal sealed partial class CanvasRenderer
    {
        public PluginHost Plugins { get; set; }
        /// <summary>The instance under the pointer: its hover frame (E3) is shown.</summary>
        public HostedInstance HoverPlugin { get; set; }

        private static readonly Color4 PluginPanel = new Color4(0.11f, 0.13f, 0.17f, 1f);
        private static readonly Color4 PluginAccent = new Color4(0.45f, 0.65f, 1f, 0.95f);

        private readonly Dictionary<IconPixels, (ID2D1Bitmap bitmap, long lastUsed)> _pluginBitmaps = new Dictionary<IconPixels, (ID2D1Bitmap, long)>();
        private readonly Dictionary<string, IconPixels> _manifestIcons = new Dictionary<string, IconPixels>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<(float size, bool bold, int align, int valign, bool wrap, bool italic, bool mono), IDWriteTextFormat> _pluginFonts =
            new Dictionary<(float, bool, int, int, bool, bool, bool), IDWriteTextFormat>();

        private void DrawPluginItem(ID2D1RenderTarget rt, CanvasItem item, float dpiScale)
        {
            if (!(item.Payload is HostedInstance inst)) return;
            DrawPluginInstance(rt, inst, item.Bounds, item.IsSelected, dpiScale);
        }

        /// <summary>One instance at <paramref name="r"/> in the current transform (canvas units, or screen DIPs when pinned).</summary>
        public void DrawPluginInstance(ID2D1RenderTarget rt, HostedInstance inst, CanvasRect frame, bool selected, float dpiScale)
        {
            var whole = new Rect((float)frame.X, (float)frame.Y, (float)frame.Width, (float)frame.Height);
            bool bare = inst.Frameless && !inst.Minimized; // Phase 39: nothing around the content
            if (selected && !bare)
            {
                var sel = new Rect(whole.X - 3, whole.Y - 3, whole.Width + 6, whole.Height + 6);
                _brush.Color = SelectionFill;
                rt.FillRoundedRectangle(new RoundedRectangle(sel, 6, 6), _brush);
            }
            if (inst.Minimized) { DrawMinimizedWindow(rt, inst, whole); return; } // Phase 36 (#85): an icon where it sits

            bool titleBar = inst.ShowsTitleBar;
            var r = PluginChrome.Content(frame, inst.Top); // the content, under its title bar (Phase 36)
            var rect = new Rect((float)r.X, (float)r.Y, (float)r.Width, (float)r.Height);
            if (titleBar) DrawTitleBar(rt, inst, frame);

            if (inst.Window != null) // Phase 23 (#12): a live window picture, not a plugin
            {
                DrawLiveWindow(rt, inst, rect);
                if (inst == HoverPlugin) DrawPluginChrome(rt, inst, frame);
                return;
            }

            string waiting = Plugins?.WaitingFor(inst); // Phase 12: a remote plugin whose computer is away
            string status = waiting != null ? $"Waiting for {waiting}…"
                          : inst.Manifest == null ? $"“{inst.PluginId}” isn't installed"
                          : Plugins != null && Plugins.IsBlocked(inst) ? $"{inst.Name} isn't allowed to run — click to choose again"
                          : inst.HasCrashed ? $"⟳  {inst.Name} stopped — click to restart"
                          : Plugins != null && Plugins.IsAwaitingApproval(inst) ? $"Waiting for your OK to run {inst.Name}…"
                          : inst.Ops == null && inst.Live ? $"Starting {inst.Name}…"
                          : null;
            if (inst.Ops != null) DrawDisplayList(rt, inst.Ops, inst.Process, rect);
            else DrawPluginStandIn(rt, inst, rect);
            if (status != null && (inst.Ops == null || waiting != null || inst.HasCrashed || inst.Manifest == null || Plugins.IsBlocked(inst))) DrawStatusBanner(rt, rect, status, inst.Ops != null);

            // Phase 43: the active window's outline only for windows without a permanent title bar, and only if asked for
            // (a title bar shows it by its colour). Frameless windows get nothing else around them.
            if (inst.Focused && OutlineActiveWindow && !titleBar)
            {
                _brush.Color = PluginAccent;
                rt.DrawRoundedRectangle(new RoundedRectangle(new Rect(whole.X - 1, whole.Y - 1, whole.Width + 2, whole.Height + 2), 6, 6), _brush, 2f / dpiScale * 2);
            }
            if (bare) return; // Phase 39
            if (inst == HoverPlugin) DrawPluginChrome(rt, inst, frame);
        }

        // ───────────────────────── Phase 36 (#85): title bars and minimized windows ─────────────────────────

        /// <summary>Phase 43: outline the active window when it has no permanent title bar (AppSettings.OutlineActiveWindow).</summary>
        public bool OutlineActiveWindow { get; set; }

        // Phase 42: the active window (the one with the keyboard) stands out: a blue bar and bright text; the others darker and dimmer.
        private static readonly Color4 TitleBarColour = new Color4(0.085f, 0.10f, 0.14f, 1f);
        private static readonly Color4 TitleBarFocused = new Color4(0.15f, 0.27f, 0.48f, 1f);

        /// <summary>The permanent title bar: icon, name and title, then minimize, maximize, close (and pin).</summary>
        private void DrawTitleBar(ID2D1RenderTarget rt, HostedInstance inst, CanvasRect frame)
        {
            var bar = PluginChrome.Bar(frame, titleBar: true);
            var barRect = new Rect((float)bar.X, (float)bar.Y, (float)bar.Width, (float)bar.Height);
            _brush.Color = inst.Focused ? TitleBarFocused : TitleBarColour;
            rt.PushAxisAlignedClip(barRect, AntialiasMode.PerPrimitive);
            // Rounded at the top only: a rounded rectangle reaching below the bar, clipped to it.
            rt.FillRoundedRectangle(new RoundedRectangle(new Rect(barRect.X, barRect.Y, barRect.Width, barRect.Height + 8), 7, 7), _brush);
            rt.PopAxisAlignedClip();
            float x = barRect.X + 7;
            var icon = ManifestIcon(inst.Manifest);
            if (icon != null && PluginBitmap(rt, icon) is ID2D1Bitmap b)
            {
                float s = 16, y = barRect.Y + (barRect.Height - s) / 2;
                rt.DrawBitmap(b, new RawRectF(x, y, x + s, y + s), 1f, BitmapInterpolationMode.Linear, null);
                x += s + 6;
            }
            bool hover = inst == HoverPlugin;
            int buttons = 4; // close, maximize, minimize, pin
            float textRight = (float)(bar.Right - buttons * (PluginChrome.TitleButton + 2) - 4);
            if (textRight > x + 8)
            {
                _brush.Color = new Color4(0.93f, 0.95f, 1f, inst.Focused ? 1f : 0.6f);
                string name = (inst.Pinned ? "📌 " : "") + inst.Name;
                var nameFont = PluginFont(12, true, 0, 1, false);
                rt.DrawText(name, nameFont, new Rect(x, barRect.Y, textRight - x, barRect.Height), _brush, DrawTextOptions.Clip);
                if (!string.IsNullOrEmpty(inst.Title))
                {
                    float nameWidth;
                    using (var layout = _dwrite.CreateTextLayout(name, nameFont, 10000, (float)barRect.Height)) nameWidth = layout.Metrics.WidthIncludingTrailingWhitespace;
                    float tx = x + nameWidth + 8;
                    if (textRight > tx + 12)
                    {
                        _brush.Color = new Color4(0.75f, 0.79f, 0.88f, inst.Focused ? 1f : 0.55f);
                        rt.DrawText("— " + inst.Title, PluginFont(12, false, 0, 1, false), new Rect(tx, barRect.Y, textRight - tx, barRect.Height), _brush, DrawTextOptions.Clip);
                    }
                }
            }
            // The buttons: always there (dimmer until the pointer is over the window), like a program's own title bar.
            float alpha = hover || inst.Focused ? 1f : 0.65f;
            DrawTitleButton(rt, PluginChrome.CloseButton(frame, true), "✕", alpha);
            DrawTitleButton(rt, PluginChrome.MaximizeButton(frame, true), inst.Maximized ? "❐" : "☐", alpha);
            DrawTitleButton(rt, PluginChrome.MinimizeButton(frame, true), "–", alpha);
            DrawTitleButton(rt, PluginChrome.PinButton(frame, true), inst.Pinned ? "⇲" : "📌", alpha * (hover ? 1f : 0.7f));
        }

        private void DrawTitleButton(ID2D1RenderTarget rt, CanvasRect r, string glyph, float alpha)
        {
            var rect = new Rect((float)r.X, (float)r.Y, (float)r.Width, (float)r.Height);
            _brush.Color = new Color4(1f, 1f, 1f, 0.08f * alpha);
            rt.FillRoundedRectangle(new RoundedRectangle(rect, 4, 4), _brush);
            _brush.Color = new Color4(0.92f, 0.94f, 1f, alpha);
            rt.DrawText(glyph, PluginFont(12, false, 1, 1, false), rect, _brush);
        }

        /// <summary>A minimized window: its icon on a small tile, its name below (the content is paused).</summary>
        private void DrawMinimizedWindow(ID2D1RenderTarget rt, HostedInstance inst, Rect r)
        {
            bool hover = inst == HoverPlugin;
            _brush.Color = new Color4(0.11f, 0.13f, 0.18f, hover ? 0.95f : 0.85f);
            rt.FillRoundedRectangle(new RoundedRectangle(r, 10, 10), _brush);
            _brush.Color = inst.Focused ? PluginAccent : new Color4(1f, 1f, 1f, hover ? 0.35f : 0.18f);
            rt.DrawRoundedRectangle(new RoundedRectangle(r, 10, 10), _brush, 1f);
            float s = 40, ix = r.X + (r.Width - s) / 2, iy = r.Y + 8;
            var icon = inst.Window == null ? ManifestIcon(inst.Manifest) : null;
            if (icon != null && PluginBitmap(rt, icon) is ID2D1Bitmap b)
                rt.DrawBitmap(b, new RawRectF(ix, iy, ix + s, iy + s), 1f, BitmapInterpolationMode.Linear, null);
            else
            {
                _brush.Color = new Color4(0.45f, 0.65f, 1f, 0.8f);
                rt.FillRoundedRectangle(new RoundedRectangle(new Rect(ix, iy, s, s), 8, 8), _brush);
            }
            _brush.Color = new Color4(0.92f, 0.94f, 1f, 1f);
            rt.DrawText(inst.Name ?? "", PluginFont(11, false, 1, 0, true), new Rect(r.X + 4, iy + s + 4, r.Width - 8, r.Bottom - (iy + s + 4) - 2), _brush, DrawTextOptions.Clip);
        }

        /// <summary>Before a plugin has drawn anything (or when it can't run): a panel with its icon and name (D2).</summary>
        private void DrawPluginStandIn(ID2D1RenderTarget rt, HostedInstance inst, Rect rect)
        {
            _brush.Color = PluginPanel;
            rt.FillRoundedRectangle(new RoundedRectangle(rect, 8, 8), _brush);
            _brush.Color = new Color4(1f, 1f, 1f, 0.14f);
            rt.DrawRoundedRectangle(new RoundedRectangle(rect, 8, 8), _brush, 1f);
            var icon = ManifestIcon(inst.Manifest);
            float s = Math.Min(48, Math.Min(rect.Width, rect.Height) / 3);
            if (icon != null && PluginBitmap(rt, icon) is ID2D1Bitmap b)
                rt.DrawBitmap(b, new RawRectF(rect.X + rect.Width / 2 - s / 2, rect.Y + rect.Height / 2 - s / 2 - 10, rect.X + rect.Width / 2 + s / 2, rect.Y + rect.Height / 2 + s / 2 - 10), 0.9f, BitmapInterpolationMode.Linear, null);
            _brush.Color = new Color4(0.85f, 0.88f, 0.95f, 0.9f);
            rt.DrawText(inst.Name ?? "", PluginFont(12, true, 1, 0, false), new Rect(rect.X + 6, rect.Y + rect.Height / 2 + s / 2 - 4, rect.Width - 12, 20), _brush);
        }

        private void DrawStatusBanner(ID2D1RenderTarget rt, Rect rect, string text, bool overContent)
        {
            float h = 26;
            var bar = new Rect(rect.X, rect.Bottom - h, rect.Width, h);
            if (!overContent) bar = new Rect(rect.X, rect.Y + rect.Height - h - 4, rect.Width, h);
            if (overContent)
            {
                _brush.Color = new Color4(0f, 0f, 0f, 0.45f); // dim the stale last frame
                rt.FillRoundedRectangle(new RoundedRectangle(rect, 8, 8), _brush);
            }
            _brush.Color = new Color4(0.85f, 0.88f, 0.95f, 1f);
            rt.DrawText(text, PluginFont(11, false, 1, 1, false), bar, _brush);
        }

        private void DrawPluginChrome(ID2D1RenderTarget rt, HostedInstance inst, CanvasRect r)
        {
            if (!inst.ShowsTitleBar) // a permanent title bar has its buttons already (Phase 36): only the edge and grip here
            {
                var bar = PluginChrome.Bar(r);
                var barRect = new Rect((float)bar.X, (float)bar.Y, (float)bar.Width, (float)bar.Height);
                _brush.Color = inst.Focused ? new Color4(0.15f, 0.27f, 0.48f, 0.97f) : new Color4(0.08f, 0.10f, 0.15f, 0.97f); // over the plugin's own top edge: nearly opaque (Phase 42: blue when active)
                rt.FillRoundedRectangle(new RoundedRectangle(barRect, 6, 6), _brush);
                _brush.Color = new Color4(0.92f, 0.94f, 1f, 1f);
                rt.DrawText((inst.Pinned ? "📌 " : "") + inst.Name, _chipText, new Rect(barRect.X + 8, barRect.Y, Math.Max(10, barRect.Width - 4 * 21 - 10), barRect.Height), _brush);
                DrawPortalButton(rt, PluginChrome.PinButton(r), inst.Pinned ? "⇲" : "📌");
                DrawPortalButton(rt, PluginChrome.MinimizeButton(r), "–"); // Phase 36 (#85)
                DrawPortalButton(rt, PluginChrome.MaximizeButton(r), inst.Maximized ? "❐" : "☐");
                DrawPortalButton(rt, PluginChrome.CloseButton(r), "✕");
            }
            _brush.Color = new Color4(1f, 1f, 1f, 0.12f);
            rt.DrawRoundedRectangle(new RoundedRectangle(new Rect((float)r.X, (float)r.Y, (float)r.Width, (float)r.Height), 8, 8), _brush, 1f);
            var g = PluginChrome.Grip(r);
            _brush.Color = new Color4(1f, 1f, 1f, 0.45f);
            for (int i = 1; i <= 3; i++)
                rt.DrawLine(new Vector2((float)(g.Right - 3 - 3 * i), (float)g.Bottom - 3), new Vector2((float)g.Right - 3, (float)(g.Bottom - 3 - 3 * i)), _brush, 1f);
        }

        /// <summary>A plugin's display list (A1), clipped to its rectangle, in the current transform.</summary>
        public void DrawDisplayList(ID2D1RenderTarget rt, IReadOnlyList<DrawOp> ops, PluginProcess process, Rect rect)
        {
            var saved = rt.Transform;
            rt.PushAxisAlignedClip(rect, AntialiasMode.PerPrimitive);
            rt.Transform = Matrix3x2.CreateTranslation(rect.X, rect.Y) * saved;
            try
            {
                foreach (var op in ops)
                {
                    if (op == null) continue;
                    try { DrawOpChecked(rt, op, process); }
                    catch (Exception ex) when (!(ex is SharpGen.Runtime.SharpGenException)) { /* one bad op is skipped, not the frame */ }
                }
            }
            finally
            {
                rt.Transform = saved;
                rt.PopAxisAlignedClip();
            }
        }

        /// <summary>One op. Values were sanitized when the list arrived (<see cref="DisplayListSanitizer"/>).</summary>
        private void DrawOpChecked(ID2D1RenderTarget rt, DrawOp op, PluginProcess process)
        {
            _brush.Color = ToColor(op.Color);
            var r = new Rect(op.X, op.Y, op.W, op.H);
            float thickness = op.Thickness > 0 ? op.Thickness : 1;
            switch (op.Kind)
            {
                case DrawKind.FillRect: rt.FillRectangle(r, _brush); break;
                case DrawKind.StrokeRect: rt.DrawRectangle(r, _brush, thickness); break;
                case DrawKind.FillRoundRect: rt.FillRoundedRectangle(new RoundedRectangle(r, op.Radius, op.Radius), _brush); break;
                case DrawKind.StrokeRoundRect: rt.DrawRoundedRectangle(new RoundedRectangle(r, op.Radius, op.Radius), _brush, thickness); break;
                case DrawKind.Line: rt.DrawLine(new Vector2(op.X, op.Y), new Vector2(op.X + op.W, op.Y + op.H), _brush, thickness); break;
                case DrawKind.Text when !string.IsNullOrEmpty(op.Text) && op.W > 0 && op.H > 0:
                    if (op.Runs == null && !op.Italic && !op.Mono)
                        rt.DrawText(op.Text, PluginFont(op.FontSize, op.Bold, op.Align, op.VAlign, op.Wrap), r, _brush, DrawTextOptions.Clip);
                    else if (StyledLayout(rt, op) is IDWriteTextLayout layout) // Phase 22: styled spans
                        rt.DrawTextLayout(new Vector2(op.X, op.Y), layout, _brush, DrawTextOptions.Clip);
                    break;
                case DrawKind.Image when Plugins?.SharedTexture(process, op.ImageId) is SharedTextureInfo texture: // Phase 25 (#54)
                    if (TextureBitmap(rt, texture, process, op.ImageId) is ID2D1Bitmap tb)
                        rt.DrawBitmap(tb, new RawRectF(op.X, op.Y, op.X + op.W, op.Y + op.H), op.Opacity > 0 ? op.Opacity : 1f, BitmapInterpolationMode.Linear, null);
                    break;
                case DrawKind.Image when Plugins?.SharedPicture(process, op.ImageId) is SharedPictureView shared: // Phase 25 (#54)
                    if (SharedPictureBitmap(rt, shared) is ID2D1Bitmap sb)
                        rt.DrawBitmap(sb, new RawRectF(op.X, op.Y, op.X + op.W, op.Y + op.H), op.Opacity > 0 ? op.Opacity : 1f, BitmapInterpolationMode.Linear, null);
                    break;
                case DrawKind.Image:
                    var pixels = Plugins?.Image(process, op.ImageId);
                    if (pixels != null && PluginBitmap(rt, pixels) is ID2D1Bitmap bitmap)
                        rt.DrawBitmap(bitmap, new RawRectF(op.X, op.Y, op.X + op.W, op.Y + op.H), op.Opacity > 0 ? op.Opacity : 1f, BitmapInterpolationMode.Linear, null);
                    break;
            }
        }

        /// <summary>Size of text as <see cref="DrawDisplayList"/> would draw it (the measureText service, A4; Phase 22: styled).</summary>
        public (double w, double h) MeasurePluginText(PluginText t)
        {
            using (var layout = CreateStyledLayout(t.Text, t.Runs, (float)t.Size, t.Bold, t.Italic, t.Mono, 0, 0, t.MaxWidth > 0,
                                                   t.MaxWidth > 0 ? (float)t.MaxWidth : 100000f, 100000f, null))
                return (layout.Metrics.WidthIncludingTrailingWhitespace, layout.Metrics.Height);
        }

        /// <summary>Phase 22 (hitTestText): the character at (x, y) of the laid-out text, or −1 if the point isn't on it.</summary>
        public int HitTestPluginText(PluginText t, double x, double y)
        {
            using (var layout = CreateStyledLayout(t.Text, t.Runs, (float)t.Size, t.Bold, t.Italic, t.Mono, 0, 0, t.MaxWidth > 0,
                                                   t.MaxWidth > 0 ? (float)t.MaxWidth : 100000f, 100000f, null))
            {
                var hit = layout.HitTestPoint((float)x, (float)y, out var trailing, out var inside);
                return inside ? (int)hit.TextPosition : -1;
            }
        }

        // ───────────────────────── Phase 22: styled text ─────────────────────────

        /// <summary>Styled text layouts by op (an op is never changed once presented), and the brushes their colours use.
        /// Both are device-bound through the brushes: released with the plugin bitmaps.</summary>
        private readonly Dictionary<DrawOp, (IDWriteTextLayout layout, long lastUsed)> _styledLayouts = new Dictionary<DrawOp, (IDWriteTextLayout, long)>();
        private readonly Dictionary<uint, ID2D1SolidColorBrush> _runBrushes = new Dictionary<uint, ID2D1SolidColorBrush>();
        private const int MaxStyledLayouts = 4000, MaxRunBrushes = 256;

        private IDWriteTextLayout StyledLayout(ID2D1RenderTarget rt, DrawOp op)
        {
            if (_styledLayouts.TryGetValue(op, out var cached))
            {
                _styledLayouts[op] = (cached.layout, _frame);
                return cached.layout;
            }
            if (_styledLayouts.Count >= MaxStyledLayouts) EvictStyledLayouts(force: true);
            var layout = CreateStyledLayout(op.Text, op.Runs, op.FontSize, op.Bold, op.Italic, op.Mono, op.Align, op.VAlign, op.Wrap, op.W, op.H, rt);
            _styledLayouts[op] = (layout, _frame);
            return layout;
        }

        /// <summary>One block of plugin text, with its spans applied (colours only when drawing: <paramref name="rt"/> set).</summary>
        private IDWriteTextLayout CreateStyledLayout(string text, List<TextRun> runs, float size, bool bold, bool italic, bool mono, int align, int valign, bool wrap,
                                                     float width, float height, ID2D1RenderTarget rt)
        {
            var layout = _dwrite.CreateTextLayout(text ?? "", PluginFont(size, bold, align, valign, wrap, italic, mono), Math.Max(1, width), Math.Max(1, height));
            if (runs == null) return layout;
            foreach (var run in runs)
            {
                var range = new TextRange(run.Start, run.Length);
                if (run.Bold) layout.SetFontWeight(FontWeight.SemiBold, range);
                if (run.Italic) layout.SetFontStyle(FontStyle.Italic, range);
                if (run.Mono) layout.SetFontFamilyName("Consolas", range);
                if (run.Underline) layout.SetUnderline(true, range);
                if (run.Strike) layout.SetStrikethrough(true, range);
                if (run.FontSize > 0) layout.SetFontSize(Math.Max(4, Math.Min(200, run.FontSize)), range);
                if (run.Color != 0 && rt != null && RunBrush(rt, run.Color) is ID2D1SolidColorBrush brush) layout.SetDrawingEffect(brush, range);
            }
            return layout;
        }

        private ID2D1SolidColorBrush RunBrush(ID2D1RenderTarget rt, uint argb)
        {
            if (_runBrushes.TryGetValue(argb, out var b)) return b;
            if (_runBrushes.Count >= MaxRunBrushes) return null; // bounded: the span is drawn in the block's colour
            b = rt.CreateSolidColorBrush(ToColor(argb));
            _runBrushes[argb] = b;
            return b;
        }

        /// <summary>Layouts not drawn for a while (their display list was replaced, or they're off screen) are let go.</summary>
        private void EvictStyledLayouts(bool force = false)
        {
            if (_styledLayouts.Count == 0) return;
            long age = force ? 1 : 600;
            foreach (var kv in _styledLayouts.Where(kv => _frame - kv.Value.lastUsed >= age).ToList())
            {
                kv.Value.layout.Dispose();
                _styledLayouts.Remove(kv.Key);
            }
        }

        private void ReleaseStyledText()
        {
            foreach (var l in _styledLayouts.Values) l.layout.Dispose();
            _styledLayouts.Clear();
            foreach (var b in _runBrushes.Values) b.Dispose();
            _runBrushes.Clear();
        }

        private IDWriteTextFormat PluginFont(float size, bool bold, int align, int valign, bool wrap, bool italic = false, bool mono = false)
        {
            size = float.IsNaN(size) || size <= 0 ? 12 : Math.Max(4, Math.Min(200, size)); // NaN slips through Max/Min
            var key = (size, bold, align, valign, wrap, italic, mono);
            if (_pluginFonts.TryGetValue(key, out var f)) return f;
            if (_pluginFonts.Count >= 128) return _chipText; // bounded: a plugin can't make us create formats without limit
            f = _dwrite.CreateTextFormat(mono ? "Consolas" : "Segoe UI", bold ? FontWeight.SemiBold : FontWeight.Normal, italic ? FontStyle.Italic : FontStyle.Normal, size);
            f.WordWrapping = wrap ? WordWrapping.Wrap : WordWrapping.NoWrap;
            f.TextAlignment = align == 1 ? TextAlignment.Center : align == 2 ? TextAlignment.Trailing : TextAlignment.Leading;
            f.ParagraphAlignment = valign == 1 ? ParagraphAlignment.Center : valign == 2 ? ParagraphAlignment.Far : ParagraphAlignment.Near;
            if (!wrap) f.SetTrimming(new Trimming { Granularity = TrimmingGranularity.Character }, _ellipsis);
            _pluginFonts[key] = f;
            return f;
        }

        private ID2D1Bitmap PluginBitmap(ID2D1RenderTarget rt, IconPixels pixels)
        {
            if (_failedPluginImages.Contains(pixels)) return null; // the GPU refused it once; don't retry (and log) every frame
            if (_pluginBitmaps.TryGetValue(pixels, out var cached))
            {
                _pluginBitmaps[pixels] = (cached.bitmap, _frame);
                return cached.bitmap;
            }
            try
            {
                var props = new BitmapProperties(new Vortice.DCommon.PixelFormat(Vortice.DXGI.Format.B8G8R8A8_UNorm, Vortice.DCommon.AlphaMode.Premultiplied));
                ID2D1Bitmap bitmap;
                unsafe
                {
                    fixed (byte* p = pixels.Bgra)
                        bitmap = rt.CreateBitmap(new System.Drawing.Size(pixels.Width, pixels.Height), (IntPtr)p, pixels.Width * 4, props);
                }
                _pluginBitmaps[pixels] = (bitmap, _frame);
                return bitmap;
            }
            catch (Exception ex)
            {
                Log.Info($"Plugin image {pixels.Width}×{pixels.Height} couldn't be uploaded: {ex.Message}");
                _failedPluginImages.Add(pixels);
                return null;
            }
        }

        /// <summary>Plugin images not drawn for a while (replaced, released, or off screen) give their GPU memory back.</summary>
        /// <summary>The host replaced or released these images: free their GPU copies now (not 600 frames later).</summary>
        public void ForgetPluginImages(IReadOnlyList<IconPixels> images)
        {
            foreach (var p in images)
            {
                _failedPluginImages.Remove(p);
                if (_pluginBitmaps.TryGetValue(p, out var b)) { b.bitmap.Dispose(); _pluginBitmaps.Remove(p); }
            }
        }

        private readonly HashSet<IconPixels> _failedPluginImages = new HashSet<IconPixels>();

        private void EvictPluginBitmaps()
        {
            EvictStyledLayouts(); // Phase 22
            EvictLiveBitmaps(all: false); // Phase 23
            EvictSharedSurfaces(all: false); // Phase 25
            if (_pluginBitmaps.Count == 0) return;
            foreach (var kv in _pluginBitmaps.Where(kv => _frame - kv.Value.lastUsed > 600).ToList())
            {
                kv.Value.bitmap.Dispose();
                _pluginBitmaps.Remove(kv.Key);
            }
        }

        private void ReleasePluginBitmaps()
        {
            ReleaseStyledText(); // Phase 22: its brushes belong to the same device
            EvictLiveBitmaps(all: true); // Phase 23: opened on that device
            EvictSharedSurfaces(all: true); // Phase 25
            foreach (var b in _pluginBitmaps.Values) b.bitmap.Dispose();
            _pluginBitmaps.Clear();
        }

        /// <summary>The manifest's icon (PNG/ICO/JPG…), decoded once.</summary>
        private IconPixels ManifestIcon(PluginManifest m)
        {
            string path = m?.IconPath;
            if (path == null) return null;
            if (_manifestIcons.TryGetValue(path, out var cached)) return cached;
            IconPixels pixels = null;
            try { pixels = ImageFiles.Decode(path, 96); }
            catch (Exception ex) { Log.Info($"Plugin icon {path} unreadable: {ex.Message}"); }
            _manifestIcons[path] = pixels;
            return pixels;
        }

        /// <summary>The single color a plugin instance is reduced to as a dot (fisheye periphery, edge dots).</summary>
        private uint PluginDotColor(CanvasItem item)
        {
            var icon = ManifestIcon((item.Payload as HostedInstance)?.Manifest);
            return icon != null ? IconColors.Amalgam(icon) : 0xFF6F8FD8;
        }

        /// <summary>Phase 37: the plugin a launcher icon opens, or null when it isn't there now (another computer not connected). Set by the owner.</summary>
        public Func<LauncherRecord, PluginManifest> LauncherFor { get; set; }

        private ID2D1Bitmap LauncherBitmap(ID2D1RenderTarget rt, CanvasItem item)
        {
            var icon = ManifestIcon(LauncherFor?.Invoke(item.Payload as LauncherRecord));
            return icon != null ? PluginBitmap(rt, icon) : null;
        }

        private uint LauncherDotColor(CanvasItem item)
        {
            var icon = ManifestIcon(LauncherFor?.Invoke(item.Payload as LauncherRecord));
            return icon != null ? IconColors.Amalgam(icon) : 0xFF6F8FD8;
        }

        /// <summary>A file being dragged out of a plugin (D4): a small label following the pointer (screen DIPs).</summary>
        public void DrawDragGhost(ID2D1RenderTarget rt, double x, double y, string text)
        {
            var saved = rt.Transform;
            rt.Transform = Matrix3x2.Identity;
            float w = (float)Math.Min(260, 24 + 7 * text.Length);
            var r = new Rect((float)x + 14, (float)y + 10, w, 24);
            _brush.Color = new Color4(0.12f, 0.16f, 0.24f, 0.92f);
            rt.FillRoundedRectangle(new RoundedRectangle(r, 5, 5), _brush);
            _brush.Color = PluginAccent;
            rt.DrawRoundedRectangle(new RoundedRectangle(r, 5, 5), _brush, 1f);
            _brush.Color = new Color4(0.95f, 0.96f, 1f, 1f);
            rt.DrawText(text, PluginFont(11, false, 1, 1, false), r, _brush);
            rt.Transform = saved;
        }

        private void DisposePluginResources()
        {
            ReleasePluginBitmaps();
            foreach (var f in _pluginFonts.Values) f.Dispose();
            _pluginFonts.Clear();
        }
    }
}
