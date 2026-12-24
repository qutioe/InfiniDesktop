using System.IO;
using System.Runtime.Serialization.Json;
using InfiniDesktop.Backgrounds;
using Xunit;

namespace InfiniDesktop.Tests
{
    /// <summary>Phase 8: background layout geometry and settings.</summary>
    public class BackgroundTests
    {
        [Fact]
        public void Screen_sizing_modes_match_windows()
        {
            // A 2:1 picture on a 4:3 screen.
            var fill = BackgroundLayout.ScreenFixed(2000, 1000, 1200, 900, "Fill");
            Assert.Equal(900, fill.h, 6);          // covers the height…
            Assert.Equal(1800, fill.w, 6);         // …and overflows the width, centred
            Assert.Equal(-300, fill.x, 6);

            var fit = BackgroundLayout.ScreenFixed(2000, 1000, 1200, 900, "Fit");
            Assert.Equal(1200, fit.w, 6);          // fits the width
            Assert.Equal(150, fit.y, 6);           // letterboxed, centred

            Assert.Equal((0d, 0d, 1200d, 900d), BackgroundLayout.ScreenFixed(2000, 1000, 1200, 900, "Stretch"));
            Assert.Equal((-400d, -50d, 2000d, 1000d), BackgroundLayout.ScreenFixed(2000, 1000, 1200, 900, "Center"));
        }

        [Fact]
        public void A_tile_fills_the_screen_times_the_scale()
        {
            var (w, h) = BackgroundLayout.TileSize(2000, 1000, 1200, 900, 1);
            Assert.Equal(1800, w, 6);
            Assert.Equal(900, h, 6);
            Assert.Equal(450, BackgroundLayout.TileSize(2000, 1000, 1200, 900, 0.5).h, 6);
        }

        [Theory]
        [InlineData(1.0)]
        [InlineData(0.5)]
        [InlineData(0.2)]
        public void A_canvas_image_is_centred_when_the_view_is_centred_on_its_anchor(double p)
        {
            double vw = 1600, vh = 900, ax = 10000, ay = 8000;
            var (cx, cy) = BackgroundLayout.Centre(ax, ay, ax - vw / 2, ay - vh / 2, p, vw, vh);
            Assert.Equal(vw / 2, cx, 6);
            Assert.Equal(vh / 2, cy, 6);
            // Panning 100 units moves it 100 × p on screen.
            var (cx2, _) = BackgroundLayout.Centre(ax, ay, ax - vw / 2 + 100, ay - vh / 2, p, vw, vh);
            Assert.Equal(-100 * p, cx2 - cx, 6);
        }

        [Fact]
        public void Background_values_are_sanitized()
        {
            var r = new BackgroundRecord { Kind = "Video", ColourHex = "nope", Parallax = 7, Scale = -1, ImageOpacity = double.NaN, GridOpacity = 3, Sizing = "Zoom", Overflow = "Mirror" }.Sanitized();
            Assert.Equal(BackgroundRecord.Colour, r.Kind);
            Assert.Equal(BackgroundRecord.DefaultColour, r.ColourHex);
            Assert.Equal(1, r.Parallax);
            Assert.Equal(0.1, r.Scale);
            Assert.Equal(1, r.ImageOpacity);
            Assert.Equal(1, r.GridOpacity);
            Assert.Equal("Fill", r.Sizing);
            Assert.Equal("Tile", r.Overflow);
        }

        [Fact]
        public void A_grid_only_override_keeps_its_kind()
        {
            var r = new BackgroundRecord { Kind = BackgroundRecord.Default, GridOpacity = 0.4 }.Sanitized();
            Assert.Equal(BackgroundRecord.Default, r.Kind);
            Assert.Equal(0.4, r.GridOpacity);
        }

        [Theory]
        [InlineData("#112233", 0xFF112233u)]
        [InlineData("aabbcc", 0xFFAABBCCu)]
        [InlineData("#12345", null)]
        [InlineData("#GG0000", null)]
        public void Colours_parse(string hex, uint? argb) => Assert.Equal(argb, BackgroundRecord.ParseColour(hex));

        [Fact]
        public void A_saved_background_round_trips_with_defaults_for_missing_fields()
        {
            var ser = new DataContractJsonSerializer(typeof(BackgroundRecord));
            using (var ms = new MemoryStream(System.Text.Encoding.UTF8.GetBytes("{\"Kind\":\"Image\",\"ImageFile\":\"abc.jpg\"}")))
            {
                var r = ((BackgroundRecord)ser.ReadObject(ms)).Sanitized();
                Assert.Equal(BackgroundRecord.Image, r.Kind);
                Assert.Equal(1, r.ImageOpacity); // absent: fully shown (B5)
                Assert.Equal(1, r.Scale);
                Assert.Equal("Tile", r.Overflow);
                Assert.Null(r.GridOpacity);      // absent: use the global grid
            }
        }
    }
}
