using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using InfiniDesktop.Canvas;
using InfiniDesktop.Folder;
using InfiniDesktop.Input;
using Xunit;

namespace InfiniDesktop.Tests
{
    public class ZoneGeometryTests
    {
        // Two zones side by side with a gap: A = [1000,1400]x[1000,1300], B = [1600,2000]x[1000,1300].
        private static (ZoneSet set, Zone a, Zone b) TwoZones()
        {
            var set = new ZoneSet();
            var a = set.Create(new CanvasRect(1000, 1000, 400, 300));
            var b = set.Create(new CanvasRect(1600, 1000, 400, 300));
            return (set, a, b);
        }

        private static void AssertNoOverlaps(ZoneSet set)
        {
            foreach (var x in set.Zones)
                foreach (var y in set.Zones)
                    if (x != y) Assert.False(x.Bounds.Intersects(y.Bounds), $"{x.Name} overlaps {y.Name}");
        }

        [Fact]
        public void Create_rejects_overlap_and_tiny_rects()
        {
            var (set, _, _) = TwoZones();
            Assert.Null(set.Create(new CanvasRect(1300, 1100, 400, 100)));    // overlaps A and B
            Assert.Null(set.Create(new CanvasRect(3000, 3000, 20, 20)));      // smaller than the minimum
            Assert.Equal(2, set.Zones.Count);
        }

        [Fact]
        public void Resizing_right_edge_hard_stops_at_the_neighbor()
        {
            var (set, a, _) = TwoZones();
            var r = set.ConstrainResize(a, a.Bounds, ZoneEdges.Right, 5000, 0);
            Assert.Equal(1600, r.Right, 6); // stopped exactly at B's left edge, not pushed through
            Assert.Equal(a.Y, r.Y);
        }

        [Fact]
        public void Resizing_respects_minimum_size_when_shrinking()
        {
            var (set, a, _) = TwoZones();
            var r = set.ConstrainResize(a, a.Bounds, ZoneEdges.Right | ZoneEdges.Bottom, 0, 0);
            Assert.Equal(ZoneSet.MinWidth, r.Width, 6);
            Assert.Equal(ZoneSet.MinHeight, r.Height, 6);
        }

        [Fact]
        public void Diagonal_corner_resize_cannot_sneak_into_a_diagonal_neighbor()
        {
            var set = new ZoneSet();
            var a = set.Create(new CanvasRect(1000, 1000, 200, 200));
            set.Create(new CanvasRect(1300, 1300, 200, 200)); // diagonal, below-right
            var r = set.ConstrainResize(a, a.Bounds, ZoneEdges.Right | ZoneEdges.Bottom, 1600, 1600);
            ZoneSet.SetBounds(a, r);
            AssertNoOverlaps(set);
        }

        [Fact]
        public void Moving_stops_flush_against_the_neighbor()
        {
            var (set, a, _) = TwoZones();
            var r = set.ConstrainMove(a, a.Bounds, 900, 0);
            Assert.Equal(1600 - 400, r.X, 6); // touching B, not overlapping
            ZoneSet.SetBounds(a, r);
            AssertNoOverlaps(set);
        }

        [Fact]
        public void Moving_clamps_to_canvas_edges()
        {
            var (set, a, _) = TwoZones();
            var r = set.ConstrainMove(a, a.Bounds, -1e6, -1e6);
            Assert.Equal(0, r.X);
            Assert.Equal(0, r.Y);
        }

        [Fact]
        public void Moving_around_a_neighbor_is_allowed()
        {
            var (set, a, _) = TwoZones();
            // Diagonal move that clears B vertically: should land where asked.
            var r = set.ConstrainMove(a, a.Bounds, 800, 500);
            Assert.Equal(1800, r.X, 6);
            Assert.Equal(1500, r.Y, 6);
            ZoneSet.SetBounds(a, r);
            AssertNoOverlaps(set);
        }

        [Fact]
        public void Randomized_moves_and_resizes_never_overlap()
        {
            var rng = new Random(3);
            var set = new ZoneSet();
            for (int i = 0; i < 12; i++)
                set.Create(new CanvasRect(rng.Next(0, 15000), rng.Next(0, 15000), rng.Next(100, 1500), rng.Next(70, 1500)));
            AssertNoOverlaps(set);
            for (int step = 0; step < 2000; step++)
            {
                var z = set.Zones[rng.Next(set.Zones.Count)];
                if (rng.Next(2) == 0)
                    ZoneSet.SetBounds(z, set.ConstrainMove(z, z.Bounds, rng.Next(-3000, 3000), rng.Next(-3000, 3000)));
                else
                {
                    var edges = (ZoneEdges)rng.Next(1, 16);
                    if ((edges & ZoneEdges.Left) != 0 && (edges & ZoneEdges.Right) != 0) edges &= ~ZoneEdges.Left;
                    if ((edges & ZoneEdges.Top) != 0 && (edges & ZoneEdges.Bottom) != 0) edges &= ~ZoneEdges.Top;
                    ZoneSet.SetBounds(z, set.ConstrainResize(z, z.Bounds, edges, rng.Next(-1000, 21000), rng.Next(-1000, 21000)));
                }
                AssertNoOverlaps(set);
                Assert.True(z.Width >= ZoneSet.MinWidth - 1e-6 && z.Height >= ZoneSet.MinHeight - 1e-6);
            }
        }

        [Fact]
        public void Create_constraint_stops_at_neighbors_in_every_direction()
        {
            var (set, _, _) = TwoZones();
            // Start in the gap between A and B and drag far right: must stop at B.
            var r = set.ConstrainCreate(1450, 1100, 9000, 1200);
            Assert.Equal(1600, r.Right, 6);
            // Drag far left: must stop at A.
            r = set.ConstrainCreate(1550, 1100, 0, 1200);
            Assert.Equal(1400, r.X, 6);
        }

        [Fact]
        public void Grid_points_stay_inside_the_zone()
        {
            var z = new Zone { X = 1000, Y = 1000, Width = 500, Height = 200, Layout = ZoneLayout.Grid, GridWidth = 180, GridHeight = 32 };
            var gp = z.NearestGridPoint(1205, 1049, 16).Value;
            Assert.Equal(1000 + Zone.GridPadding + 180, gp.x, 6);
            Assert.Equal(1000 + Zone.GridPadding + 32, gp.y, 6);
            var far = z.NearestGridPoint(9999, 9999, 16).Value; // clamped to the last cell that still fits
            Assert.True(far.x + 16 <= z.X + z.Width && far.y + 16 <= z.Y + z.Height);
            Assert.Null(new Zone { Width = 500, Height = 200 }.NearestGridPoint(0, 0, 16)); // free layout: no grid
        }
    }

    public class ZoneMembershipTests
    {
        [Fact]
        public void Membership_is_positional_and_collapse_hides_members()
        {
            var scene = new CanvasScene();
            var inside = new CanvasItem(); scene.Add(inside, 1100, 1100, 16, "in");
            var outside = new CanvasItem(); scene.Add(outside, 3000, 3000, 16, "out");
            var set = new ZoneSet();
            var z = set.Create(new CanvasRect(1000, 1000, 400, 300));

            set.UpdateMembership(scene.Items);
            Assert.Same(z, inside.Zone);
            Assert.Null(outside.Zone);
            Assert.Equal(1, z.MemberCount);

            z.Collapsed = true;
            set.UpdateMembership(scene.Items);
            Assert.True(inside.Hidden);
            Assert.Null(scene.HitTest(1108, 1108));          // hidden members aren't clickable
            Assert.NotNull(scene.HitTest(3008, 3008));
            Assert.Equal(ZonePart.Bundle, set.HitTest(1020, 1020).Part); // the bundle stands in for them
        }
    }

    public class MagneticSnapTests
    {
        private static MagneticSnap NewSnap() => new MagneticSnap
        {
            CaptureRadius = 10,
            ReleaseDistance = 24,
            NearestGridPoint = (x, y) => (Math.Round(x / 100) * 100, Math.Round(y / 100) * 100), // grid every 100 units
        };

        [Fact]
        public void Tracks_pointer_exactly_far_from_grid_points()
        {
            var s = NewSnap();
            s.Reset(50, 50);
            s.SetTarget(140, 150, 0.016);
            Assert.Equal(MagneticSnap.State.Free, s.Current);
            Assert.Equal(140, s.X); Assert.Equal(150, s.Y);
        }

        [Fact]
        public void Captures_within_radius_and_holds_until_release_distance()
        {
            var s = NewSnap();
            s.Reset(50, 50);
            s.SetTarget(195, 205, 0.016);            // within 10 of (200,200)
            Assert.Equal(MagneticSnap.State.Magnetized, s.Current);
            Assert.Equal(200, s.X); Assert.Equal(200, s.Y);

            s.SetTarget(218, 205, 0.016);            // 18.7 away: past capture, inside release → still locked
            Assert.Equal(MagneticSnap.State.Magnetized, s.Current);
            Assert.Equal(200, s.X);

            s.SetTarget(230, 200, 0.016);            // 30 away: released, starts catching up (not a jump)
            Assert.Equal(MagneticSnap.State.CatchingUp, s.Current);
            Assert.True(s.X > 200 && s.X < 230);
        }

        [Fact]
        public void Catch_up_eases_over_time_and_returns_to_free()
        {
            var s = NewSnap();
            s.Reset(50, 50);
            s.SetTarget(200, 200, 0.016);
            s.SetTarget(240, 200, 0.001);
            Assert.Equal(MagneticSnap.State.CatchingUp, s.Current);
            for (int i = 0; i < 100 && s.IsAnimating; i++) s.Step(1.0 / 60);
            Assert.Equal(MagneticSnap.State.Free, s.Current);
            Assert.Equal(240, s.X);
        }

        [Fact]
        public void No_grid_means_no_snapping()
        {
            var s = new MagneticSnap { NearestGridPoint = (x, y) => null };
            s.Reset(0, 0);
            s.SetTarget(200, 200, 0.016);
            Assert.Equal(MagneticSnap.State.Free, s.Current);
            Assert.Equal(200, s.X);
        }
    }

    public class ZoneInteractionTests
    {
        private readonly CanvasScene _scene = new CanvasScene();
        private readonly KineticCamera _camera = new KineticCamera();
        private readonly ZoneSet _zones = new ZoneSet();
        private readonly CanvasInteraction _ix;
        private int _zonesChanged;
        private double _t = 1000;

        public ZoneInteractionTests()
        {
            _camera.SetViewport(4000, 4000);
            _ix = new CanvasInteraction(_scene, _camera, _zones) { ScreenToCanvas = (x, y) => (x, y), DpiScale = () => 1f };
            _ix.ZonesChanged += () => { _zonesChanged++; _zones.UpdateMembership(_scene.Items); };
            _ix.ItemsMoved += _ => _zones.UpdateMembership(_scene.Items);
        }

        private void Drag(int x0, int y0, int x1, int y1, InputModifiers mods = InputModifiers.None)
        {
            _ix.Down(x0, y0, mods, _t += 1);
            for (int i = 1; i <= 10; i++) _ix.Move(x0 + (x1 - x0) * i / 10, y0 + (y1 - y0) * i / 10, _t += 0.016);
            _ix.Up(x1, y1, _t += 0.016);
        }

        private void Click(int x, int y) { _ix.Down(x, y, InputModifiers.None, _t += 1); _ix.Up(x, y, _t += 0.01); }

        [Fact]
        public void Edit_mode_drag_on_blank_creates_a_zone()
        {
            _zones.EditMode = true;
            Drag(100, 100, 600, 400);
            var z = Assert.Single(_zones.Zones);
            Assert.Equal(100, z.X); Assert.Equal(500, z.Width);
            Assert.Equal(1, _zonesChanged);
        }

        [Fact]
        public void Outside_edit_mode_the_same_drag_pans_instead()
        {
            _camera.CenterOn(10000, 10000);
            Drag(100, 100, 600, 400);
            Assert.Empty(_zones.Zones);
        }

        [Fact]
        public void Moving_a_zone_carries_its_members()
        {
            var z = _zones.Create(new CanvasRect(100, 100, 400, 300));
            var item = new CanvasItem(); _scene.Add(item, 150, 150, 16, "m");
            _zones.UpdateMembership(_scene.Items);
            _zones.EditMode = true;
            Drag(300, 300, 800, 900);
            Assert.Equal(600, z.X); Assert.Equal(700, z.Y);
            Assert.Equal(650, item.X); Assert.Equal(750, item.Y);
        }

        [Fact]
        public void Edge_drag_resizes()
        {
            var z = _zones.Create(new CanvasRect(100, 100, 400, 300));
            _zones.EditMode = true;
            Drag(500, 250, 700, 250); // grab the right edge
            Assert.Equal(600, z.Width, 6);
            Assert.Equal(100, z.X);
        }

        [Fact]
        public void Chips_cycle_settings_and_x_deletes()
        {
            var z = _zones.Create(new CanvasRect(100, 100, 600, 300));
            _zones.EditMode = true;
            var layout = ZoneSet.ChipRect(z, 0);
            Click((int)(layout.X + 5), (int)(layout.Y + 5));
            Assert.Equal(ZoneLayout.Grid, z.Layout);
            var outline = ZoneSet.ChipRect(z, 1);
            Click((int)(outline.X + 5), (int)(outline.Y + 5));
            Assert.Equal(ZoneOutlineMode.Hover, z.OutlineMode);
            var del = ZoneSet.DeleteRect(z);
            Click((int)(del.X + 5), (int)(del.Y + 5));
            Assert.Empty(_zones.Zones);
        }

        [Fact]
        public void Collapse_button_then_bundle_click_round_trips()
        {
            var z = _zones.Create(new CanvasRect(100, 100, 400, 300));
            var item = new CanvasItem(); _scene.Add(item, 200, 200, 16, "m");
            _zones.UpdateMembership(_scene.Items);
            _zones.SetPointer(300, 200); // hovering the zone reveals the collapse button
            var btn = ZoneSet.CollapseRect(z);
            Click((int)(btn.X + 5), (int)(btn.Y + 5));
            Assert.True(z.Collapsed);
            Assert.True(item.Hidden);

            var bundle = ZoneSet.BundleRect(z);
            Click((int)(bundle.X + 5), (int)(bundle.Y + 5));
            Assert.False(z.Collapsed);
            Assert.False(item.Hidden);
        }

        [Fact]
        public void Dropping_into_a_grid_zone_lands_on_a_grid_point()
        {
            var z = _zones.Create(new CanvasRect(1000, 1000, 800, 400));
            z.Layout = ZoneLayout.Grid; z.GridWidth = 180; z.GridHeight = 32;
            var item = new CanvasItem(); _scene.Add(item, 300, 300, 16, "m");
            Drag(308, 308, 1240, 1160); // drop somewhere inside, off-grid
            var gp = z.NearestGridPoint(item.X, item.Y, 16).Value;
            Assert.Equal(gp.x, item.X, 6);
            Assert.Equal(gp.y, item.Y, 6);
            Assert.Same(z, item.Zone);
        }
    }

    public sealed class ZonePersistenceTests : IDisposable
    {
        private readonly string _dir = Path.Combine(Path.GetTempPath(), "InfiniDesktopTests", Guid.NewGuid().ToString("N"));
        public ZonePersistenceTests() => Directory.CreateDirectory(_dir);
        public void Dispose()
        {
            try
            {
                foreach (var f in Directory.EnumerateFiles(_dir)) File.SetAttributes(f, FileAttributes.Normal);
                Directory.Delete(_dir, true);
            }
            catch { }
        }

        [Fact]
        public void Zones_round_trip_through_the_layout_file()
        {
            var zone = new Zone
            {
                Name = "Work", X = 10, Y = 20, Width = 300, Height = 200, Layout = ZoneLayout.Grid, GridWidth = 128, GridHeight = 96,
                OutlineMode = ZoneOutlineMode.Hover, OutlineStyle = ZoneOutlineStyle.Border, Collapsed = true,
            };
            var layout = new FolderLayout { Zones = new List<ZoneRecord> { ZoneRecord.From(zone) } };
            FolderLayoutStore.Save(_dir, layout);
            var back = FolderLayoutStore.Load(_dir).Zones.Single().ToZone();
            Assert.Equal(zone.Id, back.Id);
            Assert.Equal("Work", back.Name);
            Assert.Equal(ZoneLayout.Grid, back.Layout);
            Assert.Equal(128, back.GridWidth);
            Assert.Equal(ZoneOutlineMode.Hover, back.OutlineMode);
            Assert.Equal(ZoneOutlineStyle.Border, back.OutlineStyle);
            Assert.True(back.Collapsed);
            Assert.Contains("\"Layout\": \"Grid\"", File.ReadAllText(FolderLayoutStore.PathFor(_dir))); // human-readable enums
        }
    }
}
