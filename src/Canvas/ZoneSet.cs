using System;
using System.Collections.Generic;
using System.Linq;

namespace InfiniDesktop.Canvas
{
    /// <summary>What part of a zone a canvas point is on (for input routing).</summary>
    internal enum ZonePart { None, Body, Edge, LayoutChip, OutlineChip, StyleChip, RuleChip, DeleteButton, CollapseButton, Bundle, MachineCancel }

    internal readonly struct ZoneHit
    {
        public readonly Zone Zone;
        public readonly ZonePart Part;
        public readonly ZoneEdges Edges; // for ZonePart.Edge
        public ZoneHit(Zone zone, ZonePart part, ZoneEdges edges = ZoneEdges.None) { Zone = zone; Part = part; Edges = edges; }
        public static readonly ZoneHit None = new ZoneHit(null, ZonePart.None);
    }

    /// <summary>
    /// All zones on a canvas, with the §9 rules:
    ///   • non-overlapping, enforced as a hard stop while creating, moving or resizing (no pushing neighbors);
    ///   • positional membership (an icon belongs to the zone containing its square's center);
    ///   • collapsed zones hide their members;
    ///   • outline / collapse-button opacity animation (hover-reveal uses a slightly enlarged trigger area).
    /// UI thread only.
    /// </summary>
    internal sealed class ZoneSet
    {
        public const double MinWidth = 96, MinHeight = 64;
        public const double EdgeGrab = 6;            // canvas units either side of an edge that grab it in edit mode
        public const double HoverMargin = 24;        // enlarged trigger boundary for hover-reveal (§9)
        public const double FadeTau = 0.07;          // seconds; quick, smooth cross-fade (§9 "fade timing")
        public const double ChipHeight = 18, ChipGap = 4, ButtonSize = 18;
        public const double BundleSize = 32;

        private readonly List<Zone> _zones = new List<Zone>();
        private Zone _hoverZone;
        private bool _hoverCollapseButton;

        public IReadOnlyList<Zone> Zones => _zones;
        public bool EditMode { get; set; }

        /// <summary>The canvas zones are kept on (#8: each desktop has its own size).</summary>
        public double CanvasWidth { get; private set; } = CanvasShape.LegacySide;
        public double CanvasHeight { get; private set; } = CanvasShape.LegacySide;

        public void SetCanvas(double width, double height) { CanvasWidth = width; CanvasHeight = height; }

        /// <summary>Phase 13: this desktop's wells. Kept with its zones so everything that draws a desktop draws them too.</summary>
        public WellSet Wells { get; } = new WellSet();

        /// <summary>Raised after any persistent change (geometry, settings, collapse, add/remove).</summary>
        public event Action Changed;

        // ───────────────────────── Collection ─────────────────────────

        public void Load(IEnumerable<Zone> zones)
        {
            _zones.Clear();
            foreach (var z in zones)
                if (z.Width >= 1 && z.Height >= 1 && !_zones.Any(o => o.Bounds.Intersects(z.Bounds))) _zones.Add(z); // drop corrupt overlaps
        }

        public void Remove(Zone zone)
        {
            if (_zones.Remove(zone)) Changed?.Invoke();
        }

        public void NotifyChanged() => Changed?.Invoke();

        public Zone ZoneAt(double x, double y) => _zones.FirstOrDefault(z => z.Bounds.Contains(x, y));

        // ───────────────────────── Hit testing ─────────────────────────

        public ZoneHit HitTest(double x, double y)
        {
            foreach (var z in _zones)
            {
                var b = z.Bounds;
                if (z.Computer != null && z.Copy.Active && MachineCancelRect(z).Contains(x, y)) return new ZoneHit(z, ZonePart.MachineCancel);
                if (EditMode)
                {
                    if (DeleteRect(z).Contains(x, y)) return new ZoneHit(z, ZonePart.DeleteButton); // above the chips on narrow zones
                    if (ChipRect(z, 0).Contains(x, y)) return new ZoneHit(z, ZonePart.LayoutChip);
                    if (ChipRect(z, 1).Contains(x, y)) return new ZoneHit(z, ZonePart.OutlineChip);
                    if (ChipRect(z, 2).Contains(x, y)) return new ZoneHit(z, ZonePart.StyleChip);
                if (ChipRect(z, 3).Contains(x, y)) return new ZoneHit(z, ZonePart.RuleChip);
                    if (DeleteRect(z).Contains(x, y)) return new ZoneHit(z, ZonePart.DeleteButton);
                    var edges = EdgesAt(z, x, y);
                    if (edges != ZoneEdges.None) return new ZoneHit(z, ZonePart.Edge, edges);
                    if (b.Contains(x, y)) return new ZoneHit(z, ZonePart.Body);
                }
                else
                {
                    if (z.Collapsed && BundleRect(z).Contains(x, y)) return new ZoneHit(z, ZonePart.Bundle);
                    if (z == _hoverZone && CollapseRect(z).Contains(x, y)) return new ZoneHit(z, ZonePart.CollapseButton);
                    if (b.Contains(x, y)) return new ZoneHit(z, ZonePart.Body);
                }
            }
            return ZoneHit.None;
        }

        private static ZoneEdges EdgesAt(Zone z, double x, double y)
        {
            var b = z.Bounds;
            if (x < b.X - EdgeGrab || x > b.Right + EdgeGrab || y < b.Y - EdgeGrab || y > b.Bottom + EdgeGrab) return ZoneEdges.None;
            var e = ZoneEdges.None;
            if (Math.Abs(x - b.X) <= EdgeGrab) e |= ZoneEdges.Left;
            else if (Math.Abs(x - b.Right) <= EdgeGrab) e |= ZoneEdges.Right;
            if (Math.Abs(y - b.Y) <= EdgeGrab) e |= ZoneEdges.Top;
            else if (Math.Abs(y - b.Bottom) <= EdgeGrab) e |= ZoneEdges.Bottom;
            return e;
        }

        // Chrome geometry, shared with the renderer.
        public static readonly double[] ChipWidths = { 92, 92, 70, 64 };
        public static CanvasRect ChipRect(Zone z, int index)
        {
            double x = z.X + 6;
            for (int i = 0; i < index; i++) x += ChipWidths[i] + ChipGap;
            return new CanvasRect(x, z.Y + 6, ChipWidths[index], ChipHeight);
        }
        public static CanvasRect DeleteRect(Zone z) => new CanvasRect(z.X + z.Width - ButtonSize - 6, z.Y + 6, ButtonSize, ButtonSize);
        public static CanvasRect CollapseRect(Zone z) => new CanvasRect(z.X + z.Width - ButtonSize - 4, z.Y + 4, ButtonSize, ButtonSize);
        public static CanvasRect BundleRect(Zone z) =>
            new CanvasRect(z.X + 10, z.Y + 10, BundleSize + CanvasScene.LabelGap + CanvasScene.LabelWidthRight, BundleSize);

        // ───────────────────────── Machine areas (Phase 16, #50) ─────────────────────────

        public const double MachineHeaderHeight = 20;

        /// <summary>A machine area's header, just above it (where a zone's name goes): files dropped on it go to that computer.</summary>
        public static CanvasRect MachineHeaderRect(Zone z) => new CanvasRect(z.X, z.Y - MachineHeaderHeight - 2, z.Width, MachineHeaderHeight);
        /// <summary>The ✕ at the header's right end that cancels a copy in progress.</summary>
        public static CanvasRect MachineCancelRect(Zone z)
        {
            var h = MachineHeaderRect(z);
            return new CanvasRect(h.Right - 20, h.Y + 1, 18, 18);
        }

        public Zone MachineHeaderAt(double x, double y) => _zones.FirstOrDefault(z => z.Computer != null && MachineHeaderRect(z).Contains(x, y));

        /// <summary>The machine area whose header dragged files would be copied through if dropped now (drawn highlighted).</summary>
        public Zone MachineDropTarget { get; set; }

        // ───────────────────────── Geometry with hard stops ─────────────────────────

        /// <summary>
        /// Rectangle for a zone being drawn from <paramref name="ax"/>,<paramref name="ay"/> toward the pointer, stopped at
        /// neighbors and canvas edges. The anchor must be outside every zone.
        /// </summary>
        public CanvasRect ConstrainCreate(double ax, double ay, double px, double py)
        {
            var edges = (px >= ax ? ZoneEdges.Right : ZoneEdges.Left) | (py >= ay ? ZoneEdges.Bottom : ZoneEdges.Top);
            return ConstrainResize(null, new CanvasRect(ax, ay, 0, 0), edges, px, py, enforceMin: false);
        }

        /// <summary>
        /// Moves the dragged <paramref name="edges"/> of <paramref name="start"/> toward the pointer. Horizontal edges are
        /// resolved first against neighbors overlapping the original vertical span, then vertical edges against neighbors
        /// overlapping the new horizontal span, so the result never overlaps another zone (including diagonal neighbors).
        /// </summary>
        public CanvasRect ConstrainResize(Zone self, CanvasRect start, ZoneEdges edges, double px, double py, bool enforceMin = true)
        {
            double l = start.X, t = start.Y, r = start.Right, b = start.Bottom;
            var others = _zones.Where(z => z != self).Select(z => z.Bounds).ToList();
            double minW = enforceMin ? MinWidth : 0, minH = enforceMin ? MinHeight : 0;

            bool VOverlap(CanvasRect o, double top, double bottom) => o.Y < bottom + 1e-6 && o.Bottom > top - 1e-6;
            bool HOverlap(CanvasRect o, double left, double right) => o.X < right + 1e-6 && o.Right > left - 1e-6;

            if ((edges & ZoneEdges.Right) != 0)
            {
                double limit = CanvasWidth;
                foreach (var o in others) if (o.X >= start.Right - 1e-6 && VOverlap(o, t, b)) limit = Math.Min(limit, o.X);
                r = Math.Max(l + minW, Math.Min(px, limit));
            }
            else if ((edges & ZoneEdges.Left) != 0)
            {
                double limit = 0;
                foreach (var o in others) if (o.Right <= start.X + 1e-6 && VOverlap(o, t, b)) limit = Math.Max(limit, o.Right);
                l = Math.Min(r - minW, Math.Max(px, limit));
            }

            if ((edges & ZoneEdges.Bottom) != 0)
            {
                double limit = CanvasHeight;
                foreach (var o in others) if (o.Y >= start.Bottom - 1e-6 && HOverlap(o, l, r)) limit = Math.Min(limit, o.Y);
                b = Math.Max(t + minH, Math.Min(py, limit));
            }
            else if ((edges & ZoneEdges.Top) != 0)
            {
                double limit = 0;
                foreach (var o in others) if (o.Bottom <= start.Y + 1e-6 && HOverlap(o, l, r)) limit = Math.Max(limit, o.Bottom);
                t = Math.Min(b - minH, Math.Max(py, limit));
            }

            return new CanvasRect(l, t, r - l, b - t);
        }

        /// <summary>
        /// The zone moved by (dx, dy) as far as possible without overlapping neighbors or leaving the canvas.
        /// If the requested spot is free it's used as-is (so a zone can be dragged around a neighbor, not just up to it).
        /// Otherwise the zone stops flush against whatever is in the way: both axis orders are tried and the one landing
        /// closer to the pointer wins.
        /// </summary>
        public CanvasRect ConstrainMove(Zone self, CanvasRect start, double dx, double dy)
        {
            var others = _zones.Where(z => z != self).Select(z => z.Bounds).ToList();
            double tx = Math.Max(0, Math.Min(CanvasWidth - start.Width, start.X + dx));
            double ty = Math.Max(0, Math.Min(CanvasHeight - start.Height, start.Y + dy));
            var target = new CanvasRect(tx, ty, start.Width, start.Height);
            if (!others.Any(o => o.Intersects(target))) return target;

            var xFirst = MoveAxisOrdered(others, start, dx, dy, horizontalFirst: true);
            var yFirst = MoveAxisOrdered(others, start, dx, dy, horizontalFirst: false);
            double dX = Math.Abs(xFirst.X - tx) + Math.Abs(xFirst.Y - ty), dY = Math.Abs(yFirst.X - tx) + Math.Abs(yFirst.Y - ty);
            return dX <= dY ? xFirst : yFirst;
        }

        private CanvasRect MoveAxisOrdered(List<CanvasRect> others, CanvasRect start, double dx, double dy, bool horizontalFirst)
        {
            var r = start;
            if (horizontalFirst) { r = MoveX(others, r, dx); r = MoveY(others, r, dy); }
            else { r = MoveY(others, r, dy); r = MoveX(others, r, dx); }
            return r;
        }

        private CanvasRect MoveX(List<CanvasRect> others, CanvasRect r, double dx)
        {
            double x = r.X, y = r.Y, w = r.Width, h = r.Height;
            // Against neighbors sharing the current vertical span.
            if (dx > 0)
            {
                double limit = CanvasWidth - (x + w);
                foreach (var o in others) if (o.X >= x + w - 1e-6 && o.Y < y + h && o.Bottom > y) limit = Math.Min(limit, o.X - (x + w));
                x += Math.Min(dx, limit);
            }
            else if (dx < 0)
            {
                double limit = -x;
                foreach (var o in others) if (o.Right <= x + 1e-6 && o.Y < y + h && o.Bottom > y) limit = Math.Max(limit, o.Right - x);
                x += Math.Max(dx, limit);
            }
            return new CanvasRect(x, y, w, h);
        }

        private CanvasRect MoveY(List<CanvasRect> others, CanvasRect r, double dy)
        {
            double x = r.X, y = r.Y, w = r.Width, h = r.Height;
            // Against neighbors sharing the current horizontal span.
            if (dy > 0)
            {
                double limit = CanvasHeight - (y + h);
                foreach (var o in others) if (o.Y >= y + h - 1e-6 && o.X < x + w && o.Right > x) limit = Math.Min(limit, o.Y - (y + h));
                y += Math.Min(dy, limit);
            }
            else if (dy < 0)
            {
                double limit = -y;
                foreach (var o in others) if (o.Bottom <= y + 1e-6 && o.X < x + w && o.Right > x) limit = Math.Max(limit, o.Bottom - y);
                y += Math.Max(dy, limit);
            }

            return new CanvasRect(x, y, w, h);
        }

        public Zone Create(CanvasRect rect)
        {
            if (rect.Width < MinWidth || rect.Height < MinHeight) return null;
            if (_zones.Any(z => z.Bounds.Intersects(rect))) return null;
            int n = 1;
            while (_zones.Any(z => z.Name == $"Zone {n}")) n++;
            var zone = new Zone { Name = $"Zone {n}", X = rect.X, Y = rect.Y, Width = rect.Width, Height = rect.Height, OutlineOpacity = 1 };
            _zones.Add(zone);
            Changed?.Invoke();
            return zone;
        }

        public static void SetBounds(Zone z, CanvasRect r) { z.X = r.X; z.Y = r.Y; z.Width = r.Width; z.Height = r.Height; }

        // ───────────────────────── Membership ─────────────────────────

        /// <summary>Recomputes which zone each item is in and hides members of collapsed zones.</summary>
        public void UpdateMembership(IEnumerable<CanvasItem> items)
        {
            foreach (var z in _zones) z.MemberCount = 0;
            foreach (var item in items)
            {
                if (item.Kind == CanvasItemKind.Note || item.Kind == CanvasItemKind.Launcher) { item.Zone = null; item.Hidden = false; continue; } // #70: notes sit over zones, never in them (Phase 37: launcher icons too)
                var zone = ZoneOf(item);
                item.Zone = zone;
                item.Hidden = zone != null && zone.Collapsed;
                if (zone != null) zone.MemberCount++;
            }
        }

        public Zone ZoneOf(CanvasItem item) => ZoneAt(item.X + item.Size / 2, item.Y + item.Size / 2);

        // ───────────────────────── Hover + animation ─────────────────────────

        /// <summary>Updates hover from a canvas point (null = pointer left the canvas). Returns true if a redraw is needed.</summary>
        public bool SetPointer(double? x, double? y)
        {
            Zone hover = null;
            bool onButton = false;
            if (x.HasValue && y.HasValue)
            {
                foreach (var z in _zones)
                {
                    var b = z.Bounds;
                    if (x >= b.X - HoverMargin && x < b.Right + HoverMargin && y >= b.Y - HoverMargin && y < b.Bottom + HoverMargin)
                    {
                        hover = z;
                        onButton = CollapseRect(z).Contains(x.Value, y.Value);
                        break;
                    }
                }
            }
            bool changed = hover != _hoverZone || onButton != _hoverCollapseButton;
            _hoverZone = hover;
            _hoverCollapseButton = onButton;
            return Wells.SetPointer(x, y) | changed; // wells' group outlines show on hover too (Phase 13)
        }

        public Zone HoverZone => _hoverZone;
        public bool HoverOnCollapseButton => _hoverCollapseButton;

        /// <summary>Steps the fades. Returns true while anything is still animating.</summary>
        public bool Animate(double dt)
        {
            bool animating = false;
            double k = 1 - Math.Exp(-Math.Max(0, dt) / FadeTau);
            foreach (var z in _zones)
            {
                double outlineTarget = EditMode ? 1
                    : z.OutlineMode == ZoneOutlineMode.Always ? 1
                    : z.OutlineMode == ZoneOutlineMode.Hover && z == _hoverZone ? 1 : 0;
                double buttonTarget = !EditMode && z == _hoverZone ? 1 : 0;

                if (z.OutlineOpacity < 0) z.OutlineOpacity = outlineTarget;
                animating |= Approach(ref z.OutlineOpacity, outlineTarget, k);
                animating |= Approach(ref z.CollapseButtonOpacity, buttonTarget, k);
            }
            return Wells.Animate(dt) | animating;
        }

        private static bool Approach(ref double value, double target, double k)
        {
            if (Math.Abs(value - target) < 0.01) { value = target; return false; }
            value += (target - value) * k;
            return true;
        }
    }
}
