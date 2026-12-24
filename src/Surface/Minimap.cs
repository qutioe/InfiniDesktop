using System;
using System.Collections.Generic;
using InfiniDesktop.Canvas;

namespace InfiniDesktop.Surface
{
    /// <summary>What the minimap shows: the content around the view, or the whole bounded canvas (Phase 6 decision D2).</summary>
    internal enum MapExtentMode { Content, WholeCanvas }

    /// <summary>A saved canvas view (decision C3): where and how big, in canvas units (§8.3: the size future-proofs zoom).</summary>
    internal sealed class Bookmark
    {
        public string Name;
        public CanvasRect Rect;
        /// <summary>#29 (Phase 21): listed on every desktop (kept in this computer's settings), a view of <see cref="Desktop"/>.
        /// A desktop's own bookmarks have neither.</summary>
        public bool Global;
        public string Desktop;
    }

    /// <summary>
    /// The current desktop reduced to what a map draws (decision D1): icons as amalgam-colour dots, zones and plugins
    /// as rectangles. Taken on the UI thread when the scene changes, so the map never touches live scene objects.
    /// </summary>
    internal sealed class MapSnapshot
    {
        public readonly List<(double x, double y, uint argb)> Dots = new List<(double, double, uint)>();
        public readonly List<CanvasRect> Zones = new List<CanvasRect>();
        public readonly List<CanvasRect> Plugins = new List<CanvasRect>();
        /// <summary>Phase 20: each plugin's last frame, as a picture at its own size (DIPs), for the control surface's map.</summary>
        public readonly List<(CanvasRect rect, System.Windows.Media.Drawing picture, double width, double height)> PluginPictures = new List<(CanvasRect, System.Windows.Media.Drawing, double, double)>();
        /// <summary>Phase 20: the plugin instances themselves, for the corner map (it draws their display lists directly).</summary>
        public readonly List<(CanvasRect rect, Plugins.HostedInstance instance)> PluginInstances = new List<(CanvasRect, Plugins.HostedInstance)>();
        /// <summary>Phase 16: machine areas, labelled with their name and an online dot (a control room at a glance).</summary>
        public readonly List<(CanvasRect rect, string name, bool online)> Machines = new List<(CanvasRect, string, bool)>();

        /// <summary>Bounding box of everything above, or null for an empty desktop.</summary>
        public CanvasRect? ContentBounds;

        /// <summary>The desktop's canvas size (#8: each desktop has its own).</summary>
        public double CanvasWidth = CanvasShape.LegacySide, CanvasHeight = CanvasShape.LegacySide;

        public void Include(CanvasRect r) =>
            ContentBounds = ContentBounds is CanvasRect b
                ? CanvasRect.FromCorners(Math.Min(b.X, r.X), Math.Min(b.Y, r.Y), Math.Max(b.Right, r.Right), Math.Max(b.Bottom, r.Bottom))
                : r;
    }

    /// <summary>
    /// Canvas ↔ map coordinates for a minimap (design doc §8.3, Phase 6 decisions D2/D3). Pure geometry, shared by the
    /// control surface's map and the corner map on the canvas.
    /// </summary>
    internal readonly struct MinimapGeometry
    {
        /// <summary>Margin around content-fit extents, as a share of the larger side (D2: "about 10 %").</summary>
        public const double ContentMargin = 0.10;
        /// <summary>The smallest area a content-fit map shows (canvas units), so a nearly empty desktop isn't absurdly magnified.</summary>
        public const double MinExtent = 1600;

        /// <summary>The canvas area the map shows (aspect-fitted to the map, centred).</summary>
        public readonly CanvasRect World;
        /// <summary>Map size in its own units (DIPs).</summary>
        public readonly double MapWidth, MapHeight;
        /// <summary>Map units per canvas unit.</summary>
        public readonly double Scale;
        private readonly double _offsetX, _offsetY;

        public MinimapGeometry(CanvasRect world, double mapWidth, double mapHeight)
        {
            MapWidth = Math.Max(1, mapWidth);
            MapHeight = Math.Max(1, mapHeight);
            double w = Math.Max(1, world.Width), h = Math.Max(1, world.Height);
            Scale = Math.Min(MapWidth / w, MapHeight / h);
            // Letterbox: grow the shorter side of the world so it fills the map exactly, keeping it centred.
            double fw = MapWidth / Scale, fh = MapHeight / Scale;
            World = new CanvasRect(world.X - (fw - w) / 2, world.Y - (fh - h) / 2, fw, fh);
            _offsetX = World.X;
            _offsetY = World.Y;
        }

        /// <summary>#49: the content grown to take in other computers' views too, so a content-mode map shows them whole.</summary>
        public static CanvasRect? WithOthers(CanvasRect? content, IReadOnlyList<(CanvasRect view, string label)> others)
        {
            if (others == null) return content;
            foreach (var (r, _) in others)
                content = content is CanvasRect c ? CanvasRect.FromCorners(Math.Min(c.X, r.X), Math.Min(c.Y, r.Y), Math.Max(c.Right, r.Right), Math.Max(c.Bottom, r.Bottom)) : r;
            return content;
        }

        /// <summary>
        /// The area a map should show. Content mode: the content plus the current view, with a <see cref="ContentMargin"/>
        /// margin, at least <see cref="MinExtent"/> across, kept inside the canvas. Whole-canvas mode: the canvas bounds.
        /// </summary>
        public static CanvasRect Extent(MapExtentMode mode, CanvasRect? content, CanvasRect view,
                                        double canvasWidth = CanvasShape.LegacySide, double canvasHeight = CanvasShape.LegacySide)
        {
            var canvas = new CanvasRect(0, 0, canvasWidth, canvasHeight);
            if (mode == MapExtentMode.WholeCanvas) return canvas;

            var r = view;
            if (content is CanvasRect c)
                r = CanvasRect.FromCorners(Math.Min(c.X, view.X), Math.Min(c.Y, view.Y), Math.Max(c.Right, view.Right), Math.Max(c.Bottom, view.Bottom));
            double margin = Math.Max(r.Width, r.Height) * ContentMargin;
            double w = Math.Max(MinExtent, r.Width + 2 * margin), h = Math.Max(MinExtent * 0.6, r.Height + 2 * margin);
            double cx = r.X + r.Width / 2, cy = r.Y + r.Height / 2;
            w = Math.Min(w, canvas.Width);
            h = Math.Min(h, canvas.Height);
            double x = Math.Max(0, Math.Min(canvas.Width - w, cx - w / 2));
            double y = Math.Max(0, Math.Min(canvas.Height - h, cy - h / 2));
            return new CanvasRect(x, y, w, h);
        }

        public (double x, double y) ToMap(double cx, double cy) => ((cx - _offsetX) * Scale, (cy - _offsetY) * Scale);

        public (double x, double y, double w, double h) ToMap(CanvasRect r)
        {
            var (x, y) = ToMap(r.X, r.Y);
            return (x, y, r.Width * Scale, r.Height * Scale);
        }

        public (double x, double y) ToCanvas(double mx, double my) => (_offsetX + mx / Scale, _offsetY + my / Scale);

        /// <summary>Camera top-left that centres a view of <paramref name="viewW"/>×<paramref name="viewH"/> on a map point.</summary>
        public (double x, double y) CameraCenteredAt(double mx, double my, double viewW, double viewH)
        {
            var (cx, cy) = ToCanvas(mx, my);
            return (cx - viewW / 2, cy - viewH / 2);
        }

        /// <summary>
        /// #1 (Phase 21): <paramref name="world"/> scaled by <paramref name="factor"/> around canvas point (cx, cy), which
        /// stays under the pointer: in, or out past the normal fit (<paramref name="fitWidth"/>). Never narrower than
        /// <paramref name="minWidth"/> nor wider than <paramref name="maxWidth"/> (the whole canvas). Null when it lands on
        /// (within 5 % of) the fit, meaning "back to the fit": passing through it, the map rests there for a notch.
        /// </summary>
        public static CanvasRect? ZoomAround(CanvasRect world, double cx, double cy, double factor, double minWidth, double fitWidth, double maxWidth)
        {
            if (!(factor > 0) || world.Width <= 0 || world.Height <= 0) return world;
            maxWidth = Math.Max(maxWidth, fitWidth);
            double w = Math.Max(minWidth, Math.Min(maxWidth, world.Width * factor));
            if (Math.Abs(w - fitWidth) <= fitWidth * 0.05) return null;
            factor = w / world.Width;
            return new CanvasRect(cx - (cx - world.X) * factor, cy - (cy - world.Y) * factor, w, world.Height * factor);
        }

        /// <summary>#1: a zoomed area moved just enough to keep <paramref name="view"/> in it (centred on it where it can't fit).</summary>
        public static CanvasRect Follow(CanvasRect zoom, CanvasRect view)
        {
            double Axis(double z, double zSize, double v, double vSize) =>
                vSize >= zSize ? v + vSize / 2 - zSize / 2 : v < z ? v : v + vSize > z + zSize ? v + vSize - zSize : z;
            return new CanvasRect(Axis(zoom.X, zoom.Width, view.X, view.Width), Axis(zoom.Y, zoom.Height, view.Y, view.Height), zoom.Width, zoom.Height);
        }

        /// <summary>Linear blend between two extents (the map eases to a new extent instead of jumping).</summary>
        public static CanvasRect Lerp(CanvasRect a, CanvasRect b, double t) =>
            new CanvasRect(a.X + (b.X - a.X) * t, a.Y + (b.Y - a.Y) * t, a.Width + (b.Width - a.Width) * t, a.Height + (b.Height - a.Height) * t);
    }
}
