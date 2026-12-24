using System;
using System.Collections.Generic;
using System.Linq;
using InfiniDesktop.Canvas;
using Xunit;

namespace InfiniDesktop.Tests
{
    public class CanvasSceneTests
    {
        private static readonly CanvasScene Scene = CanvasScene.CreatePlaceholderScene();
        private static readonly System.Collections.Generic.List<CanvasItem> AllItems = Scene.Items;

        [Fact]
        public void Query_matches_brute_force_for_random_viewports()
        {
            var rng = new Random(42);
            for (int i = 0; i < 500; i++)
            {
                double w = 200 + rng.NextDouble() * 3000, h = 200 + rng.NextDouble() * 2000;
                var view = new CanvasRect(rng.NextDouble() * (CanvasShape.LegacySide + 400) - 200,
                                          rng.NextDouble() * (CanvasShape.LegacySide + 400) - 200, w, h);
                var got = new List<CanvasItem>();
                Scene.Query(view, got);
                var expected = AllItems.Where(ic => ic.Bounds.Intersects(view)).ToList();

                Assert.Equal(expected.Count, got.Count);
                Assert.True(new HashSet<CanvasItem>(expected).SetEquals(got), $"mismatch for view #{i}");
            }
        }

        [Fact]
        public void Query_finds_labels_that_reach_left_across_a_cell_boundary()
        {
            // Regression: "below" labels start left of the icon square. A view ending just inside that label must find it.
            foreach (var ic in AllItems.Where(i => i.Placement == LabelPlacement.Below))
            {
                var view = new CanvasRect(ic.Bounds.X - 1000, ic.Bounds.Y, 1000.5, 10);
                var got = new List<CanvasItem>();
                Scene.Query(view, got);
                Assert.Contains(ic, got);
                Assert.NotNull(Scene.HitTest(ic.Bounds.X + 0.25, ic.Bounds.Y + ic.Bounds.Height - 1));
            }
        }

        [Fact]
        public void Query_touches_only_a_fraction_of_the_scene()
        {
            var view = new CanvasRect(9000, 9000, 1920, 1080);
            var got = new List<CanvasItem>();
            Scene.Query(view, got);
            Assert.InRange(got.Count, 1, AllItems.Count / 10);
        }

        [Fact]
        public void HitTest_finds_icon_square_and_label()
        {
            var icon = AllItems[0];
            double cx = icon.X + icon.Size / 2, cy = icon.Y + icon.Size / 2;
            var hit = Scene.HitTest(cx, cy);
            Assert.NotNull(hit); // may be a different, overlapping icon, but it must contain the point
            Assert.True(hit.Bounds.Contains(cx, cy));

            var labelHit = Scene.HitTest(icon.Bounds.Right - 1, icon.Bounds.Y + 1);
            Assert.NotNull(labelHit);
        }

        [Fact]
        public void HitTest_agrees_with_draw_order()
        {
            // The renderer draws in Query order, so whatever is drawn last at a point is what the user sees on top;
            // the hit test must pick that same icon, whatever size the viewport is.
            foreach (var ic in AllItems)
            {
                double x = ic.X + ic.Size / 2, y = ic.Y + ic.Size / 2;
                var drawn = new List<CanvasItem>();
                Scene.Query(new CanvasRect(x - 1500, y - 900, 3000, 1800), drawn);
                var visibleOnTop = drawn.Last(o => o.Bounds.Contains(x, y));
                Assert.Same(visibleOnTop, Scene.HitTest(x, y));
            }
        }

        [Fact]
        public void HitTest_returns_null_on_empty_space()
        {
            var rng = new Random(7);
            for (int i = 0; i < 1000; i++)
            {
                double x = rng.NextDouble() * CanvasShape.LegacySide, y = rng.NextDouble() * CanvasShape.LegacySide;
                bool any = AllItems.Any(ic => ic.Bounds.Contains(x, y));
                Assert.Equal(any, Scene.HitTest(x, y) != null);
            }
        }

        [Fact]
        public void All_icons_lie_inside_the_canvas()
        {
            foreach (var ic in AllItems)
            {
                Assert.InRange(ic.X, 0, CanvasShape.LegacySide);
                Assert.InRange(ic.Y, 0, CanvasShape.LegacySide);
            }
        }
    }
}
