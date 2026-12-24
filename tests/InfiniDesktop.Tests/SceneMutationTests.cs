using System.Collections.Generic;
using InfiniDesktop.Canvas;
using Xunit;

namespace InfiniDesktop.Tests
{
    public class SceneMutationTests
    {
        private static CanvasItem Add(CanvasScene s, double x, double y, string label = "item")
        {
            var item = new CanvasItem { Kind = CanvasItemKind.File };
            s.Add(item, x, y, CanvasScene.SmallIconSize, label);
            return item;
        }

        private static List<CanvasItem> Query(CanvasScene s, double x, double y, double w, double h)
        {
            var list = new List<CanvasItem>();
            s.Query(new CanvasRect(x, y, w, h), list);
            return list;
        }

        [Fact]
        public void MoveTo_rebuckets_so_queries_follow_the_item()
        {
            var s = new CanvasScene();
            var item = Add(s, 1000, 1000);
            s.MoveTo(item, 15000, 12000);
            Assert.Empty(Query(s, 900, 900, 400, 400));
            Assert.Contains(item, Query(s, 14900, 11900, 400, 400));
            Assert.Same(item, s.HitTest(15008, 12008));
            Assert.Null(s.HitTest(1008, 1008));
        }

        [Fact]
        public void Another_scenes_item_is_never_indexed_here()
        {
            // An icon result for a portal's item used to relabel it through the main scene, which bucketed it there:
            // a ghost, hit-testable item on the main desktop.
            var main = new CanvasScene();
            var portal = new CanvasScene();
            var item = Add(portal, 3000, 3000);
            main.SetLabel(item, "renamed");
            main.MoveTo(item, 100, 100);
            main.Remove(item);
            Assert.Null(main.HitTest(3008, 3008));
            Assert.Null(main.HitTest(108, 108));
            Assert.Equal("item", item.Label);
            Assert.Same(item, portal.HitTest(3008, 3008));
        }

        [Fact]
        public void Removed_items_are_gone_and_MoveTo_does_not_resurrect_them()
        {
            var s = new CanvasScene();
            var item = Add(s, 500, 500);
            s.Remove(item);
            s.MoveTo(item, 600, 600); // e.g. a drag in progress when the file was deleted
            Assert.Equal(0, s.Count);
            Assert.Null(s.HitTest(608, 608));
        }

        [Fact]
        public void BringToFront_wins_hit_tests_and_draws_last()
        {
            var s = new CanvasScene();
            var a = Add(s, 100, 100);
            var b = Add(s, 100, 100);
            Assert.Same(b, s.HitTest(108, 108));
            s.BringToFront(a);
            Assert.Same(a, s.HitTest(108, 108));
            var drawn = Query(s, 0, 0, 500, 500);
            Assert.Same(a, drawn[drawn.Count - 1]);
        }

        [Fact]
        public void Label_measurement_sets_the_hit_area()
        {
            var s = new CanvasScene { MeasureLabel = (text, placement) => text.Length * 7 };
            var item = Add(s, 1000, 1000, "abc"); // 21 units of text
            double labelStart = 1000 + CanvasScene.SmallIconSize + CanvasScene.LabelGap;
            Assert.NotNull(s.HitTest(labelStart + 20, 1005));
            Assert.Null(s.HitTest(labelStart + 40, 1005)); // past the text: blank canvas, so a press there pans

            s.SetLabel(item, "a much longer label");
            Assert.NotNull(s.HitTest(labelStart + 40, 1005));
        }

        [Fact]
        public void Items_are_clamped_inside_the_canvas()
        {
            var s = new CanvasScene();
            var item = Add(s, -500, 1e9);
            Assert.True(item.X >= 0);
            Assert.True(item.Y <= CanvasShape.LegacySide);
        }
    }
}
