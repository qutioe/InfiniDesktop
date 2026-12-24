using System.Linq;
using InfiniDesktop.Canvas;
using InfiniDesktop.Rendering;
using Xunit;

namespace InfiniDesktop.Tests
{
    /// <summary>Backlog #3/#4/#38: the open canvas's icon grid and icon sizes.</summary>
    public class IconGridTests
    {
        [Fact]
        public void Small_icons_sit_in_wide_short_slots_and_big_ones_in_tall_slots()
        {
            var small = IconGrid.Pitch(16);
            var large = IconGrid.Pitch(48);
            Assert.True(small.w > small.h);
            Assert.True(large.h > 48 + CanvasScene.LabelHeightBelow);
            Assert.True(IconGrid.Pitch(256).w >= 256);
        }

        [Fact]
        public void Nearest_rounds_to_the_closest_grid_point()
        {
            var (w, h) = IconGrid.Pitch(16);
            var (x, y) = IconGrid.Nearest(IconGrid.Origin + w * 3 + w * 0.4, IconGrid.Origin + h * 5 - h * 0.4, 16);
            Assert.Equal(IconGrid.Origin + w * 3, x, 6);
            Assert.Equal(IconGrid.Origin + h * 5, y, 6);
        }

        [Fact]
        public void Around_starts_at_the_nearest_point_and_widens_without_repeats()
        {
            var points = IconGrid.Around(1000, 1000, 16, maxRing: 2).ToList();
            Assert.Equal(IconGrid.Nearest(1000, 1000, 16), points[0]);
            Assert.Equal(25, points.Count);                 // 1 + 8 + 16
            Assert.Equal(points.Count, points.Distinct().Count());
        }

        [Fact]
        public void A_new_icon_size_moves_the_label_below_from_48_up()
        {
            var scene = new CanvasScene();
            var item = new CanvasItem { Kind = CanvasItemKind.File, Name = "a.txt" };
            scene.Add(item, 100, 100, 16, "a.txt");
            Assert.Equal(LabelPlacement.Right, item.Placement);
            scene.SetIconSize(item, 96);
            Assert.Equal(96, item.Size);
            Assert.Equal(LabelPlacement.Below, item.Placement);
            Assert.Equal(item, scene.HitTest(100 + 48, 100 + 48)); // the bigger square is hit-testable
            Assert.Equal(0, item.RequestedIconPixels);              // a new icon image will be fetched
        }

        /// <summary>0.5.1: an icon with its own picture kept its raw file name ("Budget.xlsx") when that picture was already loaded.</summary>
        [Fact]
        public void An_item_with_its_own_picture_asks_for_its_shell_name_once()
        {
            var item = new CanvasItem { Kind = CanvasItemKind.File, Name = "Budget.xlsx", CustomIcon = "a.png" };
            Assert.True(CanvasRenderer.NeedsShellName(item));
            item.RequestedIconPixels = 32;                          // asked
            Assert.False(CanvasRenderer.NeedsShellName(item));
            item.IconIndex = 7; item.RequestedIconPixels = 0;       // answered; a new size doesn't change the name
            Assert.False(CanvasRenderer.NeedsShellName(item));
            item.IconIndex = -1;                                    // renamed
            Assert.True(CanvasRenderer.NeedsShellName(item));
            item.Missing = true;
            Assert.False(CanvasRenderer.NeedsShellName(item));
            Assert.False(CanvasRenderer.NeedsShellName(new CanvasItem { Kind = CanvasItemKind.Plugin }));
        }
    }
}
