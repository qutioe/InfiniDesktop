using System;
using System.IO;
using System.Linq;
using InfiniDesktop.Canvas;
using InfiniDesktop.Input;
using InfiniDesktop.Navigation;
using InfiniDesktop.Rendering;
using InfiniDesktop.Shell;
using Xunit;

namespace InfiniDesktop.Tests
{
    public class FisheyeTests
    {
        // 1920-wide view, 80% focus, camera centered on the canvas: plenty of canvas on both sides.
        private static FisheyeAxis Centered() => new FisheyeAxis(1920, 0.8, 10000, 20000);

        [Fact]
        public void Focus_region_is_exactly_normal_panning()
        {
            var ax = Centered();
            Assert.Equal(192, ax.FocusLow, 6);
            Assert.Equal(1728, ax.FocusHigh, 6);
            // Normal mode: screen = canvas − camera, camera = center − view/2 = 9040.
            foreach (double x in new[] { 9232.0, 9500, 10000, 10700, 10768 })
                Assert.Equal(x - 9040, ax.ToScreen(x), 6);
            Assert.Equal(1, ax.Scale(10000));
        }

        [Fact]
        public void Canvas_edges_land_on_screen_edges()
        {
            var ax = Centered();
            Assert.Equal(0, ax.ToScreen(0), 3);
            Assert.Equal(1920, ax.ToScreen(20000), 3);
        }

        [Fact]
        public void Mapping_is_monotonic_continuous_and_smooth_at_the_focus_edge()
        {
            var ax = Centered();
            double prev = double.NegativeInfinity;
            for (double x = 0; x <= 20000; x += 25)
            {
                double s = ax.ToScreen(x);
                Assert.True(s > prev, $"not increasing at {x}");
                prev = s;
            }
            // Slope ≈ 1 just past the focus edge (C1 continuity), then falls off.
            double edge = 10768, h = 0.01;
            Assert.Equal(1, (ax.ToScreen(edge + h) - ax.ToScreen(edge)) / h, 2);
            Assert.True(ax.Scale(edge + 500) < 0.5);
            Assert.True(ax.Scale(edge + 5000) < ax.Scale(edge + 500));
        }

        [Fact]
        public void ToCanvas_inverts_ToScreen()
        {
            var ax = new FisheyeAxis(1920, 0.7, 3000, 20000); // lopsided: little canvas on the left, lots on the right
            foreach (double x in new[] { 0.0, 500, 2400, 3000, 3700, 6000, 15000, 20000 })
                Assert.Equal(x, ax.ToCanvas(ax.ToScreen(x)), 3);
        }

        [Fact]
        public void A_side_with_less_canvas_than_screen_stays_one_to_one()
        {
            // Camera at the canvas's left edge: 960 − 768 = 192 units left of the focus, exactly the screen space there.
            var ax = new FisheyeAxis(1920, 0.8, 960, 20000);
            Assert.Equal(0, ax.ToScreen(0), 6);
            Assert.Equal(100, ax.ToScreen(100), 6);
            Assert.Equal(1, ax.Scale(50));
        }

        [Fact]
        public void An_uncompressed_side_is_touchable_to_the_screen_edge()
        {
            // Camera clamped at the left canvas edge: the left strip is 1:1 and must stay reachable (review finding 1).
            var ax = new FisheyeAxis(1920, 0.8, 960, 20000);
            Assert.Equal(0, ax.TouchLow);
            Assert.True(ax.InFocus(50));
            Assert.Equal(ax.FocusHigh, ax.TouchHigh); // the right side is compressed: focus edge as usual
            var centered = new FisheyeAxis(1920, 0.8, 10000, 20000);
            Assert.Equal(centered.FocusLow, centered.TouchLow);
        }

        [Fact]
        public void Rectangles_map_to_rectangles()
        {
            var view = new FisheyeView(9040, 9460, 1920, 1080, 0.8);
            var r = view.ToScreen(new CanvasRect(15000, 2000, 1000, 500));
            Assert.True(r.X > view.FocusRect.Right && r.Bottom < view.FocusRect.Y);
            Assert.True(r.Width > 0 && r.Width < 1000);
        }

        [Fact]
        public void SolveA_hits_the_screen_edge()
        {
            double a = FisheyeAxis.SolveA(192, 9232);
            Assert.Equal(192, a * Math.Log(1 + 9232 / a), 6);
            Assert.Equal(0, FisheyeAxis.SolveA(192, 100));
            Assert.Equal(0, FisheyeAxis.SolveA(0, 9000));
        }
    }

    public class EdgeRadarTests
    {
        [Fact]
        public void Dots_sit_on_the_edge_in_the_icons_direction()
        {
            var (x, y) = EdgeRadar.Project(1920, 1080, 5000, 0);       // straight right
            Assert.Equal(1920 - EdgeRadar.Inset, x, 6);
            Assert.Equal(540, y, 6);
            (x, y) = EdgeRadar.Project(1920, 1080, 0, -9000);          // straight up
            Assert.Equal(960, x, 6);
            Assert.Equal(EdgeRadar.Inset, y, 6);
            (x, y) = EdgeRadar.Project(1920, 1080, 4000, 4000);        // diagonal: the nearer (bottom) edge wins
            Assert.Equal(1080 - EdgeRadar.Inset, y, 6);
            Assert.Equal(960 + 535, x, 6);
        }

        [Fact]
        public void Nearest_placement_keeps_a_dot_level_with_its_icon_at_any_distance()
        {
            // Icon 300 DIPs down from the top, far off to the left: the dot stays at that height on the left edge.
            Assert.Equal((EdgeRadar.Inset, 300.0), EdgeRadar.ProjectNearest(1920, 1080, -500, 300));
            Assert.Equal((EdgeRadar.Inset, 300.0), EdgeRadar.ProjectNearest(1920, 1080, -50000, 300));
            // Off at a diagonal: the corner.
            Assert.Equal((1920 - EdgeRadar.Inset, 1080 - EdgeRadar.Inset), EdgeRadar.ProjectNearest(1920, 1080, 9000, 9000));
        }

        [Fact]
        public void Opacity_falls_with_distance_but_never_vanishes()
        {
            Assert.Equal(1, EdgeRadar.Opacity(0), 6);
            Assert.True(EdgeRadar.Opacity(1000) > EdgeRadar.Opacity(5000));
            Assert.True(EdgeRadar.Opacity(1e9) >= EdgeRadar.OpacityFloor - 1e-9);
        }

        [Fact]
        public void Distance_is_measured_to_the_view_rectangle()
        {
            var view = new CanvasRect(0, 0, 100, 100);
            Assert.Equal(0, EdgeRadar.DistanceOutside(view, 50, 50));
            Assert.Equal(50, EdgeRadar.DistanceOutside(view, 150, 50));
            Assert.Equal(5, EdgeRadar.DistanceOutside(view, 103, 104), 6);
        }
    }

    public class IconColorTests
    {
        private static IconPixels Solid(byte b, byte g, byte r, byte a, int count = 16)
        {
            var px = new byte[count * 4];
            for (int i = 0; i < count; i++) { px[i * 4] = b; px[i * 4 + 1] = g; px[i * 4 + 2] = r; px[i * 4 + 3] = a; }
            return new IconPixels { Width = count, Height = 1, Bgra = px };
        }

        [Fact]
        public void Transparent_pixels_do_not_darken_the_color()
        {
            // Half the pixels opaque red, half fully transparent: still red, not dark red.
            var p = Solid(0, 0, 255, 255, 8);
            var bgra = p.Bgra.Concat(new byte[8 * 4]).ToArray();
            uint c = IconColors.Amalgam(new IconPixels { Width = 16, Height = 1, Bgra = bgra });
            Assert.Equal(255u, (c >> 16) & 0xFF);
            Assert.True(((c >> 8) & 0xFF) < 10 && (c & 0xFF) < 10);
        }

        [Fact]
        public void Dark_icons_are_lifted_to_stay_visible_and_empty_ones_fall_back()
        {
            uint c = IconColors.Amalgam(Solid(10, 10, 10, 255));
            Assert.True(((c >> 16) & 0xFF) >= 150);
            Assert.Equal(IconColors.Fallback, IconColors.Amalgam(Solid(0, 0, 0, 0)));
            Assert.Equal(IconColors.Fallback, IconColors.Amalgam(null));
        }
    }

    public class BackgroundPreviewTests
    {
        [Fact]
        public void Preview_moves_at_the_parallax_factor_on_screen()
        {
            var p = new BackgroundPreview { BaseX = 5000, BaseY = 5000, AnchorX = 8000, AnchorY = 8000 };
            var (x0, y0) = p.CameraFor(8000, 8000, 0.5, 1920, 1080);
            Assert.Equal(5000, x0, 6);
            var (x1, _) = p.CameraFor(8100, 8000, 0.5, 1920, 1080);
            // Main moved 100 DIPs; the preview image (drawn at Scale) must move 50 DIPs on screen.
            Assert.Equal(50, (x1 - x0) * BackgroundPreview.Scale, 6);
            var (xFixed, _) = p.CameraFor(9000, 8000, 0, 1920, 1080);
            Assert.Equal(5000, xFixed, 6); // factor 0: classic fixed layer
        }

        [Fact]
        public void Preview_camera_stays_on_the_canvas()
        {
            var p = new BackgroundPreview { BaseX = 100, BaseY = 100, AnchorX = 8000, AnchorY = 8000 };
            var (x, y) = p.CameraFor(0, 0, 1, 1920, 1080);
            Assert.Equal(0, x);
            Assert.Equal(0, y);
        }

        [Fact]
        public void Cached_region_is_reused_until_the_view_leaves_it()
        {
            var p = new BackgroundPreview();
            Assert.True(p.NeedsRender(1000, 1000, 1920, 1080)); // nothing cached yet
            p.Region = BackgroundPreview.RegionAround(1000, 1000, 1920, 1080);
            p.Stale = false;
            p.Render = null;
            Assert.True(p.NeedsRender(1000, 1000, 1920, 1080)); // no surface
        }

        [Fact]
        public void Region_covers_the_visible_area_plus_a_margin_on_every_side()
        {
            var v = BackgroundPreview.VisibleRect(1000, 2000, 1920, 1080);
            var r = BackgroundPreview.RegionAround(1000, 2000, 1920, 1080);
            Assert.Equal(v.X - 1920 * BackgroundPreview.Margin, r.X, 6);
            Assert.Equal(v.Y - 1080 * BackgroundPreview.Margin, r.Y, 6);
            Assert.Equal(v.Width + 2 * 1920 * BackgroundPreview.Margin, r.Width, 6);
        }

        [Fact]
        public void The_preview_fills_the_whole_screen_at_its_scale()
        {
            // Drawn at Scale about the screen center, the visible area must cover the screen edge to edge.
            var v = BackgroundPreview.VisibleRect(1000, 2000, 1920, 1080);
            Assert.Equal(1920, v.Width * BackgroundPreview.Scale, 6);
            Assert.Equal(1080, v.Height * BackgroundPreview.Scale, 6);
            Assert.Equal(1000 + 960, v.X + v.Width / 2, 6); // centered on the camera view's center
            Assert.Equal(2000 + 540, v.Y + v.Height / 2, 6);
        }

        [Fact]
        public void Panning_within_the_margin_reuses_the_cache()
        {
            var p = new BackgroundPreview { Region = BackgroundPreview.RegionAround(1000, 1000, 1920, 1080), Stale = false };
            var r = p.Region.Value;
            var v = BackgroundPreview.VisibleRect(1000, 1000, 1920, 1080);
            Assert.True(v.X > r.X && v.Right < r.Right); // the visible area sits inside the cached region with room to pan
        }

        [Fact]
        public void Preview_looks_like_the_start_of_a_forward_transition()
        {
            var t = new DesktopTransition(TransitionKind.Forward);
            Assert.Equal(BackgroundPreview.Scale, t.IncomingScale, 9);
            Assert.Equal(BackgroundPreview.Opacity, t.IncomingOpacity, 9);
        }
    }

    [Collection("settings file")] // they all point AppSettings.PathOnDisk somewhere: not in parallel
    public sealed class AppSettingsTests : IDisposable
    {
        private readonly string _saved = AppSettings.PathOnDisk;
        private readonly string _dir = Path.Combine(Path.GetTempPath(), "InfiniDesktopTests", Guid.NewGuid().ToString("N"));

        public AppSettingsTests() => AppSettings.PathOnDisk = Path.Combine(_dir, "settings.json");
        public void Dispose()
        {
            AppSettings.PathOnDisk = _saved;
            try { Directory.Delete(_dir, true); } catch { }
        }

        /// <summary>0.5: safe defaults for someone new; someone who already used it keeps what they had.</summary>
        [Fact]
        public void A_first_start_opens_nothing_up_and_leaves_the_desktop_alone()
        {
            var s = AppSettings.Load();
            Assert.True(s.FirstStart);
            Assert.False(s.AcceptRemotePlugins);
            Assert.False(s.AcceptFilesFromComputers);
            Assert.False(s.StartAtLogin);
            s.StartInAWindow(new[] { @"\\.\DISPLAY2" });
            s.Save();
            var back = AppSettings.Load();
            Assert.False(back.FirstStart);
            Assert.Equal("Window", back.WindowMode);
            Assert.Equal(new[] { @"\\.\DISPLAY2" }, back.IgnoredMonitors);
            Assert.False(back.AcceptFilesFromComputers);

            File.WriteAllText(AppSettings.PathOnDisk, "{\"AcceptRemotePlugins\":true}"); // from before 0.5
            var older = AppSettings.Load();
            Assert.False(older.FirstStart);
            Assert.True(older.AcceptFilesFromComputers);
            Assert.Equal("Desktop", older.WindowMode);
        }

        [Fact]
        public void Settings_round_trip()
        {
            new AppSettings { BackgroundPreview = true, ParallaxFactor = 0.3, Mode = DisplayMode.Fisheye }.Save();
            var back = AppSettings.Load();
            Assert.True(back.BackgroundPreview);
            Assert.Equal(0.3, back.ParallaxFactor);
            Assert.Equal(DisplayMode.Fisheye, back.Mode);
        }

        [Fact]
        public void Missing_or_bad_values_fall_back_to_defaults()
        {
            Directory.CreateDirectory(_dir);
            File.WriteAllText(AppSettings.PathOnDisk, "{\"BackgroundPreview\":true,\"DisplayMode\":\"Sideways\",\"FisheyeFocus\":7}");
            var s = AppSettings.Load();
            Assert.True(s.BackgroundPreview);
            Assert.Equal(0.5, s.ParallaxFactor);       // absent → default, not 0
            Assert.Equal(DisplayMode.Normal, s.Mode);  // unknown name
            Assert.Equal(0.95, s.FisheyeFocus);        // clamped

            File.WriteAllText(AppSettings.PathOnDisk, "{\"DisplayMode\":\"7\"}");
            Assert.Equal(DisplayMode.Normal, AppSettings.Load().Mode); // a number isn't a mode name

            File.WriteAllText(AppSettings.PathOnDisk, "not json");
            Assert.False(AppSettings.Load().BackgroundPreview);
        }
    }

    public class FisheyeInteractionTests
    {
        private readonly CanvasScene _scene = new CanvasScene();
        private readonly KineticCamera _camera = new KineticCamera();
        private readonly CanvasInteraction _ix;
        private readonly CanvasItem _item;
        private double _t = 1000;

        public FisheyeInteractionTests()
        {
            _camera.SetViewport(1000, 1000);
            _camera.MoveTo(5000, 5000);
            _ix = new CanvasInteraction(_scene, _camera)
            {
                ScreenToCanvas = (x, y) => (x + _camera.X, y + _camera.Y),
                DpiScale = () => 1f,
                CanTouchItemsAt = (x, y) => x >= 100 && x < 900 && y >= 100 && y < 900, // focus region
                ClampPointer = (x, y) => (Math.Max(100, Math.Min(899, x)), Math.Max(100, Math.Min(899, y))),
                EdgeScroll = (x, y) => (x >= 900 ? 1000 : 0, 0),
            };
            _item = new CanvasItem { Kind = CanvasItemKind.File };
            _scene.Add(_item, 5500, 5500, CanvasScene.SmallIconSize, "x");
        }

        [Fact]
        public void Edge_scroll_stops_animating_when_the_camera_is_clamped()
        {
            _camera.MoveTo(20000, 5000); // right canvas edge: can't scroll further right
            var item = new CanvasItem { Kind = CanvasItemKind.File };
            _scene.Add(item, _camera.X + 500, 5500, CanvasScene.SmallIconSize, "x");
            _ix.Down(508, 508, InputModifiers.None, _t);
            for (int x = 520; x <= 960; x += 20) _ix.Move(x, 508, _t += 0.016);
            _ix.Tick(0.1);
            Assert.False(_ix.IsAnimating); // review finding 1: used to stay "animating" (and redrawing) forever
            _ix.Up(960, 508, _t += 0.016);
        }

        [Fact]
        public void A_long_stall_does_not_fling_the_lens()
        {
            _ix.Down(508, 508, InputModifiers.None, _t);
            for (int x = 520; x <= 960; x += 20) _ix.Move(x, 508, _t += 0.016);
            double before = _camera.X;
            _ix.Tick(2.0); // a 2 s frame (folder load, GC)
            Assert.Equal(before + 1000 * 0.1, _camera.X, 6); // capped at 0.1 s worth
            _ix.Up(960, 508, _t += 0.016);
        }

        [Fact]
        public void A_press_in_the_periphery_pans_even_over_an_icon()
        {
            // An icon whose 1:1 position is under the periphery point must not be picked.
            var hidden = new CanvasItem { Kind = CanvasItemKind.File };
            _scene.Add(hidden, 5950, 5500, CanvasScene.SmallIconSize, "x");
            _ix.Down(958, 508, InputModifiers.None, _t);
            _ix.Move(900, 508, _t += 0.016);
            _ix.Up(900, 508, _t += 0.016);
            Assert.Empty(_ix.Selection);
            Assert.Equal(5950, hidden.X);
            Assert.Equal(5058, _camera.X, 6);
        }

        [Fact]
        public void Dragging_an_icon_into_the_periphery_scrolls_the_lens_and_keeps_the_icon_at_the_edge()
        {
            _ix.Down(508, 508, InputModifiers.None, _t);
            for (int x = 520; x <= 960; x += 20) _ix.Move(x, 508, _t += 0.016);
            double camBefore = _camera.X;
            Assert.Equal(5899 - 8, _item.X, 0);       // clamped to the focus edge, not out at 960
            for (int i = 0; i < 10; i++) _ix.Tick(0.1);
            Assert.True(_ix.IsAnimating);
            Assert.Equal(camBefore + 1000, _camera.X, 6); // 1 s at 1000 units/s
            Assert.Equal(_camera.X + 899 - 8, _item.X, 0); // the icon rode along
            _ix.Up(960, 508, _t += 0.016);
            Assert.False(_ix.IsAnimating);
        }
    }
}
