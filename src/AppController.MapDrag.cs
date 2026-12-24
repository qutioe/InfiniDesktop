using System;
using System.Collections.Generic;
using System.Linq;
using InfiniDesktop.Canvas;
using InfiniDesktop.Plugins;

namespace InfiniDesktop
{
    /// <summary>
    /// Phase 40: moving things with the maps. On the corner map or the control surface's map, a middle-button press (a held
    /// finger on a touch screen) on a window or a note picks it up; anywhere else on the map, it picks up the icons selected
    /// on the canvas (as a group, centred on the pointer). Its picture follows the pointer on the map, a faded copy stays at
    /// the old spot, and it lands where it's let go, which can be far outside the view. Ctrl+Z puts it back (#72).
    /// docs/phase40-decisions.md.
    /// </summary>
    internal sealed partial class AppController
    {
        /// <summary>What a map drag carries: the items, each one's top-left relative to the pointer (canvas units).</summary>
        internal sealed class MapCarry
        {
            public List<(CanvasItem item, double dx, double dy)> Items;
            public double X, Y; // the pointer, canvas units
        }

        private MapCarry _mapDrag;

        /// <summary>A map drag is under way (the maps draw what it carries).</summary>
        public bool MapCarrying => _mapDrag != null;

        /// <summary>
        /// Picks up what's at a canvas point on a map: the topmost window or note there (within <paramref name="slop"/>
        /// canvas units, as they can be tiny on the map), or else the icons selected on the canvas. False: nothing to carry.
        /// </summary>
        public bool MapPickUp(double cx, double cy, double slop)
        {
            if (_scene == null || _source == null || _zones.EditMode || _transition != null || GestureUnderway()) return false;
            var items = _scene.Items.Where(i => !i.Hidden).ToList();
            bool carriable(CanvasItem i) => i.Kind == CanvasItemKind.Note || i.Payload is HostedInstance inst && !inst.Pinned;
            var hit = items.Where(i => carriable(i) && Grown(BoundsOf(i), slop).Contains(cx, cy))
                           .OrderByDescending(i => BoundsOf(i).Contains(cx, cy)).ThenByDescending(i => i.Z).FirstOrDefault();
            var carry = new MapCarry { X = cx, Y = cy };
            if (hit != null)
                carry.Items = new List<(CanvasItem, double, double)> { (hit, hit.X - cx, hit.Y - cy) };
            else
            {
                var selected = _interaction.Selection.Where(i => i.Owner == _scene && !i.Hidden && i.Kind != CanvasItemKind.Plugin).ToList();
                if (selected.Count == 0) return false;
                double x0 = selected.Min(i => i.X), y0 = selected.Min(i => i.Y);
                double x1 = selected.Max(i => i.X + i.Size), y1 = selected.Max(i => i.Y + i.Size);
                double gx = (x0 + x1) / 2, gy = (y0 + y1) / 2; // the group's middle comes under the pointer
                carry.Items = selected.Select(i => (i, i.X - gx, i.Y - gy)).ToList();
            }
            _mapDrag = carry;
            Log.Info($"Map drag: {carry.Items.Count} item(s) picked up");
            MapChanged();
            return true;
        }

        public void MapCarryTo(double cx, double cy)
        {
            if (_mapDrag == null) return;
            (_mapDrag.X, _mapDrag.Y) = (cx, cy);
            MapChanged();
        }

        /// <summary>Lets go: everything carried lands at the pointer (kept inside the canvas).</summary>
        public void MapDrop(double cx, double cy)
        {
            var carry = _mapDrag;
            _mapDrag = null;
            if (carry == null) return;
            var live = new HashSet<CanvasItem>(_scene.Items);
            var origins = carry.Items.Where(c => live.Contains(c.item)).Select(c => (c.item, c.item.X, c.item.Y)).ToList();
            foreach (var (item, dx, dy) in carry.Items)
            {
                if (!live.Contains(item)) continue;
                var (x, y) = LandingSpot(item, cx + dx, cy + dy);
                if (item.Payload is HostedInstance inst && inst.Maximized) inst.Maximized = false;
                _scene.MoveTo(item, x, y);
                _scene.BringToFront(item);
            }
            RecordMoves(origins);
            var moved = origins.Select(o => o.item).ToList();
            if (moved.Any(i => i.Kind == CanvasItemKind.Plugin)) SavePluginInstances(_scene);
            foreach (var item in moved) _source?.ItemMoved(item);
            RefreshZoneMembership();
            Log.Info($"Map drag: {moved.Count} item(s) dropped at ({cx:0},{cy:0})");
            MapChanged();
            NotifySurfaceContent();
        }

        public void MapCancel()
        {
            if (_mapDrag == null) return;
            _mapDrag = null;
            MapChanged();
        }

        /// <summary>Where an item would land with its top-left at (x, y): inside the canvas.</summary>
        private (double x, double y) LandingSpot(CanvasItem item, double x, double y)
        {
            var b = BoundsOf(item);
            double w = b.Width, h = b.Height;
            return (Math.Max(0, Math.Min(_scene.Width - w, x)), Math.Max(0, Math.Min(_scene.Height - h, y)));
        }

        /// <summary>What the maps draw for a drag: each item's footprint where it is, and where it would land now.</summary>
        public List<(CanvasItem item, CanvasRect from, CanvasRect to)> MapCarried()
        {
            var list = new List<(CanvasItem, CanvasRect, CanvasRect)>();
            if (_mapDrag == null) return list;
            foreach (var (item, dx, dy) in _mapDrag.Items)
            {
                var from = BoundsOf(item);
                var (x, y) = LandingSpot(item, _mapDrag.X + dx, _mapDrag.Y + dy);
                list.Add((item, from, new CanvasRect(x, y, from.Width, from.Height)));
            }
            return list;
        }

        /// <summary>A window's whole frame, a note's card, or an icon's square.</summary>
        private static CanvasRect BoundsOf(CanvasItem i) =>
            i.Kind == CanvasItemKind.Plugin || i.Kind == CanvasItemKind.Note ? new CanvasRect(i.X, i.Y, i.Width, i.Height) : i.SquareBounds;

        private static CanvasRect Grown(CanvasRect r, double by) => new CanvasRect(r.X - by, r.Y - by, r.Width + 2 * by, r.Height + 2 * by);

        private void MapChanged()
        {
            _renderer.CornerMapCarried = _mapDrag == null ? null : MapCarried();
            Invalidate();
            MapDragChanged?.Invoke();
        }

        public System.Windows.Media.Drawing MapPicture(CanvasItem item) => item.Payload is HostedInstance inst && !inst.Minimized ? PluginPicture(inst) : null;
        public uint MapDotColor(CanvasItem item) => _renderer.ItemDotColor(item);

        /// <summary>For the control surface's map: a drag started, moved or ended.</summary>
        public event Action MapDragChanged;

        // ───────────────────────── The corner map's side (middle button, or a held finger) ─────────────────────────

        private bool CornerMapPickUp(int sx, int sy)
        {
            if (!(CornerMapPoint(sx, sy) is var (mx, my))) return false;
            var g = _renderer.CornerMapGeometry();
            var (cx, cy) = g.ToCanvas(mx, my);
            if (!MapPickUp(cx, cy, 6 / Math.Max(1e-6, g.Scale))) return false;
            _renderer.CornerMapFrozen = g; // the map holds still while it's carried
            return true;
        }

        private void CornerMapCarry(int sx, int sy)
        {
            if (_mapDrag == null || !(_renderer.CornerMapFrozen is Surface.MinimapGeometry g)) return;
            var (dx, dy) = ToScreenDip(sx, sy);
            var f = Rendering.CanvasRenderer.CornerMapFrame(_camera.ViewWidth, _camera.ViewHeight);
            var (cx, cy) = g.ToCanvas(dx - f.X, dy - f.Y);
            MapCarryTo(cx, cy);
        }

        private void CornerMapDrop(int sx, int sy, bool cancelled)
        {
            if (_mapDrag == null) return;
            if (cancelled) MapCancel();
            else
            {
                CornerMapCarry(sx, sy);
                MapDrop(_mapDrag.X, _mapDrag.Y);
            }
            _renderer.CornerMapFrozen = null;
            Invalidate();
        }

        /// <summary>
        /// For the mouse hook (any thread): where on screen a middle press is taken (the corner maps), in screen pixels.
        /// Elsewhere the middle button is left alone.
        /// </summary>
        private void PublishMiddleAreas()
        {
            if (_mouse == null) return;
            var areas = new List<Native.RECT>();
            foreach (var view in _views.ToArray())
                WithView(view, () =>
                {
                    if (!_renderer.CornerMapOpen || _renderer.HideBreadcrumb || _host == null || _renderer.CornerMapContent == null) return;
                    var f = Rendering.CanvasRenderer.CornerMapFrame(_camera.ViewWidth, _camera.ViewHeight);
                    var host = _host.ScreenRect;
                    areas.Add(new Native.RECT
                    {
                        Left = host.Left + (int)(f.X * _dpiScale), Top = host.Top + (int)(f.Y * _dpiScale),
                        Right = host.Left + (int)Math.Ceiling(f.Right * _dpiScale), Bottom = host.Top + (int)Math.Ceiling(f.Bottom * _dpiScale),
                    });
                });
            _mouse.MiddleAreas = areas.ToArray();
        }
    }
}
