using InfiniDesktop.LiveWindows;
using InfiniDesktop.Native;
using InfiniDesktop.Plugins;
using Xunit;

namespace InfiniDesktop.Tests
{
    /// <summary>Phase 23 (#12): live window pictures.</summary>
    public class LiveWindowTests
    {
        [Fact]
        public void A_point_on_the_picture_maps_to_the_same_spot_of_the_window()
        {
            var window = new RECT { Left = 1000, Top = 500, Right = 1800, Bottom = 1100 }; // 800×600
            // A 400×400 picture: the window fits as 400×300, 50 from the top.
            Assert.Equal((1000, 500), LiveNative.MapToWindow(400, 400, window, 0, 50).Value);
            Assert.Equal((1400, 800), LiveNative.MapToWindow(400, 400, window, 200, 200).Value); // the middle
            Assert.Null(LiveNative.MapToWindow(400, 400, window, 200, 20));   // above the window's picture
            Assert.Null(LiveNative.MapToWindow(400, 400, window, 200, 360));  // below it
            Assert.Null(LiveNative.MapToWindow(400, 400, new RECT(), 10, 10)); // no window size
        }

        [Fact]
        public void A_window_moved_to_another_display_keeps_its_place_and_fits()
        {
            var from = new RECT { Left = 0, Top = 0, Right = 3840, Bottom = 2100 };
            var to = new RECT { Left = 3840, Top = 0, Right = 5760, Bottom = 1040 };   // a smaller display to the right
            var win = new RECT { Left = 100, Top = 50, Right = 900, Bottom = 650 };    // 800×600
            var moved = LiveNative.PlaceOn(win, from, to);
            Assert.Equal((3940, 50, 800, 600), (moved.Left, moved.Top, moved.Width, moved.Height)); // same offset in its work area
            var big = new RECT { Left = 3000, Top = 1500, Right = 6000, Bottom = 3600 }; // 3000×2100, near the bottom right
            var fitted = LiveNative.PlaceOn(big, from, to);
            Assert.Equal((3840, 0, 1920, 1040), (fitted.Left, fitted.Top, fitted.Width, fitted.Height)); // shrunk to fit, inside
        }

        [Fact]
        public void An_ignored_monitor_is_kept_in_the_settings_once()
        {
            var s = new AppSettings { IgnoredMonitors = new System.Collections.Generic.List<string> { @"\\.\DISPLAY3", @"\\.\display3", "", null } }.Sanitized();
            Assert.Equal(new[] { @"\\.\DISPLAY3" }, s.IgnoredMonitors);
        }

        [Fact]
        public unsafe void A_map_picture_is_shrunk_keeping_its_shape_and_made_opaque()
        {
            // 8×4, left half red, right half blue, alpha 0 (as GDI windows capture), rows padded to 40 bytes.
            int w = 8, h = 4, pitch = 40;
            var src = new byte[pitch * h];
            for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++)
                {
                    int o = y * pitch + x * 4;
                    if (x < 4) src[o + 2] = 200; else src[o] = 200;
                }
            fixed (byte* p = src)
            {
                var px = WindowCapture.Shrink((System.IntPtr)p, pitch, w, h, maxWidth: 4);
                Assert.Equal((4, 2), (px.Width, px.Height));
                Assert.Equal((0, 0, 200, 255), (px.Bgra[0], px.Bgra[1], px.Bgra[2], px.Bgra[3]));   // left: red, opaque
                Assert.Equal((200, 0, 0, 255), (px.Bgra[12], px.Bgra[13], px.Bgra[14], px.Bgra[15])); // right: blue
                var same = WindowCapture.Shrink((System.IntPtr)p, pitch, w, h, maxWidth: 100);
                Assert.Equal((8, 4), (same.Width, same.Height)); // never made larger
            }
        }

        [Fact]
        public void A_live_picture_is_named_after_its_window_and_runs_no_plugin()
        {
            var inst = new HostedInstance { PluginId = LiveWindow.PluginId, Window = new LiveWindow { Title = "Notes" } };
            Assert.Equal("Live: Notes", inst.Name);
            Assert.Null(inst.Manifest);
            Assert.False(inst.IsRunning);
            Assert.Equal(new[] { 60, 30, 5 }, LiveWindow.Rates);
        }
    }
}
