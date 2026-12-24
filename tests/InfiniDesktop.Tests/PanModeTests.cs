using System;
using System.IO;
using System.Runtime.Serialization.Json;
using System.Text;
using InfiniDesktop.Canvas;
using InfiniDesktop.Folder;
using Xunit;

namespace InfiniDesktop.Tests
{
    /// <summary>Phase 11: per-desktop pan modes (design doc §2).</summary>
    public class PanModeTests
    {
        private static KineticCamera Camera(PanAxis axis, double page = 0)
        {
            var cam = new KineticCamera();
            cam.SetViewport(1000, 800);
            cam.MoveTo(10000, 10000);
            cam.Policy = new PanPolicy { Axis = axis, PageFraction = page, OriginX = 10000, OriginY = 10000 };
            return cam;
        }

        private static void Drag(KineticCamera cam, double dx, double dy, double seconds, double releaseDelay = 0.008)
        {
            double t = 100;
            cam.BeginDrag(t);
            const double dt = 1.0 / 120;
            int steps = Math.Max(1, (int)(seconds / dt));
            for (int i = 0; i < steps; i++) { t += dt; cam.DragBy(dx / steps, dy / steps, t); }
            cam.EndDrag(t + releaseDelay);
        }

        private static void RunToRest(KineticCamera cam)
        {
            for (int i = 0; i < 10000 && cam.IsCoasting; i++) cam.Step(1.0 / 60);
        }

        [Fact]
        public void An_axis_lock_ignores_movement_across_it()
        {
            var cam = Camera(PanAxis.Horizontal);
            Drag(cam, -300, -200, 0.3, releaseDelay: 1); // slow, no fling
            Assert.Equal(10300, cam.X, 6);
            Assert.Equal(10000, cam.Y, 6);

            cam = Camera(PanAxis.Vertical);
            Drag(cam, -300, -200, 0.3, releaseDelay: 1);
            Assert.Equal(10000, cam.X, 6);
            Assert.Equal(10200, cam.Y, 6);
        }

        [Fact]
        public void A_slow_release_settles_on_the_nearest_page_with_a_slight_overshoot()
        {
            var cam = Camera(PanAxis.Horizontal, page: 0.5); // pages of 500
            Drag(cam, -320, 0, 0.6, releaseDelay: 1);    // 320 along: nearer page 1 (500) than page 0
            double furthest = cam.X;
            while (cam.IsCoasting) { cam.Step(1.0 / 60); furthest = Math.Max(furthest, cam.X); }
            Assert.Equal(10500, cam.X, 6);
            Assert.True(furthest > 10500, "overshoots a little before settling");
            Assert.True(furthest < 10500 + 0.05 * 180, "…but only a little");
        }

        [Fact]
        public void A_quick_flick_turns_a_page_and_a_fast_one_skips_several()
        {
            var cam = Camera(PanAxis.Horizontal, page: 0.5);
            Drag(cam, -60, 0, 0.1);                       // short but quick
            RunToRest(cam);
            Assert.Equal(10500, cam.X, 6);

            cam = Camera(PanAxis.Horizontal, page: 0.5);
            Drag(cam, -1200, 0, 0.1);                     // 12,000 units/s
            RunToRest(cam);
            Assert.True(cam.X >= 10000 + 3 * 500, $"skipped pages (at {cam.X})");
            Assert.Equal(0, (cam.X - 10000) % 500, 6);
        }

        [Fact]
        public void Keys_turn_pages_and_jumps_land_on_the_nearest_page()
        {
            var cam = Camera(PanAxis.Vertical, page: 1); // pages of 800 (the view's height)
            Assert.True(cam.Page(false, +1));
            Assert.True(cam.Page(false, +1));                   // quick presses add up
            RunToRest(cam);
            Assert.Equal(11600, cam.Y, 6);

            cam.AnimateTo(5123, 13100);                  // a jump: x stays free, y lands on a page
            RunToRest(cam);
            Assert.Equal(5123, cam.X, 6);
            Assert.Equal(13200, cam.Y, 6);              // 13,100 is nearest page 4 (10,000 + 4 × 800)

            Assert.False(Camera(PanAxis.Vertical).Page(false, 1)); // not paged: keys do nothing
        }

        [Fact]
        public void Pages_in_both_directions_move_freely_and_settle_on_a_page_each_way()
        {
            var cam = Camera(PanAxis.Both, page: 0.5);    // pages of 500 across, 400 down
            Assert.Equal(5, cam.Policy.ModeIndex);
            Drag(cam, -320, -260, 0.6, releaseDelay: 1);  // diagonal, slow: nearer page 1 both ways
            RunToRest(cam);
            Assert.Equal(10500, cam.X, 6);
            Assert.Equal(10400, cam.Y, 6);

            Assert.True(cam.Page(true, -1));             // arrows page each way
            Assert.True(cam.Page(false, +1));
            RunToRest(cam);
            Assert.Equal(10000, cam.X, 6);
            Assert.Equal(10800, cam.Y, 6);

            cam.AnimateTo(11130, 11130);                 // jumps land on a page in both directions
            RunToRest(cam);
            Assert.Equal(11000, cam.X, 6);
            Assert.Equal(11200, cam.Y, 6);
        }

        [Fact]
        public void The_canvas_edges_count_as_page_stops()
        {
            // Pages of 960 from 1400: …, −520, 440, 1400 … The left edge (0) is where the camera stops before −520.
            var cam = new KineticCamera();
            cam.SetViewport(1920, 1080);
            cam.MoveTo(0, 5000);
            cam.Policy = new PanPolicy { Axis = PanAxis.Horizontal, PageFraction = 0.5, OriginX = 1400, OriginY = 5000 };

            Assert.True(cam.Page(true, -1));       // already at the edge: nowhere to go
            RunToRest(cam);
            Assert.Equal(0, cam.X, 6);

            cam.Page(true, +1);                    // the next page, not one beyond it
            RunToRest(cam);
            Assert.Equal(440, cam.X, 6);

            cam.Page(true, -1);                    // back to the edge
            RunToRest(cam);
            Assert.Equal(0, cam.X, 6);

            cam.AnimateTo(100, 5000);        // nearer the edge than page 440
            RunToRest(cam);
            Assert.Equal(0, cam.X, 6);

            cam.MoveTo(300, 5000);
            cam.SnapToPageNow();             // nearer 440 than the edge
            Assert.Equal(440, cam.X, 6);
        }

        [Fact]
        public void The_pan_mode_is_saved_with_the_desktop_and_free_writes_nothing()
        {
            var layout = new FolderLayout { PanAxis = "Horizontal", PageFraction = 0.5, PageOriginX = 123, PageOriginY = 456 };
            var back = RoundTrip(layout);
            Assert.Equal("Horizontal", back.PanAxis);
            Assert.Equal(0.5, back.PageFraction, 9);
            Assert.Equal(123, back.PageOriginX, 9);

            string json = Json(new FolderLayout());
            Assert.DoesNotContain("PanAxis", json);
            Assert.DoesNotContain("PageFraction", json);
        }

        private static string Json(FolderLayout l)
        {
            using (var ms = new MemoryStream())
            {
                new DataContractJsonSerializer(typeof(FolderLayout)).WriteObject(ms, l);
                return Encoding.UTF8.GetString(ms.ToArray());
            }
        }

        private static FolderLayout RoundTrip(FolderLayout l)
        {
            using (var ms = new MemoryStream(Encoding.UTF8.GetBytes(Json(l))))
                return (FolderLayout)new DataContractJsonSerializer(typeof(FolderLayout)).ReadObject(ms);
        }
    }
}
