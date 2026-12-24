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
    /// <summary>Phase 13: desktop wells.</summary>
    public class WellTests
    {
        private static readonly string Folder = Path.GetTempPath();

        private static (WellSet set, WellGroup g) Computer()
        {
            var set = new WellSet();
            var g = set.NewGroup(1000, 1000, Folder, "Computer");
            set.Add(g, Folder, "Software", 1, 1);
            set.Add(g, Folder, "Hardware", 1, 2);
            return (set, g);
        }

        [Fact]
        public void A_group_is_an_indented_list_whose_area_fits_its_wells()
        {
            var (set, g) = Computer();
            var b = g.Bounds;
            Assert.Equal(1000, b.X);
            Assert.Equal(2 * WellSet.Margin + 2 * WellSet.RowHeight + WellSet.WellHeight, b.Height, 6);
            Assert.Equal(2 * WellSet.Margin + WellSet.IndentStep + g.WellWidth, b.Width, 6);
            var software = WellSet.CellRect(g, 1, 1);
            Assert.Equal(1000 + WellSet.Margin + WellSet.IndentStep, software.X, 6); // indented one step
            Assert.Equal(g.WellWidth, software.Width, 6);                         // every well as wide as the longest label
        }

        [Fact]
        public void A_press_finds_the_well_or_the_space_between_wells()
        {
            var (set, g) = Computer();
            var r = WellSet.CellRect(g, 1, 2);
            Assert.Equal("Hardware", set.HitTest(r.X + 5, r.Y + 5).well.Label);
            var (group, well) = set.HitTest(g.X + 3, g.Y + 3); // the margin: the group itself
            Assert.Same(g, group);
            Assert.Null(well);
            Assert.Null(set.HitTest(g.X - 50, g.Y).group);
        }

        [Fact]
        public void Dropping_a_well_on_another_swaps_them_and_moving_the_group_moves_every_well()
        {
            var (set, g) = Computer();
            var software = g.Wells.Single(w => w.Label == "Software");
            set.Place(g, software, 1, 2); // onto Hardware
            Assert.Equal(2, software.Row);
            Assert.Equal(1, g.Wells.Single(w => w.Label == "Hardware").Row);

            set.MoveGroup(g, 2000, 3000);
            Assert.Equal(2000 + WellSet.Margin + WellSet.IndentStep, WellSet.CellRect(g, software.Col, software.Row).X, 6);
        }

        [Fact]
        public void A_row_holds_one_well_whatever_the_indents()
        {
            var (set, g) = Computer();
            var computer = g.Wells.Single(w => w.Label == "Computer");
            var target = WellSet.CellRect(g, 3, 2);
            set.Place(g, computer, 3, 2); // onto Hardware's row, at another indent: they swap rows (Hardware keeps its indent)
            Assert.Equal(new[] { "Hardware", "Software", "Computer" }, g.Wells.OrderBy(w => w.Row).Select(w => w.Label));
            Assert.Equal(g.Wells.Count, g.Wells.Select(w => w.Row).Distinct().Count()); // never two on a row
            // Nobody is at indent 0 any more, so the cells shift and the group's origin moves: on screen it's where it was dropped.
            var now = WellSet.CellRect(g, computer.Col, computer.Row);
            Assert.Equal(target.X, now.X, 6);
            Assert.Equal(target.Y, now.Y, 6);
        }

        [Fact]
        public void A_corrupt_file_is_clamped_before_duplicates_are_dropped()
        {
            var rec = new WellGroupRecord
            {
                X = double.NaN,
                Wells = new List<WellRecord>
                {
                    new WellRecord { Folder = Folder, Label = "a", Col = -1, Row = 0 },
                    new WellRecord { Folder = Folder, Label = "b", Col = 0, Row = 0 },   // the same row after clamping
                    new WellRecord { Folder = Folder, Label = "c", Col = 999, Row = 3 },
                },
            };
            var g = rec.ToGroup();
            Assert.Equal(0, g.X);
            Assert.Equal(new[] { "a", "c" }, g.Wells.Select(w => w.Label));
            Assert.Equal(WellSet.MaxCol, g.Wells[1].Col);
        }

        [Fact]
        public void Emptying_the_top_row_shifts_the_cells_without_moving_anything_on_screen()
        {
            var (set, g) = Computer();
            var hardwareBefore = WellSet.CellRect(g, 1, 2);
            set.Remove(g, g.Wells.Single(w => w.Label == "Computer"));
            var hardware = g.Wells.Single(w => w.Label == "Hardware");
            Assert.Equal(0, g.Wells.Min(w => w.Row));
            Assert.Equal(0, g.Wells.Min(w => w.Col));
            var after = WellSet.CellRect(g, hardware.Col, hardware.Row);
            Assert.Equal(hardwareBefore.X, after.X, 6);
            Assert.Equal(hardwareBefore.Y, after.Y, 6);
        }

        [Fact]
        public void New_well_below_inserts_into_the_list()
        {
            var (set, g) = Computer();
            set.Insert(g, Folder, "Networking", 1, 2); // between Software and Hardware
            Assert.Equal(new[] { "Computer", "Software", "Networking", "Hardware" }, g.Wells.OrderBy(w => w.Row).Select(w => w.Label));
        }

        [Fact]
        public void Removing_the_last_well_removes_its_group_and_the_folder_is_never_touched()
        {
            var set = new WellSet();
            var g = set.NewGroup(0, 0, Folder, null);
            set.Remove(g, g.Wells[0]);
            Assert.Empty(set.Groups);
            Assert.True(Directory.Exists(Folder));
        }

        [Fact]
        public void A_well_whose_folder_is_gone_is_marked_missing()
        {
            var set = new WellSet();
            var g = set.NewGroup(0, 0, Path.Combine(Folder, "no-such-folder-" + Guid.NewGuid()), "Gone");
            Assert.True(g.Wells[0].Missing);
        }

        [Fact]
        public void Wells_are_saved_with_the_desktop()
        {
            var (set, g) = Computer();
            var back = WellGroupRecord.From(g).ToGroup();
            Assert.Equal(g.X, back.X);
            Assert.Equal(new[] { ("Computer", 0, 0), ("Software", 1, 1), ("Hardware", 1, 2) },
                         back.Wells.Select(w => (w.Label, w.Col, w.Row)));
            Assert.All(back.Wells, w => Assert.Equal(Folder, w.Folder));
        }

        [Fact]
        public void Dragging_icons_onto_a_well_hands_their_files_over_and_puts_the_icons_back()
        {
            var scene = new CanvasScene();
            var camera = new KineticCamera();
            camera.SetViewport(3000, 3000);
            var zones = new ZoneSet();
            var g = zones.Wells.NewGroup(500, 500, Folder, "Sort");
            var ix = new CanvasInteraction(scene, camera, zones) { ScreenToCanvas = (x, y) => (x, y), DpiScale = () => 1f };
            var item = new CanvasItem { Kind = CanvasItemKind.File, Path = @"C:\x\a.txt" };
            scene.Add(item, 100, 100, 16, "a.txt");
            (IReadOnlyList<CanvasItem> items, Well well, bool copy)? dropped = null;
            ix.DroppedOnWell += (items, well, copy) => dropped = (items, well, copy);

            var target = WellSet.CellRect(g, 0, 0);
            double t = 100;
            ix.Down(108, 108, InputModifiers.None, t);
            ix.Move(200, 200, t += 0.05);
            ix.Move((int)target.X + 30, (int)target.Y + 10, t += 0.05);
            Assert.Same(g.Wells[0], zones.Wells.DropTarget);
            ix.Up((int)target.X + 30, (int)target.Y + 10, t += 0.05);

            Assert.NotNull(dropped);
            Assert.Same(g.Wells[0], dropped.Value.well);
            Assert.False(dropped.Value.copy);
            Assert.Equal(100, item.X); // back where it was; the file move happens in Windows
            Assert.Null(zones.Wells.DropTarget);
        }

        [Fact]
        public void A_well_dragged_lands_on_a_cell_and_the_space_between_wells_moves_the_group()
        {
            var scene = new CanvasScene();
            var camera = new KineticCamera();
            camera.SetViewport(3000, 3000);
            var zones = new ZoneSet();
            var g = zones.Wells.NewGroup(500, 500, Folder, "Computer");
            zones.Wells.Add(g, Folder, "Software", 0, 1);
            var software = g.Wells[1];
            var ix = new CanvasInteraction(scene, camera, zones) { ScreenToCanvas = (x, y) => (x, y), DpiScale = () => 1f };
            double t = 100;

            var r = WellSet.CellRect(g, 0, 1);
            ix.Down((int)r.X + 30, (int)r.Y + 10, InputModifiers.None, t);
            ix.Move((int)r.X + 52, (int)r.Y + 12, t += 0.05); // one indent step right
            ix.Up((int)r.X + 52, (int)r.Y + 12, t += 0.05);
            Assert.Equal((1, 1), (software.Col, software.Row));

            ix.Down(503, 503, InputModifiers.None, t += 1); // the margin (the group is at 500, 500)
            ix.Move(603, 553, t += 0.05);
            ix.Up(603, 553, t += 0.05);
            Assert.Equal(600, g.X, 6);
            Assert.Equal(550, g.Y, 6);
            Assert.Equal(0, camera.X); // it didn't pan
        }
    }
}
