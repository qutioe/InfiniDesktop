using System;
using System.Collections.Generic;
using InfiniDesktop.Canvas;
using InfiniDesktop.Surface;
using Vortice.Direct2D1;
using Vortice.Mathematics;
using Rect = System.Drawing.RectangleF;

namespace InfiniDesktop.Rendering
{
    /// <summary>
    /// The small minimap in the canvas corner (Phase 6 decision F2: the single-monitor fallback for the control
    /// surface's map). Same content and rules as the surface's map (D1–D3), drawn with Direct2D in screen space.
    /// </summary>
    internal sealed partial class CanvasRenderer
    {
        public const double CornerMapWidth = 280, CornerMapHeight = 176, CornerMapMargin = 16;

        public bool CornerMapOpen { get; set; }
        /// <summary>What the corner map shows (refreshed by the owner when the desktop changes).</summary>
        public MapSnapshot CornerMapContent { get; set; }
        public IReadOnlyList<Bookmark> CornerMapBookmarks { get; set; }
        /// <summary>#49: where other computers look on this desktop (canvas units), with their labels.</summary>
        public IReadOnlyList<(CanvasRect view, string label)> CornerMapOtherComputers { get; set; }
        /// <summary>Phase 28: how the boxes look (the settings file's "MapLook").</summary>
        public MapLook CornerMapLook { get; set; }
        private ID2D1StrokeStyle _dashedStroke, _dottedStroke;

        /// <summary>A box on the corner map with its name inside, cut to the box's width ("…").</summary>
        private void DrawMapBox(ID2D1RenderTarget rt, Rect box, string name, BoxLook look)
        {
            static Color4 C(uint argb) => new Color4(((argb >> 16) & 0xFF) / 255f, ((argb >> 8) & 0xFF) / 255f, (argb & 0xFF) / 255f, (argb >> 24) / 255f);
            _brush.Color = C(look.FillArgb);
            rt.FillRectangle(box, _brush);
            if (look.HasOutline)
            {
                ID2D1StrokeStyle stroke = null;
                if (look.Dashes is double[] dashes)
                {
                    ref ID2D1StrokeStyle cached = ref look.Outline == BoxLook.Dotted ? ref _dottedStroke : ref _dashedStroke;
                    if (cached == null)
                        using (var factory = rt.Factory)
                            cached = factory.CreateStrokeStyle(new StrokeStyleProperties { DashStyle = DashStyle.Custom }, Array.ConvertAll(dashes, d => (float)d));
                    stroke = cached;
                }
                _brush.Color = C(look.OutlineArgb);
                rt.DrawRectangle(box, _brush, 1f, stroke);
            }
            if (!look.HasLabel || string.IsNullOrEmpty(name) || box.Width < 16 || box.Height < 8) return;
            _brush.Color = C(look.LabelArgb);
            rt.DrawText(name, _mapLabel, new Rect(box.X + 3, box.Y + 1, box.Width - 6, Math.Min(14, box.Height - 1)), _brush, DrawTextOptions.Clip);
        }
        /// <summary>The camera view in canvas units, and the mapping held still during a drag on the map (null = live).</summary>
        public CanvasRect CornerMapView { get; set; }
        public MinimapGeometry? CornerMapFrozen { get; set; }
        /// <summary>Phase 40: what a map drag carries: each item where it is and where it would land (null: no drag).</summary>
        public List<(CanvasItem item, CanvasRect from, CanvasRect to)> CornerMapCarried { get; set; }

        /// <summary>The corner map's frame in screen DIPs (bottom right), for drawing and hit-testing.</summary>
        public static CanvasRect CornerMapFrame(double viewWidth, double viewHeight) =>
            new CanvasRect(viewWidth - CornerMapWidth - CornerMapMargin, viewHeight - CornerMapHeight - CornerMapMargin, CornerMapWidth, CornerMapHeight);

        /// <summary>The mapping the corner map uses now: content plus the view, ~10 % margin (D2's content mode).</summary>
        public MinimapGeometry CornerMapGeometry() =>
            CornerMapFrozen ?? new MinimapGeometry(MinimapGeometry.Extent(MapExtentMode.Content, MinimapGeometry.WithOthers(CornerMapContent?.ContentBounds, CornerMapOtherComputers), CornerMapView, CanvasW, CanvasH), CornerMapWidth, CornerMapHeight);

        private void DrawCornerMap(ID2D1RenderTarget rt, double viewWidth, double viewHeight)
        {
            if (!CornerMapOpen || CornerMapContent == null) return;
            var f = CornerMapFrame(viewWidth, viewHeight);
            var frame = new Rect((float)f.X, (float)f.Y, (float)f.Width, (float)f.Height);
            _brush.Color = new Color4(0f, 0f, 0f, 0.35f);
            rt.FillRoundedRectangle(new RoundedRectangle(new Rect(frame.X + 2, frame.Y + 4, frame.Width, frame.Height), 8, 8), _brush);
            _brush.Color = new Color4(0.04f, 0.05f, 0.07f, 0.92f);
            rt.FillRoundedRectangle(new RoundedRectangle(frame, 8, 8), _brush);

            var g = CornerMapGeometry();
            rt.PushAxisAlignedClip(frame, AntialiasMode.Aliased);
            try
            {
                Rect ToScreen(CanvasRect r)
                {
                    var (x, y, w, h) = g.ToMap(r);
                    return new Rect((float)(f.X + x), (float)(f.Y + y), (float)Math.Max(1, w), (float)Math.Max(1, h));
                }
                _brush.Color = new Color4(0.075f, 0.082f, 0.098f, 1f);
                rt.FillRectangle(ToScreen(new CanvasRect(0, 0, CanvasW, CanvasH)), _brush);
                foreach (var z in CornerMapContent.Zones)
                {
                    _brush.Color = new Color4(0.36f, 0.55f, 0.94f, 0.20f);
                    rt.FillRectangle(ToScreen(z), _brush);
                }
                _brush.Color = new Color4(0.63f, 0.66f, 0.72f, 0.32f);
                foreach (var p in CornerMapContent.Plugins) rt.FillRectangle(ToScreen(p), _brush);
                // Phase 20: each plugin's frame, shrunk into its panel (its display list, so it's how the plugin last looked).
                void drawPlugin(InfiniDesktop.Plugins.HostedInstance inst, Rect m)
                {
                    if (inst.Window != null) { if (m.Width >= 6 && m.Height >= 4) DrawLiveOnMap(rt, inst, m); return; } // #61
                    if (m.Width < 6 || m.Height < 4 || inst.Ops == null || inst.Width <= 0 || inst.Height <= 0) return;
                    var before = rt.Transform;
                    rt.Transform = System.Numerics.Matrix3x2.CreateScale((float)(m.Width / inst.Width), (float)(m.Height / inst.Height))
                                 * System.Numerics.Matrix3x2.CreateTranslation(m.X, m.Y) * before;
                    try { DrawDisplayList(rt, inst.Ops, inst.Process, new Rect(0, 0, (float)inst.Width, (float)inst.Height)); }
                    finally { rt.Transform = before; }
                }
                foreach (var (pr, inst) in CornerMapContent.PluginInstances) drawPlugin(inst, ToScreen(pr));
                foreach (var (mr, name, online) in CornerMapContent.Machines)
                {
                    var m = ToScreen(mr);
                    if (m.Width < 24) continue;
                    _brush.Color = online ? new Color4(0.36f, 0.82f, 0.47f, 1f) : new Color4(0.55f, 0.57f, 0.62f, 1f);
                    rt.FillEllipse(new Ellipse(new System.Numerics.Vector2(m.X + 5, m.Y + 6), 2.5f, 2.5f), _brush);
                    _brush.Color = new Color4(1f, 1f, 1f, 0.85f);
                    rt.DrawText(name, _mapLabel, new Rect(m.X + 10, m.Y, Math.Max(10, m.Width - 12), 14), _brush);
                }
                float r = (float)Math.Max(1.2, Math.Min(3, 16 * g.Scale));
                foreach (var (x, y, argb) in CornerMapContent.Dots)
                {
                    var (mx, my) = g.ToMap(x, y);
                    _brush.Color = new Color4(((argb >> 16) & 0xFF) / 255f, ((argb >> 8) & 0xFF) / 255f, (argb & 0xFF) / 255f, 1f);
                    rt.FillRectangle(new Rect((float)(f.X + mx) - r, (float)(f.Y + my) - r, 2 * r, 2 * r), _brush);
                }
                // Boxes with names (Phase 28: how they look comes from the settings file's "MapLook").
                var look = CornerMapLook ?? new MapLook();
                if (CornerMapBookmarks != null)
                    foreach (var b in CornerMapBookmarks) DrawMapBox(rt, ToScreen(b.Rect), b.Name, look.Bookmarks);
                if (CornerMapOtherComputers != null)
                    foreach (var (ov, name) in CornerMapOtherComputers) DrawMapBox(rt, ToScreen(ov), name, look.OtherComputers);
                var view = ToScreen(CornerMapView);
                _brush.Color = new Color4(0.45f, 0.65f, 1f, 0.10f);
                rt.FillRectangle(view, _brush);
                _brush.Color = new Color4(0.61f, 0.76f, 1f, 1f);
                rt.DrawRectangle(view, _brush, 1.5f);

                // Phase 40: a map drag. The old spot fades; the picture follows the pointer.
                if (CornerMapCarried is List<(CanvasItem item, CanvasRect from, CanvasRect to)> carried)
                {
                    foreach (var (_, from, _) in carried)
                    {
                        _brush.Color = new Color4(0.075f, 0.082f, 0.098f, 0.65f);
                        rt.FillRectangle(ToScreen(from), _brush);
                    }
                    foreach (var (item, _, to) in carried)
                    {
                        var m = ToScreen(to);
                        if (item.Payload is InfiniDesktop.Plugins.HostedInstance inst)
                        {
                            _brush.Color = new Color4(0.63f, 0.66f, 0.72f, 0.55f);
                            rt.FillRectangle(m, _brush);
                            if (!inst.Minimized) drawPlugin(inst, ToScreen(InfiniDesktop.Plugins.PluginChrome.Content(to, inst.Top)));
                        }
                        else if (item.Kind == CanvasItemKind.Note)
                        {
                            _brush.Color = new Color4(0.98f, 0.91f, 0.55f, 0.9f);
                            rt.FillRectangle(m, _brush);
                        }
                        else
                        {
                            uint argb = ItemDotColor(item);
                            float rr = (float)Math.Max(2, Math.Min(4, 16 * g.Scale));
                            _brush.Color = new Color4(((argb >> 16) & 0xFF) / 255f, ((argb >> 8) & 0xFF) / 255f, (argb & 0xFF) / 255f, 1f);
                            rt.FillRectangle(new Rect(m.X + m.Width / 2 - rr, m.Y + m.Height / 2 - rr, 2 * rr, 2 * rr), _brush);
                            continue;
                        }
                        _brush.Color = new Color4(1f, 1f, 1f, 0.85f);
                        rt.DrawRectangle(m, _brush, 1f);
                    }
                }
            }
            finally { rt.PopAxisAlignedClip(); }
            _brush.Color = new Color4(1f, 1f, 1f, 0.12f);
            rt.DrawRoundedRectangle(new RoundedRectangle(frame, 8, 8), _brush, 1f);
        }
    }
}
