using System;
using System.IO;
using Xunit;

namespace InfiniDesktop.Tests
{
    /// <summary>Phase 28: how the boxes on the maps look, hand-edited in settings.json ("MapLook").</summary>
    [Collection("settings file")]
    public sealed class MapLookTests : IDisposable
    {
        private readonly string _saved = AppSettings.PathOnDisk;
        private readonly string _dir = Path.Combine(Path.GetTempPath(), "InfiniDesktopTests-" + Guid.NewGuid().ToString("N"));

        public MapLookTests()
        {
            Directory.CreateDirectory(_dir);
            AppSettings.PathOnDisk = Path.Combine(_dir, "settings.json");
        }

        public void Dispose()
        {
            AppSettings.PathOnDisk = _saved;
            try { Directory.Delete(_dir, true); } catch { }
        }

        [Fact]
        public void Every_value_is_written_out_so_the_file_shows_what_can_be_changed()
        {
            new AppSettings().Save();
            string json = File.ReadAllText(AppSettings.PathOnDisk);
            foreach (var key in new[] { "\"MapLook\"", "\"OtherComputers\"", "\"OtherMonitors\"", "\"Bookmarks\"", "\"Outline\"", "\"OutlineOpacity\"", "\"FillOpacity\"", "\"LabelOpacity\"" })
                Assert.Contains(key, json);
            var look = AppSettings.Load().MapLook;
            Assert.Equal(BoxLook.Solid, look.OtherComputers.Outline); // the new default: a solid, fainter outline
        }

        [Fact]
        public void An_older_settings_file_gets_the_section_written_in_at_start()
        {
            File.WriteAllText(AppSettings.PathOnDisk, "{\"CornerMap\":true}");
            AppSettings.Load();
            string json = File.ReadAllText(AppSettings.PathOnDisk);
            Assert.Contains("\"MapLook\"", json);
            Assert.Contains("\"Renderer\":\"Auto\"", json.Replace(" ", "")); // Phase 29
            Assert.Contains("\"CornerMap\":true", json.Replace(" ", ""));
            var stamp = File.GetLastWriteTimeUtc(AppSettings.PathOnDisk);
            System.Threading.Thread.Sleep(30);
            AppSettings.Load();                                                     // already there: not written again
            Assert.Equal(stamp, File.GetLastWriteTimeUtc(AppSettings.PathOnDisk));
        }

        [Fact]
        public void A_hand_edit_is_kept_and_mistakes_fall_back_to_the_defaults()
        {
            File.WriteAllText(AppSettings.PathOnDisk,
                "{\"MapLook\":{\"OtherComputers\":{\"Color\":\"#FF0000\",\"Outline\":\"dashed\",\"OutlineOpacity\":2,\"LabelOpacity\":0.25}," +
                "\"Bookmarks\":{\"Color\":\"not a colour\",\"Outline\":\"wavy\"}}}");
            var look = AppSettings.Load().MapLook;
            var c = look.OtherComputers;
            Assert.Equal(("#FF0000", BoxLook.Dashed, 1.0, 0.25), (c.Color, c.Outline, c.OutlineOpacity.Value, c.LabelOpacity.Value)); // case-insensitive, clamped
            Assert.Equal(MapLook.DefaultOtherComputers.FillOpacity, c.FillOpacity);                                   // missing: default
            Assert.Equal((MapLook.DefaultBookmarks.Color, MapLook.DefaultBookmarks.Outline), (look.Bookmarks.Color, look.Bookmarks.Outline));
            Assert.Equal(MapLook.DefaultOtherMonitors.Color, look.OtherMonitors.Color);                               // a whole box missing: defaults
        }

        [Theory]
        [InlineData("swapchain", "SwapChain")]
        [InlineData("WPF", "WPF")]
        [InlineData("Auto", "Auto")]
        [InlineData("DirectX 12", "Auto")]
        public void The_renderer_setting_is_read_loosely(string written, string read)
        {
            File.WriteAllText(AppSettings.PathOnDisk, "{\"Renderer\":\"" + written + "\"}");
            Assert.Equal(read, AppSettings.Load().Renderer);
        }

        [Fact]
        public void Opacities_become_the_colours_alpha()
        {
            var b = BoxLook.Complete(new BoxLook { Color = "#80102030", OutlineOpacity = 0.5, FillOpacity = 0, LabelOpacity = 1, Outline = BoxLook.None }, MapLook.DefaultBookmarks);
            Assert.Equal(0x80102030u, b.LabelArgb);   // the colour's own alpha times 1
            Assert.Equal(0x00102030u, b.FillArgb);
            Assert.False(b.HasOutline);              // None: no outline whatever its opacity
            Assert.Null(BoxLook.Complete(new BoxLook { Outline = BoxLook.Solid }, MapLook.DefaultBookmarks).Dashes);
            Assert.NotNull(BoxLook.Complete(new BoxLook { Outline = BoxLook.Dotted }, MapLook.DefaultBookmarks).Dashes);
        }
    }
}
