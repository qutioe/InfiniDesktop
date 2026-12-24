using System.Collections.Generic;
using InfiniDesktop.Canvas;
using InfiniDesktop.Input;
using InfiniDesktop.Navigation;
using InfiniDesktop.Surface;
using Xunit;

namespace InfiniDesktop.Tests
{
    /// <summary>Phase 6: minimap geometry, the stack order, the hotkey parser, the camera fly-to and touch gestures.</summary>
    public class ControlSurfaceTests
    {
        // ───────────────────────── Minimap (D2/D3) ─────────────────────────

        [Fact]
        public void Map_round_trips_between_canvas_and_map_coordinates()
        {
            var g = new MinimapGeometry(new CanvasRect(1000, 2000, 4000, 2000), 400, 200);
            var (mx, my) = g.ToMap(3000, 3000);
            var (cx, cy) = g.ToCanvas(mx, my);
            Assert.Equal(3000, cx, 6);
            Assert.Equal(3000, cy, 6);
            Assert.Equal(0.1, g.Scale, 6);
        }

        [Fact]
        public void Map_letterboxes_to_keep_the_aspect_ratio_and_centres_the_world()
        {
            // A square world in a wide map: the world grows sideways, still centred on the same point.
            var g = new MinimapGeometry(new CanvasRect(0, 0, 1000, 1000), 400, 200);
            Assert.Equal(0.2, g.Scale, 6);
            Assert.Equal(2000, g.World.Width, 6);
            Assert.Equal(500, g.World.X + g.World.Width / 2, 6);
        }

        [Fact]
        public void Content_extent_covers_content_and_view_with_a_margin_inside_the_canvas()
        {
            var content = new CanvasRect(5000, 5000, 4000, 2000);
            var view = new CanvasRect(12000, 5000, 1920, 1080);
            var e = MinimapGeometry.Extent(MapExtentMode.Content, content, view);
            Assert.True(e.X < 5000 && e.Right > view.Right, "content and view inside");
            double span = view.Right - 5000;
            Assert.True(e.Width >= span * 1.19, "about 10 % on each side");

            var corner = MinimapGeometry.Extent(MapExtentMode.Content, new CanvasRect(0, 0, 100, 100), new CanvasRect(0, 0, 1920, 1080));
            Assert.True(corner.X >= 0 && corner.Y >= 0, "clamped to the canvas");
        }

        [Fact]
        public void Whole_canvas_extent_is_the_canvas()
        {
            var e = MinimapGeometry.Extent(MapExtentMode.WholeCanvas, null, new CanvasRect(0, 0, 10, 10));
            Assert.Equal(CanvasShape.LegacySide, e.Width);
            Assert.Equal(CanvasShape.LegacySide, e.Height);
        }

        [Fact]
        public void Camera_centres_on_a_clicked_map_point()
        {
            var g = new MinimapGeometry(new CanvasRect(0, 0, 4000, 2000), 400, 200);
            var (x, y) = g.CameraCenteredAt(200, 100, 1000, 500);
            Assert.Equal(1500, x, 6);
            Assert.Equal(750, y, 6);
        }

        // ───────────────────────── Top-level stack order (D4) ─────────────────────────

        [Fact]
        public void Stack_order_keeps_Home_first_and_appends_unlisted_entries()
        {
            var entries = new List<string> { @"C:\Users\u\Desktop", @"C:\", @"D:\", @"E:\" };
            var ordered = NavigationModel.ApplyOrder(entries, new[] { @"E:\", @"X:\", @"C:\" });
            Assert.Equal(new[] { @"C:\Users\u\Desktop", @"E:\", @"C:\", @"D:\" }, ordered);
        }

        [Fact]
        public void Navigation_model_uses_the_preferred_order_for_siblings()
        {
            var nav = new NavigationModel(@"C:\Users\u\Desktop", () => new List<string> { @"C:\Users\u\Desktop", @"C:\", @"D:\" })
            {
                PreferredOrder = new[] { @"D:\", @"C:\" },
            };
            Assert.Equal(@"D:\", nav.Sibling(@"C:\Users\u\Desktop", +1));
            Assert.Equal(@"C:\", nav.Sibling(@"D:\", +1));
        }

        // ───────────────────────── Hotkey (F1) ─────────────────────────

        [Theory]
        [InlineData("Win+Alt+Space", 8u | 1u, 0x20u)]
        [InlineData("ctrl + shift + F12", 2u | 4u, 0x7Bu)]
        [InlineData("Alt+D", 1u, (uint)'D')]
        [InlineData("F9", 0u, 0x78u)]
        public void Hotkeys_parse(string text, uint mods, uint vk)
        {
            Assert.True(GlobalHotkey.TryParse(text, out uint m, out uint k));
            Assert.Equal(mods, m);
            Assert.Equal(vk, k);
        }

        [Theory]
        [InlineData("")]
        [InlineData("Space")]        // a bare key would swallow typing
        [InlineData("Ctrl+A+B")]     // two keys
        [InlineData("Ctrl+Banana")]
        [InlineData("Ctrl+65")]
        public void Bad_hotkeys_are_rejected(string text) => Assert.False(GlobalHotkey.TryParse(text, out _, out _));

        // ───────────────────────── Camera fly-to (D3) ─────────────────────────

        [Fact]
        public void Fly_to_eases_out_and_lands_exactly()
        {
            var cam = new KineticCamera();
            cam.SetViewport(1000, 500);
            cam.MoveTo(1000, 1000);
            cam.AnimateTo(3000, 1000, 0.25);
            Assert.True(cam.IsCoasting);
            cam.Step(0.05);
            double first = cam.X - 1000;
            cam.Step(0.05);
            double second = cam.X - 1000 - first;
            Assert.True(first > second, "ease-out: the first step is the longest");
            for (int i = 0; i < 10; i++) cam.Step(0.05);
            Assert.Equal(3000, cam.X, 6);
            Assert.False(cam.IsCoasting);
        }

        [Fact]
        public void Grabbing_the_canvas_stops_a_fly_to()
        {
            var cam = new KineticCamera();
            cam.SetViewport(1000, 500);
            cam.MoveTo(1000, 1000);
            cam.AnimateTo(3000, 1000);
            cam.BeginDrag(0);
            Assert.False(cam.IsCoasting);
            Assert.False(cam.Step(0.05));
        }

        // ───────────────────────── Touch gestures (E2) ─────────────────────────

        private sealed class Sink : ITouchGestureSink
        {
            public readonly List<string> Log = new List<string>();
            public void Tap(int x, int y, double t) => Log.Add($"tap {x},{y}");
            public void PanBegin(int x, int y, double t) => Log.Add($"pan {x},{y}");
            public void PanMove(int x, int y, double t) => Log.Add("panmove");
            public void PanEnd(int x, int y, double t) => Log.Add("panend");
            public void HoldBegin(int x, int y, double t) => Log.Add($"hold {x},{y}");
            public void HoldMove(int x, int y, double t) => Log.Add("holdmove");
            public void HoldEnd(int x, int y, double t, bool moved) => Log.Add(moved ? "holdend moved" : "holdend still");
            public void Swipe(int direction) => Log.Add($"swipe {direction}");
            public void Pinch(int direction, int x, int y) => Log.Add($"pinch {direction}");
        }

        [Fact]
        public void A_quick_touch_is_a_tap_at_the_press_point()
        {
            var s = new Sink(); var g = new TouchGestures(s);
            g.Down(1, 100, 100, 0);
            g.Move(1, 104, 103, 0.05); // within the slop
            g.Up(1, 104, 103, 0.1);
            Assert.Equal(new[] { "tap 100,100" }, s.Log);
            Assert.False(g.IsActive);
        }

        [Fact]
        public void A_finger_drag_pans()
        {
            var s = new Sink(); var g = new TouchGestures(s);
            g.Down(1, 100, 100, 0);
            g.Move(1, 140, 100, 0.05);
            g.Move(1, 180, 100, 0.1);
            g.Up(1, 180, 100, 0.15);
            Assert.Equal(new[] { "pan 100,100", "panmove", "panmove", "panend" }, s.Log);
        }

        [Fact]
        public void A_held_finger_becomes_a_hold_that_drags_or_opens_the_menu()
        {
            var s = new Sink(); var g = new TouchGestures(s);
            g.Down(1, 100, 100, 0);
            g.Tick(0.3);
            Assert.Empty(s.Log);
            g.Tick(0.55);
            g.Move(1, 160, 100, 0.7);
            g.Up(1, 160, 100, 0.8);
            Assert.Equal(new[] { "hold 100,100", "holdmove", "holdend moved" }, s.Log);

            s.Log.Clear();
            g.DownHeld(1, 50, 50, 1.0); // Windows' emulation already decided it's held
            g.Up(1, 50, 50, 1.2);
            Assert.Equal(new[] { "hold 50,50", "holdend still" }, s.Log);
        }

        [Fact]
        public void Two_fingers_swipe_sideways_between_siblings()
        {
            var s = new Sink(); var g = new TouchGestures(s);
            g.Down(1, 500, 400, 0);
            g.Down(2, 500, 600, 0.01);
            for (int i = 1; i <= 10; i++) { g.Move(1, 500 - 20 * i, 400, 0.01 * i); g.Move(2, 500 - 20 * i, 600, 0.01 * i); }
            g.Up(1, 300, 400, 0.2); g.Up(2, 300, 600, 0.2);
            Assert.Equal(new[] { "swipe 1" }, s.Log); // fingers moved left: the next sibling, once
        }

        [Fact]
        public void Two_fingers_spreading_or_pinching_navigate_in_or_out()
        {
            var s = new Sink(); var g = new TouchGestures(s);
            g.Down(1, 400, 500, 0); g.Down(2, 600, 500, 0);
            g.Move(1, 300, 500, 0.1); g.Move(2, 700, 500, 0.1);
            g.Up(1, 300, 500, 0.2); g.Up(2, 700, 500, 0.2);
            g.Down(1, 300, 500, 1); g.Down(2, 700, 500, 1);
            g.Move(1, 450, 500, 1.1); g.Move(2, 550, 500, 1.1);
            g.Up(1, 450, 500, 1.2); g.Up(2, 550, 500, 1.2);
            Assert.Equal(new[] { "pinch 1", "pinch -1" }, s.Log);
        }

        [Fact]
        public void A_second_finger_ends_a_pan_and_never_taps()
        {
            var s = new Sink(); var g = new TouchGestures(s);
            g.Down(1, 100, 100, 0);
            g.Move(1, 150, 100, 0.05);
            g.Down(2, 150, 300, 0.1);
            g.Up(2, 150, 300, 0.2);
            g.Up(1, 150, 100, 0.25);
            Assert.Equal(new[] { "pan 100,100", "panmove", "panend" }, s.Log);
        }

        [Fact]
        public void A_second_tap_near_the_first_lands_on_it_so_it_double_clicks()
        {
            var s = new Sink(); var g = new TouchGestures(s) { DoubleTapSeconds = 0.5 };
            g.Down(1, 100, 100, 0); g.Up(1, 100, 100, 0.05);
            g.Down(1, 109, 95, 0.3); g.Up(1, 109, 95, 0.35);
            g.Down(1, 109, 95, 2.0); g.Up(1, 109, 95, 2.05); // much later: its own point
            Assert.Equal(new[] { "tap 100,100", "tap 100,100", "tap 109,95" }, s.Log);
        }

        [Fact]
        public void Lifting_a_finger_spends_a_two_finger_gesture()
        {
            var s = new Sink(); var g = new TouchGestures(s);
            g.Down(1, 500, 400, 0); g.Down(2, 500, 600, 0);
            g.Up(2, 500, 600, 0.1);
            g.Down(3, 900, 600, 0.2);              // put back far away
            g.Move(3, 910, 600, 0.3);
            g.Move(1, 505, 400, 0.3);
            g.Up(1, 505, 400, 0.4); g.Up(3, 910, 600, 0.4);
            Assert.Empty(s.Log);                   // no stale swipe or pinch
        }

        [Fact]
        public void A_lost_contact_ends_the_gesture_without_a_menu()
        {
            var s = new Sink(); var g = new TouchGestures(s);
            g.DownHeld(1, 10, 10, 0);
            g.Cancel(0.1);
            Assert.Equal(new[] { "hold 10,10", "holdend moved" }, s.Log);
            Assert.False(g.IsActive);
        }
    }
}
