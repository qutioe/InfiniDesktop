using System;
using System.Collections.Generic;
using System.Linq;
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
    /// Draws the visible slice of the canvas: background, grid, canvas edges, culled items (real shell icons when
    /// available), selection and the rubber band. screen = (canvas − camera); D2D's DPI handles canvas units → pixels.
    /// </summary>
    internal sealed partial class CanvasRenderer : IDisposable
    {
        private const float GridMinor = 200, GridMajor = 1000;
        private const int MaxCachedBitmaps = 512;

        private static readonly Color4 OutsideCanvas = new Color4(0.03f, 0.03f, 0.035f, 1f);
        private static readonly Color4 EdgeColor = new Color4(0.45f, 0.6f, 0.9f, 0.6f);
        private static readonly Color4 LabelColor = new Color4(0.92f, 0.93f, 0.95f, 1f);
        private static readonly Color4 LabelShadow = new Color4(0f, 0f, 0f, 0.6f);
        private static readonly Color4 SelectionFill = new Color4(0.35f, 0.55f, 0.95f, 0.30f);
        private static readonly Color4 SelectionEdge = new Color4(0.45f, 0.65f, 1f, 0.75f);
        private static readonly Color4 RubberFill = new Color4(0.35f, 0.55f, 0.95f, 0.15f);

        /// <summary>The scene to draw. Swapped when navigating to another desktop.</summary>
        public CanvasScene Scene { get; set; }

        /// <summary>The size of the canvas being drawn (#8: each desktop has its own).</summary>
        private double CanvasW => Scene?.Width ?? CanvasShape.LegacySide;
        private double CanvasH => Scene?.Height ?? CanvasShape.LegacySide;

        /// <summary>
        /// Drawn in screen space (DIPs) over the canvas background, under the grid and icons: the next desktop's preview
        /// layer (§6). Arguments: target, view width, view height. Not drawn inside portals.
        /// </summary>
        public Action<ID2D1RenderTarget, double, double> Backdrop { get; set; }
        private float _iconDpi = 1f;

        /// <summary>Display mode of the main desktop (§6.6/§6.7). Portals and the preview always draw normally.</summary>
        public DisplayMode Mode { get; set; }
        /// <summary>Fisheye: share of the screen shown at 1:1, per axis.</summary>
        public double FisheyeFocus { get; set; } = 0.8;
        /// <summary>Edge dots: nearest edge point (level with the icon) rather than the direction from the view center.</summary>
        public bool EdgeDotsNearest { get; set; }

        private readonly List<CanvasItem> _all = new List<CanvasItem>(512);
        private readonly Dictionary<int, uint> _amalgam = new Dictionary<int, uint>(); // icon index → amalgam color
        private readonly IDWriteFactory _dwrite;
        private readonly List<CanvasItem> _visible = new List<CanvasItem>(512);
        private readonly IDWriteTextFormat _labelRight, _labelBelow, _chatGist, _chatGistCentered;
        private ID2D1SolidColorBrush _brush;

        // Icon images: pixels arrive from the shell loader and are kept (small); GPU bitmaps are made on demand, LRU-evicted,
        // and thrown away whenever the render target is recreated.
        private readonly Dictionary<(int index, int px), IconPixels> _iconPixels = new Dictionary<(int, int), IconPixels>();
        // #14: the largest pixels of each icon. Monitors at other scales share items; one draws the other's size, scaled.
        private readonly Dictionary<int, int> _largestIconPx = new Dictionary<int, int>();
        private readonly Dictionary<(int index, int px), (ID2D1Bitmap bitmap, long lastUsed)> _bitmaps = new Dictionary<(int, int), (ID2D1Bitmap, long)>();
        private long _frame;

        public int LastVisibleCount { get; private set; }

        /// <summary>Review 2.5 (Phase 35): the screen rectangle (DIPs) this frame redraws, or null for a whole frame. Set by the owner per frame.</summary>
        public System.Drawing.RectangleF? Clip { get; set; }

        /// <summary>Canvas-space rubber-band rectangle to draw, or null.</summary>
        public CanvasRect? RubberBand { get; set; }

        /// <summary>Raised during Draw when a visible file item needs its icon at a pixel size we don't have yet.</summary>
        public event Action<CanvasItem, int> IconNeeded;

        public CanvasRenderer(CanvasScene scene, IDWriteFactory dwrite)
        {
            Scene = scene;
            _dwrite = dwrite;
            _labelRight = dwrite.CreateTextFormat("Segoe UI", 12f);
            _labelRight.WordWrapping = WordWrapping.NoWrap;
            _labelRight.ParagraphAlignment = ParagraphAlignment.Center;
            _ellipsis = dwrite.CreateEllipsisTrimmingSign(_labelRight); // long names end in "…" instead of being cut off
            _labelRight.SetTrimming(new Trimming { Granularity = TrimmingGranularity.Character }, _ellipsis);
            _labelBelow = dwrite.CreateTextFormat("Segoe UI", 12f);
            _labelBelow.TextAlignment = TextAlignment.Center;
            _labelBelow.WordWrapping = WordWrapping.Wrap;
            // #84 (Phase 33): a chat tile's gist, smaller, under its title; two lines at most, ending in "…".
            _chatGist = dwrite.CreateTextFormat("Segoe UI", 10.5f);
            _chatGist.WordWrapping = WordWrapping.Wrap;
            _chatGist.SetTrimming(new Trimming { Granularity = TrimmingGranularity.Word }, _ellipsis);
            _chatGistCentered = dwrite.CreateTextFormat("Segoe UI", 10.5f);
            _chatGistCentered.TextAlignment = TextAlignment.Center;
            _chatGistCentered.WordWrapping = WordWrapping.Wrap;
            _chatGistCentered.SetTrimming(new Trimming { Granularity = TrimmingGranularity.Word }, _ellipsis);

            _chipText = dwrite.CreateTextFormat("Segoe UI", 10.5f);
            _chipText.WordWrapping = WordWrapping.NoWrap;
            _barText = dwrite.CreateTextFormat("Segoe UI", 10.5f); // a portal's title: in the middle of its bar, long names end in "…"
            _barText.WordWrapping = WordWrapping.NoWrap;
            _barText.ParagraphAlignment = ParagraphAlignment.Center;
            _barText.SetTrimming(new Trimming { Granularity = TrimmingGranularity.Character }, _ellipsis);
            _chipTextCentered = dwrite.CreateTextFormat("Segoe UI", 10.5f);
            _chipTextCentered.WordWrapping = WordWrapping.NoWrap;
            _chipTextCentered.TextAlignment = TextAlignment.Center;
            _chipTextCentered.ParagraphAlignment = ParagraphAlignment.Center;
            _badgeText = dwrite.CreateTextFormat("Segoe UI", FontWeight.SemiBold, FontStyle.Normal, 10f);
            _badgeText.TextAlignment = TextAlignment.Center;
            _badgeText.ParagraphAlignment = ParagraphAlignment.Center;
            _chipTextCenteredLarge = dwrite.CreateTextFormat("Segoe UI", FontWeight.SemiBold, FontStyle.Normal, 17f);
            _chipTextCenteredLarge.TextAlignment = TextAlignment.Center;
            _chipTextCenteredLarge.ParagraphAlignment = ParagraphAlignment.Center;
            _crumbText = dwrite.CreateTextFormat("Segoe UI", FontWeight.SemiBold, FontStyle.Normal, 12f);
            _crumbText.WordWrapping = WordWrapping.NoWrap;
            _crumbText.ParagraphAlignment = ParagraphAlignment.Center;
            _glyphText = dwrite.CreateTextFormat("Segoe MDL2 Assets", 12f);
            _glyphText.TextAlignment = TextAlignment.Center;
            _glyphText.ParagraphAlignment = ParagraphAlignment.Center;
            _mapLabel = dwrite.CreateTextFormat("Segoe UI", 10f);
            _mapLabel.WordWrapping = WordWrapping.NoWrap;
            _mapLabel.SetTrimming(new Trimming { Granularity = TrimmingGranularity.Character }, _ellipsis); // Phase 28: names end in "…" at the box edge
        }

        private readonly IDWriteTextFormat _chipText, _barText, _chipTextCentered, _chipTextCenteredLarge, _badgeText, _crumbText, _glyphText, _mapLabel;
        private readonly IDWriteInlineObject _ellipsis;

        /// <summary>Device-dependent resources (brush, bitmaps) die with the render target.</summary>
        public void OnRenderTargetCreated(ID2D1RenderTarget rt)
        {
            _brush?.Dispose();
            _brush = rt.CreateSolidColorBrush(new Color4(1f, 1f, 1f, 1f));
            foreach (var b in _bitmaps.Values) b.bitmap.Dispose();
            _bitmaps.Clear();
            ReleasePluginBitmaps();
            ReleaseBackgroundBitmaps();
            ReleaseCustomIcons();
        }

        /// <summary>Width of a label in canvas units (DIPs), for hit-testing and selection highlights.</summary>
        public double MeasureLabel(string text, LabelPlacement placement)
        {
            var format = placement == LabelPlacement.Right ? _labelRight : _labelBelow;
            float maxW = (float)(placement == LabelPlacement.Right ? CanvasScene.LabelWidthRight : CanvasScene.LabelWidthBelow);
            using (var layout = _dwrite.CreateTextLayout(text, format, maxW, 100f))
                return layout.Metrics.WidthIncludingTrailingWhitespace + 2; // + shadow offset
        }

        /// <summary>#14: a new monitor's renderer starts with the icons the others already have (their items won't ask again).</summary>
        public void CopyIconsFrom(CanvasRenderer other)
        {
            foreach (var kv in other._iconPixels) AddIconPixels(kv.Key.index, kv.Key.px, kv.Value);
        }

        public void AddIconPixels(int index, int px, IconPixels pixels)
        {
            _iconPixels[(index, px)] = pixels;
            if (!_largestIconPx.TryGetValue(index, out int largest) || px > largest) _largestIconPx[index] = px;
            if (!_amalgam.ContainsKey(index)) _amalgam[index] = IconColors.Amalgam(pixels);
        }

        /// <summary>The single color an item is reduced to as a dot: its icon's amalgam, or its placeholder color.</summary>
        public uint ItemDotColor(CanvasItem item) => DotColor(item);

        private uint DotColor(CanvasItem item) =>
            item.Kind == CanvasItemKind.Plugin ? PluginDotColor(item) :
            item.Kind == CanvasItemKind.Launcher ? LauncherDotColor(item) : // Phase 37
            item.Kind == CanvasItemKind.Note && item.Payload is NoteRecord note ? (note.Card ? NoteLook.Colors[note.Color].card | 0xFF000000 : NoteLook.LabelColors[note.Color]) : // #70
            item.CustomIcon != null && _amalgamByName.TryGetValue(item.CustomIcon, out uint own) ? own :
            item.IconIndex >= 0 && _amalgam.TryGetValue(item.IconIndex, out uint c) ? c
            : (item.Kind == CanvasItemKind.File || item.Kind == CanvasItemKind.ShellFolder) ? IconColors.Fallback : item.ColorArgb;

        /// <param name="screenOverlays">Breadcrumb and edit banner. Off when drawing a desktop into a transition layer, so
        /// the overlays don't scale and fade with it.</param>
        /// <param name="iconDpiScale">Pixel density to pick icon images for (default: <paramref name="dpiScale"/>). A
        /// low-resolution layer passes the screen's, so it reuses the icons already loaded instead of asking for tiny ones.</param>
        public void Draw(ID2D1RenderTarget rt, double cameraX, double cameraY, double viewWidth, double viewHeight, float dpiScale, bool screenOverlays = true,
                         float? iconDpiScale = null)
        {
            _frame++;
            _iconDpi = iconDpiScale ?? dpiScale;
            var clipNow = Clip; Clip = null; // review 2.5: used once, by this frame (not by a desktop drawn inside it: portal, preview)
            // Snap the camera to whole device pixels so text and 1px lines stay crisp while coasting.
            double camX = Math.Round(cameraX * dpiScale) / dpiScale;
            double camY = Math.Round(cameraY * dpiScale) / dpiScale;

            if (Mode == DisplayMode.Fisheye)
            {
                DrawFisheye(rt, camX, camY, viewWidth, viewHeight, dpiScale);
                if (screenOverlays) DrawScreenOverlays(rt, viewWidth, viewHeight);
                EvictBitmaps();
                return;
            }

            rt.Transform = Matrix3x2.Identity;
            rt.Clear(NoBackground ? new Color4(0f, 0f, 0f, 0f) : OutsideCanvas);

            // From here on, draw in canvas units relative to the camera.
            rt.Transform = Matrix3x2.CreateTranslation((float)-camX, (float)-camY);
            var view = new CanvasRect(camX, camY, viewWidth, viewHeight);
            var fullView = view; // edge dots and the canvas edge need the whole view, whatever the clip
            // Review 2.5 (Phase 35): a region frame (one plugin's new picture) looks only at what's inside its clip.
            if (clipNow is System.Drawing.RectangleF clip)
            {
                var inClip = new CanvasRect(camX + clip.X - 2, camY + clip.Y - 2, clip.Width + 4, clip.Height + 4);
                double cl = Math.Max(view.X, inClip.X), ct = Math.Max(view.Y, inClip.Y);
                double cr = Math.Min(view.Right, inClip.Right), cb = Math.Min(view.Bottom, inClip.Bottom);
                if (cr > cl && cb > ct) view = new CanvasRect(cl, ct, cr - cl, cb - ct);
            }

            float l = (float)Math.Max(0, view.X), t = (float)Math.Max(0, view.Y);
            float r = (float)Math.Min(CanvasW, view.Right), b = (float)Math.Min(CanvasH, view.Bottom);
            if (r > l && b > t) // the visible part of the canvas, in screen DIPs: its background (§10)
                DrawBackgroundLayer(rt, camX, camY, viewWidth, viewHeight, new Rect((float)(l - camX), (float)(t - camY), r - l, b - t));
            if (Backdrop != null)
            {
                var canvasTransform = rt.Transform;
                rt.Transform = Matrix3x2.Identity;
                Backdrop(rt, viewWidth, viewHeight); // may draw another desktop through this renderer (nested Draw)
                rt.Transform = canvasTransform;
                _iconDpi = iconDpiScale ?? dpiScale;
            }
            if (r > l && b > t && GridAlpha > 0) DrawGrid(rt, l, t, r, b, dpiScale);
            DrawCanvasEdges(rt, fullView);
            if (Zones != null) foreach (var z in Zones.Zones) if (z.Bounds.Intersects(view)) DrawZoneBackground(rt, z, dpiScale);
            DrawWells(rt, view, dpiScale); // Phase 13: under the icons, above zone panels

            _visible.Clear();
            Scene.Query(view, _visible);
            LastVisibleCount = _visible.Count;
            foreach (var item in _visible) DrawItem(rt, item, dpiScale);

            if (Zones != null) foreach (var z in Zones.Zones) if (z.Bounds.Intersects(view) || z.Computer != null && ZoneSet.MachineHeaderRect(z).Intersects(view)) DrawZoneChrome(rt, z, dpiScale); // a header can show alone (Phase 16)
            if (ZonePreview is CanvasRect preview)
            {
                var pr = ToRect(preview);
                _brush.Color = new Color4(0.45f, 0.65f, 1f, 0.12f);
                rt.FillRoundedRectangle(new RoundedRectangle(pr, 10, 10), _brush);
                _brush.Color = EditAccent;
                rt.DrawRoundedRectangle(new RoundedRectangle(pr, 10, 10), _brush, 1.5f);
            }

            if (RubberBand is CanvasRect band)
            {
                var rect = new Rect((float)band.X, (float)band.Y, (float)band.Width, (float)band.Height);
                _brush.Color = RubberFill;
                rt.FillRectangle(rect, _brush);
                _brush.Color = SelectionEdge;
                rt.DrawRectangle(rect, _brush, 1f / dpiScale);
            }

            if (Mode == DisplayMode.EdgeDots) DrawEdgeDots(rt, fullView, viewWidth, viewHeight);
            if (screenOverlays) DrawScreenOverlays(rt, viewWidth, viewHeight);

            EvictBitmaps();
        }

        // ───────────────────────── Screen overlays: breadcrumb (§5.4) + edit banner ─────────────────────────

        /// <summary>Breadcrumb labels, top-level entry first (Phase 3 draft D5: a stand-in until the §8 toolbar exists).</summary>
        public IReadOnlyList<string> Breadcrumb { get; set; }
        /// <summary>The control surface shows the breadcrumb on another monitor (Phase 6 decision A4): don't draw the pill.</summary>
        public bool HideBreadcrumb { get; set; }
        private readonly List<(Rect rect, int index)> _crumbRects = new List<(Rect, int)>();
        private readonly Dictionary<string, float> _crumbWidths = new Dictionary<string, float>();
        private readonly Dictionary<(string, float, float), IDWriteTextLayout> _crumbLayouts = new Dictionary<(string, float, float), IDWriteTextLayout>();

        /// <summary>Phase 25: a breadcrumb segment's text, laid out once (DrawText lays it out again on every frame).</summary>
        private IDWriteTextLayout CrumbLayout(string text, float width, float height)
        {
            var key = (text, width, height);
            if (_crumbLayouts.TryGetValue(key, out var layout)) return layout;
            if (_crumbLayouts.Count > 256) { foreach (var l in _crumbLayouts.Values) l.Dispose(); _crumbLayouts.Clear(); }
            layout = _dwrite.CreateTextLayout(text, _crumbText, Math.Max(1, width), height);
            _crumbLayouts[key] = layout;
            return layout;
        }

        /// <summary>Whether the back/forward arrows at the start of the breadcrumb are enabled (Phase 3 draft D12).</summary>
        public (bool back, bool forward) History { get; set; }
        public const int CrumbBack = -3, CrumbForward = -4, CrumbHome = -5, CrumbMap = -6, CrumbBookmarks = -7;
        /// <summary>#17 (Phase 21): there are bookmarks to list, so the pill's ☆ is filled.</summary>
        public bool HasBookmarks { get; set; }
        /// <summary>Whether the Home button on the pill is enabled (not already home), and the corner map is open (Phase 6 F2).</summary>
        public bool CanGoHome { get; set; }

        /// <summary>Which breadcrumb segment (index into <see cref="Breadcrumb"/>) is at a screen point in DIPs; −1 = none,
        /// −2 = the "…" stand-in for collapsed segments (no action), <see cref="CrumbBack"/>/<see cref="CrumbForward"/> = the
        /// history arrows (reported even when disabled, so a click on them never falls through to the canvas).</summary>
        public int HitBreadcrumb(double x, double y)
        {
            foreach (var (rect, index) in _crumbRects)
                if (rect.Contains((float)x, (float)y)) return index;
            return -1;
        }

        public void DrawScreenOverlays(ID2D1RenderTarget rt, double viewWidth, double viewHeight)
        {
            var saved = rt.Transform;
            rt.Transform = Matrix3x2.Identity;
            DrawBreadcrumb(rt, viewWidth);
            if (!HideBreadcrumb) DrawCornerMap(rt, viewWidth, viewHeight);
            DrawNotices(rt, viewHeight); // #75
            rt.Transform = saved;
            if (Zones != null && Zones.EditMode) DrawEditBanner(rt, viewWidth, viewHeight);
        }

        /// <summary>
        /// A quiet pill at the top center: "Desktop › Projects › Inner". Earlier segments are clickable. Deep paths collapse
        /// their middle into "…" (keeping the top-level entry and the nearest parents) so the pill stays under ~60% of the
        /// screen width.
        /// </summary>
        private void DrawBreadcrumb(ID2D1RenderTarget rt, double viewWidth)
        {
            _crumbRects.Clear();
            if (Breadcrumb == null || Breadcrumb.Count == 0 || HideBreadcrumb) return;
            const float pad = 10, gap = 18, top = 12, height = 26;
            const int Ellipsis = -2;

            // Phase 25: widths are remembered. Measuring every segment with a new text layout on every frame cost ~7 ms a
            // frame with a long path (found while measuring a plugin animating at 60 frames a second).
            float Measure(string s)
            {
                if (_crumbWidths.TryGetValue(s, out float known)) return known;
                float width;
                using (var layout = _dwrite.CreateTextLayout(s, _crumbText, 400f, height))
                    width = Math.Min(400f, layout.Metrics.WidthIncludingTrailingWhitespace) + 2;
                if (_crumbWidths.Count > 512) _crumbWidths.Clear();
                _crumbWidths[s] = width;
                return width;
            }

            // Which segments to show: all of them, or first + "…" + as many trailing segments as fit.
            var shown = Enumerable.Range(0, Breadcrumb.Count).ToList();
            var widths = Breadcrumb.Select(Measure).ToList();
            float ellipsisWidth = Measure("…");
            float Total(List<int> idx) => pad * 2 + idx.Sum(i => i == Ellipsis ? ellipsisWidth : widths[i]) + gap * (idx.Count - 1);
            float budget = (float)viewWidth * 0.6f;
            if (Total(shown) > budget && Breadcrumb.Count > 2)
            {
                shown = new List<int> { 0, Ellipsis, Breadcrumb.Count - 1 };
                for (int i = Breadcrumb.Count - 2; i > 0; i--)
                {
                    var candidate = new List<int>(shown);
                    candidate.Insert(2, i);
                    if (Total(candidate) > budget) break;
                    shown = candidate;
                }
            }

            // Back / forward arrows lead the pill, set off by a thin divider.
            const float arrowW = 20, arrowsW = arrowW * 3 + 9, starW = 24, mapW = 30;
            float total = Total(shown) + arrowsW + starW + mapW;
            float x = (float)(viewWidth - total) / 2;
            var pill = new Rect(x, top, total, height);
            _brush.Color = new Color4(0.08f, 0.10f, 0.14f, 0.82f);
            rt.FillRoundedRectangle(new RoundedRectangle(pill, 13, 13), _brush);
            _brush.Color = new Color4(1f, 1f, 1f, 0.10f);
            rt.DrawRoundedRectangle(new RoundedRectangle(pill, 13, 13), _brush, 1f);

            x += 6;
            foreach (var (glyph, enabled, code) in new[] { ("‹", History.back, CrumbBack), ("›", History.forward, CrumbForward) })
            {
                var r = new Rect(x, top, arrowW, height);
                _crumbRects.Add((r, code));
                _brush.Color = enabled ? new Color4(0.85f, 0.90f, 1f, 1f) : new Color4(1f, 1f, 1f, 0.22f);
                rt.DrawText(glyph, _chipTextCenteredLarge, r, _brush);
                x += arrowW;
            }
            {
                // Phase 6 F2: Home on the pill, for when there's no control surface.
                var r = new Rect(x, top, arrowW, height);
                _crumbRects.Add((r, CrumbHome));
                _brush.Color = CanGoHome ? new Color4(0.85f, 0.90f, 1f, 1f) : new Color4(1f, 1f, 1f, 0.22f);
                rt.DrawText("\uE80F", _glyphText, r, _brush);
                x += arrowW;
            }
            _brush.Color = new Color4(1f, 1f, 1f, 0.14f);
            rt.FillRectangle(new Rect(x + 1, top + 6, 1, height - 12), _brush);
            x += 3;

            x += pad;
            for (int n = 0; n < shown.Count; n++)
            {
                int i = shown[n];
                bool current = i == Breadcrumb.Count - 1;
                string text = i == Ellipsis ? "…" : Breadcrumb[i];
                float w = i == Ellipsis ? ellipsisWidth : widths[i];
                var r = new Rect(x, top, w, height);
                _crumbRects.Add((r, i));
                _brush.Color = current ? new Color4(0.95f, 0.96f, 1f, 1f)
                             : i == Ellipsis ? new Color4(1f, 1f, 1f, 0.45f)
                             : new Color4(0.62f, 0.72f, 0.92f, 1f);
                rt.DrawTextLayout(new Vector2(r.X, r.Y), CrumbLayout(text, w, height), _brush);
                x += w;
                if (!current)
                {
                    _brush.Color = new Color4(1f, 1f, 1f, 0.35f);
                    rt.DrawTextLayout(new Vector2(x, top), CrumbLayout("›", gap, height), _brush);
                    x += gap;
                }
            }
            // #17 (Phase 21): the bookmarks ☆, then the corner map toggle (F2), set off by a divider at the end.
            x += pad - 2;
            _brush.Color = new Color4(1f, 1f, 1f, 0.14f);
            rt.FillRectangle(new Rect(x, top + 6, 1, height - 12), _brush);
            var sr = new Rect(x + 3, top, starW - 2, height);
            _crumbRects.Add((sr, CrumbBookmarks));
            _brush.Color = HasBookmarks ? new Color4(0.94f, 0.75f, 0.38f, 1f) : new Color4(0.85f, 0.90f, 1f, 0.8f);
            rt.DrawText(HasBookmarks ? "" : "", _glyphText, sr, _brush); // FavoriteStarFill / FavoriteStar
            x += starW;
            var mr = new Rect(x + 2, top, mapW - 6, height);
            _crumbRects.Add((mr, CrumbMap));
            _brush.Color = CornerMapOpen ? new Color4(0.55f, 0.75f, 1f, 1f) : new Color4(0.85f, 0.90f, 1f, 0.8f);
            rt.DrawText("\uE826", _glyphText, mr, _brush);
        }

        // ───────────────────────── Portals (§6.5) ─────────────────────────

        /// <summary>
        /// Draws another desktop (a portal's scene) into <paramref name="rt"/>: the same rendering as the main canvas,
        /// without the main desktop's interaction overlays (rubber band, drop target, zone preview, screen overlays).
        /// </summary>
        /// <param name="background">That desktop's background (Phase 8), or null for the plain colour without an image
        /// (the blurred preview, B8).</param>
        /// <param name="screenFrame">A portal: where its content is on screen, and the screen's size (B8b).</param>
        public void DrawDesktopInto(ID2D1RenderTarget rt, CanvasScene scene, ZoneSet zones, double camX, double camY,
                                    double viewWidth, double viewHeight, float dpiScale, float? iconDpiScale = null,
                                    Backgrounds.ResolvedBackground background = null, (double, double, double, double)? screenFrame = null,
                                    bool edgeDots = false)
        {
            var (s, z, rb, zp, dt, bd, mode) = (Scene, Zones, RubberBand, ZonePreview, DropTarget, Backdrop, Mode);
            var (dbg, drawImage, frame) = (DesktopBackground, DrawBackgroundImage, ScreenFrame);
            Scene = scene; Zones = zones; RubberBand = null; ZonePreview = null; DropTarget = null; Backdrop = null;
            Mode = edgeDots ? DisplayMode.EdgeDots : DisplayMode.Normal; // #40: a portal shows edge dots when the desktop around it does
            DesktopBackground = background; DrawBackgroundImage = background != null; ScreenFrame = screenFrame;
            bool noBackground = NoBackground;
            NoBackground = background == null && screenFrame == null; // the blurred preview: only its icons (B8)
            try { Draw(rt, camX, camY, viewWidth, viewHeight, dpiScale, screenOverlays: false, iconDpiScale); }
            finally
            {
                (Scene, Zones, RubberBand, ZonePreview, DropTarget, Backdrop, Mode) = (s, z, rb, zp, dt, bd, mode);
                (DesktopBackground, DrawBackgroundImage, ScreenFrame) = (dbg, drawImage, frame);
                NoBackground = noBackground;
            }
        }

        /// <summary>A portal in screen space: soft shadow, frame, title bar with buttons, cached content, resize grip.</summary>
        public void DrawPortal(ID2D1RenderTarget rt, Portals.Portal p, ID2D1Bitmap content, double viewWidth, double viewHeight, bool active)
        {
            var saved = rt.Transform;
            rt.Transform = Matrix3x2.Identity;
            var f = p.Frame(viewWidth, viewHeight);
            var frame = ToRect(f);
            float radius = p.Fullscreen ? 0 : 8;

            if (!p.Fullscreen)
            {
                _brush.Color = new Color4(0f, 0f, 0f, 0.35f);
                rt.FillRoundedRectangle(new RoundedRectangle(new Rect(frame.X + 3, frame.Y + 5, frame.Width, frame.Height), radius, radius), _brush);
            }
            _brush.Color = new Color4(0.10f, 0.12f, 0.16f, 1f);
            rt.FillRoundedRectangle(new RoundedRectangle(frame, radius, radius), _brush);

            var c = Portals.Portal.ContentRect(f);
            if (content != null)
                rt.DrawBitmap(content, new RawRectF((float)c.X, (float)c.Y, (float)c.Right, (float)c.Bottom), 1f, BitmapInterpolationMode.NearestNeighbor, null);

            // Title bar: folder name, fullscreen and close buttons.
            var title = new Rect(frame.X, frame.Y, frame.Width, (float)Portals.Portal.TitleHeight);
            _brush.Color = active ? new Color4(0.16f, 0.22f, 0.34f, 1f) : new Color4(0.13f, 0.16f, 0.22f, 1f);
            rt.FillRoundedRectangle(new RoundedRectangle(title, radius, radius), _brush);
            rt.FillRectangle(new Rect(title.X, title.Y + title.Height / 2, title.Width, title.Height / 2), _brush); // square bottom corners
            _brush.Color = new Color4(0.92f, 0.94f, 1f, 1f);
            rt.DrawText("◳  " + (p.Title ?? p.Target), _barText, new Rect(title.X + 8, title.Y, Math.Max(10, title.Width - 70), title.Height), _brush);
            DrawPortalButton(rt, Portals.Portal.FullscreenRect(f), p.Fullscreen ? "⤡" : "⤢");
            DrawPortalButton(rt, Portals.Portal.CloseRect(f), "✕");

            _brush.Color = active ? new Color4(0.45f, 0.65f, 1f, 0.9f) : new Color4(1f, 1f, 1f, 0.18f);
            rt.DrawRoundedRectangle(new RoundedRectangle(frame, radius, radius), _brush, 1f);

            if (!p.Fullscreen)
            {
                var g = Portals.Portal.GripRect(f);
                _brush.Color = new Color4(1f, 1f, 1f, 0.35f);
                for (int i = 1; i <= 3; i++)
                    rt.DrawLine(new Vector2((float)(g.Right - 3 - 3 * i), (float)g.Bottom - 3), new Vector2((float)g.Right - 3, (float)(g.Bottom - 3 - 3 * i)), _brush, 1f);
            }
            rt.Transform = saved;
        }

        private void DrawPortalButton(ID2D1RenderTarget rt, CanvasRect r, string glyph)
        {
            var rect = ToRect(r);
            _brush.Color = new Color4(1f, 1f, 1f, 0.08f);
            rt.FillRoundedRectangle(new RoundedRectangle(rect, 3, 3), _brush);
            _brush.Color = new Color4(0.92f, 0.94f, 1f, 1f);
            rt.DrawText(glyph, _chipTextCentered, rect, _brush);
        }

        // ───────────────────────── Desktop transition (§5.3) ─────────────────────────

        /// <summary>
        /// Composites one transition frame: the live incoming desktop (sharp, cross-faded with a blurred copy while it
        /// "comes into focus"), scaled about the screen center, under the snapshot of the outgoing desktop.
        /// </summary>
        public void DrawTransition(ID2D1RenderTarget rt, ID2D1Bitmap outgoing, ID2D1Bitmap incoming, ID2D1Bitmap incomingBlurred,
                                   Navigation.DesktopTransition t, double viewWidth, double viewHeight)
        {
            rt.Transform = Matrix3x2.Identity;
            rt.Clear(OutsideCanvas);
            var full = new RawRectF(0, 0, (float)viewWidth, (float)viewHeight);
            var center = new Vector2((float)viewWidth / 2, (float)viewHeight / 2);

            float op = (float)t.IncomingOpacity, blur = (float)t.IncomingBlur;
            rt.Transform = Matrix3x2.CreateScale((float)t.IncomingScale, center);
            rt.DrawBitmap(incoming, full, op, BitmapInterpolationMode.Linear, null);
            if (incomingBlurred != null && blur > 0.01f)
                rt.DrawBitmap(incomingBlurred, full, op * blur, BitmapInterpolationMode.Linear, null);

            if (outgoing != null && t.OutgoingOpacity > 0.01)
            {
                rt.Transform = Matrix3x2.CreateScale((float)t.OutgoingScale, center);
                rt.DrawBitmap(outgoing, full, (float)t.OutgoingOpacity, BitmapInterpolationMode.Linear, null);
            }
            rt.Transform = Matrix3x2.Identity;
        }

        // ───────────────────────── Display modes (§6.6 edge dots, §6.7 fisheye) ─────────────────────────

        private void DrawEdgeDots(ID2D1RenderTarget rt, in CanvasRect view, double viewWidth, double viewHeight)
        {
            var saved = rt.Transform;
            rt.Transform = Matrix3x2.Identity;
            Scene.CopyItemsTo(_all);
            double cx = view.X + view.Width / 2, cy = view.Y + view.Height / 2;
            float radius = (float)EdgeRadar.DotRadius;
            foreach (var item in _all)
            {
                if (item.Hidden || item.Bounds.Intersects(view)) continue;
                double ix = item.X + item.Size / 2, iy = item.Y + item.Size / 2;
                var (x, y) = EdgeDotsNearest
                    ? EdgeRadar.ProjectNearest(viewWidth, viewHeight, ix - view.X, iy - view.Y)
                    : EdgeRadar.Project(viewWidth, viewHeight, ix - cx, iy - cy);
                var c = ToColor(DotColor(item));
                _brush.Color = new Color4(c.R, c.G, c.B, (float)EdgeRadar.Opacity(EdgeRadar.DistanceOutside(view, ix, iy)));
                rt.FillEllipse(new Ellipse(new Vector2((float)x, (float)y), radius, radius), _brush);
            }
            rt.Transform = saved;
        }

        /// <summary>
        /// The whole canvas at once (§6.7): the focus region exactly as normal panning would draw it, and everything else
        /// compressed toward the screen edges, shrinking with distance, labels dropped, tiny icons reduced to one
        /// amalgam-colored dot. The axes map independently, so rectangles (canvas, zones) stay rectangles.
        /// </summary>
        private void DrawFisheye(ID2D1RenderTarget rt, double camX, double camY, double viewWidth, double viewHeight, float dpiScale)
        {
            var fe = new FisheyeView(camX, camY, viewWidth, viewHeight, FisheyeFocus, CanvasW, CanvasH);
            // The 1:1 area: the focus region, plus any side that isn't compressed (camera near that canvas edge).
            var focus = fe.TouchRect;
            var focusCanvas = new CanvasRect(camX + focus.X, camY + focus.Y, focus.Width, focus.Height);
            var canvasTransform = Matrix3x2.CreateTranslation((float)-camX, (float)-camY); // focus region: identical to normal
            float hair = 1f / dpiScale;

            rt.Transform = Matrix3x2.Identity;
            rt.Clear(OutsideCanvas);
            var canvas = ToRect(fe.ToScreen(new CanvasRect(0, 0, CanvasW, CanvasH)));
            DrawBackgroundLayer(rt, camX, camY, viewWidth, viewHeight, canvas);

            // Grid: minor lines only while they're still well apart; major lines down to a few DIPs apart.
            double lastMajor = double.NegativeInfinity;
            for (double x = 0; x <= CanvasW; x += GridMinor)
            {
                bool major = x % GridMajor == 0;
                double sx = fe.X.ToScreen(x);
                if (major ? sx - lastMajor < 4 : fe.X.Scale(x) < 0.4) continue;
                if (major) lastMajor = sx;
                _brush.Color = major ? GridMajorColor : GridMinorColor;
                rt.FillRectangle(new Rect((float)sx, canvas.Y, hair, canvas.Height), _brush);
            }
            lastMajor = double.NegativeInfinity;
            for (double y = 0; y <= CanvasH; y += GridMinor)
            {
                bool major = y % GridMajor == 0;
                double sy = fe.Y.ToScreen(y);
                if (major ? sy - lastMajor < 4 : fe.Y.Scale(y) < 0.4) continue;
                if (major) lastMajor = sy;
                _brush.Color = major ? GridMajorColor : GridMinorColor;
                rt.FillRectangle(new Rect(canvas.X, (float)sy, canvas.Width, hair), _brush);
            }
            _brush.Color = EdgeColor;
            rt.DrawRectangle(canvas, _brush, 2f);

            // The periphery is context, not workspace: dim it, and outline the 1:1 region.
            var f = ToRect(focus);
            _brush.Color = new Color4(0f, 0f, 0f, 0.22f);
            rt.FillRectangle(new Rect(0, 0, (float)viewWidth, f.Y), _brush);
            rt.FillRectangle(new Rect(0, f.Bottom, (float)viewWidth, (float)viewHeight - f.Bottom), _brush);
            rt.FillRectangle(new Rect(0, f.Y, f.X, f.Height), _brush);
            rt.FillRectangle(new Rect(f.Right, f.Y, (float)viewWidth - f.Right, f.Height), _brush);
            _brush.Color = new Color4(1f, 1f, 1f, 0.10f);
            rt.DrawRectangle(f, _brush, hair);

            // Zones: entirely in the 1:1 area drawn as usual; otherwise a plain mapped panel (the mapping is exact inside the
            // 1:1 area too, so a zone crossing the edge keeps its true shape).
            if (Zones != null)
                foreach (var z in Zones.Zones)
                {
                    if (Contains(focusCanvas, z.Bounds)) { rt.Transform = canvasTransform; DrawZoneBackground(rt, z, dpiScale); rt.Transform = Matrix3x2.Identity; continue; }
                    var zr = ToRect(fe.ToScreen(z.Bounds));
                    float rad = Math.Min(10f, Math.Min(zr.Width, zr.Height) / 4);
                    _brush.Color = new Color4(1f, 1f, 1f, Zones.EditMode ? 0.08f : 0.05f);
                    rt.FillRoundedRectangle(new RoundedRectangle(zr, rad, rad), _brush);
                    _brush.Color = Zones.EditMode ? EditAccent : new Color4(1f, 1f, 1f, 0.12f);
                    rt.DrawRoundedRectangle(new RoundedRectangle(zr, rad, rad), _brush, hair);
                }

            // Wells: in the 1:1 area, as usual, clipped to it (a group across the edge isn't drawn full size over the border).
            rt.Transform = canvasTransform;
            rt.PushAxisAlignedClip(ToRect(focusCanvas), AntialiasMode.Aliased);
            DrawWells(rt, focusCanvas, dpiScale);
            rt.PopAxisAlignedClip();
            rt.Transform = Matrix3x2.Identity;

            Scene.CopyItemsTo(_all);
            int drawn = 0;
            float dot = Math.Max(2 * hair, 2f); // "one pixel" per §6.7, but a 4K screen's pixel is too small to see
            foreach (var item in _all)
            {
                if (item.Hidden) continue;
                drawn++;
                if (item.Kind == CanvasItemKind.Plugin && !Contains(focusCanvas, item.Bounds))
                {
                    // A plugin instance outside (or across) the 1:1 area: its mapped rectangle as a panel in its color.
                    var pr = ToRect(fe.ToScreen(item.Bounds));
                    var pc = ToColor(PluginDotColor(item));
                    _brush.Color = new Color4(pc.R * 0.5f, pc.G * 0.5f, pc.B * 0.5f, 0.85f);
                    if (pr.Width < dot || pr.Height < dot) pr = new Rect(pr.X, pr.Y, Math.Max(dot, pr.Width), Math.Max(dot, pr.Height));
                    rt.FillRectangle(pr, _brush);
                    continue;
                }
                double ccx = item.X + item.Size / 2, ccy = item.Y + item.Size / 2;
                if (focusCanvas.Contains(ccx, ccy))
                {
                    // 1:1. Not clipped to the 1:1 area: its label runs on into the border as it is, and once the icon crosses
                    // the edge its border label continues from the same place at nearly the same size (#16).
                    rt.Transform = canvasTransform;
                    DrawItem(rt, item, dpiScale);
                    rt.Transform = Matrix3x2.Identity;
                    continue;
                }
                float sx = (float)fe.X.ToScreen(ccx), sy = (float)fe.Y.ToScreen(ccy);
                float size = (float)(item.Size * Math.Min(fe.X.Scale(ccx), fe.Y.Scale(ccy)));
                if (size * dpiScale >= 4)
                {
                    var icon = new Rect(sx - size / 2, sy - size / 2, size, size);
                    var bitmap = item.CustomIcon != null ? CustomIconBitmap(rt, item.CustomIcon, (float)(CanvasScene.SmallIconSize * dpiScale)) : null; // its own picture here too (#38)
                    if (bitmap != null && NeedsShellName(item)) GetIconBitmap(rt, item, dpiScale);
                    if (bitmap == null && (item.Kind == CanvasItemKind.File || item.Kind == CanvasItemKind.ShellFolder)) bitmap = GetIconBitmap(rt, item, dpiScale);
                    if (bitmap != null) rt.DrawBitmap(bitmap, new RawRectF(icon.X, icon.Y, icon.Right, icon.Bottom), 1f, BitmapInterpolationMode.Linear, null);
                    else { _brush.Color = ToColor(item.ColorArgb); rt.FillRectangle(icon, _brush); }
                    if (KeepsPeripheryLabel(item, size)) _peripheryLabels.Add((item, sx, sy, size)); // backlog #16
                }
                else
                {
                    if ((item.Kind == CanvasItemKind.File || item.Kind == CanvasItemKind.ShellFolder) && item.IconIndex < 0) GetIconBitmap(rt, item, dpiScale); // ask for the icon: its color is the dot's
                    _brush.Color = ToColor(DotColor(item));
                    rt.FillRectangle(new Rect(sx - dot / 2, sy - dot / 2, dot, dot), _brush);
                    if (KeepsPeripheryLabel(item, size)) _peripheryLabels.Add((item, sx, sy, Math.Max(size, dot))); // a dot too, if the slider allows (#16)
                }
            }
            LastVisibleCount = drawn;
            DrawPeripheryLabels(rt);

            rt.Transform = canvasTransform;
            if (Zones != null) foreach (var z in Zones.Zones) if (Contains(focusCanvas, z.Bounds)) DrawZoneChrome(rt, z, dpiScale);
            if (ZonePreview is CanvasRect preview)
            {
                _brush.Color = EditAccent;
                rt.DrawRoundedRectangle(new RoundedRectangle(ToRect(preview), 10, 10), _brush, 1.5f);
            }
            if (RubberBand is CanvasRect band)
            {
                _brush.Color = RubberFill;
                rt.FillRectangle(ToRect(band), _brush);
                _brush.Color = SelectionEdge;
                rt.DrawRectangle(ToRect(band), _brush, hair);
            }
            rt.Transform = Matrix3x2.Identity;
        }

        private static bool Contains(in CanvasRect outer, in CanvasRect inner) =>
            inner.X >= outer.X && inner.Y >= outer.Y && inner.Right <= outer.Right && inner.Bottom <= outer.Bottom;

        // ───────────────────────── Zones (design doc §9) ─────────────────────────

        private static readonly Color4 EditAccent = new Color4(0.45f, 0.65f, 1f, 0.9f);

        public ZoneSet Zones { get; set; }
        public CanvasRect? ZonePreview { get; set; }
        /// <summary>A folder icon that dragged items would be moved into if dropped now.</summary>
        public CanvasItem DropTarget { get; set; }

        private static Rect ToRect(CanvasRect r) => new Rect((float)r.X, (float)r.Y, (float)r.Width, (float)r.Height);

        private void DrawZoneBackground(ID2D1RenderTarget rt, Zone z, float dpiScale)
        {
            float op = (float)Math.Max(0, Math.Min(1, z.OutlineOpacity));
            if (op <= 0.001f) return;
            var rr = new RoundedRectangle(ToRect(z.Bounds), 10, 10);
            if (Zones.EditMode)
            {
                _brush.Color = new Color4(0.45f, 0.65f, 1f, 0.07f);
                rt.FillRoundedRectangle(rr, _brush);
                _brush.Color = EditAccent;
                rt.DrawRoundedRectangle(rr, _brush, 1.5f);
                return;
            }
            if (z.OutlineStyle == ZoneOutlineStyle.Panel)
            {
                _brush.Color = new Color4(1f, 1f, 1f, 0.05f * op);
                rt.FillRoundedRectangle(rr, _brush);
                _brush.Color = new Color4(1f, 1f, 1f, 0.12f * op);
                rt.DrawRoundedRectangle(rr, _brush, 1f / dpiScale);
            }
            else
            {
                _brush.Color = new Color4(1f, 1f, 1f, 0.35f * op);
                rt.DrawRoundedRectangle(rr, _brush, 1.5f);
            }
            if (!z.Collapsed && z.Computer == null) // a machine area has its header there instead (Phase 16)
            {
                // Zone name just above the top-left corner (inside, it would collide with icons near the top), as quiet as the panel.
                _brush.Color = new Color4(1f, 1f, 1f, 0.45f * op);
                rt.DrawText(z.Name, _chipText, new Rect((float)z.X + 8, (float)z.Y - 17, (float)Math.Max(10, z.Width - 16), 16), _brush);
            }
        }

        private void DrawZoneChrome(ID2D1RenderTarget rt, Zone z, float dpiScale)
        {
            if (z.Computer != null) DrawMachineHeader(rt, z);
            if (z.Collapsed) DrawBundle(rt, z);

            if (Zones.EditMode)
            {
                var layoutText = z.Layout == ZoneLayout.Free ? "Layout: free" : $"Grid {z.GridWidth:0}×{z.GridHeight:0}";
                DrawChip(rt, ZoneSet.ChipRect(z, 0), layoutText);
                DrawChip(rt, ZoneSet.ChipRect(z, 1), "Outline: " + z.OutlineMode.ToString().ToLowerInvariant());
                DrawChip(rt, ZoneSet.ChipRect(z, 2), z.OutlineStyle == ZoneOutlineStyle.Panel ? "Style: panel" : "Style: border");
            DrawChip(rt, ZoneSet.ChipRect(z, 3), z.Rule != null ? (z.Rule.NewFiles ? "Rule: new" : "Rule: on") : "Rule…");
                DrawChip(rt, ZoneSet.DeleteRect(z), "✕");

                // Resize handles at the corners and edge midpoints.
                _brush.Color = EditAccent;
                float hs = 6f;
                foreach (var (hx, hy) in new[] { (z.X, z.Y), (z.X + z.Width / 2, z.Y), (z.X + z.Width, z.Y), (z.X + z.Width, z.Y + z.Height / 2),
                                                 (z.X + z.Width, z.Y + z.Height), (z.X + z.Width / 2, z.Y + z.Height), (z.X, z.Y + z.Height), (z.X, z.Y + z.Height / 2) })
                    rt.FillRectangle(new Rect((float)hx - hs / 2, (float)hy - hs / 2, hs, hs), _brush);

                if (z.Layout == ZoneLayout.Grid) DrawGridDots(rt, z);
                return;
            }

            float bop = (float)z.CollapseButtonOpacity;
            if (bop > 0.01f && !z.Collapsed)
            {
                var r = ToRect(ZoneSet.CollapseRect(z));
                bool hot = Zones.HoverZone == z && Zones.HoverOnCollapseButton;
                _brush.Color = new Color4(1f, 1f, 1f, (hot ? 0.22f : 0.10f) * bop);
                rt.FillRoundedRectangle(new RoundedRectangle(r, 4, 4), _brush);
                _brush.Color = new Color4(1f, 1f, 1f, 0.85f * bop);
                // "Collapse" glyph: a chevron pointing up into a bar.
                float cx = r.X + r.Width / 2, cy = r.Y + r.Height / 2;
                rt.DrawLine(new Vector2(cx - 4, cy + 2), new Vector2(cx, cy - 2), _brush, 1.5f);
                rt.DrawLine(new Vector2(cx, cy - 2), new Vector2(cx + 4, cy + 2), _brush, 1.5f);
            }
        }

        /// <summary>A collapsed zone's stand-in: stacked tiles (reads as "a collection", not a folder) + count badge + name.</summary>
        private void DrawBundle(ID2D1RenderTarget rt, Zone z)
        {
            float x = (float)z.X + 10, y = (float)z.Y + 10, s = (float)ZoneSet.BundleSize;
            for (int i = 2; i >= 0; i--)
            {
                float off = i * 4;
                _brush.Color = i == 0 ? new Color4(0.38f, 0.56f, 0.92f, 1f) : new Color4(0.30f, 0.42f, 0.66f, 1f - i * 0.25f);
                rt.FillRoundedRectangle(new RoundedRectangle(new Rect(x + off, y - off + 8, s - 8, s - 8), 4, 4), _brush);
            }
            string count = z.MemberCount.ToString();
            float bw = Math.Max(16, 7 * count.Length + 8);
            var badge = new Rect(x + s - bw / 2, y - 6, bw, 16);
            _brush.Color = new Color4(0.85f, 0.30f, 0.30f, 1f);
            rt.FillRoundedRectangle(new RoundedRectangle(badge, 8, 8), _brush);
            _brush.Color = new Color4(1f, 1f, 1f, 1f);
            rt.DrawText(count, _badgeText, badge, _brush);

            var label = new Rect(x + s + (float)CanvasScene.LabelGap, y, (float)CanvasScene.LabelWidthRight, s);
            _brush.Color = LabelShadow;
            rt.DrawText(z.Name, _labelRight, new Rect(label.X + 1, label.Y + 1, label.Width, label.Height), _brush);
            _brush.Color = LabelColor;
            rt.DrawText(z.Name, _labelRight, label, _brush);
        }

        private void DrawChip(ID2D1RenderTarget rt, CanvasRect r, string text)
        {
            var rect = ToRect(r);
            _brush.Color = new Color4(0.12f, 0.16f, 0.24f, 0.95f);
            rt.FillRoundedRectangle(new RoundedRectangle(rect, 4, 4), _brush);
            _brush.Color = EditAccent;
            rt.DrawRoundedRectangle(new RoundedRectangle(rect, 4, 4), _brush, 1f);
            _brush.Color = new Color4(0.92f, 0.94f, 1f, 1f);
            rt.DrawText(text, _chipTextCentered, rect, _brush);
        }

        private void DrawGridDots(ID2D1RenderTarget rt, Zone z)
        {
            _brush.Color = new Color4(0.45f, 0.65f, 1f, 0.45f);
            double ox = z.X + Zone.GridPadding, oy = z.Y + Zone.GridPadding;
            int count = 0;
            for (double gy = oy; gy <= z.Y + z.Height - Zone.GridPadding - CanvasScene.SmallIconSize && count < 4000; gy += z.GridHeight)
                for (double gx = ox; gx <= z.X + z.Width - Zone.GridPadding - CanvasScene.SmallIconSize && count < 4000; gx += z.GridWidth, count++)
                    rt.FillRectangle(new Rect((float)gx - 1.5f, (float)gy - 1.5f, 3, 3), _brush);
        }

        private void DrawEditBanner(ID2D1RenderTarget rt, double viewWidth, double viewHeight)
        {
            var saved = rt.Transform;
            rt.Transform = Matrix3x2.Identity; // screen space (DIPs)
            const string text = "Zone edit mode — drag empty space to add a zone · drag a zone to move it · drag edges to resize · " +
                                "Shift+drag pans · leave via the tray icon";
            float w = (float)Math.Min(viewWidth - 40, 900), x = (float)(viewWidth - w) / 2;
            var r = new Rect(x, (float)viewHeight - 40, w, 26); // bottom edge: zones near the top keep their chips visible
            _brush.Color = new Color4(0.10f, 0.14f, 0.22f, 0.92f);
            rt.FillRoundedRectangle(new RoundedRectangle(r, 6, 6), _brush);
            _brush.Color = EditAccent;
            rt.DrawRoundedRectangle(new RoundedRectangle(r, 6, 6), _brush, 1f);
            _brush.Color = new Color4(0.92f, 0.94f, 1f, 1f);
            rt.DrawText(text, _chipTextCentered, r, _brush);
            rt.Transform = saved;
        }

        private void DrawGrid(ID2D1RenderTarget rt, float l, float t, float r, float b, float dpiScale)
        {
            float hair = 1f / dpiScale; // one device pixel
            for (float x = (float)Math.Ceiling(l / GridMinor) * GridMinor; x <= r; x += GridMinor)
            {
                _brush.Color = x % GridMajor == 0 ? GridMajorColor : GridMinorColor;
                rt.FillRectangle(new Rect(x, t, hair, b - t), _brush);
            }
            for (float y = (float)Math.Ceiling(t / GridMinor) * GridMinor; y <= b; y += GridMinor)
            {
                _brush.Color = y % GridMajor == 0 ? GridMajorColor : GridMinorColor;
                rt.FillRectangle(new Rect(l, y, r - l, hair), _brush);
            }
        }

        private void DrawCanvasEdges(ID2D1RenderTarget rt, in CanvasRect view)
        {
            var canvas = new CanvasRect(0, 0, CanvasW, CanvasH);
            if (view.X > 0 && view.Y > 0 && view.Right < canvas.Right && view.Bottom < canvas.Bottom) return;
            _brush.Color = EdgeColor;
            rt.DrawRectangle(new Rect(0, 0, (float)canvas.Width, (float)canvas.Height), _brush, 2f);
        }

        private void DrawItem(ID2D1RenderTarget rt, CanvasItem item, float dpiScale)
        {
            if (item.Kind == CanvasItemKind.Plugin) { DrawPluginItem(rt, item, dpiScale); return; }
            if (item.Kind == CanvasItemKind.Note) { DrawNoteItem(rt, item); return; } // #70
            float x = (float)item.X, y = (float)item.Y, s = (float)item.Size;

            Rect labelRect;
            IDWriteTextFormat format;
            if (item.Placement == LabelPlacement.Right)
            {
                format = _labelRight;
                float h = (float)Math.Max(s, CanvasScene.LabelHeightRight);
                labelRect = new Rect(x + s + (float)CanvasScene.LabelGap, y + (s - h) / 2, (float)(item.Chat != null ? CanvasScene.ChatLabelWidth : CanvasScene.LabelWidthRight), h);
            }
            else
            {
                format = _labelBelow;
                float w = (float)(item.Chat != null ? CanvasScene.ChatLabelWidth : CanvasScene.LabelWidthBelow);
                labelRect = new Rect(x + s / 2 - w / 2, y + s + (float)CanvasScene.LabelGap, w, (float)CanvasScene.LabelHeightBelow);
            }

            if (item.Chat != null && !item.Missing) DrawChatCard(rt, item, alpha0: item.PendingDelete ? 0.3f : 1f); // #84: reads as a tile

            if (item == DropTarget)
            {
                // "Drop here to move into this folder": stronger than a selection, so it reads as a different thing.
                var b = item.Bounds;
                var r = new Rect((float)b.X - 4, (float)b.Y - 4, (float)b.Width + 8, (float)b.Height + 8);
                _brush.Color = new Color4(0.35f, 0.75f, 0.45f, 0.35f);
                rt.FillRoundedRectangle(new RoundedRectangle(r, 4, 4), _brush);
                _brush.Color = new Color4(0.45f, 0.9f, 0.55f, 0.95f);
                rt.DrawRoundedRectangle(new RoundedRectangle(r, 4, 4), _brush, 1.5f);
            }
            else if (item.IsSelected)
            {
                var b = item.Bounds;
                var sel = new Rect((float)b.X - 2, (float)b.Y - 2, (float)b.Width + 4, (float)b.Height + 4);
                _brush.Color = SelectionFill;
                rt.FillRoundedRectangle(new RoundedRectangle(sel, 3, 3), _brush);
                _brush.Color = SelectionEdge;
                rt.DrawRectangle(sel, _brush, 1f / dpiScale);
            }

            // Phase 7 A6: a virtual desktop's reference to a file that's gone is drawn faded.
            float alpha = item.Missing ? 0.35f : item.PendingDelete ? 0.3f : 1f; // and #9: waiting to be deleted
            var own = item.CustomIcon != null && !item.Missing ? CustomIconBitmap(rt, item.CustomIcon, s * dpiScale) : null; // backlog #38
            if (own != null && NeedsShellName(item)) GetIconBitmap(rt, item, dpiScale);
            var bitmap = own == null && (item.Kind == CanvasItemKind.File || item.Kind == CanvasItemKind.ShellFolder) && !item.Missing ? GetIconBitmap(rt, item, dpiScale) : null;
            if (item.Kind == CanvasItemKind.Launcher) // Phase 37: its plugin's icon (faded: not here now)
            {
                bitmap = LauncherBitmap(rt, item);
                if (LauncherFor?.Invoke(item.Payload as LauncherRecord) == null) alpha = Math.Min(alpha, 0.45f);
            }
            if (own != null)
            {
                rt.DrawBitmap(own, Letterboxed(own, x, y, s), alpha, BitmapInterpolationMode.Linear, null);
            }
            else if (bitmap != null)
            {
                rt.DrawBitmap(bitmap, new RawRectF(x, y, x + s, y + s), alpha, BitmapInterpolationMode.Linear, null);
            }
            else if (item.Kind == CanvasItemKind.VirtualDesktop)
            {
                DrawVirtualDesktopIcon(rt, x, y, s);
            }
            else
            {
                float radius = s >= CanvasScene.LargeIconSize ? 8f : 3f;
                var c = ToColor(item.ColorArgb);
                _brush.Color = new Color4(c.R, c.G, c.B, c.A * alpha);
                rt.FillRoundedRectangle(new RoundedRectangle(new Rect(x, y, s, s), radius, radius), _brush);
            }
            if (item.IsNew) DrawNewDot(rt, x, y, s); // Phase 7 C5

            // Cheap legibility over arbitrary backgrounds: 1-unit drop shadow.
            DrawLabel(rt, item, format, labelRect, alpha);
        }

        private static readonly Color4 NewDotColor = new Color4(1f, 0.62f, 0.2f, 1f);

        /// <summary>The "new" marker (Phase 7 C5): a small accent dot with a dark rim at the icon's top-right corner.</summary>
        private void DrawNewDot(ID2D1RenderTarget rt, float x, float y, float s)
        {
            float r = Math.Max(3f, s * 0.14f);
            var center = new Vector2(x + s - r * 0.4f, y + r * 0.4f);
            _brush.Color = new Color4(0f, 0f, 0f, 0.7f);
            rt.FillEllipse(new Ellipse(center, r + 1f, r + 1f), _brush);
            _brush.Color = NewDotColor;
            rt.FillEllipse(new Ellipse(center, r, r), _brush);
        }

        /// <summary>A virtual desktop's icon (Phase 7 A1): three stacked cards on a blue tile, readable from 16 px up.</summary>
        private void DrawVirtualDesktopIcon(ID2D1RenderTarget rt, float x, float y, float s)
        {
            float radius = s >= CanvasScene.LargeIconSize ? 8f : 3f;
            _brush.Color = new Color4(0.22f, 0.36f, 0.66f, 1f);
            rt.FillRoundedRectangle(new RoundedRectangle(new Rect(x, y, s, s), radius, radius), _brush);
            float inset = s * 0.2f, w = s * 0.42f, step = s * 0.12f;
            for (int i = 2; i >= 0; i--)
            {
                var card = new Rect(x + inset + i * step, y + inset + (2 - i) * step, w, w * 0.8f);
                _brush.Color = i == 0 ? new Color4(0.93f, 0.95f, 1f, 1f) : new Color4(0.75f, 0.83f, 0.98f, 0.75f - i * 0.2f);
                rt.FillRectangle(card, _brush);
            }
        }

        /// <summary>
        /// 0.5.1: an item drawn with its own picture still has to ask for the shell's icon once: its name comes with it
        /// (without the extension, when Windows hides those).
        /// </summary>
        internal static bool NeedsShellName(CanvasItem item) =>
            (item.Kind == CanvasItemKind.File || item.Kind == CanvasItemKind.ShellFolder) && !item.Missing && item.IconIndex < 0 && item.RequestedIconPixels == 0;

        private ID2D1Bitmap GetIconBitmap(ID2D1RenderTarget rt, CanvasItem item, float dpiScale)
        {
            int px = (int)Math.Round(item.Size * _iconDpi);
            if (item.IconIndex >= 0 && !_iconPixels.ContainsKey((item.IconIndex, px)) && _largestIconPx.TryGetValue(item.IconIndex, out int larger) && larger > px)
                px = larger; // drawn scaled down: another monitor (#14) or an earlier, larger size asked for it
            if (item.IconIndex < 0 || !_iconPixels.TryGetValue((item.IconIndex, px), out var pixels))
            {
                // Monitors at different scales ask for different sizes: the larger wins, so they don't take turns asking.
                if (item.RequestedIconPixels < px || item.IconIndex < 0 && item.RequestedIconPixels != px)
                {
                    item.RequestedIconPixels = px;
                    IconNeeded?.Invoke(item, px);
                }
                return null;
            }

            var key = (item.IconIndex, px);
            if (_bitmaps.TryGetValue(key, out var cached))
            {
                _bitmaps[key] = (cached.bitmap, _frame);
                return cached.bitmap;
            }

            var props = new BitmapProperties(new Vortice.DCommon.PixelFormat(Vortice.DXGI.Format.B8G8R8A8_UNorm, Vortice.DCommon.AlphaMode.Premultiplied));
            ID2D1Bitmap bitmap;
            unsafe
            {
                fixed (byte* p = pixels.Bgra)
                    bitmap = rt.CreateBitmap(new System.Drawing.Size(pixels.Width, pixels.Height), (IntPtr)p, pixels.Width * 4, props);
            }
            _bitmaps[key] = (bitmap, _frame);
            return bitmap;
        }

        private void EvictBitmaps()
        {
            EvictPluginBitmaps();
            if (_bitmaps.Count <= MaxCachedBitmaps) return;
            foreach (var kv in _bitmaps.OrderBy(kv => kv.Value.lastUsed).Take(_bitmaps.Count - MaxCachedBitmaps * 3 / 4).ToList())
            {
                kv.Value.bitmap.Dispose();
                _bitmaps.Remove(kv.Key);
            }
        }

        private static Color4 ToColor(uint argb) =>
            new Color4(((argb >> 16) & 0xFF) / 255f, ((argb >> 8) & 0xFF) / 255f, (argb & 0xFF) / 255f, ((argb >> 24) & 0xFF) / 255f);

        public void Dispose()
        {
            foreach (var b in _bitmaps.Values) b.bitmap.Dispose();
            _bitmaps.Clear();
            _brush?.Dispose();
            _dashedStroke?.Dispose(); _dottedStroke?.Dispose(); // map boxes (#49, Phase 28)
            _labelRight?.Dispose();
            _labelBelow?.Dispose();
            _noticeText?.Dispose();
            _chatGist?.Dispose();
            _chatGistCentered?.Dispose();
            _chipText?.Dispose();
            _barText?.Dispose();
            _chipTextCentered?.Dispose();
            _chipTextCenteredLarge?.Dispose();
            DisposePluginResources();
            DisposeMachineResources();
            _badgeText?.Dispose();
            _crumbText?.Dispose();
            _ellipsis?.Dispose();
        }
    }
}
